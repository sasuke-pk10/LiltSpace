namespace LiltSpace.Core.Spaces;

/// <summary>
/// ウィンドウの一意識別子。HWND は閉じられると別ウィンドウに再利用されるため、
/// プロセス ID とクラス名を合わせて同一性を検証する。
/// </summary>
public readonly record struct WindowRef(long Handle, int ProcessId, string ClassName);

public readonly record struct VisibleWindow(
    WindowRef Window,
    string MonitorId,
    bool IsMinimized = false,
    bool IsParked = false);

public readonly record struct SpaceStatus(int Current, int Total);

public readonly record struct WindowRelocation(WindowRef Window, string TargetMonitorId);

public sealed record WindowPlan(
    IReadOnlyList<WindowRef> Hide,
    IReadOnlyList<WindowRef> Show,
    long? Focus = null,
    IReadOnlyList<WindowRelocation>? Relocate = null)
{
    public IReadOnlyList<WindowRelocation> EffectiveRelocate => Relocate ?? [];

    public static readonly WindowPlan Empty = new([], [], null, []);
}

public sealed record WindowMove(WindowPlan Plan, int TargetSpaceIndex, int TotalSpaces);

public sealed record SpaceSnapshot(
    int Index,
    int Number,
    bool IsActive,
    IReadOnlyList<WindowRef> Windows,
    long? LastFocusedHandle,
    int SpaceId);

public sealed record MonitorSpacesSnapshot(
    string MonitorId,
    int ActiveIndex,
    IReadOnlyList<SpaceSnapshot> Spaces);
