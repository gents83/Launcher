using Launcher.App;

namespace Launcher.App.Tests.Web;

public sealed class MainWindowStartupTests
{
    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    public void First_use_setup_auto_open_is_limited_to_initial_production_navigation(
        bool navigationSucceeded,
        bool testMode,
        bool alreadyChecked,
        bool expected)
    {
        Assert.Equal(
            expected,
            MainWindow.ShouldAutoOpenFirstUseWorkspaceSetup(navigationSucceeded, testMode, alreadyChecked));
    }
}
