using System.Windows;
using System.Windows.Media;
using System.Runtime.Versioning;

namespace JARVIS.InteractionAndSession.Notifications;

/// <summary>
/// Minimal WPF overlay window used for Toast notifications.
/// Appears in the bottom-right corner; auto-closes after 5 seconds via the caller.
/// Requires no external notification package.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ToastOverlayWindow : Window
{
    public ToastOverlayWindow(string title, string message)
    {
        Title              = "JARVIS";
        Width              = 360;
        SizeToContent      = SizeToContent.Height;   // the whole sentence, not cut at a fixed height
        MaxHeight          = 240;
        WindowStyle        = WindowStyle.None;
        ResizeMode         = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background         = new SolidColorBrush(Color.FromArgb(230, 24, 28, 36));
        Foreground         = Brushes.White;
        Topmost            = true;
        ShowInTaskbar      = false;
        ShowActivated      = false;                  // never takes the keyboard from what the user is typing in

        var screen = SystemParameters.WorkArea;
        Left = screen.Right - Width - 12;
        Top  = screen.Bottom - 100 - 12;
        // Bottom-right corner once the height is known.
        Loaded += (_, _) => Top = screen.Bottom - ActualHeight - 12;

        var panel = new System.Windows.Controls.StackPanel
        {
            Margin = new Thickness(14, 10, 14, 12)
        };
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text        = title,
            FontWeight  = FontWeights.SemiBold,
            Foreground  = new SolidColorBrush(Color.FromRgb(120, 200, 255)),
            FontSize    = 12,
            Margin      = new Thickness(0, 0, 0, 4)
        });
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text         = message,
            Foreground   = Brushes.White,
            FontSize     = 14,
            TextWrapping = System.Windows.TextWrapping.Wrap
        });
        Content = panel;
    }
}
