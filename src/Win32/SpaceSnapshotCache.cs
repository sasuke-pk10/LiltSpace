using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiltSpace.Win32;

/// <summary>
/// スライド遷移用 GPU フル解像度 DDB キャッシュ（LRU 6）＋スペース小窓用縮小 DIB（LRU 32・遅延生成＆DC即解放）＋
/// 個別ウィンドウ縮小 DIB（LRU 48・240×150・32bpp DIB 初期化）を統合管理する（Python v1.4.1 完全準拠）。
/// </summary>
public sealed class SpaceSnapshotCache : IDisposable
{
    private const int MaxFullEntries = 6;
    private const int MaxThumbEntries = 32;
    private const int MaxWindowThumbs = 48;
    private const int MaxThumbW = 320;
    private const int MaxThumbH = 180;
    private const int MaxWinThumbW = 240;
    private const int MaxWinThumbH = 150;

    private sealed class FullDdb
    {
        public nint Dc, Bitmap, OldBitmap;
        public int Width, Height;
    }

    /// <summary>DC を即選択解除・破棄して HBITMAP + Bits のみ保持する（GDI+ Scan0 規約準拠・DC 消費ゼロ）。</summary>
    private sealed class ThumbDib
    {
        public nint Bitmap, Bits;
        public int Width, Height;
    }

    private sealed class SpaceEntry
    {
        public required string MonitorId;
        public required PixelRect WorkArea;
        public required long[] SortedHandles;
        public FullDdb? Full;
        public ThumbDib? Thumb;
        public long LastAccess;
    }

    private sealed class WindowThumbEntry
    {
        public required ThumbDib Dib;
        public long LastAccess;
        public long CapturedTicks;
    }

    private readonly Dictionary<int, SpaceEntry> _spaces = [];
    private readonly Dictionary<long, WindowThumbEntry> _windows = [];
    private long _seq;

    private static long[] CanonicalizeHandles(IReadOnlyList<long> handles)
    {
        if (handles.Count == 0) return [];
        var set = new HashSet<long>(handles);
        var arr = set.ToArray();
        Array.Sort(arr);
        return arr;
    }

    private static bool HandlesEqual(long[] sortedA, IReadOnlyList<long> rawB)
    {
        var sortedB = CanonicalizeHandles(rawB);
        if (sortedA.Length != sortedB.Length) return false;
        for (var i = 0; i < sortedA.Length; i++)
        {
            if (sortedA[i] != sortedB[i]) return false;
        }
        return true;
    }

    private static void FreeFull(FullDdb? f)
    {
        if (f is null) return;
        if (f.Dc != 0 && f.OldBitmap != 0) NativeMethods.SelectObject(f.Dc, f.OldBitmap);
        if (f.Bitmap != 0) NativeMethods.DeleteObject(f.Bitmap);
        if (f.Dc != 0) NativeMethods.DeleteDC(f.Dc);
    }

    private static void FreeThumb(ThumbDib? t)
    {
        if (t is null) return;
        if (t.Bitmap != 0) NativeMethods.DeleteObject(t.Bitmap);
    }

