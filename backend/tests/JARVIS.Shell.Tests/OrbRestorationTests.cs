using System.Windows;
using System.Windows.Interop;
using JARVIS.Shell.Services;
using JARVIS.Shell.ViewModels;
using Microsoft.Extensions.Logging;
using Xunit;

namespace JARVIS.Shell.Tests;

/// <summary>
/// D042: the minimized orb comes back through the shared ActivateOrb path (Win+J and tray),
/// and a failed Win+J registration is reported instead of silently claiming the hotkey works.
/// </summary>
public sealed class OrbRestorationTests
{
    [Fact]
    public async Task ActivatedMinimizedOrb_RestoresToNormalVisibleWindow_Repeatedly()
    {
        await Ui.Run(() =>
        {
            var vm = new OrbViewModel();
            var orb = NewOrb(vm);
            try
            {
                orb.Show();
                orb.Topmost = true;

                orb.WindowState = WindowState.Minimized;
                orb.ActivateOrb();
                Assert.Equal(WindowState.Normal, orb.WindowState);
                Assert.True(orb.IsVisible);
                Assert.True(orb.Topmost);

                orb.WindowState = WindowState.Minimized;
                orb.ActivateOrb();
                Assert.Equal(WindowState.Normal, orb.WindowState);
                Assert.True(orb.IsVisible);
                Assert.Single(Application.Current.Windows.Cast<Window>().OfType<OrbWindow>());
                Assert.True(ReferenceEquals(orb, Application.Current.Windows.Cast<Window>().OfType<OrbWindow>().Single()));
            }
            finally { orb.Close(); }
        });
    }

    [Fact]
    public async Task ActivatedOrb_FromStartMinimisedHiddenState_BecomesVisibleNormal()
    {
        await Ui.Run(() =>
        {
            var orb = NewOrb(null);
            try
            {
                new WindowInteropHelper(orb).EnsureHandle();
                Assert.False(orb.IsVisible);

                orb.ActivateOrb();

                Assert.Equal(WindowState.Normal, orb.WindowState);
                Assert.True(orb.IsVisible);
            }
            finally { orb.Close(); }
        });
    }

    [Fact]
    public async Task StartMinimisedEnsureHandle_RaisesSourceInitializedForHotkeyRegistration()
    {
        await Ui.Run(() =>
        {
            var orb = NewOrb(null);
            try
            {
                var initialised = 0;
                orb.SourceInitialized += (_, _) => initialised++;
                new WindowInteropHelper(orb).EnsureHandle();
                Assert.True(initialised > 0);
            }
            finally { orb.Close(); }
        });
    }

    [Fact]
    public async Task ActivatingOrb_KeepsOwnedSecondaryWindowAttached()
    {
        await Ui.Run(() =>
        {
            var orb = NewOrb(null);
            var child = new Window
            {
                Title = "Secondary",
                Width = 120, Height = 80, Left = -3000, Top = -3000,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false, ShowActivated = false
            };
            try
            {
                orb.Show();
                child.Show();
                WindowOwnership.Attach(child, orb);
                Assert.Same(orb, child.Owner);

                orb.WindowState = WindowState.Minimized;
                orb.ActivateOrb();

                Assert.Equal(WindowState.Normal, orb.WindowState);
                Assert.Same(orb, child.Owner);
            }
            finally
            {
                child.Close();
                orb.Close();
            }
        });
    }

    [Fact]
    public async Task FailedHotkeyRegistration_IsReportedAndNotClaimedAsRegistered()
    {
        await Ui.Run(() =>
        {
            var window = NewTestWindow();
            var logger = new ListLogger();
            var service = new GlobalHotkeyService(logger)
            {
                RegisterHotKeyImpl = (_, _, _, _) => false,
                UnregisterHotKeyImpl = (_, _) => throw new InvalidOperationException("must not unregister")
            };
            try
            {
                window.Show();
                service.Register(window);

                Assert.False(service.IsRegistered);
                Assert.NotNull(service.RegistrationFailure);
                Assert.Contains("Win+J", service.RegistrationFailure);
                Assert.Contains(logger.Messages, m => m.Contains("registration failed"));
            }
            finally
            {
                service.Dispose();
                window.Close();
            }
        });
    }

    [Fact]
    public async Task SuccessfulHotkeyRegistration_ReportsRegisteredAndUnregistersOnDispose()
    {
        await Ui.Run(() =>
        {
            var window = NewTestWindow();
            var unregistered = 0;
            var service = new GlobalHotkeyService
            {
                RegisterHotKeyImpl = (_, _, _, _) => true,
                UnregisterHotKeyImpl = (_, _) => unregistered++
            };
            try
            {
                window.Show();
                service.Register(window);

                Assert.True(service.IsRegistered);
                Assert.Null(service.RegistrationFailure);
            }
            finally
            {
                service.Dispose();
                window.Close();
            }
            Assert.Equal(1, unregistered);
        });
    }

    private static OrbWindow NewOrb(OrbViewModel? vm) => vm is null
        ? new OrbWindow { Left = -3000, Top = -3000, ShowInTaskbar = false, ShowActivated = false }
        : new OrbWindow(vm) { Left = -3000, Top = -3000, ShowInTaskbar = false, ShowActivated = false };

    private static Window NewTestWindow() => new()
    {
        Title = "Hotkey fixture",
        Width = 80, Height = 60, Left = -3000, Top = -3000,
        WindowStartupLocation = WindowStartupLocation.Manual,
        ShowInTaskbar = false,
        ShowActivated = false
    };

    private sealed class ListLogger : ILogger<GlobalHotkeyService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
