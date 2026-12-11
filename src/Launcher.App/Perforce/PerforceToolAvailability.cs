namespace Launcher.App.Perforce;

public sealed record PerforceToolAvailability(string? P4Executable, string? P4vExecutable)
{
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(P4Executable)
        && !string.IsNullOrWhiteSpace(P4vExecutable);
}
