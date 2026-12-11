namespace Launcher.Core.Processes;

public sealed record ProcessOutputUpdate(
    ProcessOutputStream? Stream,
    string Text,
    bool IsComplete = false);
