using System.Windows;
using System.Windows.Media;
using JARVIS.Contracts.Authorization;
using RadioButton = System.Windows.Controls.RadioButton;
using ColorConverter = System.Windows.Media.ColorConverter;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBlock = System.Windows.Controls.TextBlock;

namespace JARVIS.Shell.Views;

/// <summary>
/// PHASE 2: Rich confirmation dialog with enhanced UX.
/// Provides clear visual hierarchy, risk indicators, and permission scope options.
/// 
/// Addresses Architecture Spec §3.4 Security requirement:
/// "Sensitive actions require capability policy evaluation" with improved UX.
/// </summary>
public partial class RichConfirmationDialog : Window
{
    public PermissionGrantScope Result { get; private set; } = PermissionGrantScope.DenyOnce;
    private readonly List<RadioButton> _scopeOptions = new();

    public RichConfirmationDialog(ConfirmationPromptSpec spec)
    {
        InitializeComponent();
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);
        PopulateFromSpec(spec);
    }

    private void PopulateFromSpec(ConfirmationPromptSpec spec)
    {
        // Set title
        TitleText.Text = $"{spec.CapabilityDisplayName} requires permission";
        
        // Set capability details
        CapabilityNameText.Text = spec.CapabilityDisplayName;
        ScopeText.Text = spec.ScopeDescription;
        ModuleText.Text = spec.RequestingModuleIdentity;
        if (!string.IsNullOrEmpty(spec.Details))
        {
            DetailsText.Text = spec.Details;
            DetailsPanel.Visibility = Visibility.Visible;
        }
        
        // Set risk indicator with color coding
        SetRiskIndicator(spec.RiskTier);
        
        // Show warning for high-risk operations
        if (spec.RiskTier >= RiskTierDisplay.High)
        {
            ShowWarning(spec.RiskTier);
        }
        
        // Populate permission scope options
        PopulatePermissionOptions(spec.AvailableScopes);
        
        // Set additional info based on risk level
        SetAdditionalInfo(spec.RiskTier);
    }

    private void SetRiskIndicator(RiskTierDisplay riskTier)
    {
        var (label, color) = riskTier switch
        {
            RiskTierDisplay.Low => ("LOW RISK", "#28A745"),
            RiskTierDisplay.Medium => ("MEDIUM RISK", "#FFA500"),
            RiskTierDisplay.High => ("HIGH RISK", "#FF6B6B"),
            RiskTierDisplay.Critical => ("⚠ CRITICAL RISK", "#DC3545"),
            _ => ("UNKNOWN", "#888")
        };
        
        RiskIndicator.Text = label;
        RiskIndicator.Foreground = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(color));
    }

    private void ShowWarning(RiskTierDisplay riskTier)
    {
        WarningPanel.Visibility = Visibility.Visible;
        
        if (riskTier == RiskTierDisplay.Critical)
        {
            WarningTitle.Text = "⚠ CRITICAL OPERATION";
            WarningText.Text = "This action can cause data loss, system shutdown, or other irreversible changes. " +
                             "Make sure you understand the implications before allowing.";
            WarningPanel.BorderBrush = new SolidColorBrush(Colors.Red);
            WarningPanel.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#3A1A1A"));
        }
        else if (riskTier == RiskTierDisplay.High)
        {
            WarningTitle.Text = "⚠ High-Risk Operation";
            WarningText.Text = "This action can make significant changes to your system. " +
                             "Review the capability details carefully.";
        }
    }

    private void PopulatePermissionOptions(IReadOnlyList<PermissionGrantScope> availableScopes)
    {
        PermissionOptionsPanel.Children.Clear();
        _scopeOptions.Clear();
        if (availableScopes.Contains(PermissionGrantScope.DenyForSession)) DenySessionButton.Visibility = Visibility.Visible;
        if (availableScopes.Contains(PermissionGrantScope.Deny)) AlwaysDenyButton.Visibility = Visibility.Visible;
        
        foreach (var scope in availableScopes)
        {
            if (scope.IsDenial())
                continue; // Denials have their own buttons
            
            var radio = new RadioButton
            {
                GroupName = "PermissionScope",
                Tag = scope,
                Margin = new Thickness(0, 0, 0, 10),
                FontSize = 14,
                Foreground = Brushes.White
            };
            
            var (label, description) = GetScopeDescription(scope);
            
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = label,
                FontWeight = FontWeights.SemiBold
            });
            panel.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 12,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#AAA")),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            });
            
            radio.Content = panel;
            
            // Select the first (most restrictive) option by default
            if (_scopeOptions.Count == 0)
                radio.IsChecked = true;
            
            _scopeOptions.Add(radio);
            PermissionOptionsPanel.Children.Add(radio);
        }
    }

    private (string Label, string Description) GetScopeDescription(PermissionGrantScope scope)
    {
        return scope switch
        {
            PermissionGrantScope.AllowOnce => 
                ("Allow Once", "Grant permission for this request only. You'll be asked again next time."),
            
            PermissionGrantScope.AllowForSession => 
                ("Allow for Session", "Grant permission for this conversation, for up to eight hours."),
            
            PermissionGrantScope.AllowPersistent => 
                ("Always Allow", "Remember this decision permanently. You won't be asked again."),
            
            _ => ("Unknown", "")
        };
    }

    private void SetAdditionalInfo(RiskTierDisplay riskTier)
    {
        AdditionalInfoText.Text = riskTier switch
        {
            RiskTierDisplay.Critical => 
                "💡 Critical operations always require confirmation, even if you chose 'Always Allow' before.",
            
            RiskTierDisplay.High => 
                "💡 High-risk operations require explicit approval for your protection.",
            
            RiskTierDisplay.Medium => 
                "💡 This operation has been identified as potentially sensitive.",
            
            _ => ""
        };
    }

    private void AllowButton_Click(object sender, RoutedEventArgs e)
    {
        // Get selected permission scope
        var selected = _scopeOptions.FirstOrDefault(r => r.IsChecked == true);
        Result = selected?.Tag as PermissionGrantScope? ?? PermissionGrantScope.AllowOnce;
        
        DialogResult = true;
        Close();
    }

    private void DenyButton_Click(object sender, RoutedEventArgs e) => Deny(PermissionGrantScope.DenyOnce);

    private void DenySessionButton_Click(object sender, RoutedEventArgs e) => Deny(PermissionGrantScope.DenyForSession);

    private void AlwaysDenyButton_Click(object sender, RoutedEventArgs e) => Deny(PermissionGrantScope.Deny);

    private void Deny(PermissionGrantScope scope)
    {
        Result = scope;
        DialogResult = false;
        Close();
    }

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        // Escape = Deny this request (fail-closed)
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            DenyButton_Click(this, new RoutedEventArgs());
        }
        base.OnKeyDown(e);
    }
}
