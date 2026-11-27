namespace Launcher.App.Perforce;

public interface IPerforceCommandRunner
{
    Task<PerforceCommandResult> RunAsync(
        string server,
        string user,
        string? workspace,
        IReadOnlyList<string> commandArguments,
        string? standardInput,
        CancellationToken cancellationToken = default);
}

public sealed record PerforceCommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError)
{
    public bool Succeeded => ExitCode == 0;
}
