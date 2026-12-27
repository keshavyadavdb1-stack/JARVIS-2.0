using System.Windows;
using JARVIS.Shell.Services;
using Xunit;

namespace JARVIS.Shell.Tests;

public sealed class WindowOwnershipTests
{
    [Fact]
    public async Task Attach_MakesSecondaryWindowOwnedWithoutChangingTopmostPreference()
    {
        await Ui.Run(() =>
        {
            var owner = NewWindow("Owner");
            var child = NewWindow("Child");
            try
            {
                owner.Topmost = true;
                owner.Show();
                child.Show();

                Assert.Null(child.Owner);
                WindowOwnership.Attach(child, owner);
                WindowOwnership.Attach(child, owner);

                Assert.Same(owner, child.Owner);
                Assert.Contains(child, owner.OwnedWindows.Cast<Window>());
                Assert.True(owner.Topmost);
            }
            finally
            {
                child.Close();
                owner.Close();
            }
        });
    }

    [Fact]
    public async Task Attach_LeavesUnloadedOwnerUnassigned()
    {
        await Ui.Run(() =>
        {
            var owner = NewWindow("Unloaded owner");
            var child = NewWindow("Child 2");
            WindowOwnership.Attach(child, owner);
            Assert.Null(child.Owner);
        });
    }

    private static Window NewWindow(string title) => new()
    {
        Title = title,
        Width = 120,
        Height = 80,
        Left = -3000,
        Top = -3000,
        WindowStartupLocation = WindowStartupLocation.Manual,
        ShowInTaskbar = false,
        ShowActivated = false
    };
}
