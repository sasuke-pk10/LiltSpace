namespace LiltSpace.Win32;

/// <summary>Windows 11 で物が現れるときの動きの曲線。速く始まって静かに止まる。</summary>
public static class Motion
{
    /// <summary>cubic-bezier(0, 0, 0, 1)</summary>
    public static double Enter(double progress)
    {
        var t = Math.Cbrt(Math.Clamp(progress, 0, 1));
        return t * t * (3 - 2 * t);
    }

    /// <summary>Windows の設定で、アニメーション効果がオンになっているか。</summary>
    public static unsafe bool IsEnabled()
    {
        var on = 1;
        return !NativeMethods.SystemParametersInfoW(NativeMethods.SPI_GETCLIENTAREAANIMATION, 0, (char*)&on, 0) || on != 0;
    }
}

public readonly record struct HudBar(LayoutRect Rect, int SpaceIndex, bool IsActive);

/// <summary>切り替え表示の寸法。ロゴと同じ縦の棒をスペースの数だけ並べ、今いるスペースだけを高くする。</summary>
public sealed record HudLayout(int Width, int Height, double CornerRadius, IReadOnlyList<HudBar> Bars, LayoutRect? MessageRect)
{
    public const int MaxBars = 16;
    public const double MessageFontSize = 13;

    /// <summary>棒が多すぎるときに、今いるスペースを含む連続した範囲だけを選ぶ。</summary>
    public static (int First, int Count) VisibleBars(int current, int total)
    {
        var t = Math.Max(1, total);
        var active = Math.Clamp(current - 1, 0, t - 1);
        return t <= MaxBars ? (0, t) : (Math.Clamp(active - MaxBars / 2, 0, t - MaxBars), MaxBars);
    }

    /// <param name="messageWidth">文を添えるときの文の幅（px）。棒だけなら 0。</param>
    public static HudLayout Compute(int current, int total, double scale, int messageWidth, int maxWidth)
    {
        int S(double dip) => Math.Max(1, (int)Math.Round(dip * scale));
        var (first, count) = VisibleBars(current, total);
        var hasMessage = messageWidth > 0;
        int barW = S(11), gap = S(6.5), tall = S(hasMessage ? 28 : 40), low = S(hasMessage ? 16 : 22);
        int padX = S(20), padY = S(hasMessage ? 12 : 13.5);
        var room = Math.Max(count * 2, maxWidth - padX * 2);
        if (count * barW + (count - 1) * gap > room)
        {
            var pitch = room / (double)count;
            barW = Math.Max(1, (int)(pitch * 0.6));
            gap = count > 1 ? Math.Max(1, (int)(pitch * 0.4)) : 0;
        }

        var barsW = count * barW + (count - 1) * gap;
        var messageH = hasMessage ? S(22) : 0;
        var messageGap = hasMessage ? S(6) : 0;
        var width = Math.Min(maxWidth, Math.Max(S(67), Math.Max(barsW, messageWidth) + padX * 2));
        var height = padY * 2 + tall + messageGap + messageH;
        var x = (width - barsW) / 2;
        var active = Math.Clamp(current - 1, 0, Math.Max(1, total) - 1);
        var bars = Enumerable.Range(0, count).Select(i =>
        {
            var on = first + i == active;
            var h = on ? tall : low;
            return new HudBar(new LayoutRect(x + i * (barW + gap), padY + (tall - h) / 2, barW, h), first + i, on);
        }).ToList();
        LayoutRect? message = hasMessage ? new LayoutRect(padX / 2, padY + tall + messageGap, width - padX / 2 * 2, messageH) : null;
        return new HudLayout(width, height, 14.4 * scale, bars, message);
    }
}