    private static ThumbDib? CreateThumbFromDc(nint refDc, nint srcDc, int srcX, int srcY, int srcW, int srcH, int maxW, int maxH)
    {
        if (srcDc == 0 || srcW <= 0 || srcH <= 0) return null;
        var scale = Math.Min(1.0, Math.Min(maxW / (double)srcW, maxH / (double)srcH));
        var tw = Math.Max(1, (int)Math.Round(srcW * scale));
        var th = Math.Max(1, (int)Math.Round(srcH * scale));

        var dc = NativeMethods.CreateCompatibleDC(refDc);
        if (dc == 0) return null;
        nint bmp = 0;
        nint old = 0;
        try
        {
            var bmi = new NativeMethods.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = tw;
            bmi.bmiHeader.biHeight = -th;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = NativeMethods.BI_RGB;

            bmp = NativeMethods.CreateDIBSection(dc, ref bmi, NativeMethods.DIB_RGB_COLORS, out var bits, 0, 0);
            if (bmp == 0 || bits == 0) return null;
            old = NativeMethods.SelectObject(dc, bmp);
            if (old == 0) return null;

            NativeMethods.SetStretchBltMode(dc, NativeMethods.HALFTONE);
            NativeMethods.SetBrushOrgEx(dc, 0, 0, 0);
            if (!NativeMethods.StretchBlt(dc, 0, 0, tw, th, srcDc, srcX, srcY, srcW, srcH, NativeMethods.SRCCOPY))
            {
                return null;
            }
            NativeMethods.SelectObject(dc, old);
            old = 0;
            NativeMethods.DeleteDC(dc);
            dc = 0;
            NativeMethods.GdiFlush();
            var result = new ThumbDib { Bitmap = bmp, Bits = bits, Width = tw, Height = th };
            bmp = 0; // 所有権移譲
            return result;
        }
        finally
        {
            if (dc != 0 && old != 0) NativeMethods.SelectObject(dc, old);
            if (bmp != 0) NativeMethods.DeleteObject(bmp);
            if (dc != 0) NativeMethods.DeleteDC(dc);
        }
    }

    private void EnsureThumb(SpaceEntry entry)
    {
        if (entry.Thumb is not null || entry.Full is null) return;
        var screenDc = NativeMethods.GetDC(0);
        if (screenDc == 0) return;
        try
        {
            entry.Thumb = CreateThumbFromDc(screenDc, entry.Full.Dc, 0, 0, entry.Full.Width, entry.Full.Height, MaxThumbW, MaxThumbH);
        }
        finally
        {
            NativeMethods.ReleaseDC(0, screenDc);
        }
    }

    public void StoreFromDc(
        int spaceId, string monitorId, PixelRect wa, IReadOnlyList<long> handles,
        nint srcDc, int srcX, int srcY, bool storeFull = true)
    {
        if (spaceId <= 0 || srcDc == 0 || wa.Width <= 0 || wa.Height <= 0) return;

        var screenDc = NativeMethods.GetDC(0);
        if (screenDc == 0) return;
        try
        {
            if (_spaces.TryGetValue(spaceId, out var existing))
            {
                FreeFull(existing.Full);
                FreeThumb(existing.Thumb);
                _spaces.Remove(spaceId);
            }

            FullDdb? full = null;
            ThumbDib? thumb = null;

            if (storeFull)
            {
                // クリティカルパス最適化: GPU DDB へ BitBlt のみ行い、小窓サムネイルは遅延生成する
                var fdc = NativeMethods.CreateCompatibleDC(screenDc);
                if (fdc != 0)
                {
                    var fbmp = NativeMethods.CreateCompatibleBitmap(screenDc, wa.Width, wa.Height);
                    if (fbmp != 0)
                    {
                        var fold = NativeMethods.SelectObject(fdc, fbmp);
                        if (fold != 0 && NativeMethods.BitBlt(fdc, 0, 0, wa.Width, wa.Height, srcDc, srcX, srcY, NativeMethods.SRCCOPY))
                        {
                            full = new FullDdb { Dc = fdc, Bitmap = fbmp, OldBitmap = fold, Width = wa.Width, Height = wa.Height };
                        }
                        else
                        {
                            if (fold != 0) NativeMethods.SelectObject(fdc, fold);
                            NativeMethods.DeleteObject(fbmp);
                            NativeMethods.DeleteDC(fdc);
                        }
                    }
                    else NativeMethods.DeleteDC(fdc);
                }
            }

            if (full is null)
            {
                thumb = CreateThumbFromDc(screenDc, srcDc, srcX, srcY, wa.Width, wa.Height, MaxThumbW, MaxThumbH);
            }

            if (full is null && thumb is null) return;
            _spaces[spaceId] = new SpaceEntry
            {
                MonitorId = monitorId,
                WorkArea = wa,
                SortedHandles = CanonicalizeHandles(handles),
                Full = full,
                Thumb = thumb,
                LastAccess = ++_seq,
            };
            EnforceSpaceLru();
        }
        finally
        {
            NativeMethods.ReleaseDC(0, screenDc);
        }
    }

