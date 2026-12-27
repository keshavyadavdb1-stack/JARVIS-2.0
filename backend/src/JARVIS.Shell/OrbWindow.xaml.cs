using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using JARVIS.Shell.Services;
using JARVIS.Shell.ViewModels;

namespace JARVIS.Shell;

/// <summary>
/// The orb window — always on screen, drives all animations from OrbState.
/// No chat history. No panels. Just a glowing orb.
/// </summary>
public partial class OrbWindow : Window
{
    private OrbViewModel? _vm;
    private Storyboard?   _currentStoryboard;
    private System.Windows.Threading.DispatcherTimer? _audioLevelTimer;

    public OrbWindow()
    {
        InitializeComponent();
        PositionBottomRight();
    }

    public OrbWindow(OrbViewModel viewModel) : this()
    {
        _vm         = viewModel;
        DataContext = viewModel;
        viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _audioLevelTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _audioLevelTimer.Tick += (s, e) => UpdateAudioLevelVisual(); // 30 Hz
        StartIdleAnimation();
    }

    // ── State → Animation ─────────────────────────────────────────────────────

    private void ViewModel_PropertyChanged(object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OrbViewModel.State))
        {
            Dispatcher.Invoke(ApplyStateAnimation);
        }
        else if (e.PropertyName == nameof(OrbViewModel.IsRecording))
        {
            if (_vm?.IsRecording == true)
                _audioLevelTimer?.Start();
            else
                _audioLevelTimer?.Stop();
        }
    }

    private void ApplyStateAnimation()
    {
        if (_vm is null) return;
        _currentStoryboard?.Stop(OrbContainer);

        switch (_vm.State)
        {
            case OrbState.Idle:
                SetOrbGradient(C(0xFF, 0x0A, 0x16, 0x28), C(0xFF, 0x0F, 0x20, 0x50), C(0xFF, 0x33, 0x55, 0xBB));
                SetGlow(C(0xAA, 0x55, 0x99, 0xFF), 12);
                SpinArc.Opacity     = 0;
                PulseRing2.Opacity  = 0;
                StartIdleAnimation();
                break;

            case OrbState.Active:
                SetOrbGradient(C(0xFF, 0x10, 0x15, 0x40), C(0xFF, 0x15, 0x25, 0x70), C(0xFF, 0x44, 0x66, 0xDD));
                SetGlow(C(0xAA, 0x77, 0x99, 0xFF), 24);
                SpinArc.Opacity     = 0;
                PulseRing2.Opacity  = 0;
                StartActiveAnimation();
                Dispatcher.InvokeAsync(() => InputBox?.Focus(),
                    System.Windows.Threading.DispatcherPriority.Input);
                break;

            case OrbState.Listening:
                SetOrbGradient(C(0xFF, 0x08, 0x22, 0x18), C(0xFF, 0x10, 0x30, 0x20), C(0xFF, 0x33, 0xAA, 0x55));
                SetGlow(C(0xAA, 0x00, 0xCC, 0x66), 28);
                SpinArc.Opacity     = 0;
                SpinArc.Stroke      = new SolidColorBrush(C(0xFF, 0x00, 0xCC, 0x66));
                StartListenAnimation();
                break;

            case OrbState.Processing:
                SetOrbGradient(C(0xFF, 0x10, 0x10, 0x35), C(0xFF, 0x15, 0x20, 0x60), C(0xFF, 0x55, 0x44, 0xFF));
                SetGlow(C(0xAA, 0x44, 0x66, 0xFF), 32);
                SpinArc.Opacity     = 0.9;
                SpinArc.Stroke      = new SolidColorBrush(C(0xFF, 0x33, 0x66, 0xFF));
                StartProcessingAnimation();
                break;

            case OrbState.Responding:
                SetOrbGradient(C(0xFF, 0x10, 0x10, 0x30), C(0xFF, 0x18, 0x22, 0x55), C(0xFF, 0x55, 0x55, 0xCC));
                SetGlow(C(0xCC, 0x88, 0xAA, 0xFF), 36);
                SpinArc.Opacity     = 0;
                StartActiveAnimation();
                break;
        }
    }

    // ── Storyboard helpers ────────────────────────────────────────────────────

    private void UpdateAudioLevelVisual()
    {
        if (_vm is null || !_vm.IsRecording) return;
        
        var level = _vm.AudioLevel;
        var baseSize = 100.0;
        var scale = 1.0 + level * 0.5;
        var targetWidth = baseSize * scale;
        var targetOpacity = 0.3 + level * 0.6;
        
        Dispatcher.Invoke(() =>
        {
            PulseRing1.Width = targetWidth;
            PulseRing1.Height = targetWidth;
            PulseRing1.Opacity = Math.Clamp(targetOpacity, 0.0, 1.0);
        });
    }

    private void StartIdleAnimation()
    {
        var sb = (Storyboard)Resources["IdlePulse"];
        _currentStoryboard = sb;
        sb.Begin(OrbContainer, true);
    }

    private void StartActiveAnimation()
    {
        var sb = (Storyboard)Resources["ActivePulse"];
        _currentStoryboard = sb;
        sb.Begin(OrbContainer, true);
    }

    private void StartListenAnimation()
    {
        var sb = (Storyboard)Resources["ListenPulse"];
        _currentStoryboard = sb;
        sb.Begin(OrbContainer, true);
    }

    private void StartProcessingAnimation()
    {
        var sb = (Storyboard)Resources["ProcessSpin"];
        _currentStoryboard = sb;
        sb.Begin(OrbContainer, true);
    }

    // ── Visual property setters ───────────────────────────────────────────────

    private void SetOrbGradient(Color c1, Color c2, Color c3)
    {
        if (MainOrb.Fill is RadialGradientBrush brush)
        {
            brush.GradientStops[0].Color = c1;
            brush.GradientStops[1].Color = c2;
            brush.GradientStops[2].Color = c3;
        }
    }

    private void SetGlow(Color color, double blur)
    {
        if (MainOrb.Effect is DropShadowEffect glow)
        {
            glow.Color      = color;
            glow.BlurRadius = blur;
        }
    }

    // Shorthand: Color.FromArgb(a, r, g, b)
    private static Color C(byte a, byte r, byte g, byte b) => Color.FromArgb(a, r, g, b);

    // ── Input ─────────────────────────────────────────────────────────────────

    private void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                if (_vm?.SendCommand.CanExecute(null) == true)
                {
                    _vm.SendCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.Escape:
                _vm?.DismissCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Global keyboard handler for the window (ADR-031 barge-in).
    /// Escape key interrupts TTS and dismisses the orb.
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && _vm is not null)
        {
            _vm.InterruptAndDismiss();
            e.Handled = true;
        }
    }

    // ── Window behaviour ──────────────────────────────────────────────────────

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Allow dragging from anywhere on the window for better UX
        try
        {
            DragMove();
        }
        catch
        {
            // DragMove can throw if window is maximized or other edge cases
        }
    }

    private void PositionBottomRight()
    {
        var screen = SystemParameters.WorkArea;
        // Position at top-center for overlay effect
        Left = (screen.Width - Width) / 2;   // Center horizontally
        Top  = 40;  // 40px from top
    }

    /// <summary>Called by GlobalHotkeyService or tray double-click.</summary>
    public void ActivateOrb()
    {
        // A minimized window ignores Show()/Activate(); restore it to normal first.
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Show();
        Activate();
        _vm?.Activate();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Removed MakeTransparentToHitTest() to allow proper mouse interaction and dragging
        // The window Background="Transparent" and AllowsTransparency="True" still work
        // but now all UI elements remain interactive
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _audioLevelTimer?.Stop();
    }
}
