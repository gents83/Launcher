namespace Launcher.App.Perforce;

public interface IPerforceToolLocator
{
    PerforceToolAvailability Locate();

    string? ResolveP4Executable();

    string? ResolveP4vExecutable(string configuredPath);
}
