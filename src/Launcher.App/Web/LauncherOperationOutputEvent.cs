using System.Text.Json.Serialization;

namespace Launcher.App.Web;

public sealed record LauncherOperationOutputEvent(
    [property: JsonPropertyName("eventType")] string EventType,
    [property: JsonPropertyName("operationId")] string OperationId,
    [property: JsonPropertyName("stream")] string? Stream,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("isComplete")] bool IsComplete)
{
    public const string OutputEventType = "operation-output";
}
