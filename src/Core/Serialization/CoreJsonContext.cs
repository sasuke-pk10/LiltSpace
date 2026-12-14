using System.Text.Json.Serialization;
using LiltSpace.Core.Recovery;
using LiltSpace.Core.Spaces;

namespace LiltSpace.Core.Serialization;

internal sealed class JournalPayloadDto
{
    [JsonPropertyName("Version")]
    public int? Version { get; set; }

    [JsonPropertyName("Windows")]
    public List<WindowRefDto>? Windows { get; set; }
}

public sealed class WindowRefDto
{
    [JsonPropertyName("handle")]
    public long Handle { get; set; }

    [JsonPropertyName("processId")]
    public int ProcessId { get; set; }

    [JsonPropertyName("className")]
    public string ClassName { get; set; } = "";

    public static WindowRefDto FromRef(WindowRef w) => new()
    {
        Handle = w.Handle,
        ProcessId = w.ProcessId,
        ClassName = w.ClassName,
    };

    public WindowRef ToRef() => new(Handle, ProcessId, ClassName ?? "");
}

public sealed class SavedSpaceDto
{
    [JsonPropertyName("windows")]
    public List<WindowRefDto> Windows { get; set; } = [];

    [JsonPropertyName("lastFocusedHandle")]
    public long? LastFocusedHandle { get; set; }
}

public sealed class SavedMonitorLayoutDto
{
    [JsonPropertyName("monitorId")]
    public string MonitorId { get; set; } = "";

    [JsonPropertyName("activeIndex")]
    public int ActiveIndex { get; set; }

    [JsonPropertyName("spaces")]
    public List<SavedSpaceDto> Spaces { get; set; } = [];
}

public sealed class SessionLayoutDto
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("sessionId")]
    public int SessionId { get; set; }

    [JsonPropertyName("logonLuid")]
    public string? LogonLuid { get; set; }

    [JsonPropertyName("savedAtUtc")]
    public string SavedAtUtc { get; set; } = "";

    [JsonPropertyName("monitors")]
    public List<SavedMonitorLayoutDto> Monitors { get; set; } = [];
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(JournalPayloadDto))]
[JsonSerializable(typeof(SessionLayoutDto))]
internal sealed partial class CoreJsonContext : JsonSerializerContext
{
}
