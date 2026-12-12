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
    public void MissingOrUnknownArgumentsKeepTheDefaultLaunchIntent()
    {
        Assert.Equal(AppLaunchAction.None, AppLaunchCommand.Parse([]));
        Assert.Equal(
            AppLaunchAction.None,
            AppLaunchCommand.Parse(["ignored", "--other"]));
        Assert.Equal(AppLaunchAction.None, AppLaunchCommand.Parse(null));
    }

    [Fact]
    public void LogonHasADistinctIntentAndDoesNotOverrideAnExplicitNotesTarget()
    {
        Assert.NotEqual(AppLaunchAction.None, AppLaunchCommand.Parse(["--background"]));
        Assert.NotEqual(AppLaunchAction.OpenNotes, AppLaunchCommand.Parse(["--background"]));
        Assert.Equal(AppLaunchAction.OpenNotes, AppLaunchCommand.Parse(["--background", "--notes"]));
        Assert.Equal(AppLaunchAction.OpenNotes, AppLaunchCommand.Parse(["--notes", "--background"]));
    }
}
