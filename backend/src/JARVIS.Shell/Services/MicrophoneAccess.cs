using Microsoft.Win32;

namespace JARVIS.Shell.Services;

/// <summary>Reads (never changes) the Windows privacy switches that block desktop apps from the microphone.</summary>
public static class MicrophoneAccess
{
    private const string ConsentKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    /// <summary>What the user must turn on, or null when Windows is not blocking the microphone.</summary>
    public static string? BlockedReason() => Describe(
        Read(Registry.LocalMachine, ConsentKey),
        Read(Registry.CurrentUser, ConsentKey),
        Read(Registry.CurrentUser, ConsentKey + @"\NonPackaged"));

    public static string? Describe(string? device, string? user, string? desktopApps)
    {
        const string where = "in Windows Settings > Privacy & security > Microphone";
        if (IsDeny(device)) return $"Microphone access is off for this PC. Turn on \"Microphone access\" {where}.";
        if (IsDeny(user)) return $"Microphone access is off for apps. Turn on \"Let apps access your microphone\" {where}.";
        if (IsDeny(desktopApps)) return $"Microphone access is off for desktop apps. Turn on \"Let desktop apps access your microphone\" {where}.";
        return null;
    }

    private static bool IsDeny(string? value) => string.Equals(value, "Deny", StringComparison.OrdinalIgnoreCase);

    private static string? Read(RegistryKey root, string path)
    {
        try
        {
            using var key = root.OpenSubKey(path);
            return key?.GetValue("Value") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return null;
        }
    }
}
