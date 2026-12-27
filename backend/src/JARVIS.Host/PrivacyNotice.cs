using System.Windows;

namespace JARVIS.Host;

/// <summary>Says once, before anything is sent, what leaves this PC.</summary>
internal static class PrivacyNotice
{
    private const string Text =
        "What JARVIS sends over the internet:\n\n" +
        "•  What you type or say, when it needs AI, goes to the AI service whose key you enter (Groq, Gemini or OpenRouter). " +
        "Recent conversation and saved memories that fit the question go with it.\n" +
        "•  A screenshot goes to the AI service when you ask about your screen.\n" +
        "•  What you say after \"Hey JARVIS\" goes to Google, unless you choose Vosk (offline) in Voice Settings.\n\n" +
        "What stays on this PC:\n\n" +
        "•  Listening for \"Hey JARVIS\". Recordings are never saved.\n" +
        "•  Memories, reminders and logs, in %APPDATA%\\JARVIS. Daily backups there can hold deleted memories for a while.\n\n" +
        "Do you want to use JARVIS?";

    public static bool Accepted(string dataDirectory) => Accepted(dataDirectory,
        () => MessageBox.Show(Text, "JARVIS and your privacy", MessageBoxButton.YesNo, MessageBoxImage.Information)
            == MessageBoxResult.Yes);

    internal const string SkipForTestingArgument = "--skip-privacy-notice";

    /// <summary>
    /// Automated runs cannot answer the notice. Only a development build's throwaway testing profile
    /// can go without it, and only when the command line asks; nothing is recorded as accepted.
    /// </summary>
    /// <param name="testingProfile">The directory Main created for this run, or null outside testing mode.</param>
    internal static bool SkippedForTesting(string[] args, string? testingProfile, string dataDirectory)
    {
#if JARVIS_PRODUCTION_PACKAGE
        return false;
#else
        return testingProfile is not null
            && args.Contains("--testing", StringComparer.OrdinalIgnoreCase)
            && args.Contains(SkipForTestingArgument, StringComparer.OrdinalIgnoreCase)
            && string.Equals(Path.GetFullPath(testingProfile), Path.GetFullPath(dataDirectory), StringComparison.OrdinalIgnoreCase);
#endif
    }

    internal static bool Accepted(string dataDirectory, Func<bool> requestConsent)
    {
        var marker = Path.Combine(dataDirectory, ".privacy-notice-1");
        if (File.Exists(marker)) return true;
        if (!requestConsent()) return false;
        Directory.CreateDirectory(dataDirectory);
        File.WriteAllText(marker, DateTimeOffset.Now.ToString("O"));
        return true;
    }
}