    public nint GetFreshFullDc(int spaceId, string monitorId, PixelRect wa, IReadOnlyList<long> handles)
    {
        if (!_spaces.TryGetValue(spaceId, out var e) || e.Full is null) return 0;
        if (!string.Equals(e.MonitorId, monitorId, StringComparison.Ordinal) || e.WorkArea != wa)
        {
            if (e.WorkArea.Width != wa.Width || e.WorkArea.Height != wa.Height)
            {
                EnsureThumb(e);
                FreeFull(e.Full);
                e.Full = null;
            }
            return 0;
        }
        if (!HandlesEqual(e.SortedHandles, handles)) return 0;
        e.LastAccess = ++_seq;
        return e.Full.Dc;
    }

    public bool IsThumbnailFresh(int spaceId, string monitorId, PixelRect wa, IReadOnlyList<long> handles)
    {
        if (!_spaces.TryGetValue(spaceId, out var e) || (e.Thumb is null && e.Full is null)) return false;
        return string.Equals(e.MonitorId, monitorId, StringComparison.Ordinal)
            && e.WorkArea == wa
            && HandlesEqual(e.SortedHandles, handles);
    }

    public (nint Bits, int Width, int Height)? GetThumbnail(int spaceId)
    {
        if (!_spaces.TryGetValue(spaceId, out var e)) return null;
        EnsureThumb(e);
        if (e.Thumb is null) return null;
        e.LastAccess = ++_seq;
        return (e.Thumb.Bits, e.Thumb.Width, e.Thumb.Height);
    }

    public (nint Bits, int Width, int Height)? GetFreshThumbnail(int spaceId, string monitorId, PixelRect wa, IReadOnlyList<long> handles)
    {
        if (!IsThumbnailFresh(spaceId, monitorId, wa, handles)) return null;
        return GetThumbnail(spaceId);
    }

    public void Invalidate(int spaceId)
    {
        if (!_spaces.Remove(spaceId, out var e)) return;
        FreeFull(e.Full);
        FreeThumb(e.Thumb);
    }

