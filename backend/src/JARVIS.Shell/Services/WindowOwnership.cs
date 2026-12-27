using System.Windows;
using Microsoft.Win32;

namespace JARVIS.Shell.Services;

/// <summary>Keeps JARVIS secondary windows above the always-on-top orb via owner relationship.</summary>
internal static class WindowOwnership
{
    public static Window? MainWindow =>
        Application.Current?.MainWindow is { IsLoaded: true } owner ? owner : null;

    public static void Attach(Window window, Window owner)
    {
        if (window.Owner is null && !ReferenceEquals(window, owner) && owner.IsLoaded)
            window.Owner = owner;
    }

    public static void AttachToMain(Window window)
    {
        if (MainWindow is { } owner)
            Attach(window, owner);
    }

    public static bool? ShowDialog(Microsoft.Win32.CommonDialog dialog)
    {
        var owner = MainWindow;
        return owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
    }
}
