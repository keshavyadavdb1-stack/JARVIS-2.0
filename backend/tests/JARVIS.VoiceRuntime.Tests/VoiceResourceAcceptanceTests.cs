using System.Diagnostics;
using System.IO;
using System.Text;
using JARVIS.VoiceRuntime;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.VoiceRuntime.Tests;

/// <summary>
/// Opt-in measurements of the local wake-word subsystem (model load, armed idle CPU/memory,
/// arm/disarm latency). Runs only when JARVIS_ACCEPTANCE_DIR is set and the model exists.
/// </summary>
public sealed class VoiceResourceAcceptanceTests
{
    [Fact]
    public async Task MeasuresWakeWordResourceUsageAndLatency()
    {
        var dir = Environment.GetEnvironmentVariable("JARVIS_ACCEPTANCE_DIR");
        if (string.IsNullOrWhiteSpace(dir)) return;
        var model = FindModel();
        if (model is null) return;
        Directory.CreateDirectory(dir);

        var initTimes = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            var sw = Stopwatch.StartNew();
            using var d = new VoskWakeWordDetector(NullLogger<VoskWakeWordDetector>.Instance, model);
            sw.Stop();
            initTimes.Add(sw.ElapsedMilliseconds);
        }

        var armTimes = new List<long>();
        var disarmTimes = new List<long>();
        using var detector = new VoskWakeWordDetector(NullLogger<VoskWakeWordDetector>.Instance, model);
        for (var i = 0; i < 3; i++)
        {
            var sw = Stopwatch.StartNew();
            await detector.ArmAsync();
            sw.Stop();
            armTimes.Add(sw.ElapsedMilliseconds);
            await Task.Delay(50);
            sw.Restart();
            await detector.DisarmAsync();
            sw.Stop();
            disarmTimes.Add(sw.ElapsedMilliseconds);
        }

        var process = Process.GetCurrentProcess();
        process.Refresh();
        var baselineCpu = process.TotalProcessorTime;
        var baselineWs = process.WorkingSet64;
        var swIdle = Stopwatch.StartNew();
        await Task.Delay(2000);
        swIdle.Stop();
        process.Refresh();
        var idleCpu = (process.TotalProcessorTime - baselineCpu).TotalMilliseconds / swIdle.ElapsedMilliseconds;
        var wsAfterInit = (process.WorkingSet64 - baselineWs) / 1048576.0;

        using var listening = new CancellationTokenSource();
        var wake = detector.WaitForWakeAsync(listening.Token);
        await Task.Delay(1000); // settle
        process.Refresh();
        var armedCpuStart = process.TotalProcessorTime;
        var armedWsStart = process.WorkingSet64;
        var armedThreadsStart = process.Threads.Count;
        var swArmed = Stopwatch.StartNew();
        await Task.Delay(5000);
        swArmed.Stop();
        process.Refresh();
        var armedCpu = (process.TotalProcessorTime - armedCpuStart).TotalMilliseconds / swArmed.ElapsedMilliseconds;
        var armedWsDelta = (process.WorkingSet64 - armedWsStart) / 1048576.0;
        var armedThreadsDelta = process.Threads.Count - armedThreadsStart;
        listening.Cancel();
        try { await wake; } catch (OperationCanceledException) { }
        await detector.DisarmAsync();

        using var benchDetector = new VoskWakeWordDetector(NullLogger<VoskWakeWordDetector>.Instance, model);
        var silencePcm = new byte[16000 * 2 * 5];
        var decodeSilence = DecodeCpuPercent(benchDetector, silencePcm);
        using var synth = new System.Speech.Synthesis.SpeechSynthesizer();
        using var speechStream = new MemoryStream();
        synth.SetOutputToAudioStream(speechStream,
            new System.Speech.AudioFormat.SpeechAudioFormatInfo(16000,
                System.Speech.AudioFormat.AudioBitsPerSample.Sixteen,
                System.Speech.AudioFormat.AudioChannel.Mono));
        synth.Speak("Tell me the current time. What is my CPU usage? How much memory is available?");
        var speechPcm = speechStream.ToArray();
        var decodeSpeech = DecodeCpuPercent(benchDetector, speechPcm);
        var cores = Environment.ProcessorCount;

