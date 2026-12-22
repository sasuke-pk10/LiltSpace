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

public sealed class SavedRectDto
{
    [JsonPropertyName("x")]
    public int X { get; set; }

    [JsonPropertyName("y")]
    public int Y { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }
}

public sealed class TopologyWindowDto
{
    [JsonPropertyName("handle")]
    public long Handle { get; set; }

    [JsonPropertyName("processId")]
    public int ProcessId { get; set; }

    [JsonPropertyName("className")]
    public string ClassName { get; set; } = "";

    [JsonPropertyName("rect")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SavedRectDto? Rect { get; set; }

    [JsonPropertyName("maximized")]
    public bool Maximized { get; set; }
}

public sealed class TopologySpaceDto
{
    [JsonPropertyName("lastFocusedHandle")]
    public long? LastFocusedHandle { get; set; }

    [JsonPropertyName("windows")]
    public List<TopologyWindowDto> Windows { get; set; } = [];
}

public sealed class TopologyMonitorDto
{
    [JsonPropertyName("stableId")]
    public string StableId { get; set; } = "";

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = "";

    [JsonPropertyName("isPrimary")]
    public bool IsPrimary { get; set; }

    [JsonPropertyName("left")]
    public int Left { get; set; }

    [JsonPropertyName("top")]
    public int Top { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("activeIndex")]
    public int ActiveIndex { get; set; }

    [JsonPropertyName("spaces")]
    public List<TopologySpaceDto> Spaces { get; set; } = [];
}

public sealed class TopologyLayoutDto
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = "";

    [JsonPropertyName("monitors")]
    public List<TopologyMonitorDto> Monitors { get; set; } = [];
}

/// <summary>
/// v1: 終了直前の 1 構成だけを monitors に持つ。v2: モニター接続構成ごとの記憶を topologies に持つ（最近使った順）。
/// </summary>
public sealed class SessionLayoutDto
{
    public const int CurrentVersion = 2;

    [JsonPropertyName("version")]
    public int Version { get; set; } = CurrentVersion;

    [JsonPropertyName("sessionId")]
    public int SessionId { get; set; }

    [JsonPropertyName("logonLuid")]
    public string? LogonLuid { get; set; }

    [JsonPropertyName("savedAtUtc")]
    public string SavedAtUtc { get; set; } = "";

    [JsonPropertyName("appVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppVersion { get; set; }

    [JsonPropertyName("cleanExit")]
    public bool CleanExit { get; set; }

    [JsonPropertyName("watchdogRecovered")]
    public bool WatchdogRecovered { get; set; }

    [JsonPropertyName("monitors")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SavedMonitorLayoutDto>? Monitors { get; set; }

    [JsonPropertyName("topologies")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<TopologyLayoutDto>? Topologies { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(JournalPayloadDto))]
[JsonSerializable(typeof(SessionLayoutDto))]
[JsonSerializable(typeof(TopologyLayoutDto))]
internal sealed partial class CoreJsonContext : JsonSerializerContext
{
}
