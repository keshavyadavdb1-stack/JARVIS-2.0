using System.Runtime.CompilerServices;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Shell.Services;
using JARVIS.Shell.ViewModels;
using Xunit;

namespace JARVIS.Shell.Tests;

/// <summary>VoiceInputService: failures do not stop listening, empty text does nothing, cancel recovers.</summary>
public sealed class VoiceInputLifecycleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task FailedRecognition_DoesNotSendTurn_AndNextWakeCommandWorks()
    {
        var turns = new StreamingTurns(firstFragment: null);
        var vm = await NewViewModelAsync(turns);
        var stt = new ScriptedStt(
            async (call, ct, yield) =>
            {
                if (call == 1)
                {
                    yield(new SpeechTranscriptFragment { Text = "", IsFinal = true, Failure = SpeechRecognitionFailure.NoSpeech });
                    return;
                }
                await Task.Yield();
                yield(new SpeechTranscriptFragment { Text = "Tell me the current time", IsFinal = true });
            });
        var wake = new QueueWakeFixture();
        var voice = await Ui.Run(() => new VoiceInputService(vm, stt, wake));
        try
        {
            await WaitUntil(() => wake.WaitCount >= 1);
            wake.Trigger();
            await WaitUntil(() => stt.Calls == 1);
            await Task.Delay(200);
            Assert.Equal(0, turns.Calls);

            await WaitUntil(() => wake.WaitCount >= 2, TimeSpan.FromSeconds(8));
            wake.Trigger();
            var input = await turns.Received.Task.WaitAsync(Timeout);
            Assert.Equal("Tell me the current time", input.Text);
            Assert.Equal(InputModality.Voice, input.Modality);
        }
        finally
        {
            await Ui.Run(() => { vm.CancelCommand.Execute(null); voice.Dispose(); });
        }
    }

    [Fact]
    public async Task EmptyTranscript_DoesNotStartATurn()
    {
        var turns = new StreamingTurns(firstFragment: null);
        var vm = await NewViewModelAsync(turns);
        var stt = new ScriptedStt((call, ct, yield) =>
        {
            yield(new SpeechTranscriptFragment { Text = "   ", IsFinal = true });
            return Task.CompletedTask;
        });
        var wake = new QueueWakeFixture();
        var voice = await Ui.Run(() => new VoiceInputService(vm, stt, wake));
        try
        {
            await WaitUntil(() => wake.WaitCount >= 1);
            wake.Trigger();
            await WaitUntil(() => stt.Calls == 1);
            await Task.Delay(300);
            Assert.Equal(0, turns.Calls);
            Assert.Equal(OrbState.Active, await Ui.Run(() => vm.State));
        }
        finally
        {
            await Ui.Run(() => voice.Dispose());
        }
    }

    [Fact]
    public async Task ManualStop_CancelsCapture_AndMicrophoneWorksAgain()
    {
        var turns = new StreamingTurns(firstFragment: null);
        var vm = await NewViewModelAsync(turns);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stt = new ScriptedStt(async (call, ct, yield) =>
        {
            if (call == 1)
            {
                entered.TrySetResult();
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
                return;
            }
            await Task.Yield();
            yield(new SpeechTranscriptFragment { Text = "What is my CPU usage", IsFinal = true });
        });
        var voice = await Ui.Run(() => new VoiceInputService(vm, stt, null));
        try
        {
            await Ui.Run(() => vm.ToggleVoiceCommand.Execute(null));
            await entered.Task.WaitAsync(Timeout);
            await Ui.Run(() => vm.ToggleVoiceCommand.Execute(null));
            await WaitUntil(() => stt.Completed == 1);
            await Task.Delay(200);
            Assert.Equal(0, turns.Calls);

            await Ui.Run(() => vm.ToggleVoiceCommand.Execute(null));
            var input = await turns.Received.Task.WaitAsync(Timeout);
            Assert.Equal("What is my CPU usage", input.Text);
        }
        finally
        {
            await Ui.Run(() => { vm.CancelCommand.Execute(null); voice.Dispose(); });
        }
    }

    private static async Task<JARVIS.Shell.ViewModels.OrbViewModel> NewViewModelAsync(ITurnLifecycle turns)
    {
        var sessions = new FakeSessions();
        var vm = await Ui.Run(() => new OrbViewModel(turns, cancellation: null, sessions));
        await sessions.Created.Task.WaitAsync(Timeout);
        await Ui.Run(() => { });
        return vm;
    }

    private static async Task WaitUntil(Func<bool> condition, TimeSpan? timeout = null)
    {
        var end = DateTime.UtcNow + (timeout ?? Timeout);
        while (!condition())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException("Condition was not reached in time.");
            await Task.Delay(25);
        }
    }

    private sealed class ScriptedStt(Func<int, CancellationToken, Action<SpeechTranscriptFragment>, Task> script)
        : ISpeechToText
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        private int _completed;
        public int Completed => Volatile.Read(ref _completed);
        public bool RequiresInternet => false;

        public async IAsyncEnumerable<SpeechTranscriptFragment> TranscribeAsync(
            SpeechCaptureSession session, [EnumeratorCancellation] CancellationToken ct = default)
        {
            var call = Interlocked.Increment(ref _calls);
            var fragments = new List<SpeechTranscriptFragment>();
            try
            {
                await script(call, ct, fragments.Add);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _completed);
                throw;
            }
            ct.ThrowIfCancellationRequested();
            foreach (var fragment in fragments) yield return fragment;
            Interlocked.Increment(ref _completed);
        }
    }

    private sealed class QueueWakeFixture : IWakeWordDetector
    {
        private readonly object _lock = new();
        private readonly Queue<TaskCompletionSource<SpeechCaptureSession>> _waiters = new();
        private int _waitCount;
        public int WaitCount => Volatile.Read(ref _waitCount);
        public bool IsArmed { get; private set; }
        public Task ArmAsync(CancellationToken ct = default) { IsArmed = true; return Task.CompletedTask; }
        public Task DisarmAsync(CancellationToken ct = default) { IsArmed = false; return Task.CompletedTask; }
        public string? GetDeviceIdentifier() => null;

        public Task<SpeechCaptureSession> WaitForWakeAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _waitCount);
            var tcs = new TaskCompletionSource<SpeechCaptureSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock) _waiters.Enqueue(tcs);
            return tcs.Task.WaitAsync(ct);
        }

        public void Trigger()
        {
            TaskCompletionSource<SpeechCaptureSession>? waiter = null;
            lock (_lock)
                if (_waiters.Count > 0) waiter = _waiters.Dequeue();
            waiter?.TrySetResult(new SpeechCaptureSession(Guid.NewGuid(), CorrelationId.New()));
        }
    }
}
