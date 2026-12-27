namespace LiltSpace.Win32;

/// <summary>ぼけた影 1 層。Sigma はぼけの広がり（標準偏差）、OffsetY は下へのずれ。</summary>
public readonly record struct ShadowLayer(double OffsetY, double Sigma, byte Alpha)
{
    public ShadowLayer Scaled(double scale) => new(OffsetY * scale, Sigma * scale, Alpha);
}

/// <summary>
/// 外へ向かって薄くなる影を 32bpp の画素へ直接重ねる。GDI+ にはぼかした影がなく、同じ濃さの板を重ねると段差が見えるため。
/// </summary>
public static class SoftShadow
{
    /// <summary>ウィンドウの影（輪郭の細い暗がり・接地の影・大きく広がる影）。値は 100% 表示での大きさ。</summary>
    public static readonly ShadowLayer[] Window = [new(0, 0.5, 0x38), new(2.4, 3.2, 0x44), new(14.4, 17.6, 0x77)];

    /// <summary>スペースの小窓の影。</summary>
    public static readonly ShadowLayer[] Preview = [new(1.6, 3.2, 0x55)];

    /// <summary>切り替え表示の影。</summary>
    public static readonly ShadowLayer[] Panel = [new(1.6, 2.4, 0x33), new(11.2, 14.4, 0x66)];

    /// <summary>案内のカードの影。影の上ではクリックが下のアプリへ届かないので、広げすぎない。影は四角いので、くっきりした層を足すと丸い角の外にはみ出して見える。</summary>
    public static readonly ShadowLayer[] Card = [new(2, 3, 0x40), new(6, 5.6, 0x5A)];

    /// <summary>影が box の外へ届く最大の距離。</summary>
    public static int Extent(ReadOnlySpan<ShadowLayer> layers, double scale)
    {
        double reach = 0;
        foreach (var l in layers) reach = Math.Max(reach, l.OffsetY + l.Sigma * 3);
        return (int)Math.Ceiling(reach * scale);
    }

    public static unsafe void Paint(
        nint bits, int width, int height, LayoutRect box, double cornerRadius, ReadOnlySpan<ShadowLayer> layers, double scale, double strength = 1)
    {
        if (bits == 0 || width <= 0 || height <= 0) return;
        Paint(new Span<uint>((void*)bits, checked(width * height)), width, height, box, cornerRadius, layers, scale, strength);
    }

    /// <summary>box の外側にだけ影を重ねる（内側は上に乗る面が覆うので塗らない）。画素は不透明でも乗算済みアルファでもよい。</summary>
    public static void Paint(
        Span<uint> pixels, int width, int height, LayoutRect box, double cornerRadius, ReadOnlySpan<ShadowLayer> layers, double scale, double strength = 1)
    {
        if (box.Width <= 0 || box.Height <= 0 || pixels.Length < width * height) return;
        foreach (var layer in layers) PaintLayer(pixels, width, height, box, cornerRadius, layer.Scaled(scale), strength);
    }

    private static void PaintLayer(Span<uint> pixels, int width, int height, LayoutRect box, double cornerRadius, ShadowLayer layer, double strength)
    {
        var reach = (int)Math.Ceiling(layer.Sigma * 3);
        var x0 = Math.Max(0, box.X - reach);
        var x1 = Math.Min(width, box.Right + reach);
        var y0 = Math.Max(0, (int)Math.Floor(box.Y + layer.OffsetY) - reach);
        var y1 = Math.Min(height, (int)Math.Ceiling(box.Bottom + layer.OffsetY) + reach);
        if (x0 >= x1 || y0 >= y1) return;

        Span<float> across = x1 - x0 <= 4096 ? stackalloc float[x1 - x0] : new float[x1 - x0];
        for (var x = x0; x < x1; x++) across[x - x0] = (float)Coverage(x + 0.5, box.X, box.Right, layer.Sigma);

        for (var y = y0; y < y1; y++)
        {
            var down = Coverage(y + 0.5, box.Y + layer.OffsetY, box.Bottom + layer.OffsetY, layer.Sigma) * layer.Alpha * strength;
            if (down < 0.5) continue;
            var row = pixels.Slice(y * width, width);
            var (holeL, holeR) = CoveredSpan(box, cornerRadius, y);
            DarkenRow(row, x0, Math.Min(x1, holeL), across, x0, (float)down);
            DarkenRow(row, Math.Max(x0, holeR), x1, across, x0, (float)down);
        }
    }

    /// <summary>その行で、上に乗る角丸の面が隠す範囲（なければ幅 0）。縁のなめらかな 1px には影を残す。</summary>
    private static (int Left, int Right) CoveredSpan(LayoutRect box, double radius, int y)
    {
        if (y < box.Y + 1 || y >= box.Bottom - 1) return (box.X, box.X);
        var r = Math.Min(radius, Math.Min(box.Width, box.Height) / 2.0);
        var fromEdge = Math.Min(y + 0.5 - box.Y, box.Bottom - y - 0.5);
        var inset = 1.0;
        if (fromEdge < r)
        {
            var d = r - fromEdge;
            inset += r - Math.Sqrt(r * r - d * d);
        }
        var left = box.X + (int)Math.Ceiling(inset);
        var right = box.Right - (int)Math.Ceiling(inset);
        return left < right ? (left, right) : (box.X, box.X);
    }

    private static void DarkenRow(Span<uint> row, int from, int to, ReadOnlySpan<float> across, int origin, float down)
    {
        for (var x = from; x < to; x++)
        {
            var a = (uint)(across[x - origin] * down + 0.5f);
            if (a == 0) continue;
            var keep = 255 - a;
            var p = row[x];
            var rb = (p & 0x00FF00FF) * keep + 0x00800080;
            var ag = ((p >> 8) & 0x00FF00FF) * keep + 0x00800080;
            rb = ((rb + ((rb >> 8) & 0x00FF00FF)) >> 8) & 0x00FF00FF;
            ag = (ag + ((ag >> 8) & 0x00FF00FF)) & 0xFF00FF00;
            row[x] = (rb | ag) + (a << 24);
        }
    }

    private static double Coverage(double at, double from, double to, double sigma)
    {
        var k = 1 / (Math.Max(0.01, sigma) * Math.Sqrt(2));
        return 0.5 * (Erf((at - from) * k) - Erf((at - to) * k));
    }

    private static double Erf(double x)
    {
        var t = 1 / (1 + 0.3275911 * Math.Abs(x));
        var y = 1 - ((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x);
        return x >= 0 ? y : -y;
    }
}
