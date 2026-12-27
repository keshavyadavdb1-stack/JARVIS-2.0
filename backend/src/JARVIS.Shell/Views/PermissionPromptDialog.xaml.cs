using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using JARVIS.Contracts.Authorization;

namespace JARVIS.Shell.Views;

/// <summary>
/// IFC-PS-02 — IPermissionPromptSurface implementation.
/// Interface Spec §2.1.
///
/// INVARIANT: Shell NEVER auto-approves. Absence of user input / timeout = Deny.
/// INVARIANT: Dispatched with elevated priority — never queued behind ordinary UI work.
///            (Enforced in PermissionPromptSurface.ShowPromptAsync via Dispatcher.InvokeAsync
///             with DispatcherPriority.Send)
/// </summary>
public partial class PermissionPromptDialog : Window
{
    public PermissionGrantScope Result { get; private set; } = PermissionGrantScope.DenyOnce;

    public PermissionPromptDialog(ConfirmationPromptSpec spec)
    {
        InitializeComponent();
        PopulateFromSpec(spec);
    }

    private void PopulateFromSpec(ConfirmationPromptSpec spec)
    {
        CapabilityNameText.Text = spec.CapabilityDisplayName;
        ScopeText.Text = $"Scope: {spec.ScopeDescription}\nRequested by: {spec.RequestingModuleIdentity}";

        // Risk badge colour
        (RiskBadge.Background, RiskText.Foreground, RiskText.Text) = spec.RiskTier switch
        {
            RiskTierDisplay.Low      => (new SolidColorBrush(Color.FromRgb(0x1A, 0x5C, 0x38)),
                                        new SolidColorBrush(Colors.LightGreen), "LOW RISK"),
            RiskTierDisplay.Medium   => (new SolidColorBrush(Color.FromRgb(0x5C, 0x46, 0x00)),
                                        new SolidColorBrush(Colors.Yellow),     "MEDIUM RISK"),
            RiskTierDisplay.High     => (new SolidColorBrush(Color.FromRgb(0x5C, 0x28, 0x00)),
                                        new SolidColorBrush(Colors.Orange),     "HIGH RISK"),
            RiskTierDisplay.Critical => (new SolidColorBrush(Color.FromRgb(0x5C, 0x00, 0x00)),
                                        new SolidColorBrush(Colors.Red),        "⚠ CRITICAL"),
            _ => (Brushes.DarkGray, Brushes.White, "UNKNOWN")
        };

        // Build allow-scope buttons from the spec's available scopes
        foreach (var scope in spec.AvailableScopes.Where(s => !s.IsDenial()))
        {
            var label = scope switch
            {
                PermissionGrantScope.AllowOnce        => "Allow once",
                PermissionGrantScope.AllowForSession  => "Allow for this session",
                PermissionGrantScope.AllowPersistent  => "Always allow",
                _ => scope.ToString()
            };

            var btn = new Button
            {
                Content     = label,
                Tag         = scope,
                Margin      = new Thickness(0, 0, 0, 6),
                Background  = new SolidColorBrush(Color.FromArgb(0x33, 0x0F, 0x34, 0x60)),
                Foreground  = new SolidColorBrush(Color.FromRgb(0x5D, 0xAD, 0xE2)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x44, 0x00, 0x88, 0xCC)),
                BorderThickness = new Thickness(1),
                Padding     = new Thickness(10, 6, 10, 6),
                Cursor      = System.Windows.Input.Cursors.Hand
            };
            btn.Click += ScopeButton_Click;
            ScopeButtonPanel.Children.Add(btn);
        }
    }

    private void ScopeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is PermissionGrantScope scope)
        {
            Result = scope;
            DialogResult = true;
        }
    }

    private void DenyButton_Click(object sender, RoutedEventArgs e)
    {
        Result = PermissionGrantScope.DenyOnce;
        DialogResult = false;
    }
}
