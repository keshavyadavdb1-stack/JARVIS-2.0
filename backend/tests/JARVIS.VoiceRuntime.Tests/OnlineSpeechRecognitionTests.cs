using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.VoiceRuntime;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.VoiceRuntime.Tests;

public sealed class OnlineSpeechRecognitionTests
{
    [Theory]
    [InlineData(null, "en-US", "What time is it?")]
    [InlineData("en-IN", "en-IN", "Calculator kholo")]
    [InlineData("hi-IN", "hi-IN", "??? ????? ??? ????")]
    [InlineData("invalid", "en-US", "Show the open windows.")]
    public async Task RequestsSelectedLocaleAndPreservesFinalTranscript(string? configured, string language, string transcript)
    {
        using var server = CreatePipe(out var pipeName);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var runtime = Runtime(pipeName, configured);
        var pending = ReadAsync(runtime, deadline.Token);
        var request = await AcceptAsync(server, deadline.Token);
        Assert.Equal(language, request.GetProperty("language").GetString());
        Assert.Equal("transcribe", request.GetProperty("command").GetString());
        await WriteAsync(server, new { success = true, text = transcript, confidence = 0.84 }, deadline.Token);
        var result = await pending;
        Assert.Equal(transcript, result.Text);
        Assert.Equal(0.84, result.Confidence);
        Assert.Null(result.Failure);
    }

    [Theory]
    [InlineData("no_speech", SpeechRecognitionFailure.NoSpeech)]
    [InlineData("microphone", SpeechRecognitionFailure.MicrophoneUnavailable)]
    [InlineData("provider", SpeechRecognitionFailure.ProviderUnavailable)]
    [InlineData("timeout", SpeechRecognitionFailure.TimedOut)]
    public async Task WorkerFailureDoesNotBecomeACommand(string code, SpeechRecognitionFailure expected)
    {
        using var server = CreatePipe(out var pipeName);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var runtime = Runtime(pipeName, "hi-IN");
        var pending = ReadAsync(runtime, deadline.Token);
        await AcceptAsync(server, deadline.Token);
        await WriteAsync(server, new { success = false, text = "must not be delivered", errorCode = code }, deadline.Token);
        var result = await pending;
        Assert.Empty(result.Text);
        Assert.Equal(expected, result.Failure);
    }

    [Fact]
    public async Task CancellationClosesBlockedPipeAndNextRequestCanRun()
    {
        using var server = CreatePipe(out var pipeName);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var user = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var runtime = Runtime(pipeName, "en-US");
        var pending = ReadAsync(runtime, user.Token);
        await AcceptAsync(server, deadline.Token);
        user.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, await server.ReadAsync(new byte[1], deadline.Token));

        server.Disconnect();
        var next = ReadAsync(runtime, deadline.Token);
        await AcceptAsync(server, deadline.Token);
        await WriteAsync(server, new { success = true, text = "What time is it?" }, deadline.Token);
        Assert.Equal("What time is it?", (await next).Text);
    }

    [Fact]
    public async Task UnansweredWorkerRequestHonorsItsDeadline()
    {
        using var server = CreatePipe(out var pipeName);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var runtime = Runtime(pipeName, "en-US", TimeSpan.FromSeconds(3));
        var pending = ReadAsync(runtime, deadline.Token);
        await AcceptAsync(server, deadline.Token);
        Assert.Equal(SpeechRecognitionFailure.TimedOut, (await pending).Failure);
        Assert.Equal(0, await server.ReadAsync(new byte[1], deadline.Token));
    }

    [Fact]
    public async Task FirstTranscriptionStartsTheWorkerBeforeConnecting()
    {
        using var server = CreatePipe(out var pipeName);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var started = 0;
        using var runtime = new WindowsSttVoiceRuntime(
            NullLogger<WindowsSttVoiceRuntime>.Instance, null, null, () => "en-US",
            pipeName, TimeSpan.FromSeconds(5), () => Interlocked.Increment(ref started));

        var first = ReadAsync(runtime, deadline.Token);
        await AcceptAsync(server, deadline.Token);
        await WriteAsync(server, new { success = true, text = "first" }, deadline.Token);
        Assert.Equal("first", (await first).Text);
        Assert.Equal(1, Volatile.Read(ref started));

        server.Disconnect();
        var second = ReadAsync(runtime, deadline.Token);
        await AcceptAsync(server, deadline.Token);
        await WriteAsync(server, new { success = true, text = "second" }, deadline.Token);
        Assert.Equal("second", (await second).Text);
        Assert.True(Volatile.Read(ref started) >= 1);
    }

    private static WindowsSttVoiceRuntime Runtime(string pipeName, string? language, TimeSpan? timeout = null) =>
        new(NullLogger<WindowsSttVoiceRuntime>.Instance, null, null, () => language,
            pipeName, timeout ?? TimeSpan.FromSeconds(5));

    private static NamedPipeServerStream CreatePipe(out string name)
    {
        name = $"jarvis-fixture-{Guid.NewGuid():N}";
        return new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    private static async Task<JsonElement> AcceptAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await pipe.WaitForConnectionAsync(ct);
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        using var request = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
        return request.RootElement.Clone();
    }

    private static Task WriteAsync(NamedPipeServerStream pipe, object value, CancellationToken ct) =>
        pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value) + "\n"), ct).AsTask();

    private static async Task<SpeechTranscriptFragment> ReadAsync(WindowsSttVoiceRuntime runtime, CancellationToken ct)
    {
        await using var session = new SpeechCaptureSession(Guid.NewGuid(), CorrelationId.New());
        var fragments = new List<SpeechTranscriptFragment>();
        await foreach (var fragment in runtime.TranscribeAsync(session, ct)) fragments.Add(fragment);
        return Assert.Single(fragments, fragment => fragment.IsFinal);
    }
}