        var rows = new List<(string Metric, string Value, string Unit, string Notes)>
        {
            ("voice_wake_model_cold_init_ms", string.Join("/", initTimes), "ms", "3 samples"),
            ("voice_wake_model_cold_init_avg_ms", initTimes.Average().ToString("F0"), "ms", "3 samples"),
            ("voice_wake_arm_ms", string.Join("/", armTimes), "ms", "3 samples, StartRecording"),
            ("voice_wake_disarm_ms", string.Join("/", disarmTimes), "ms", "3 samples, StopRecording"),
            ("voice_wake_armed_idle_cpu_one_core_pct", (armedCpu * 100).ToString("F1"), "%", "5s armed on real mic within test process"),
            ("voice_wake_armed_idle_cpu_all_cores_pct", (armedCpu * 100 / cores).ToString("F1"), "%", $"{cores} logical processors; existing manual test metric"),
            ("test_process_baseline_cpu_one_core_pct", (idleCpu * 100).ToString("F1"), "%", "2s before arming"),
            ("voice_wake_decode_silence_cpu_one_core_pct", decodeSilence.ToString("F1"), "%", "5s in-memory silence through HearsWakeWord"),
            ("voice_wake_decode_speech_cpu_one_core_pct", decodeSpeech.ToString("F1"), "%", "in-memory synthesized speech through HearsWakeWord"),
            ("voice_wake_working_set_increment_mb", wsAfterInit.ToString("F1"), "MB", "detector loaded vs test baseline"),
            ("voice_wake_armed_working_set_delta_mb", armedWsDelta.ToString("F1"), "MB", "5s armed window"),
            ("voice_wake_armed_threads_delta", armedThreadsDelta.ToString(), "threads", "5s armed window"),
            ("voice_wake_decode_ms_avg", "", "ms", "see BATCH7F_WAKE_WORD_RESULTS.csv"),
        };
        var csv = new StringBuilder("metric,value,unit,notes\n");
        foreach (var (metric, value, unit, notes) in rows)
            csv.Append($"{metric},{value},{unit},{notes}\n");
        File.WriteAllText(Path.Combine(dir, "BATCH7F_VOICE_RESOURCE_USAGE.csv"), csv.ToString(), new UTF8Encoding(false));
        var latencyCsv = new StringBuilder("stage,value_ms,notes\n");
        latencyCsv.Append($"wake_arm,{armTimes.Average().ToString("F0")},\"3 samples, StartRecording\"\n");
        latencyCsv.Append($"wake_disarm,{disarmTimes.Average().ToString("F0")},\"3 samples, StopRecording + gate release\"\n");
        latencyCsv.Append($"wake_model_init,{initTimes.Average().ToString("F0")},\"3 samples, cold Vosk model load\"\n");
        latencyCsv.Append("playback_to_rearm,2000,\"fixed guard in VoiceInputService.RunWakeLoopAsync before waiting for next wake\"\n");
        File.WriteAllText(Path.Combine(dir, "BATCH7F_VOICE_LATENCY.csv"), latencyCsv.ToString(), new UTF8Encoding(false));
    }

    private static double DecodeCpuPercent(VoskWakeWordDetector detector, byte[] pcm)
    {
        var process = Process.GetCurrentProcess();
        process.Refresh();
        var cpuStart = process.TotalProcessorTime;
        var sw = Stopwatch.StartNew();
        for (var offset = 0; offset + 1600 <= pcm.Length; offset += 1600)
            detector.HearsWakeWord(pcm[offset..(offset + 1600)], 1600);
        sw.Stop();
        process.Refresh();
        var cpuMs = (process.TotalProcessorTime - cpuStart).TotalMilliseconds;
        var audioMs = pcm.Length / 2 / 16000.0 * 1000.0;
        return cpuMs / audioMs * 100.0;
    }

    private static string? FindModel()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "models", "vosk", "vosk-model-small-en-us-0.15");
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }
}
