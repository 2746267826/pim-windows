using Pim.Client.Core.Services;
using Xunit;

namespace Pim.Client.Tests;

public sealed class AppLaunchCommandTests
{
    [Fact]
    public void NotesArgumentSelectsTheNotesEntryPoint()
    {
        Assert.Equal(
            AppLaunchAction.OpenNotes,
            AppLaunchCommand.Parse(["--notes"]));
        Assert.Equal(
            AppLaunchAction.OpenNotes,
            AppLaunchCommand.Parse(["--NOTES"]));
        Assert.Equal(
            AppLaunchAction.OpenNotes,
            AppLaunchCommand.Parse(["ignored", "--notes"]));
    }

    [Fact]
    public void MissingOrUnknownArgumentsKeepTheDaemonTrayStartup()
    {
        Assert.Equal(AppLaunchAction.None, AppLaunchCommand.Parse([]));
        Assert.Equal(
            AppLaunchAction.None,
            AppLaunchCommand.Parse(["ignored", "--other"]));
        Assert.Equal(AppLaunchAction.None, AppLaunchCommand.Parse(null));
    }
}