    public bool CaptureWindowThumbnail(long hwnd, PixelRect? winRect, nint fallbackBgDc = 0, PixelRect? fallbackWorkArea = null, bool fallbackIsScreenDc = false)
    {
        if (hwnd <= 0) return false;
        var h = (nint)hwnd;
        if (!NativeMethods.IsWindow(h) || !NativeMethods.IsWindowVisible(h) || NativeMethods.IsIconic(h) || NativeMethods.IsHungAppWindow(h))
        {
            return false;
        }

        var rect = winRect;
        if (!rect.HasValue || rect.Value.Width <= 0 || rect.Value.Height <= 0)
        {
            if (NativeMethods.GetWindowRect(h, out var wr))
            {
                rect = new PixelRect(wr.Left, wr.Top, wr.Right, wr.Bottom);
            }
        }
        if (!rect.HasValue || rect.Value.Width < 16 || rect.Value.Height < 16) return false;
        var r = rect.Value;

        var screenDc = NativeMethods.GetDC(0);
        if (screenDc == 0) return false;
        try
        {
            ThumbDib? dstDib = null;

            // 1. PrintWindow(PW_RENDERFULLCONTENT) — 0 初期化される 32bpp DIB を一時サーフェスに使用
            // Chrome / Electron / DirectComposition 等は戻り値 true のまま全黒を返すことがあるため、黒フレーム検査で弾く
            var tmpDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (tmpDc != 0)
            {
                nint tmpBmp = 0;
                nint tmpOld = 0;
                try
                {
                    var bmi = new NativeMethods.BITMAPINFO();
                    bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
                    bmi.bmiHeader.biWidth = r.Width;
                    bmi.bmiHeader.biHeight = -r.Height;
                    bmi.bmiHeader.biPlanes = 1;
                    bmi.bmiHeader.biBitCount = 32;
                    bmi.bmiHeader.biCompression = NativeMethods.BI_RGB;
                    tmpBmp = NativeMethods.CreateDIBSection(tmpDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out var tmpBits, 0, 0);
                    if (tmpBmp != 0 && tmpBits != 0)
                    {
                        tmpOld = NativeMethods.SelectObject(tmpDc, tmpBmp);
                        if (tmpOld != 0 && NativeMethods.PrintWindow(h, tmpDc, NativeMethods.PW_RENDERFULLCONTENT))
                        {
                            NativeMethods.GdiFlush();
                            if (!IsUniformlyBlack32Bpp(tmpBits, r.Width, r.Height))
                            {
                                dstDib = CreateThumbFromDc(screenDc, tmpDc, 0, 0, r.Width, r.Height, MaxWinThumbW, MaxWinThumbH);
                            }
                        }
                    }
                }
                finally
                {
                    if (tmpOld != 0) NativeMethods.SelectObject(tmpDc, tmpOld);
                    if (tmpBmp != 0) NativeMethods.DeleteObject(tmpBmp);
                    NativeMethods.DeleteDC(tmpDc);
                }
            }

            // 2. PrintWindow 失敗時はキャプチャ済みデスクトップ背景またはスクリーン DC からのクロップへフォールバック
            if (dstDib is null && fallbackBgDc != 0 && fallbackWorkArea.HasValue)
            {
                var wa = fallbackWorkArea.Value;
                int srcX, srcY, cw, ch;
                if (fallbackIsScreenDc)
                {
                    var cl = Math.Max(wa.Left, r.Left);
                    var ct = Math.Max(wa.Top, r.Top);
                    var cr = Math.Min(wa.Right, r.Right);
                    var cb = Math.Min(wa.Bottom, r.Bottom);
                    srcX = cl;
                    srcY = ct;
                    cw = cr - cl;
                    ch = cb - ct;
                }
                else
                {
                    var cl = Math.Max(0, r.Left - wa.Left);
                    var ct = Math.Max(0, r.Top - wa.Top);
                    var cr = Math.Min(wa.Width, r.Right - wa.Left);
                    var cb = Math.Min(wa.Height, r.Bottom - wa.Top);
                    srcX = cl;
                    srcY = ct;
                    cw = cr - cl;
                    ch = cb - ct;
                }
                if (cw >= 16 && ch >= 16)
                {
                    dstDib = CreateThumbFromDc(screenDc, fallbackBgDc, srcX, srcY, cw, ch, MaxWinThumbW, MaxWinThumbH);
                }
            }

            if (dstDib is null) return false;
            if (_windows.TryGetValue(hwnd, out var prev))
            {
                FreeThumb(prev.Dib);
            }
            _windows[hwnd] = new WindowThumbEntry { Dib = dstDib, LastAccess = ++_seq, CapturedTicks = Stopwatch.GetTimestamp() };
            while (_windows.Count > MaxWindowThumbs)
            {
                var oldestKey = _windows.OrderBy(kv => kv.Value.LastAccess).First().Key;
                FreeThumb(_windows[oldestKey].Dib);
                _windows.Remove(oldestKey);
            }
            return true;
        }
        finally
        {
            NativeMethods.ReleaseDC(0, screenDc);
        }
    }

    public bool HasFreshWindowThumbnail(long hwnd, int maxAgeMs) =>
        _windows.TryGetValue(hwnd, out var e) &&
        (Stopwatch.GetTimestamp() - e.CapturedTicks) * 1000.0 / Stopwatch.Frequency <= maxAgeMs;

