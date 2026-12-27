using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using JARVIS.Contracts.Interfaces;
using JARVIS.Scheduling;

namespace JARVIS.Shell.ViewModels;

/// <summary>
/// ViewModel for the JARVIS orb UI.
/// Five visual states that drive all animations in OrbWindow.xaml:
///   Idle         — tiny dim orb, barely visible
///   Active       — expanded orb, input bar visible, awaiting user
///   Listening    — green pulse wave, microphone live
///   Processing   — spinning arc, request in flight
///   Responding   — orb glows, response text fades in above
///
/// The orb lives bottom-right on screen and never leaves the desktop.
/// Win+J activates it; Escape or natural completion returns it to Idle.
/// </summary>
public sealed class OrbViewModel : INotifyPropertyChanged, IShellStatusSink, IDisposable
{
    private readonly ITurnLifecycle?    _turns;
    private readonly ITurnCancellation? _cancellation;
    private readonly ISessionManager?   _sessions;
    private readonly ITextToSpeech?     _tts;
    private readonly IProviderHealth?   _providerHealth; // MED-7: Provider health for UI display
    private readonly IScheduleManagement? _scheduler; // Reminder display

    private Guid   _currentSessionId;
    private JARVIS.Contracts.Common.CorrelationId _activeTurnCorrelationId;
    private CancellationTokenSource? _turnCts;
    private CancellationTokenSource? _dismissCts;  // Cancels auto-dismiss from previous response
    private CancellationTokenSource? _ttsCts;      // Cancels active TTS for barge-in (ADR-031)
    private System.Threading.Timer? _healthPollingTimer; // MED-7: Poll provider health
    private System.Threading.Timer? _reminderPollingTimer; // Reminder polling

    // FEAT-001: TTS state flag for barge-in detection (volatile for lock-free reads)
    private volatile bool _isTtsSpeaking;

    // ── Reminder display ──
    private ObservableCollection<ReminderInfo> _reminders = new();
    public ObservableCollection<ReminderInfo> Reminders
    {
        get => _reminders;
        set => Set(ref _reminders, value);
    }

    private bool _hasReminders;
    public bool HasReminders
    {
        get => _hasReminders;
        set => Set(ref _hasReminders, value);
    }

    private bool _showReminderPanel;
    public bool ShowReminderPanel
    {
        get => _showReminderPanel;
        set => Set(ref _showReminderPanel, value);
    }

    // ── Orb state ──

