using System.Runtime.CompilerServices;
using System.Speech.Synthesis;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.VoiceRuntime;

/// <summary>
/// Real TTS implementation using System.Speech.Synthesis.
/// Complies with ADR-031 and THR-VOI-01: TTS only, never opens microphone, never persists audio.
/// 
/// FEAT-001: Wake word detector stays ARMED during TTS for barge-in support (user interruption).
/// The microphone hears the speakers, so the detector is told what is being said and listens for
/// the wake phrases through it.
/// User can say "Hey JARVIS" mid-speech to cancel TTS and start new command (ADR-031).
/// </summary>
public sealed class WindowsTtsVoiceRuntime : ITextToSpeech, IDisposable
{
    private readonly SpeechSynthesizer _synthesizer;
    private readonly IWakeWordDetector? _wakeWordDetector;
    private readonly SemaphoreSlim _speakLock = new(1, 1);
    private bool _disposed;

    private readonly Func<string?>? _configuredPersona;
    private readonly string _defaultVoice;

    public static string? ResolveInstalledPersona(string name)
    {
        if (name.Equals("default", StringComparison.OrdinalIgnoreCase)) return "default";
        using var synth = new SpeechSynthesizer();
        return FindVoice(synth, name);
    }

    private static string? FindVoice(SpeechSynthesizer synth, string name)
    {
        var matches = synth.GetInstalledVoices().Where(v => v.Enabled &&
            (v.VoiceInfo.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
             v.VoiceInfo.Name.EndsWith(" " + name, StringComparison.OrdinalIgnoreCase)))
            .Select(v => v.VoiceInfo.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public WindowsTtsVoiceRuntime(IWakeWordDetector? wakeWordDetector = null, Func<string?>? configuredPersona = null)
    {
        _synthesizer = new SpeechSynthesizer();
        _synthesizer.SetOutputToDefaultAudioDevice();
        _synthesizer.Volume = 100;  // Permanent fix: Set TTS volume to maximum (0-100 scale)
        _wakeWordDetector = wakeWordDetector;
        SelectBestAvailableVoice();
        _defaultVoice = _synthesizer.Voice.Name;
        _configuredPersona = configuredPersona;
    }

    /// <summary>
    /// Selects the best available Windows TTS voice for natural-sounding speech.
    /// Priority: Neural voices (Aria, Guy) > Standard voices (Zira, Mark) > Default.
    /// Logs selected voice for diagnostics.
    /// </summary>
    /// <summary>Test hook: synthesize without playing audio.</summary>
    internal void SilenceOutputForTests() => _synthesizer.SetOutputToNull();

    /// <summary>Test hook: the lock that serialises speech.</summary>
    internal SemaphoreSlim SpeakLockForTests => _speakLock;

    private void SelectBestAvailableVoice()
    {
        try
        {
            var installedVoices = _synthesizer.GetInstalledVoices()
                .Where(v => v.Enabled && v.VoiceInfo.Culture.TwoLetterISOLanguageName == "en")
                .ToList();

            if (!installedVoices.Any())
            {
                Console.WriteLine("[TTS] Selected Default voice: No enabled English voices found");
                return;
            }

            var voice = installedVoices
                .OrderByDescending(v => v.VoiceInfo.Gender == VoiceGender.Male)
                .ThenByDescending(v => v.VoiceInfo.Name.Contains("Guy", StringComparison.OrdinalIgnoreCase) ||
                    v.VoiceInfo.Name.Contains("Aria", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(v => v.VoiceInfo.Name.Contains("Mark", StringComparison.OrdinalIgnoreCase) ||
                    v.VoiceInfo.Name.Contains("Zira", StringComparison.OrdinalIgnoreCase))
                .First();
            _synthesizer.SelectVoice(voice.VoiceInfo.Name);
            Console.WriteLine($"[TTS] Selected voice: {voice.VoiceInfo.Name}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TTS] Voice selection failed: {ex.Message}. Using default voice.");
        }
    }

    public Task SpeakAsync(string text, VoicePersona? persona, CancellationToken ct = default) =>
        SpeakCoreAsync(text, persona, speakingLimit: null, ct);

    /// <summary>F27: the limit covers speaking only, not waiting for another reply to finish.</summary>
    public Task SpeakAsync(string text, VoicePersona? persona, TimeSpan speakingLimit, CancellationToken ct = default) =>
        SpeakCoreAsync(text, persona, speakingLimit, ct);

    private async Task SpeakCoreAsync(string text, VoicePersona? persona, TimeSpan? speakingLimit, CancellationToken ct)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(WindowsTtsVoiceRuntime));
        if (string.IsNullOrWhiteSpace(text)) return;

        // ADR-031: Sanitize symbols before sentence splitting to prevent TTS reading punctuation aloud
        text = SanitizeTextForSpeech(text);

        // FEAT-001 (Voice Interruption): Wake word detector stays ARMED during TTS
        // This enables barge-in: user can say "Hey JARVIS" to interrupt mid-speech
        // ADR-031: Barge-in interruption budget ≤200ms
        // Previous FIX-001 disabled wake word during TTS, blocking interruption

        await _speakLock.WaitAsync(ct);
        // The speaking limit starts now that it is this text's turn (F27).
        using var limitCts = speakingLimit.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        if (limitCts is not null) limitCts.CancelAfter(speakingLimit!.Value);
        ct = limitCts?.Token ?? ct;
        try
        {
            _wakeWordDetector?.SetAssistantSpeech(text);
            var requested = persona is { Id: not "default" } ? persona.DisplayName : _configuredPersona?.Invoke();
            var selected = requested is null || requested.Equals("default", StringComparison.OrdinalIgnoreCase)
                ? _defaultVoice : FindVoice(_synthesizer, requested) ?? _defaultVoice;
            if (_synthesizer.Voice.Name != selected)
                _synthesizer.SelectVoice(selected);

            // PHASE 1 TASK 1.3: Sentence-Aware TTS Streaming (ADR-031, IFC-VR-03)
            // Split text into sentences and speak them sequentially with minimal gaps
            // This achieves low time-to-first-audio for long responses
            
            var sentences = SplitIntoSentences(text);
            var firstAudioStarted = false;
            var firstAudioTime = System.Diagnostics.Stopwatch.StartNew();

            foreach (var sentence in sentences)
            {
                if (string.IsNullOrWhiteSpace(sentence))
                    continue;

                ct.ThrowIfCancellationRequested();

                _synthesizer.SpeakAsyncCancelAll(); // Clear any previous
                
                var tcs = new TaskCompletionSource<bool>();
                void OnCompleted(object? sender, SpeakCompletedEventArgs e)
                {
                    if (e.Cancelled) tcs.TrySetCanceled();
                    else if (e.Error != null) tcs.TrySetException(e.Error);
                    else tcs.TrySetResult(true);
                }

                _synthesizer.SpeakCompleted += OnCompleted;
                
                try
                {
                    _synthesizer.SpeakAsync(sentence);
                    
                    if (!firstAudioStarted)
                    {
                        firstAudioStarted = true;
                        firstAudioTime.Stop();
                        Console.WriteLine($"[TTS] First audio started after {firstAudioTime.ElapsedMilliseconds}ms");
                    }
                    
                    // Wait for this sentence to complete
                    using var ctr = ct.Register(() =>
                    {
                        _synthesizer.SpeakAsyncCancelAll();
                        tcs.TrySetCanceled(ct);
                    });
                    
                    await tcs.Task;
                }
                finally
                {
                    _synthesizer.SpeakCompleted -= OnCompleted;
                }
            }
            
            // FEAT-001: Wait for audio to finish playing through speakers (100ms buffer)
            // Wake word detector remains armed - no re-arm needed
            await Task.Delay(100, ct);
        }
        finally
        {
            _wakeWordDetector?.SetAssistantSpeech(null);
            _speakLock.Release();
            // FEAT-001: Wake word stays armed throughout - no re-arm logic needed
        }
    }

    /// <summary>
    /// Sanitizes text for speech synthesis by removing/replacing symbols that TTS reads aloud.
    /// Removes markdown formatting (#, **, *, _, backticks), replaces common symbols (@, $, %, &),
    /// and normalizes whitespace while preserving sentence boundaries for natural pauses.
    /// Performance: <10ms for typical text (ADR-031 requirement).
    /// </summary>
    private static string SanitizeTextForSpeech(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;

        // Remove markdown headers (# ## ###)
        text = System.Text.RegularExpressions.Regex.Replace(text, @"#{1,6}\s*", "");

        // Remove standalone hashtag symbols
        text = text.Replace("#", "");

        // Remove markdown bold/italic/underline (**, *, __, _)
        text = text.Replace("**", "").Replace("__", "").Replace("_", "");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\*+", "");

        // Remove backticks and code blocks
        text = text.Replace("`", "");

        // Replace common symbols with words
        text = text.Replace("@", " at ");
        text = text.Replace("&", " and ");
        text = text.Replace("%", " percent ");
        text = text.Replace("$", " dollars ");
        text = text.Replace("+", " plus ");

        // Remove brackets, braces, and other structural symbols
        text = text.Replace("{", " ").Replace("}", " ");
        text = text.Replace("[", " ").Replace("]", " ");
        text = text.Replace("<", " ").Replace(">", " ");
        text = text.Replace("|", " ");
        text = text.Replace("\\", " ");
        text = text.Replace("~", " ");
        text = text.Replace("^", " ");

        // Remove colons and semicolons (often read awkwardly)
        text = text.Replace(":", " ");
        text = text.Replace(";", " ");

        // Remove quotes
        text = text.Replace("\"", "");
        text = text.Replace("'", "");

        // Replace multiple commas with single comma (avoid "comma comma comma")
        // Keep single commas for natural speech pauses - TTS handles them properly
        text = System.Text.RegularExpressions.Regex.Replace(text, @",{2,}", ",");

        // Replace newlines and line breaks with period + space for natural pauses
        text = System.Text.RegularExpressions.Regex.Replace(text, @"[\r\n]+", ". ");

        // Collapse multiple spaces into single space
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");

        // Clean up multiple periods (avoid long pauses)
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\.{2,}", ".");

        return text.Trim();
    }

    /// <summary>
    /// Split text into sentences for streaming TTS.
    /// Handles common abbreviations (Dr., Mr., etc.) to avoid false splits.
    /// </summary>
    private static IEnumerable<string> SplitIntoSentences(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            yield break;

        // Protect common abbreviations by temporarily replacing periods
        var protectedText = text
            .Replace("Dr.", "Dr<DOT>")
            .Replace("Mr.", "Mr<DOT>")
            .Replace("Mrs.", "Mrs<DOT>")
            .Replace("Ms.", "Ms<DOT>")
            .Replace("vs.", "vs<DOT>")
            .Replace("etc.", "etc<DOT>")
            .Replace("i.e.", "i<DOT>e<DOT>")
            .Replace("e.g.", "e<DOT>g<DOT>");

        // Split on sentence boundaries: . ! ? followed by space and capital letter
        var sentences = System.Text.RegularExpressions.Regex.Split(
            protectedText, 
            @"(?<=[.!?])\s+(?=[A-Z])"
        );

        foreach (var sentence in sentences)
        {
            if (string.IsNullOrWhiteSpace(sentence))
                continue;

            // Restore abbreviations
            var restored = sentence.Replace("<DOT>", ".");
            yield return restored.Trim();
        }
    }

    public Task CancelSpeechAsync(CancellationToken ct = default)
    {
        if (_disposed) return Task.CompletedTask;
        
        _synthesizer.SpeakAsyncCancelAll();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _synthesizer?.Dispose();
        _speakLock?.Dispose();
    }
}
