namespace LiltSpace.Win32;

public static class IconPixels
{
    /// <summary>同じ絵を黒地と白地に描いた画素から、乗算済みアルファの画素を求める。何も描かれていなければ null。</summary>
    public static int[]? Combine(int[] onBlack, int[] onWhite)
    {
        var result = new int[onBlack.Length];
        var drawn = false;
        for (var i = 0; i < result.Length; i++)
        {
            int b = onBlack[i], w = onWhite[i];
            // 下地の透けた分だけ白地のほうが明るい。丸めのずれを避けるため、差がいちばん小さい色で決める
            var through = Math.Min(((w >> 16) & 255) - ((b >> 16) & 255), Math.Min(((w >> 8) & 255) - ((b >> 8) & 255), (w & 255) - (b & 255)));
            var alpha = 255 - Math.Clamp(through, 0, 255);
            if (alpha == 0) continue;
            drawn = true;
            result[i] = (alpha << 24)
                | (Math.Min((b >> 16) & 255, alpha) << 16)
                | (Math.Min((b >> 8) & 255, alpha) << 8)
                | Math.Min(b & 255, alpha);
        }
        return drawn ? result : null;
    }
}