    /// <summary>32bpp BGRX/BGRA バッファが全面真っ黒（R=G=B=0）かサンプリング検査する。</summary>
    public static unsafe bool IsUniformlyBlack32Bpp(nint bits, int width, int height)
    {
        if (bits == 0 || width <= 0 || height <= 0) return true;
        var byteLen = (long)width * height * 4;
        if (byteLen <= 0 || byteLen > int.MaxValue) return true;
        return IsUniformlyBlack32Bpp(new ReadOnlySpan<byte>((void*)bits, (int)byteLen), width, height);
    }

    public static bool IsUniformlyBlack32Bpp(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < (long)width * height * 4) return true;
        var totalPixels = (long)width * height;
        if (totalPixels <= 4096)
        {
            var limit = (int)totalPixels * 4;
            for (var i = 0; i < limit; i += 4)
            {
                if (bgra[i] != 0 || bgra[i + 1] != 0 || bgra[i + 2] != 0) return false;
            }
            return true;
        }
        var cols = Math.Min(24, width);
        var rows = Math.Min(24, height);
        for (var ry = 0; ry < rows; ry++)
        {
            var y = (int)(((ry + 0.5) * height) / rows);
            if (y >= height) y = height - 1;
            var rowOffset = y * width * 4;
            for (var rx = 0; rx < cols; rx++)
            {
                var x = (int)(((rx + 0.5) * width) / cols);
                if (x >= width) x = width - 1;
                var idx = rowOffset + x * 4;
                if (bgra[idx] != 0 || bgra[idx + 1] != 0 || bgra[idx + 2] != 0)
                {
                    return false;
                }
            }
        }
        return true;
    }

    public (nint Bits, int Width, int Height)? GetWindowThumbnail(long hwnd)
    {
        if (!_windows.TryGetValue(hwnd, out var e)) return null;
        e.LastAccess = ++_seq;
        return (e.Dib.Bits, e.Dib.Width, e.Dib.Height);
    }

    public void ClearFullSnapshots()
    {
        foreach (var e in _spaces.Values)
        {
            EnsureThumb(e);
            FreeFull(e.Full);
            e.Full = null;
        }
    }

    public void Prune(HashSet<int> validSpaceIds, HashSet<long>? validWindowHandles = null)
    {
        foreach (var id in _spaces.Keys.Where(k => !validSpaceIds.Contains(k)).ToList())
        {
            FreeFull(_spaces[id].Full);
            FreeThumb(_spaces[id].Thumb);
            _spaces.Remove(id);
        }
        if (validWindowHandles is not null)
        {
            foreach (var h in _windows.Keys.Where(k => !validWindowHandles.Contains(k)).ToList())
            {
                FreeThumb(_windows[h].Dib);
                _windows.Remove(h);
            }
        }
    }

    private void EnforceSpaceLru()
    {
        var fullEntries = _spaces.Where(kv => kv.Value.Full is not null).OrderBy(kv => kv.Value.LastAccess).ToList();
        while (fullEntries.Count > MaxFullEntries)
        {
            var oldest = fullEntries[0].Value;
            EnsureThumb(oldest);
            FreeFull(oldest.Full);
            oldest.Full = null;
            fullEntries.RemoveAt(0);
        }
        while (_spaces.Count > MaxThumbEntries)
        {
            var oldestKey = _spaces.OrderBy(kv => kv.Value.LastAccess).First().Key;
            FreeFull(_spaces[oldestKey].Full);
            FreeThumb(_spaces[oldestKey].Thumb);
            _spaces.Remove(oldestKey);
        }
    }

    public void Dispose()
    {
        foreach (var e in _spaces.Values)
        {
            FreeFull(e.Full);
            FreeThumb(e.Thumb);
        }
        _spaces.Clear();
        foreach (var w in _windows.Values)
        {
            FreeThumb(w.Dib);
        }
        _windows.Clear();
    }
}
