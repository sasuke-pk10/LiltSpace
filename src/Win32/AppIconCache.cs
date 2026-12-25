using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiltSpace.Win32;

/// <summary>一覧の題名に添えるアプリのアイコン。応答しないアプリに一覧を待たせないよう、問い合わせる時間を限る。</summary>
internal sealed class AppIconCache : IDisposable
{
    private const uint WmGetIcon = 0x007F;
    private const int GclpHIcon = -14, GclpHIconSm = -34;
    private const uint BlockAndAbortIfHung = 0x0001 | 0x0002;
    private const uint PerWindowMs = 15;
    private const int BudgetMs = 60;
    private const uint DiNormal = 0x0003;
    private const int LoadSize = 48;

    private readonly Dictionary<long, nint> _pixels = [];
    private readonly Stopwatch _spent = new();

    /// <summary>一覧を開くたびに呼ぶ。アイコンは表示中に変わることがあるため、開き直したら取り直す。</summary>
    public void Reset()
    {
        foreach (var p in _pixels.Values) if (p != 0) Marshal.FreeHGlobal(p);
        _pixels.Clear();
        _spent.Reset();
    }

    public (nint Bits, int Size)? Get(long hwnd)
    {
        if (!_pixels.TryGetValue(hwnd, out var pixels))
        {
            if (_spent.ElapsedMilliseconds >= BudgetMs) return null;
            _spent.Start();
            try { pixels = Load(new nint(hwnd)); }
            finally { _spent.Stop(); }
            _pixels[hwnd] = pixels;
        }
        return pixels == 0 ? null : (pixels, LoadSize);
    }

    private static nint Load(nint hwnd)
    {
        var icon = FindIcon(hwnd);
        if (icon == 0) return 0;
        // アルファを持たない古い形式のアイコンもあるので、黒地と白地に描いた差から透け具合を求める
        if (Draw(icon, NativeMethods.BLACKNESS) is not { } onBlack || Draw(icon, NativeMethods.WHITENESS) is not { } onWhite) return 0;
        var pixels = IconPixels.Combine(onBlack, onWhite);
        if (pixels is null) return 0;
        var mem = Marshal.AllocHGlobal(pixels.Length * 4);
        Marshal.Copy(pixels, 0, mem, pixels.Length);
        return mem;
    }

    private static nint FindIcon(nint hwnd)
    {
        foreach (var kind in (ReadOnlySpan<nuint>)[1, 2, 0]) // ICON_BIG, ICON_SMALL2, ICON_SMALL
        {
            if (NativeMethods.SendMessageTimeoutW(hwnd, WmGetIcon, kind, 0, BlockAndAbortIfHung, PerWindowMs, out var icon) == 0) break;
            if (icon != 0) return icon;
        }
        var fromClass = NativeMethods.GetClassLongPtrW(hwnd, GclpHIcon);
        return fromClass != 0 ? fromClass : NativeMethods.GetClassLongPtrW(hwnd, GclpHIconSm);
    }

    private static int[]? Draw(nint icon, uint background)
    {
        var dc = NativeMethods.CreateCompatibleDC(0);
        if (dc == 0) return null;
        nint bmp = 0, old = 0;
        try
        {
            var bmi = new NativeMethods.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = LoadSize;
            bmi.bmiHeader.biHeight = -LoadSize;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = NativeMethods.BI_RGB;
            bmp = NativeMethods.CreateDIBSection(dc, ref bmi, NativeMethods.DIB_RGB_COLORS, out var bits, 0, 0);
            if (bmp == 0 || bits == 0) return null;
            old = NativeMethods.SelectObject(dc, bmp);
            NativeMethods.PatBlt(dc, 0, 0, LoadSize, LoadSize, background);
            if (!NativeMethods.DrawIconEx(dc, 0, 0, icon, LoadSize, LoadSize, 0, 0, DiNormal)) return null;
            NativeMethods.GdiFlush();
            var pixels = new int[LoadSize * LoadSize];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return pixels;
        }
        finally
        {
            if (old != 0) NativeMethods.SelectObject(dc, old);
            if (bmp != 0) NativeMethods.DeleteObject(bmp);
            NativeMethods.DeleteDC(dc);
        }
    }

    public void Dispose() => Reset();
}
