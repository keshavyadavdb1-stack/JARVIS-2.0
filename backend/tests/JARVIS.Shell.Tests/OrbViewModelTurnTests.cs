using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Shell.ViewModels;
using JARVIS.Shell.Services;
using Xunit;

namespace JARVIS.Shell.Tests;

/// <summary>
/// Runs OrbViewModel on a real WPF dispatcher (STA thread with an Application), as the orb
/// window does, and drives it through its public commands.
/// </summary>
public sealed class OrbViewModelTurnTests
{
    [Fact]
    public async Task StreamingReply_CanStillBeCancelled()
    {
        var turns = new StreamingTurns();
        var vm = await NewViewModelAsync(turns);

        await Ui.Run(() => { vm.InputText = "explain quantum computing"; vm.SendCommand.Execute(null); });
        await turns.FragmentSent.Task.WaitAsync(Timeout);
        await Ui.Run(() => { });   // let the fragment reach the UI

        Assert.Equal(OrbState.Responding, await Ui.Run(() => vm.State));
        Assert.True(await Ui.Run(() => vm.CancelCommand.CanExecute(null)),
            "Cancel must stay available while the reply is still streaming");

        await Ui.Run(() => vm.CancelCommand.Execute(null));
        await turns.Cancelled.Task.WaitAsync(Timeout);
        await Ui.Run(() => { });
        Assert.Equal(OrbState.Idle, await Ui.Run(() => vm.State));
    }

    [Fact]
    public async Task DismissDuringStreamingReply_CancelsTheTurn()
    {
        var turns = new StreamingTurns();
        var vm = await NewViewModelAsync(turns);

        await Ui.Run(() => { vm.InputText = "write a long story"; vm.SendCommand.Execute(null); });
        await turns.FragmentSent.Task.WaitAsync(Timeout);
        await Ui.Run(() => { });

        await Ui.Run(vm.Dismiss);
        await turns.Cancelled.Task.WaitAsync(Timeout);
        await Ui.Run(() => { });
        Assert.Equal(OrbState.Idle, await Ui.Run(() => vm.State));
        Assert.Equal(string.Empty, await Ui.Run(() => vm.ResponseText));
    }

    [Fact]
    public async Task SecondRequest_WhileTurnRuns_IsRefused()   // F30
    {
        var turns = new StreamingTurns(firstFragment: null);
        var vm = await NewViewModelAsync(turns);

        await Ui.Run(() => { vm.InputText = "first"; vm.SendCommand.Execute(null); });
        await turns.Started.Task.WaitAsync(Timeout);
        await Ui.Run(() => { vm.InputText = "second"; vm.SendCommand.Execute(null); });
        await Ui.Run(() => { });

        Assert.Equal(1, turns.Calls);
        await Ui.Run(() => vm.CancelCommand.Execute(null));
        await turns.Cancelled.Task.WaitAsync(Timeout);
    }

    [Fact]
    public async Task CancelledTurn_DoesNotReopenTheOrb()   // F31
    {
        var turns = new StreamingTurns(firstFragment: null);
        var vm = await NewViewModelAsync(turns);

        await Ui.Run(() => { vm.InputText = "something slow"; vm.SendCommand.Execute(null); });
        await turns.Started.Task.WaitAsync(Timeout);
        await Ui.Run(() => vm.CancelCommand.Execute(null));
        await turns.Cancelled.Task.WaitAsync(Timeout);

        await Task.Delay(300);   // ShowResponseAsync would set Responding almost immediately
        Assert.Equal(OrbState.Idle, await Ui.Run(() => vm.State));
        Assert.Equal(string.Empty, await Ui.Run(() => vm.ResponseText));
    }

    [Fact]
    public async Task CancelledTurn_ShowsThatTheActionHadStarted()   // F35
    {
        var turns = new StreamingTurns(firstFragment: null, noteOnCancel: "Part of it may have happened.");
        var vm = await NewViewModelAsync(turns);

        await Ui.Run(() => { vm.InputText = "type a long text"; vm.SendCommand.Execute(null); });
        await turns.Started.Task.WaitAsync(Timeout);
        await Ui.Run(() => vm.CancelCommand.Execute(null));
        await turns.Cancelled.Task.WaitAsync(Timeout);

        var end = DateTime.UtcNow + Timeout;
        while (await Ui.Run(() => vm.State) != OrbState.Responding && DateTime.UtcNow < end) await Task.Delay(20);
        Assert.Equal("Part of it may have happened.", await Ui.Run(() => vm.ResponseText));
        await Ui.Run(vm.Dismiss);
    }

