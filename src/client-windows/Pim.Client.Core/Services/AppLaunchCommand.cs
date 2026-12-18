namespace Pim.Client.Core.Services;

public enum AppLaunchAction
{
    None,
    OpenNotes,
    Background,
}

public static class AppLaunchCommand
{
    public const string OpenNotesArgument = "--notes";
    public const string BackgroundArgument = "--background";

    public static string BackgroundCommandLine(string executable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        return $"\"{executable}\" {BackgroundArgument}";
    }

    public static bool IsDaemonRunEntry(string? value, string executable)
        => !string.IsNullOrWhiteSpace(executable)
            && (string.Equals(value, BackgroundCommandLine(executable), StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, $"\"{executable}\"", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, executable, StringComparison.OrdinalIgnoreCase));

    public static AppLaunchAction Parse(IReadOnlyList<string>? arguments)
    {
        if (arguments?.Contains(OpenNotesArgument, StringComparer.OrdinalIgnoreCase) == true)
            return AppLaunchAction.OpenNotes;
        return arguments?.Contains(BackgroundArgument, StringComparer.OrdinalIgnoreCase) == true
            ? AppLaunchAction.Background
            : AppLaunchAction.None;
    }
}