    private OrbState _state = OrbState.Idle;
    public OrbState State
    {
        get => _state;
        private set
        {
            if (_state == value) return;
            _state = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(IsListening));
            OnPropertyChanged(nameof(IsProcessing));
            OnPropertyChanged(nameof(IsResponding));
            OnPropertyChanged(nameof(IsIdle));
            OnPropertyChanged(nameof(ShowInputBar));
        }
    }

    public bool IsIdle       => State == OrbState.Idle;
    public bool IsActive     => State is OrbState.Active or OrbState.Listening;
    public bool IsListening  => State == OrbState.Listening;
    public bool IsProcessing => State == OrbState.Processing;
    public bool IsResponding => State == OrbState.Responding;
    public bool ShowInputBar => State is OrbState.Active or OrbState.Listening;
    public bool HasResponse  => !string.IsNullOrEmpty(ResponseText);

    // FEAT-001: TTS state property for barge-in detection by VoiceInputService
    public bool IsTtsSpeaking => _isTtsSpeaking;

    // ── Input ──

    private string _inputText = string.Empty;
    public string InputText
    {
        get => _inputText;
        set
        {
            if (Set(ref _inputText, value))
                SendCommand.RaiseCanExecuteChanged();
        }
    }

    private bool _isRecording;
    public bool IsRecording
    {
        get => _isRecording;
        set => Set(ref _isRecording, value);
    }

    // ── Response display ──

    private string _responseText = string.Empty;
    public string ResponseText
    {
        get => _responseText;
        set
        {
            if (Set(ref _responseText, value))
                OnPropertyChanged(nameof(HasResponse));
        }
    }

    private string _statusText = string.Empty;
    public string StatusText
    {
        get => _statusText;
        set => Set(ref _statusText, value);
    }

    // Audio level 0.0–1.0 for the voice waveform visual
    private double _audioLevel;
    public double AudioLevel
    {
        get => _audioLevel;
        set => Set(ref _audioLevel, Math.Clamp(value, 0.0, 1.0));
    }

    // MED-3: Visual feedback during long operations (IFC-IS-02)
    // Show indeterminate progress bar for operations >2s
    private bool _showProgress;
    public bool ShowProgress
    {
        get => _showProgress;
        set => Set(ref _showProgress, value);
    }

    // MED-4: Capability health status display (IFC-CP-04)
    // Collection of capability health states for UI display
    private ObservableCollection<CapabilityHealthInfo> _capabilityHealth = new();
    public ObservableCollection<CapabilityHealthInfo> CapabilityHealth
    {
        get => _capabilityHealth;
        set => Set(ref _capabilityHealth, value);
    }

    // Indicates if any capabilities are degraded or quarantined
    private bool _hasUnhealthyCapabilities;
    public bool HasUnhealthyCapabilities
    {
        get => _hasUnhealthyCapabilities;
        set => Set(ref _hasUnhealthyCapabilities, value);
    }

    // ── Commands ──

    public NotifyCommand SendCommand    { get; }
    public RelayCommand  CancelCommand  { get; }
    public RelayCommand  ToggleVoiceCommand { get; }
    public RelayCommand  DismissCommand { get; }
    public RelayCommand  DismissRemindersCommand { get; }
    public RelayCommand<ReminderInfo>  EditReminderCommand { get; }
    public RelayCommand<ReminderInfo>  DeleteReminderCommand { get; }

    public OrbViewModel(
        ITurnLifecycle?    turns       = null,
        ITurnCancellation? cancellation= null,
        ISessionManager?   sessions    = null,
        ITextToSpeech?     tts         = null,
        IProviderHealth?   providerHealth = null,
        IScheduleManagement? scheduler = null) // Reminder display
    {
        _turns        = turns;
        _cancellation = cancellation;
        _sessions     = sessions;
        _tts          = tts;
        _providerHealth = providerHealth;
        _scheduler    = scheduler;

        SendCommand        = new NotifyCommand(() => SendAsync(InputModality.Text),       () => !IsProcessing && !string.IsNullOrWhiteSpace(InputText));
        // A streamed reply switches the orb to Responding while the turn is still running; it
        // must stay cancellable then too, since a new request is refused until it ends (F30).
        CancelCommand      = new RelayCommand(CancelTurn,        () => IsProcessing || IsListening || _turnCts is not null);
        ToggleVoiceCommand = new RelayCommand(ToggleVoice);
        DismissCommand     = new RelayCommand(Dismiss);
        DismissRemindersCommand = new RelayCommand(DismissReminders);
        EditReminderCommand     = new RelayCommand<ReminderInfo>(EditReminder, r => r is not null);
        DeleteReminderCommand   = new RelayCommand<ReminderInfo>(DeleteReminder, r => r is not null);

        if (_sessions is not null)
            InitSession();
            
        // MED-7: Start polling provider health every 10 seconds for UI updates
        if (_providerHealth is not null)
        {
            _healthPollingTimer = new System.Threading.Timer(
                _ => UpdateProviderHealthUI(),
                null,
                TimeSpan.Zero,        // Start immediately
                TimeSpan.FromSeconds(10)); // Poll every 10s
        }

        // Reminder polling: fetch reminders every 30 seconds
        if (_scheduler is not null)
        {
            _reminderPollingTimer = new System.Threading.Timer(
                _ => UpdateRemindersUI(),
                null,
                TimeSpan.FromSeconds(2), // Start after 2 seconds
                TimeSpan.FromSeconds(30)); // Poll every 30s
        }
    }

    // ── Activation ──

    /// <summary>Called by GlobalHotkeyService when Win+J is pressed.</summary>
    public void Activate()
    {
        if (State is OrbState.Processing or OrbState.Responding)
            return;  // don't interrupt

        if (State == OrbState.Idle)
            State = OrbState.Active;
        else
            Dismiss(); // second press = dismiss
    }

    /// <summary>
    /// Shows a notice (a reminder going off) without speaking it — the reminder service speaks — and without
    /// toggling the orb (Activate on an open orb closes it). Hides itself after <paramref name="duration"/>.
    /// A turn in progress is not interrupted; the notification still shows the reminder.
    /// </summary>
    public void ShowNotice(string text, TimeSpan duration)
    {
        if (State is OrbState.Processing or OrbState.Responding or OrbState.Listening)
            return;

        // Only cancel another owner's timer: its owner disposes it (F31).
        TryCancel(_dismissCts);
        var cts = new CancellationTokenSource();
        _dismissCts = cts;

        ShowProgress = false;
        StatusText   = string.Empty;
        ResponseText = text;
        State        = OrbState.Responding;

        _ = Task.Delay(duration, cts.Token).ContinueWith(t =>
        {
            try
            {
                if (t.IsCanceled) return;
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    if (State == OrbState.Responding && ReferenceEquals(_dismissCts, cts))
                        Dismiss();
                });
            }
            finally
            {
                // Clear and dispose on the UI thread, where every Cancel() call runs,
                // so no caller can cancel this source after it is disposed.
                void Release()
                {
                    if (ReferenceEquals(_dismissCts, cts)) _dismissCts = null;
                    cts.Dispose();
                }
                if (Application.Current?.Dispatcher is { } dispatcher) dispatcher.BeginInvoke(Release);
                else Release();
            }
        }, TaskScheduler.Default);
    }

    public void Dismiss()
    {
        // Also while a streamed reply is still arriving (state Responding, turn running):
        // otherwise the turn keeps going and speaks into a dismissed orb.
        if (State is OrbState.Processing || _turnCts is not null)
            CancelTurn();

        // Cancel auto-dismiss timer if active (its owner disposes it)
        TryCancel(_dismissCts);
        _dismissCts = null;

        InputText   = string.Empty;
        ResponseText= string.Empty;
        StatusText  = string.Empty;
        IsRecording = false;
        ShowProgress= false; // MED-3: Hide progress on dismiss
        State       = OrbState.Idle;
    }

    /// <summary>
    /// Interrupts active TTS and dismisses the orb (Escape key / barge-in, ADR-031).
    /// </summary>
    public void InterruptAndDismiss()
    {
        TryCancel(_ttsCts);
        Dismiss();
    }

    /// <summary>
    /// Cancels a token source that another code path owns and may already have disposed.
    /// Barge-in calls this from the wake-word thread, so a dispose can race the cancel.
    /// </summary>
    private static void TryCancel(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { /* owner already finished with it */ }
    }

    /// <summary>
    /// FEAT-001: Cancels active TTS for barge-in when wake word detected during speech.
    /// Called by VoiceInputService when "Hey JARVIS" detected while TTS is playing.
    /// ADR-031: Barge-in interruption budget ≤200ms.
    /// </summary>
    public void CancelTtsForBargeIn()
    {
        Console.WriteLine("[OrbVM] Barge-in detected — cancelling TTS");
        TryCancel(_ttsCts);
        TryCancel(_dismissCts); // Also cancel auto-dismiss timer
        _isTtsSpeaking = false;
        // Note: State remains Responding - VoiceInputService will transition to Listening
    }

    // ── Voice toggle ──

    private void ToggleVoice()
    {
        if (IsRecording)
        {
            IsRecording = false;
            State       = OrbState.Active;
            VoiceRecordingStopRequested?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            IsRecording = true;
            State       = OrbState.Listening;
            VoiceRecordingStartRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Called by VoiceInputService when transcription completes.</summary>
    public void OnTranscriptionComplete(string transcript)
    {
        IsRecording = false;
        if (!string.IsNullOrWhiteSpace(transcript))
        {
            InputText = transcript;
            SendAsync(InputModality.Voice);
        }
        else
        {
            State = OrbState.Active;
        }
    }

    // ── Send ──

    private static string GetUserFriendlyErrorMessage(Exception ex)
    {
        return ex switch
        {
            HttpRequestException => "Network error. Check your internet connection and try again.",
            TaskCanceledException tce when tce.InnerException is TimeoutException => "Request timed out. Please try again.",
            UnauthorizedAccessException => "Permission denied. Check file or folder permissions.",
            FileNotFoundException => "File not found. Check the path and try again.",
            InvalidOperationException => "That action is not available right now.",
            _ => "Something went wrong. Please try again."
        };
    }

    private async void SendAsync(InputModality modality)
    {
        var text = InputText.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        // F1: one turn at a time. Send is re-enabled once the reply starts streaming, and voice
        // has no CanExecute guard; a second turn would be rejected by TurnLifecycle anyway, and
        // starting it here used to replace the running turn's cancellation handle.
        if (_turnCts is not null)
        {
            StatusText = "Still working on the previous request…";
            return;
        }

        // HIGH-SEC-01: Input validation per Security Specification §3.1
        // Enforce maximum input length (10000 chars) to prevent DoS
        if (text.Length > 10000)
        {
            text = text.Substring(0, 10000);
            Console.WriteLine($"[OrbVM] Input truncated to 10000 chars (DoS prevention)");
        }

        // Unicode normalization to NFC (Canonical Composition) to prevent
        // Unicode confusion attacks and ensure consistent character representation
        text = text.Normalize(NormalizationForm.FormC);

        // Check for reminder display request
        var lowerText = text.ToLowerInvariant();
        if (lowerText.Contains("show reminder") || lowerText.Contains("list reminder") || 
            lowerText.Contains("my reminder") || lowerText.Contains("view reminder"))
        {
            ShowReminderPanel = true;
            UpdateRemindersUI();
        }

        Console.WriteLine($"[OrbVM] SendAsync START: input='{text}' (validated & normalized)");

        // Cancel any pending auto-dismiss from previous response.
        // Cancel only: the previous ShowResponseAsync owns these sources and disposes them (F30/F31).
        TryCancel(_dismissCts);
        _dismissCts = null;

        // Interrupt any active TTS from previous turn (ADR-031 barge-in)
        TryCancel(_ttsCts);
        _ttsCts = null;

        InputText   = string.Empty;
        ResponseText= string.Empty;
        Console.WriteLine($"[OrbVM] Cleared ResponseText for new turn");
        State       = OrbState.Processing;
        ShowProgress= true; // MED-3: Show progress indicator during processing
        StatusText  = "Thinking…";

        if (_turns is null || _sessions is null)
        {
            // No backend — show demo response
            await ShowResponseAsync($"I heard you say: \"{text}\"\n(Backend not connected — running in demo mode)");
            return;
        }

        _activeTurnCorrelationId = JARVIS.Contracts.Common.CorrelationId.New();
        var turnCts = new CancellationTokenSource();
        _turnCts = turnCts;

        var input = new TurnInput
        {
            SessionId     = _currentSessionId,
            CorrelationId = _activeTurnCorrelationId,
            Text          = text,
            Modality      = modality,
            SubmittedAt   = DateTimeOffset.UtcNow
        };

        var responseBuilder = new System.Text.StringBuilder();
        TurnOutcome? finalOutcome = null;
        var cancelled = false;

        try
        {
            await foreach (var update in _turns.ExecuteTurnAsync(input, TurnIngress.TrustedInteractive, turnCts.Token))
            {
                if (update.StatusMessage is not null)
                    Application.Current?.Dispatcher.Invoke(() => StatusText = update.StatusMessage);

                if (update.AssistantTextFragment is not null)
                {
                    Console.WriteLine($"[OrbVM] Received AssistantTextFragment: '{update.AssistantTextFragment}'");
                    responseBuilder.Append(update.AssistantTextFragment);
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        if (State == OrbState.Processing)
                            State = OrbState.Responding;
                        ResponseText = responseBuilder.ToString();
                    });
                }

                if (update.FinalOutcome is not null)
                {
                    finalOutcome = update.FinalOutcome;
                    Console.WriteLine($"[OrbVM] FinalOutcome received. AssistantText: '{update.FinalOutcome.AssistantText}', responseBuilder.Length: {responseBuilder.Length}");
                    
                    // Fallback: if no fragments came through, use FinalOutcome.AssistantText
                    if (responseBuilder.Length == 0 && !string.IsNullOrWhiteSpace(update.FinalOutcome.AssistantText))
                    {
                        responseBuilder.Append(update.FinalOutcome.AssistantText);
                        Console.WriteLine($"[OrbVM] Using FinalOutcome.AssistantText: '{update.FinalOutcome.AssistantText}'");
                    }
                    break;
                }
            }
        }
        catch (OperationCanceledException) { cancelled = true; }
        catch (Exception ex)
        {
            // LOW-5: User-friendly error messages (IFC-IS-03)
            var friendlyError = GetUserFriendlyErrorMessage(ex);
            Console.WriteLine($"[OrbVM] Error: {ex.Message} -> User sees: {friendlyError}");
            responseBuilder.Append(friendlyError);
        }
        finally
        {
            // MED-3: Always hide progress when done
            ShowProgress = false;
            if (ReferenceEquals(_turnCts, turnCts)) _turnCts = null;
            turnCts.Dispose();
        }

        // F31: the user cancelled or dismissed the turn (CancelTurn set Idle). Don't bring the
        // orb back to show and speak the cancellation text.
        if ((cancelled || turnCts.IsCancellationRequested) && State == OrbState.Idle)
        {
            // F35: except to say, silently, that the action had already started.
            if (finalOutcome is { Kind: TurnOutcomeKind.Cancelled, AssistantText.Length: > 0 })
                ShowNotice(finalOutcome.AssistantText, TimeSpan.FromSeconds(10));
            return;
        }

        var finalText = TurnOutcome.ResolveResponseText(responseBuilder.ToString(), finalOutcome, cancelled);

        Console.WriteLine($"[OrbVM] SendAsync END: input was '{text}', finalText='{finalText}'");
        
        await ShowResponseAsync(finalText);
    }

    private async Task ShowResponseAsync(string text)
    {
        Console.WriteLine($"[OrbVM] ShowResponseAsync: {text.Length} chars, first 50: '{text.Substring(0, Math.Min(50, text.Length))}'");
        
        // MED-3: Hide progress indicator when showing response
        ShowProgress = false;
        
        Application.Current?.Dispatcher.Invoke(() =>
        {
            Console.WriteLine($"[OrbVM] UI thread update: State -> Responding");
            ResponseText = "";  // Clear for typewriter effect
            StatusText   = string.Empty;
            State        = OrbState.Responding;
        });

        if (Application.Current == null)
            Console.WriteLine($"[OrbVM] ERROR: Application.Current is NULL - UI won't update");
        
        // FEAT-002: Run TTS and typewriter in PARALLEL for simultaneous display/speech
        // User request: "speak just after command... does not wait for text to show first"
        var words = text.Split(new[] { ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var currentText = "";
        var ttsDuration = TimeSpan.Zero;
        
        // F30: this invocation owns its token source. Tasks use the local token, never the
        // shared field, which a new turn or barge-in may cancel and clear at any moment.
        var ttsCts = new CancellationTokenSource();
        _ttsCts = ttsCts;
        var token = ttsCts.Token;

        try
        {
            // Create TTS task (runs in parallel)
            Task ttsTask = Task.CompletedTask;
            if (_tts is not null && !string.IsNullOrWhiteSpace(text))
            {
                // BLOCKER 4 FIX: Move flag management INSIDE Task.Run to prevent race condition
                // Flag must be set/cleared atomically with TTS playback lifecycle
                ttsTask = Task.Run(async () =>
                {
                    _isTtsSpeaking = true; // Set on TTS thread when audio starts
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        await _tts.SpeakAsync(text, new VoicePersona("default", "Default"), token);
                        sw.Stop();
                        ttsDuration = sw.Elapsed;
                        Console.WriteLine($"[OrbVM] TTS duration: {ttsDuration.TotalSeconds:F1}s");
                    }
                    catch (OperationCanceledException)
                    {
                        Console.WriteLine($"[OrbVM] TTS cancelled (barge-in)");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[OrbVM] TTS failed: {ex.Message}");
                    }
                    finally
                    {
                        _isTtsSpeaking = false; // Clear on same thread when audio stops
                    }
                });
            }

            // Create typewriter task (runs in parallel with TTS)
            var typewriterTask = Task.Run(async () =>
            {
                foreach (var word in words)
                {
                    token.ThrowIfCancellationRequested();
                    currentText += word + " ";
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        ResponseText = currentText.TrimEnd();
                    });
                    await Task.Delay(40, token);
                }
            });

            // Wait for BOTH tasks to complete in parallel
            await Task.WhenAll(ttsTask, typewriterTask);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"[OrbVM] ShowResponse cancelled (barge-in)");
        }
        catch (Exception ex)
        {
            // Never let a display failure escape the async void caller (F30).
            Console.WriteLine($"[OrbVM] ShowResponse failed: {ex.Message}");
        }
        finally
        {
            // BLOCKER 4 FIX: Flag now managed inside TTS task, not here
            if (ReferenceEquals(_ttsCts, ttsCts)) _ttsCts = null;
            ttsCts.Dispose();
        }

        // F31: an interrupted response (new turn, barge-in, Escape) must not start a dismiss
        // timer: it would fire later and dismiss whatever is on screen by then.
        if (token.IsCancellationRequested)
            return;

        // Auto-dismiss after display duration
        // If TTS played, use TTS duration + 3s buffer (minimum 8s)
        // Otherwise, use text length heuristic (8-20s range)
        // Use a cancellable token so new turns can interrupt the previous dismiss timer
        var dismissCts = new CancellationTokenSource();
        _dismissCts = dismissCts;
        var displaySeconds = ttsDuration.TotalSeconds > 0
            ? Math.Max(ttsDuration.TotalSeconds + 3.0, 8.0)
            : Math.Clamp(text.Length / 8.0, 8.0, 20.0);

        Console.WriteLine($"[OrbVM] Display duration: {displaySeconds:F1}s (TTS: {ttsDuration.TotalSeconds:F1}s)");

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(displaySeconds), dismissCts.Token);

            Application.Current?.Dispatcher.Invoke(() =>
            {
                // Only this response's own timer may dismiss (same guard as ShowNotice).
                if (State == OrbState.Responding && ReferenceEquals(_dismissCts, dismissCts))
                    Dismiss();
            });
        }
        catch (OperationCanceledException)
        {
            // New turn started — dismiss timer was cancelled (expected behavior)
        }
        finally
        {
            if (ReferenceEquals(_dismissCts, dismissCts)) _dismissCts = null;
            dismissCts.Dispose();
        }
    }

    private void CancelTurn()
    {
        TryCancel(_turnCts);
        if (_cancellation is not null)
            _ = _cancellation.RequestCancellationAsync(
                _activeTurnCorrelationId, CancellationSource.UserExplicit);
        State = OrbState.Idle;
    }

    // ── IFC-PS-01 IShellStatusSink ──

    public void PublishStatus(ShellStatus status)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            if (status.Severity == StatusSeverity.Critical)
                StatusText = $"⚠ {status.Summary}";
        });
    }

    // ── Events for VoiceInputService ──

    public event EventHandler? VoiceRecordingStartRequested;
    public event EventHandler? VoiceRecordingStopRequested;

    /// <summary>
    /// Called by the wake word loop when "Hey JARVIS" is detected.
    /// Shows the orb, sets Listening state, fires VoiceRecordingStartRequested.
    /// Must be called on the UI dispatcher thread.
    /// </summary>
    /// <summary>
    /// Called by the wake word loop ONLY — does NOT fire VoiceRecordingStartRequested.
    /// VoiceInputService handles transcription directly after calling this.
    /// Firing VoiceRecordingStartRequested here would cause double mic grab (NAudio + Python).
    /// </summary>
    public void ActivateForWakeWord()
    {
        // Show the orb if it was hidden/idle
        if (State == OrbState.Idle)
            State = OrbState.Active;

        // Enter listening state — UI shows "listening" animation
        IsRecording = true;
        State       = OrbState.Listening;

        // NOTE: Do NOT fire VoiceRecordingStartRequested here.
        // The wake word loop calls TranscribeFromSessionAsync directly.
        // VoiceRecordingStartRequested is only for the manual mic button (NAudio path).
    }

    // ── Session init ──

    private async void InitSession()
    {
        var handle = await _sessions!.CreateSessionAsync(InputModality.Text);
        _currentSessionId = handle.SessionId;
    }

    // ── MED-7: Provider Health Monitoring for UI ──

    /// <summary>
    /// Updates capability health UI based on provider health state.
    /// Called every 10 seconds by polling timer.
    /// </summary>
    private void UpdateProviderHealthUI()
    {
        if (_providerHealth == null) return;

        try
        {
            var providers = _providerHealth.GetAllProviderHealth();
            var unhealthy = new List<CapabilityHealthInfo>();

            foreach (var provider in providers)
            {
                // Only show degraded/open providers (not healthy closed ones)
                if (provider.State != CircuitBreakerState.Closed)
                {
                    var healthState = provider.State switch
                    {
                        CircuitBreakerState.Open => "Quarantined",
                        CircuitBreakerState.HalfOpen => "Degraded",
                        _ => "Healthy"
                    };

                    unhealthy.Add(new CapabilityHealthInfo
                    {
                        CapabilityId = $"AI.{provider.ProviderId}",
                        DisplayName = $"AI Provider ({provider.ProviderId})",
                        HealthState = healthState,
                        StatusMessage = provider.LastFailureReason ?? 
                            $"Circuit {provider.State}, Success Rate: {provider.SuccessRate:P0}",
                        ConsecutiveFailures = 0, // Not tracked per-request
                        LastFailureTime = provider.LastFailureTime
                    });
                }
            }

            // Update UI on dispatcher thread
            Application.Current?.Dispatcher.Invoke(() =>
            {
                CapabilityHealth.Clear();
                foreach (var item in unhealthy)
                {
                    CapabilityHealth.Add(item);
                }
                HasUnhealthyCapabilities = unhealthy.Count > 0;
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[OrbVM] Error updating provider health: {ex.Message}");
        }
    }

    /// <summary>
    /// Updates reminder UI by fetching from scheduler.
    /// Called every 30 seconds by polling timer.
    /// </summary>
    private void UpdateRemindersUI()
    {
        if (_scheduler == null) return;

        try
        {
            var schedules = _scheduler.ListAsync(
                handlerReference: "notification:reminder",
                includeDisabled: false,
                CancellationToken.None).GetAwaiter().GetResult();

            var reminderList = schedules.Select(s => new ReminderInfo
            {
                Id = s.Id,
                Message = s.DisplayName.StartsWith("Reminder: ", StringComparison.OrdinalIgnoreCase)
                    ? s.DisplayName["Reminder: ".Length..]
                    : s.DisplayName,
                NextFireTime = s.NextFireTime?.ToString("g") ?? "—",
                IsRecurring = s.Trigger.Recurrence is not null,
                Recurrence = s.Trigger.Recurrence?.CronExpression ?? "",
                IsEnabled = s.IsEnabled,
                TimeZoneId = s.TimeZoneId,
                CreatedAt = s.CreatedAt.ToString("g"),
                SkipWeekends = s.SkipWeekends,
                HolidayCalendar = s.HolidayCalendar ?? "",
                // "every weekday at 9:30 AM (next tomorrow at 9:30 AM)" / "today at 5:00 PM" — never a cron string.
                WhenText = s.Trigger.Recurrence is { } rule
                    ? " · " + JARVIS.Contracts.Common.ReminderFormat.Repeat(rule.CronExpression)
                      + (s.Trigger.Until is { } u ? " " + JARVIS.Contracts.Common.ReminderFormat.Until(u) : "")
                      + (s.NextFireTime is { } nx ? $" (next {JARVIS.Contracts.Common.ReminderFormat.When(nx)})" : "")
                    : s.NextFireTime is { } at ? " · " + JARVIS.Contracts.Common.ReminderFormat.When(at) : ""
            }).ToList();

            Application.Current?.Dispatcher.Invoke(() =>
            {
                Reminders.Clear();
                foreach (var r in reminderList)
                {
                    Reminders.Add(r);
                }
                HasReminders = Reminders.Count > 0;
                
                // Show panel automatically when reminders are due (next fire time is in the past or very soon)
                if (Reminders.Count > 0)
                {
                    var anyDue = Reminders.Any(r => 
                    {
                        if (DateTime.TryParse(r.NextFireTime, out var fireTime))
                        {
                            return fireTime <= DateTime.Now.AddMinutes(1);
                        }
                        return false;
                    });
                    
                    if (anyDue && !ShowReminderPanel)
                    {
                        ShowReminderPanel = true;
                    }
                }
                else
                {
                    ShowReminderPanel = false;
                }
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[OrbVM] Error updating reminders: {ex.Message}");
        }
    }

    // ── Reminder Commands ──

    private void DismissReminders()
    {
        ShowReminderPanel = false;
    }

    private void EditReminder(ReminderInfo reminder)
    {
        if (reminder is null || _scheduler is null) return;

        try
        {
            var dialog = new EditReminderDialog(reminder, _scheduler);
            JARVIS.Shell.Services.WindowOwnership.AttachToMain(dialog);
            if (dialog.ShowDialog() == true)
            {
                // Refresh the list
                UpdateRemindersUI();
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Failed to edit reminder: {ex.Message}",
                "Edit Error",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
        }
    }

    private void DeleteReminder(ReminderInfo reminder)
    {
        if (reminder is null || _scheduler is null) return;

        var result = System.Windows.MessageBox.Show(
            $"Are you sure you want to delete this reminder?\n\n\"{reminder.Message}\"",
            "Confirm Delete",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question);

        if (result != System.Windows.MessageBoxResult.Yes) return;

        try
        {
            _scheduler.CancelAsync(reminder.Id, CancellationToken.None).GetAwaiter().GetResult();
            
            // Refresh the list
            UpdateRemindersUI();
            
            System.Windows.MessageBox.Show(
                "Reminder deleted successfully.",
                "Success",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Failed to delete reminder: {ex.Message}",
                "Delete Error",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
        }
    }

    // ── INPC ──

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    // ── IDisposable ──

    public void Dispose()
    {
        _healthPollingTimer?.Dispose();
        _reminderPollingTimer?.Dispose();
        _turnCts?.Dispose();
        _dismissCts?.Dispose();
        _ttsCts?.Dispose();
    }
}

public enum OrbState { Idle, Active, Listening, Processing, Responding }

// ── Minimal command types ──

public sealed class RelayCommand(Action execute, Func<bool>? canExecute = null)
    : System.Windows.Input.ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add    => System.Windows.Input.CommandManager.RequerySuggested += value;
        remove => System.Windows.Input.CommandManager.RequerySuggested -= value;
    }
    public bool CanExecute(object? _) => canExecute?.Invoke() ?? true;
    public void Execute(object? _)    => execute();
}

public sealed class RelayCommand<T>(Action<T> execute, Func<T, bool>? canExecute = null)
    : System.Windows.Input.ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add    => System.Windows.Input.CommandManager.RequerySuggested += value;
        remove => System.Windows.Input.CommandManager.RequerySuggested -= value;
    }
    public bool CanExecute(object? parameter)
    {
        if (canExecute is null) return true;
        if (parameter is T typedParam) return canExecute(typedParam);
        return false;
    }
    public void Execute(object? parameter)
    {
        if (parameter is T typedParam) execute(typedParam);
    }
}

public sealed class NotifyCommand(Action execute, Func<bool>? canExecute = null)
    : System.Windows.Input.ICommand
{
    public event EventHandler? CanExecuteChanged;
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    public bool CanExecute(object? _) => canExecute?.Invoke() ?? true;
    public void Execute(object? _)    => execute();
}

// ── MED-4: Capability Health Status for UI Display (IFC-CP-04)──

/// <summary>
/// Represents the health status of a capability for UI display.
/// Three states: Healthy (green), Degraded (yellow), Quarantined (red).
/// </summary>
public sealed class CapabilityHealthInfo
{
    public string CapabilityId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string HealthState { get; set; } = "Healthy"; // Healthy, Degraded, Quarantined
    public string StatusMessage { get; set; } = string.Empty;
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? LastFailureTime { get; set; }
    
    public string HealthColor => HealthState switch
    {
        "Healthy" => "#4CAF50",      // Green
        "Degraded" => "#FF9800",     // Orange
        "Quarantined" => "#F44336",  // Red
        _ => "#9E9E9E"               // Gray (unknown)
    };
    
    public string HealthIcon => HealthState switch
    {
        "Healthy" => "✓",
        "Degraded" => "⚠",
        "Quarantined" => "✗",
        _ => "?"
    };
}

// ── Reminder Display ──

/// <summary>
/// Represents a reminder for UI display.
/// </summary>
public sealed class ReminderInfo
{
    public Guid Id { get; set; }
    public string Message { get; set; } = string.Empty;
    public string NextFireTime { get; set; } = string.Empty;
    public bool IsRecurring { get; set; }
    public string Recurrence { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public string TimeZoneId { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public bool SkipWeekends { get; set; }
    public string HolidayCalendar { get; set; } = string.Empty;
    
    public string StatusText => IsEnabled ? "Active" : "Inactive";
    /// <summary>When it goes off, in words (set by the view model).</summary>
    public string WhenText { get; set; } = string.Empty;
    public string RecurrenceText => WhenText.Length > 0 ? WhenText
        : IsRecurring ? $" (recurring: {Recurrence})" : $" (fires: {NextFireTime})";
    public string StatusColor => IsEnabled ? "#4CAF50" : "#9E9E9E";
}