    [Theory]
    [InlineData(false, "What is my CPU usage?")]
    [InlineData(false, "??? ????? ??? ????")]
    [InlineData(true, "Calculator open karo aur usko focus mein lao.")]
    public async Task VoiceCaptureDeliversTheFinalTextToTurnLifecycle(bool wake, string transcript)
    {
        var turns = new StreamingTurns(firstFragment: null);
        var vm = await NewViewModelAsync(turns);
        var wakeDetector = wake ? new WakeFixture() : null;
        var stt = new TranscriptFixture(transcript);
        var voice = await Ui.Run(() => new VoiceInputService(vm, stt, wakeDetector));
        try
        {
            if (wakeDetector is not null) wakeDetector.Trigger();
            else await Ui.Run(() => vm.ToggleVoiceCommand.Execute(null));
            var input = await turns.Received.Task.WaitAsync(Timeout);
            Assert.Equal(transcript, input.Text);
            Assert.Equal(InputModality.Voice, input.Modality);
            if (wakeDetector is not null)
            {
                Assert.Equal(wakeDetector.SessionId, stt.SessionId);
                await wakeDetector.Rearmed.Task.WaitAsync(Timeout);
            }
        }
        finally
        {
            await Ui.Run(() => { vm.CancelCommand.Execute(null); voice.Dispose(); });
        }
    }

    private sealed class TranscriptFixture(string text) : ISpeechToText
    {
        public bool RequiresInternet => false;
        public Guid SessionId { get; private set; }

        public async IAsyncEnumerable<SpeechTranscriptFragment> TranscribeAsync(
            SpeechCaptureSession session, [EnumeratorCancellation] CancellationToken ct = default)
        {
            SessionId = session.SessionId;
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new SpeechTranscriptFragment { Text = text, IsFinal = true };
        }
    }

    private sealed class WakeFixture : IWakeWordDetector
    {
        private readonly TaskCompletionSource<SpeechCaptureSession> _heard = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arms;
        public Guid SessionId { get; } = Guid.NewGuid();
        public bool IsArmed { get; private set; }
        public TaskCompletionSource Rearmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? GetDeviceIdentifier() => null;
        public Task ArmAsync(CancellationToken ct = default) { IsArmed = true; return Task.CompletedTask; }
        public Task DisarmAsync(CancellationToken ct = default) { IsArmed = false; return Task.CompletedTask; }

        public async Task<SpeechCaptureSession> WaitForWakeAsync(CancellationToken ct = default)
        {
            await ArmAsync(ct);
            if (++_arms == 1) return await _heard.Task.WaitAsync(ct);
            Rearmed.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }

        public void Trigger() => _heard.SetResult(new SpeechCaptureSession(SessionId, CorrelationId.New()));
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static async Task<OrbViewModel> NewViewModelAsync(ITurnLifecycle turns)
    {
        var sessions = new FakeSessions();
        var vm = await Ui.Run(() => new OrbViewModel(turns, cancellation: null, sessions));
        await sessions.Created.Task.WaitAsync(Timeout);
        await Ui.Run(() => { });   // InitSession's continuation stores the session ID
        return vm;
    }
}

internal static class Ui
{
    private static readonly Lazy<Dispatcher> Dispatcher = new(() =>
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var thread = new Thread(() =>
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            ready.SetResult(System.Windows.Threading.Dispatcher.CurrentDispatcher);
            System.Windows.Threading.Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return ready.Task.Result;
    });

    public static Task Run(Action action) =>
        Dispatcher.Value.InvokeAsync(action, DispatcherPriority.Background).Task;

    public static Task<T> Run<T>(Func<T> func) =>
        Dispatcher.Value.InvokeAsync(func, DispatcherPriority.Background).Task;
}

internal sealed class StreamingTurns(string? firstFragment = "Here is the first part of a long answer",
    string? noteOnCancel = null) : ITurnLifecycle
{
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public TaskCompletionSource<TurnInput> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource FragmentSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async IAsyncEnumerable<TurnStateUpdate> ExecuteTurnAsync(
        TurnInput input, TurnIngress ingress, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        Received.TrySetResult(input);
        Started.TrySetResult();
        if (firstFragment is not null)
        {
            yield return new TurnStateUpdate
            {
                CorrelationId = input.CorrelationId,
                State = TurnState.Composing,
                Timestamp = DateTimeOffset.UtcNow,
                AssistantTextFragment = firstFragment
            };
            FragmentSent.TrySetResult();
        }

        try { await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken); }
        catch (OperationCanceledException)
        {
            Cancelled.TrySetResult();
            if (noteOnCancel is null) throw;
        }
        yield return new TurnStateUpdate
        {
            CorrelationId = input.CorrelationId,
            State = TurnState.Cancelled,
            Timestamp = DateTimeOffset.UtcNow,
            AssistantTextFragment = noteOnCancel,
            FinalOutcome = new TurnOutcome
            {
                Kind = TurnOutcomeKind.Cancelled, CorrelationId = input.CorrelationId, AssistantText = noteOnCancel
            }
        };
    }
}

internal sealed class FakeSessions : ISessionManager
{
    public TaskCompletionSource Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<SessionHandle> CreateSessionAsync(InputModality modality, CancellationToken ct = default)
    {
        Created.TrySetResult();
        return Task.FromResult(new SessionHandle(Guid.NewGuid(), modality, DateTimeOffset.UtcNow));
    }

    public Task<SessionHandle> ResumeSessionAsync(Guid priorSessionId, CancellationToken ct = default) =>
        Task.FromResult(new SessionHandle(priorSessionId, InputModality.Text, DateTimeOffset.UtcNow));

    public Task CloseSessionAsync(Guid sessionId, SessionCloseReason reason, CancellationToken ct = default) =>
        Task.CompletedTask;

    public SessionState? GetSessionState(Guid sessionId) => null;
}
