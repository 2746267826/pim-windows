namespace Pim.Client.Core.Services;

public enum AppLaunchAction
{
    None,
    OpenNotes,
}

public static class AppLaunchCommand
{
    public const string OpenNotesArgument = "--notes";

    public static AppLaunchAction Parse(IReadOnlyList<string>? arguments)
    {
        if (arguments is null)
        {
            return AppLaunchAction.None;
        }

        foreach (var argument in arguments)
        {
            if (string.Equals(
                    argument,
                    OpenNotesArgument,
                    StringComparison.OrdinalIgnoreCase))
            {
                return AppLaunchAction.OpenNotes;
            }
        }

        return AppLaunchAction.None;
    }
}
