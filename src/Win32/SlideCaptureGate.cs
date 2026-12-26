namespace LiltSpace.Win32;

public enum SlideCaptureDecision
{
    Wait,
    Capture,
    CaptureTimedOut,
}

/// <summary>
/// キャッシュのない切替先を撮影してよいかを決める。表示した窓がすべて対象モニターへ着地し、
/// その状態が一定時間続いてから撮影する。最小化からの復帰は DWM のアニメーションが長いので下限を引き上げる。
/// </summary>
public sealed class SlideCaptureGate
{
    public const int PollIntervalMs = 16;
    public const int SettleAfterLandingMs = 30;
    public const int MaxWaitMs = 280;
    public const int RestoredFromMinimizedFloorMs = TransitionTimings.SlideMinimizeCaptureSettleMs;

    private readonly int _floorMs;
    private double? _landedAtMs;

    public SlideCaptureGate(int baseSettleMs, bool restoresMinimized)
    {
        var floor = restoresMinimized ? Math.Max(baseSettleMs, RestoredFromMinimizedFloorMs) : baseSettleMs;
        _floorMs = Math.Clamp(floor, 0, MaxWaitMs);
    }

    /// <summary>着地した状態が続き、描き終わったと見なせるか。待つ時間の上限は含まない。</summary>
    public bool IsSettled(double elapsedMs, bool allLanded)
    {
        if (!allLanded)
        {
            _landedAtMs = null;
            return false;
        }
        var landedAt = _landedAtMs ??= elapsedMs;
        return elapsedMs - landedAt >= SettleAfterLandingMs && elapsedMs >= _floorMs;
    }

    public SlideCaptureDecision Evaluate(double elapsedMs, bool allLanded)
    {
        var settled = IsSettled(elapsedMs, allLanded);
        if (elapsedMs >= MaxWaitMs)
        {
            return allLanded ? SlideCaptureDecision.Capture : SlideCaptureDecision.CaptureTimedOut;
        }
        return settled ? SlideCaptureDecision.Capture : SlideCaptureDecision.Wait;
    }
}
