using System.Runtime.InteropServices;

namespace LiltSpace.Win32;

public enum WallpaperPosition
{
    Center = 0,
    Tile = 1,
    Stretch = 2,
    Fit = 3,
    Fill = 4,
    Span = 5,
}

public enum WicDecodeResult
{
    Ok,
    UnsupportedOrFailed,
    TooLarge,
}

public sealed record WallpaperMonitorEntry(string DevicePath, PixelRect Bounds);

public sealed record WallpaperDescriptor(
    bool IsSolidColor,
    string? ImagePath,
    WallpaperPosition Position,
    uint BackgroundColorRef);

public sealed record WallpaperCacheKey(
    string? EffectiveImagePath,
    long LastWriteTicksUtc,
    long FileLength,
    WallpaperPosition Position,
    uint BackgroundColorRef,
    PixelRect MonitorBounds,
    PixelRect WorkArea,
    PixelRect VirtualBounds);

public readonly record struct WallpaperCachedBackdrop(
    nint BlurredDc,
    int Width,
    int Height,
    (nint Bits, int Width, int Height)? MiniPreview,
    uint BackgroundColorRef);

/// <summary>
/// Windows デスクトップ壁紙の配置 6 モード計算・モニター照合・単色/キャッシュ解決・EXIF 回転変換の純粋ロジック。
/// </summary>
public static class WallpaperLayoutCalculator
{
    private const int MaxTileCount = 4096;

    /// <summary>COLORREF (0x00BBGGRR) を GDI+ ARGB (0xFFRRGGBB) へ変換する。</summary>
    public static uint ColorRefToArgb(uint colorRef)
    {
        var r = colorRef & 0xFF;
        var g = (colorRef >> 8) & 0xFF;
        var b = (colorRef >> 16) & 0xFF;
        return 0xFF000000u | (r << 16) | (g << 8) | b;
    }

    /// <summary>レジストリの WallpaperStyle / TileWallpaper から配置モードを復元する（COM 不可時フォールバック用）。</summary>
    public static WallpaperPosition ParseRegistryPosition(string? wallpaperStyle, string? tileWallpaper)
    {
        if (string.Equals(tileWallpaper?.Trim(), "1", StringComparison.Ordinal))
        {
            return WallpaperPosition.Tile;
        }
        return wallpaperStyle?.Trim() switch
        {
            "0" => WallpaperPosition.Center,
            "2" => WallpaperPosition.Stretch,
            "6" => WallpaperPosition.Fit,
            "22" => WallpaperPosition.Span,
            _ => WallpaperPosition.Fill,
        };
    }

    /// <summary>全モニターの外接矩形（仮想デスクトップ矩形）を返す。</summary>
    public static PixelRect ComputeVirtualBounds(IReadOnlyList<MonitorInfo> monitors, PixelRect fallback)
    {
        if (monitors.Count == 0) return fallback;
        var left = monitors.Min(m => m.Bounds.Left);
        var top = monitors.Min(m => m.Bounds.Top);
        var right = monitors.Max(m => m.Bounds.Right);
        var bottom = monitors.Max(m => m.Bounds.Bottom);
        return right > left && bottom > top ? new PixelRect(left, top, right, bottom) : fallback;
    }

    /// <summary>MonitorInfo に対応する IDesktopWallpaper のモニターデバイスパスを照合する（StableId 優先、次点で Bounds 一致）。</summary>
    public static string? MatchMonitorDevicePath(MonitorInfo monitor, IReadOnlyList<WallpaperMonitorEntry> entries)
    {
        if (entries.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(monitor.StableId))
        {
            foreach (var e in entries)
            {
                if (string.Equals(e.DevicePath, monitor.StableId, StringComparison.OrdinalIgnoreCase))
                {
                    return e.DevicePath;
                }
            }
        }
        foreach (var e in entries)
        {
            if (e.Bounds == monitor.Bounds)
            {
                return e.DevicePath;
            }
        }
        return null;
    }

    /// <summary>
    /// 単色背景モードと元ファイル欠損を区別して、実際にデコードを試みる候補パスの優先順リストを返す。
    /// 単色背景モードでは残留する TranscodedWallpaper を読まない。
    /// 元画像ファイルが存在しても HEIC 等でデコードできない場合があるため、TranscodedWallpaper を第 2 候補に残す。
    /// </summary>
    public static IReadOnlyList<string> ResolveCandidateImagePaths(
        WallpaperDescriptor descriptor,
        string? transcodedWallpaperPath,
        Func<string, bool>? fileExists = null)
    {
        if (descriptor.IsSolidColor) return [];
        var exists = fileExists ?? File.Exists;
        var list = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(descriptor.ImagePath) && exists(descriptor.ImagePath))
        {
            list.Add(descriptor.ImagePath);
        }
        if (!string.IsNullOrWhiteSpace(transcodedWallpaperPath) &&
            !list.Contains(transcodedWallpaperPath, StringComparer.OrdinalIgnoreCase) &&
            exists(transcodedWallpaperPath))
        {
            list.Add(transcodedWallpaperPath);
        }
        return list;
    }

    /// <summary>最優先の有効壁紙パス（なければ null）を返す。</summary>
    public static string? ResolveEffectiveImagePath(
        WallpaperDescriptor descriptor,
        string? transcodedWallpaperPath,
        Func<string, bool>? fileExists = null)
    {
        var candidates = ResolveCandidateImagePaths(descriptor, transcodedWallpaperPath, fileExists);
        return candidates.Count > 0 ? candidates[0] : null;
    }

    /// <summary>Span 以外では VirtualBounds を正規化し、関係のない他モニター変更でキャッシュが切れないようにする。</summary>
    public static WallpaperCacheKey BuildCacheKey(
        string? effectiveImagePath,
        long lastWriteTicksUtc,
        long fileLength,
        WallpaperPosition position,
        uint backgroundColorRef,
        PixelRect monitorBounds,
        PixelRect workArea,
        PixelRect virtualBounds)
    {
        var normalizedVirtual = position == WallpaperPosition.Span ? virtualBounds : default;
        var normalizedPath = string.IsNullOrWhiteSpace(effectiveImagePath) ? null : effectiveImagePath;
        return new WallpaperCacheKey(
            normalizedPath,
            normalizedPath is null ? 0 : lastWriteTicksUtc,
            normalizedPath is null ? 0 : fileLength,
            position,
            backgroundColorRef,
            monitorBounds,
            workArea,
            normalizedVirtual);
    }

    /// <summary>
    /// 32bpp BGRA ピクセル配列へ EXIF Orientation (1〜8) の回転・反転を適用する。
    /// Orientation == 1 または範囲外なら入力配列をそのまま返す。
    /// </summary>
    public static byte[] ApplyExifOrientation(byte[] src, int width, int height, ushort orientation, out int outWidth, out int outHeight)
    {
        outWidth = width;
        outHeight = height;
        if (orientation <= 1 || orientation > 8 || width <= 0 || height <= 0 || src.Length < (long)width * height * 4)
        {
            return src;
        }

        var swap = orientation is 5 or 6 or 7 or 8;
        outWidth = swap ? height : width;
        outHeight = swap ? width : height;
        var dst = new byte[(long)outWidth * outHeight * 4];

        for (var y = 0; y < height; y++)
        {
            var srcRow = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                int dx, dy;
                switch (orientation)
                {
                    case 2: dx = width - 1 - x; dy = y; break;
                    case 3: dx = width - 1 - x; dy = height - 1 - y; break;
                    case 4: dx = x; dy = height - 1 - y; break;
                    case 5: dx = y; dy = x; break;
                    case 6: dx = height - 1 - y; dy = x; break;
                    case 7: dx = height - 1 - y; dy = width - 1 - x; break;
                    case 8: dx = y; dy = width - 1 - x; break;
                    default: dx = x; dy = y; break;
                }
                var sIdx = srcRow + x * 4;
                var dIdx = (dy * outWidth + dx) * 4;
                dst[dIdx] = src[sIdx];
                dst[dIdx + 1] = src[sIdx + 1];
                dst[dIdx + 2] = src[sIdx + 2];
                dst[dIdx + 3] = src[sIdx + 3];
            }
        }
        return dst;
    }

    /// <summary>画面を埋める表示で縦にはみ出すとき、Windows は中央でそろえず、はみ出した分の 1/3 を上で切る（実測）。横は中央でそろえる。</summary>
    private static int CroppedAbove(int overflow) => (int)Math.Round(overflow / 3.0);

    /// <summary>
    /// モニター全体 Bounds（Span 時は VirtualBounds）基準で壁紙配置を計算し、
    /// WorkArea 左上を (0, 0) とする描画先矩形の列を返す。
    /// </summary>
    public static IReadOnlyList<LayoutRect> ComputeDrawRects(
        WallpaperPosition position,
        int imageWidth,
        int imageHeight,
        PixelRect monitorBounds,
        PixelRect workArea,
        PixelRect virtualBounds)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || workArea.Width <= 0 || workArea.Height <= 0)
        {
            return [];
        }

        var bounds = monitorBounds.Width > 0 && monitorBounds.Height > 0 ? monitorBounds : workArea;
        var offX = bounds.Left - workArea.Left;
        var offY = bounds.Top - workArea.Top;

        switch (position)
        {
            case WallpaperPosition.Center:
            {
                var dx = offX + (bounds.Width - imageWidth) / 2;
                var dy = offY + (bounds.Height - imageHeight) / 2;
                return [new LayoutRect(dx, dy, imageWidth, imageHeight)];
            }
            case WallpaperPosition.Stretch:
            {
                return [new LayoutRect(offX, offY, bounds.Width, bounds.Height)];
            }
            case WallpaperPosition.Fit:
            {
                var scale = Math.Min(bounds.Width / (double)imageWidth, bounds.Height / (double)imageHeight);
                var dw = Math.Max(1, (int)Math.Round(imageWidth * scale));
                var dh = Math.Max(1, (int)Math.Round(imageHeight * scale));
                var dx = offX + (bounds.Width - dw) / 2;
                var dy = offY + (bounds.Height - dh) / 2;
                return [new LayoutRect(dx, dy, dw, dh)];
            }
            case WallpaperPosition.Span:
            {
                var canvas = virtualBounds.Width > 0 && virtualBounds.Height > 0 ? virtualBounds : bounds;
                var scale = Math.Max(canvas.Width / (double)imageWidth, canvas.Height / (double)imageHeight);
                var dw = Math.Max(1, (int)Math.Round(imageWidth * scale));
                var dh = Math.Max(1, (int)Math.Round(imageHeight * scale));
                var dx = (canvas.Left - workArea.Left) + (canvas.Width - dw) / 2;
                var dy = (canvas.Top - workArea.Top) - CroppedAbove(dh - canvas.Height);
                return [new LayoutRect(dx, dy, dw, dh)];
            }
            case WallpaperPosition.Tile:
            {
                // Windows は仮想デスクトップ原点 (0, 0) からタイルを並べる。int オーバーフローと極小画像での爆発を防ぐ
                long tw = imageWidth;
                long th = imageHeight;
                long startX = FloorDiv(workArea.Left, tw) * tw;
                long startY = FloorDiv(workArea.Top, th) * th;
                long cols = (workArea.Right - startX + tw - 1) / tw;
                long rows = (workArea.Bottom - startY + th - 1) / th;
                if (cols <= 0 || rows <= 0 || cols > MaxTileCount || rows > MaxTileCount || cols * rows > MaxTileCount)
                {
                    return [new LayoutRect(0, 0, workArea.Width, workArea.Height)];
                }
                var list = new List<LayoutRect>((int)(cols * rows));
                for (var y = startY; y < workArea.Bottom; y += th)
                {
                    for (var x = startX; x < workArea.Right; x += tw)
                    {
                        list.Add(new LayoutRect((int)(x - workArea.Left), (int)(y - workArea.Top), imageWidth, imageHeight));
                    }
                }
                return list;
            }
            default: // WallpaperPosition.Fill
            {
                var scale = Math.Max(bounds.Width / (double)imageWidth, bounds.Height / (double)imageHeight);
                var dw = Math.Max(1, (int)Math.Round(imageWidth * scale));
                var dh = Math.Max(1, (int)Math.Round(imageHeight * scale));
                var dx = offX + (bounds.Width - dw) / 2;
                var dy = offY - CroppedAbove(dh - bounds.Height);
                return [new LayoutRect(dx, dy, dw, dh)];
            }
        }
    }

    private static long FloorDiv(long a, long b)
    {
        var q = a / b;
        var r = a % b;
        return (r != 0 && ((a < 0) ^ (b < 0))) ? q - 1 : q;
    }
}

/// <summary>
/// Trimming 完全互換の直接 COM vtable 呼び出しによる IDesktopWallpaper 照会および WIC 画像デコーダ。
/// </summary>
public static unsafe class Win32DesktopWallpaper
{
    public const int MaxDecodedDimension = 16384;
    public const long MaxDecodedPixels = 64_000_000;

    private const uint CLSCTX_INPROC_SERVER = 0x1;
    private const uint CLSCTX_LOCAL_SERVER = 0x4;
    private const uint CLSCTX_ALL = CLSCTX_INPROC_SERVER | CLSCTX_LOCAL_SERVER;
    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private const uint GENERIC_READ = 0x80000000;
    private const uint WICDecodeMetadataCacheOnDemand = 0;
    private const uint WICBitmapDitherTypeNone = 0;
    private const uint WICBitmapPaletteTypeCustom = 0;
    private const ushort VT_UI2 = 18;
    private const uint DSS_SLIDESHOW = 0x2;

    private static readonly Guid CLSID_DesktopWallpaper = new("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD");
    private static readonly Guid IID_IDesktopWallpaper = new("B92B56A9-8B55-4E14-9A89-0199BBB6F93B");

    private static readonly Guid CLSID_WICImagingFactory = new("CACAF262-9370-4615-A13B-9F5539DA4C0A");
    private static readonly Guid IID_IWICImagingFactory = new("EC5EC8A9-C395-4314-9C77-54D7A935FF70");
    private static readonly Guid GUID_WICPixelFormat32bppBGRA = new("6FDDC324-4E03-4BFE-B185-3D77768DC90F");

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public ulong value;
        public ulong padding;
    }

    private static void ReleaseCom(nint unk)
    {
        if (unk == 0) return;
        var vtbl = *(nint**)unk;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2];
        release(unk);
    }

    public static string? DefaultTranscodedWallpaperPath()
    {
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(appData)) return null;
            return Path.Combine(appData, "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>指定モニターの現在の壁紙情報を取得する（IDesktopWallpaper 優先、失敗時は SPI + レジストリへフォールバック）。</summary>
    public static WallpaperDescriptor QueryMonitorWallpaper(MonitorInfo monitor)
    {
        if (TryQueryViaCom(monitor, out var desc))
        {
            return desc;
        }
        return QueryViaFallback();
    }

    private static bool TryQueryViaCom(MonitorInfo monitor, out WallpaperDescriptor descriptor)
    {
        descriptor = new WallpaperDescriptor(true, null, WallpaperPosition.Fill, 0x001E1A16);
        var coInitHr = NativeMethods.CoInitializeEx(0, COINIT_APARTMENTTHREADED);
        var needUninit = coInitHr == 0 || coInitHr == 1;
        nint wp = 0;
        try
        {
            var clsid = CLSID_DesktopWallpaper;
            var iid = IID_IDesktopWallpaper;
            if (NativeMethods.CoCreateInstance(ref clsid, 0, CLSCTX_ALL, ref iid, out wp) != 0 || wp == 0)
            {
                return false;
            }

            var vtbl = *(nint**)wp;
            var getWallpaper = (delegate* unmanaged[Stdcall]<nint, char*, nint*, int>)vtbl[4];
            var getMonitorDevicePathAt = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)vtbl[5];
            var getMonitorDevicePathCount = (delegate* unmanaged[Stdcall]<nint, uint*, int>)vtbl[6];
            var getMonitorRect = (delegate* unmanaged[Stdcall]<nint, char*, NativeMethods.RECT*, int>)vtbl[7];
            var getBackgroundColor = (delegate* unmanaged[Stdcall]<nint, uint*, int>)vtbl[9];
            var getPosition = (delegate* unmanaged[Stdcall]<nint, int*, int>)vtbl[11];
            var getStatus = (delegate* unmanaged[Stdcall]<nint, uint*, int>)vtbl[17];

            uint bgColor = NativeMethods.GetSysColor(NativeMethods.COLOR_DESKTOP);
            if (getBackgroundColor(wp, &bgColor) != 0)
            {
                bgColor = NativeMethods.GetSysColor(NativeMethods.COLOR_DESKTOP);
            }

            var position = WallpaperPosition.Fill;
            int rawPos = 0;
            if (getPosition(wp, &rawPos) == 0 && rawPos >= 0 && rawPos <= 5)
            {
                position = (WallpaperPosition)rawPos;
            }

            var entries = new List<WallpaperMonitorEntry>();
            uint count = 0;
            if (getMonitorDevicePathCount(wp, &count) == 0 && count > 0 && count <= 64)
            {
                for (uint i = 0; i < count; i++)
                {
                    nint devPtr = 0;
                    if (getMonitorDevicePathAt(wp, i, &devPtr) != 0 || devPtr == 0) continue;
                    string? devPath;
                    try
                    {
                        devPath = Marshal.PtrToStringUni(devPtr);
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(devPtr);
                    }
                    if (string.IsNullOrWhiteSpace(devPath)) continue;

                    NativeMethods.RECT rc = default;
                    fixed (char* pDev = devPath)
                    {
                        if (getMonitorRect(wp, pDev, &rc) != 0) continue;
                    }
                    entries.Add(new WallpaperMonitorEntry(devPath, new PixelRect(rc.Left, rc.Top, rc.Right, rc.Bottom)));
                }
            }

            var matchedDevice = WallpaperLayoutCalculator.MatchMonitorDevicePath(monitor, entries);
            string? path = null;
            bool isSolid;
            if (matchedDevice is not null)
            {
                nint pathPtr = 0;
                int hr;
                fixed (char* pDev = matchedDevice)
                {
                    hr = getWallpaper(wp, pDev, &pathPtr);
                }
                if (pathPtr != 0)
                {
                    try { path = Marshal.PtrToStringUni(pathPtr); }
                    finally { Marshal.FreeCoTaskMem(pathPtr); }
                }
                if (hr < 0) return false;
                // モニター指定で S_FALSE (1) または空文字なら単色背景モード
                isSolid = hr == 1 || (hr == 0 && string.IsNullOrWhiteSpace(path));
            }
            else
            {
                nint pathPtr = 0;
                var hr = getWallpaper(wp, null, &pathPtr);
                if (pathPtr != 0)
                {
                    try { path = Marshal.PtrToStringUni(pathPtr); }
                    finally { Marshal.FreeCoTaskMem(pathPtr); }
                }
                if (hr < 0) return false;
                if (string.IsNullOrWhiteSpace(path))
                {
                    // S_FALSE (1) は単色背景でもマルチモニター別壁紙でも返るため、GetStatus (DSS_SLIDESHOW) と SPI で単色を判別する
                    uint status = 0;
                    var slideshowEnabled = getStatus(wp, &status) == 0 && (status & DSS_SLIDESHOW) != 0;
                    var spiPath = QuerySpiWallpaperPath();
                    isSolid = !slideshowEnabled && string.IsNullOrWhiteSpace(spiPath);
                    if (!isSolid && !string.IsNullOrWhiteSpace(spiPath)) path = spiPath;
                }
                else
                {
                    isSolid = false;
                }
            }

            descriptor = new WallpaperDescriptor(
                IsSolidColor: isSolid,
                ImagePath: string.IsNullOrWhiteSpace(path) ? null : path,
                Position: position,
                BackgroundColorRef: bgColor);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseCom(wp);
            if (needUninit) NativeMethods.CoUninitialize();
        }
    }

    private static string? QuerySpiWallpaperPath()
    {
        try
        {
            var buf = stackalloc char[520];
            new Span<char>(buf, 520).Clear();
            if (NativeMethods.SystemParametersInfoW(NativeMethods.SPI_GETDESKWALLPAPER, 520, buf, 0))
            {
                buf[519] = '\0';
                var s = new string(buf);
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
        }
        catch { }
        return null;
    }

    private static WallpaperDescriptor QueryViaFallback()
    {
        var path = QuerySpiWallpaperPath();
        var style = ReadHkcuString(@"Control Panel\Desktop", "WallpaperStyle");
        var tile = ReadHkcuString(@"Control Panel\Desktop", "TileWallpaper");
        var pos = WallpaperLayoutCalculator.ParseRegistryPosition(style, tile);
        uint bgColor = 0x001E1A16;
        try { bgColor = NativeMethods.GetSysColor(NativeMethods.COLOR_DESKTOP); } catch { }

        return new WallpaperDescriptor(
            IsSolidColor: string.IsNullOrWhiteSpace(path),
            ImagePath: path,
            Position: pos,
            BackgroundColorRef: bgColor);
    }

    private static string? ReadHkcuString(string subKey, string valueName)
    {
        try
        {
            var buf = stackalloc char[64];
            uint sizeBytes = 64 * sizeof(char);
            if (NativeMethods.RegGetValueW(
                    NativeMethods.HKEY_CURRENT_USER, subKey, valueName,
                    NativeMethods.RRF_RT_REG_SZ, out _, buf, ref sizeBytes) == 0 && sizeBytes >= sizeof(char))
            {
                buf[63] = '\0';
                return new string(buf);
            }
        }
        catch { }
        return null;
    }

    private static ushort ReadExifOrientation(nint frame)
    {
        nint reader = 0;
        try
        {
            var frVtbl = *(nint**)frame;
            // IWICBitmapFrameDecode: IUnknown(0..2) + IWICBitmapSource(3..7) + GetMetadataQueryReader(8) + GetColorContexts(9) + GetThumbnail(10)
            var getMetaReader = (delegate* unmanaged[Stdcall]<nint, nint*, int>)frVtbl[8];
            if (getMetaReader(frame, &reader) != 0 || reader == 0) return 1;

            var mrVtbl = *(nint**)reader;
            // IWICMetadataQueryReader: IUnknown(0..2) + GetContainerFormat(3) + GetLocation(4) + GetMetadataByName(5)
            var getByName = (delegate* unmanaged[Stdcall]<nint, char*, PROPVARIANT*, int>)mrVtbl[5];

            foreach (var query in new[] { "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}", "System.Photo.Orientation" })
            {
                PROPVARIANT pv = default;
                try
                {
                    int hr;
                    fixed (char* pQuery = query)
                    {
                        hr = getByName(reader, pQuery, &pv);
                    }
                    if (hr == 0 && pv.vt == VT_UI2)
                    {
                        var val = (ushort)(pv.value & 0xFFFF);
                        if (val is >= 1 and <= 8) return val;
                    }
                }
                finally
                {
                    NativeMethods.PropVariantClear((nint)(&pv));
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(reader);
        }
        return 1;
    }

    /// <summary>
    /// WIC (IWICImagingFactory) を用いて画像ファイルを 32bpp BGRA 配列へデコードし、EXIF Orientation を適用する。
    /// </summary>
    public static WicDecodeResult DecodeImageWithWic(string filePath, out int width, out int height, out byte[] bgraPixels)
    {
        width = 0;
        height = 0;
        bgraPixels = [];
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return WicDecodeResult.UnsupportedOrFailed;

        var coInitHr = NativeMethods.CoInitializeEx(0, COINIT_APARTMENTTHREADED);
        var needUninit = coInitHr == 0 || coInitHr == 1;
        nint factory = 0, decoder = 0, frame = 0, converter = 0;
        try
        {
            var clsid = CLSID_WICImagingFactory;
            var iid = IID_IWICImagingFactory;
            if (NativeMethods.CoCreateInstance(ref clsid, 0, CLSCTX_INPROC_SERVER, ref iid, out factory) != 0 || factory == 0)
            {
                return WicDecodeResult.UnsupportedOrFailed;
            }

            var fVtbl = *(nint**)factory;
            var createDecoderFromFilename = (delegate* unmanaged[Stdcall]<nint, char*, Guid*, uint, uint, nint*, int>)fVtbl[3];
            var createFormatConverter = (delegate* unmanaged[Stdcall]<nint, nint*, int>)fVtbl[10];

            fixed (char* pPath = filePath)
            {
                if (createDecoderFromFilename(factory, pPath, null, GENERIC_READ, WICDecodeMetadataCacheOnDemand, &decoder) != 0 || decoder == 0)
                {
                    return WicDecodeResult.UnsupportedOrFailed;
                }
            }

            var dVtbl = *(nint**)decoder;
            var getFrame = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)dVtbl[13];
            if (getFrame(decoder, 0, &frame) != 0 || frame == 0)
            {
                return WicDecodeResult.UnsupportedOrFailed;
            }

            var orientation = ReadExifOrientation(frame);

            if (createFormatConverter(factory, &converter) != 0 || converter == 0)
            {
                return WicDecodeResult.UnsupportedOrFailed;
            }

            var cVtbl = *(nint**)converter;
            var getSize = (delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)cVtbl[3];
            var copyPixels = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, byte*, int>)cVtbl[7];
            var initialize = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, nint, double, uint, int>)cVtbl[8];

            var dstFmt = GUID_WICPixelFormat32bppBGRA;
            if (initialize(converter, frame, &dstFmt, WICBitmapDitherTypeNone, 0, 0.0, WICBitmapPaletteTypeCustom) != 0)
            {
                return WicDecodeResult.UnsupportedOrFailed;
            }

            uint w = 0, h = 0;
            if (getSize(converter, &w, &h) != 0 || w == 0 || h == 0)
            {
                return WicDecodeResult.UnsupportedOrFailed;
            }
            if (w > MaxDecodedDimension || h > MaxDecodedDimension || (long)w * h > MaxDecodedPixels)
            {
                return WicDecodeResult.TooLarge;
            }

            var stride = w * 4;
            var totalBytes = (long)stride * h;
            if (totalBytes <= 0 || totalBytes > int.MaxValue) return WicDecodeResult.TooLarge;

            var pixels = new byte[totalBytes];
            fixed (byte* pPixels = pixels)
            {
                if (copyPixels(converter, 0, stride, (uint)totalBytes, pPixels) != 0)
                {
                    return WicDecodeResult.UnsupportedOrFailed;
                }
            }

            pixels = WallpaperLayoutCalculator.ApplyExifOrientation(pixels, (int)w, (int)h, orientation, out width, out height);
            bgraPixels = pixels;
            return WicDecodeResult.Ok;
        }
        catch
        {
            return WicDecodeResult.UnsupportedOrFailed;
        }
        finally
        {
            ReleaseCom(converter);
            ReleaseCom(frame);
            ReleaseCom(decoder);
            ReleaseCom(factory);
            if (needUninit) NativeMethods.CoUninitialize();
        }
    }

    public static bool TryDecodeImageWithWic(string filePath, out int width, out int height, out byte[] bgraPixels) =>
        DecodeImageWithWic(filePath, out width, out height, out bgraPixels) == WicDecodeResult.Ok;
}

/// <summary>
/// モニターごとのデスクトップ壁紙をメタデータ照合でキャッシュし、
/// 高精細 WorkArea DIB と縮小プレビュー DIB を提供する。
/// </summary>
public sealed unsafe class DesktopWallpaperCache : IDisposable
{
    private const int MaxPreviewW = 320;
    private const int MaxPreviewH = 180;

    private sealed class Entry
    {
        public required WallpaperCacheKey Key;
        public nint BlurredDc, BlurredBmp, BlurredOldBmp;
        public int Width, Height;
        public nint PreviewBmp, PreviewBits;
        public int PreviewW, PreviewH;
        public uint BackgroundColorRef;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Path, long LastWrite, long Length)> _skippedPrimary = new(StringComparer.Ordinal);
    private nuint _gdipToken;
    private bool _gdipStarted;
    private bool _disposed;

    public DesktopWallpaperCache()
    {
        try
        {
            var input = new NativeMethods.GdiplusStartupInput { GdiplusVersion = 1 };
            _gdipStarted = NativeMethods.GdiplusStartup(out _gdipToken, ref input, 0) == 0;
        }
        catch
        {
            _gdipStarted = false;
        }
    }

    public WallpaperCachedBackdrop? GetOrUpdate(MonitorInfo monitor, IReadOnlyList<MonitorInfo> allMonitors)
    {
        if (_disposed || !_gdipStarted) return null;
        var wa = monitor.WorkArea;
        if (wa.Width <= 0 || wa.Height <= 0) return null;

        var desc = Win32DesktopWallpaper.QueryMonitorWallpaper(monitor);
        var candidates = WallpaperLayoutCalculator.ResolveCandidateImagePaths(
            desc, Win32DesktopWallpaper.DefaultTranscodedWallpaperPath());
        var virtualBounds = WallpaperLayoutCalculator.ComputeVirtualBounds(allMonitors, monitor.Bounds);

        // 単色背景または利用可能な画像ファイルがない場合
        if (candidates.Count == 0)
        {
            var solidKey = WallpaperLayoutCalculator.BuildCacheKey(
                null, 0, 0, desc.Position, desc.BackgroundColorRef, monitor.Bounds, wa, virtualBounds);
            return GetOrBuildForKey(monitor.Id, solidKey, imageRequired: false, monitor.Bounds, wa, virtualBounds);
        }

        // 元画像 → TranscodedWallpaper の順に試行し、成功した候補のキーでキャッシュする
        // 第 1 候補がデコード不可・サイズ超過で前回すでに失敗しており更新もなければ再試行を省く
        for (var i = 0; i < candidates.Count; i++)
        {
            var path = candidates[i];
            if (!TryStatFile(path, out var lastWrite, out var fileLength)) continue;
            if (i == 0 && candidates.Count > 1 &&
                _skippedPrimary.TryGetValue(monitor.Id, out var failed) &&
                string.Equals(failed.Path, path, StringComparison.OrdinalIgnoreCase) &&
                failed.LastWrite == lastWrite && failed.Length == fileLength)
            {
                continue;
            }

            var key = WallpaperLayoutCalculator.BuildCacheKey(
                path, lastWrite, fileLength, desc.Position, desc.BackgroundColorRef, monitor.Bounds, wa, virtualBounds);

            if (_entries.TryGetValue(monitor.Id, out var existing) && existing.Key == key && existing.BlurredDc != 0)
            {
                if (i == 0) _skippedPrimary.Remove(monitor.Id);
                return ToBackdrop(existing);
            }

            var built = BuildEntry(key, imageRequired: true, monitor.Bounds, wa, virtualBounds);
            if (built is not null)
            {
                if (i == 0) _skippedPrimary.Remove(monitor.Id);
                if (existing is not null) FreeEntry(existing);
                _entries[monitor.Id] = built;
                return ToBackdrop(built);
            }
            if (i == 0 && candidates.Count > 1)
            {
                _skippedPrimary[monitor.Id] = (path, lastWrite, fileLength);
            }
        }

        // 全候補のデコードが一時失敗した場合: 既存の有効キャッシュがあれば維持し、失敗結果はキャッシュしない
        if (_entries.TryGetValue(monitor.Id, out var prev) && prev.BlurredDc != 0 && prev.Width == wa.Width && prev.Height == wa.Height)
        {
            return ToBackdrop(prev);
        }
        return null;
    }

    private WallpaperCachedBackdrop? GetOrBuildForKey(
        string monitorId, WallpaperCacheKey key, bool imageRequired, PixelRect bounds, PixelRect wa, PixelRect virtualBounds)
    {
        if (_entries.TryGetValue(monitorId, out var existing) && existing.Key == key && existing.BlurredDc != 0)
        {
            return ToBackdrop(existing);
        }
        var next = BuildEntry(key, imageRequired, bounds, wa, virtualBounds);
        if (next is null)
        {
            return existing is not null && existing.BlurredDc != 0 && existing.Width == wa.Width && existing.Height == wa.Height
                ? ToBackdrop(existing)
                : null;
        }
        if (existing is not null) FreeEntry(existing);
        _entries[monitorId] = next;
        return ToBackdrop(next);
    }

    private static bool TryStatFile(string path, out long lastWriteTicksUtc, out long fileLength)
    {
        lastWriteTicksUtc = 0;
        fileLength = 0;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return false;
            lastWriteTicksUtc = fi.LastWriteTimeUtc.Ticks;
            fileLength = fi.Length;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public (nint Bits, int Width, int Height)? GetMiniPreview(string monitorId)
    {
        if (!_entries.TryGetValue(monitorId, out var e) || e.PreviewBits == 0 || e.PreviewW <= 0 || e.PreviewH <= 0)
        {
            return null;
        }
        return (e.PreviewBits, e.PreviewW, e.PreviewH);
    }

    public void Prune(HashSet<string> validMonitorIds)
    {
        foreach (var id in _entries.Keys.Where(k => !validMonitorIds.Contains(k)).ToList())
        {
            FreeEntry(_entries[id]);
            _entries.Remove(id);
            _skippedPrimary.Remove(id);
        }
    }

    private static WallpaperCachedBackdrop ToBackdrop(Entry e) =>
        new(e.BlurredDc, e.Width, e.Height,
            e.PreviewBits != 0 && e.PreviewW > 0 && e.PreviewH > 0 ? (e.PreviewBits, e.PreviewW, e.PreviewH) : null,
            e.BackgroundColorRef);

    private static Entry? BuildEntry(WallpaperCacheKey key, bool imageRequired, PixelRect bounds, PixelRect wa, PixelRect virtualBounds)
    {
        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return null;

        nint blurDc = 0, blurBmp = 0, blurOld = 0;
        nint previewBmp = 0, previewBits = 0;
        int previewW = 0, previewH = 0;
        try
        {
            if (!AllocDib(sdc, wa.Width, wa.Height, out blurDc, out blurBmp, out blurOld, out var blurBits)) return null;

            var rendered = RenderWallpaperToDc(blurDc, wa.Width, wa.Height, key, bounds, wa, virtualBounds);
            if (imageRequired && !rendered)
            {
                return null;
            }

            // 未ぼかし縮小プレビュー DIB を生成（DC 即解放）
            CreateMiniPreview(sdc, blurDc, wa.Width, wa.Height, out previewBmp, out previewBits, out previewW, out previewH);
            ApplySmoothBlur(sdc, blurDc, blurDc, blurBits, wa.Width, wa.Height);

            var entry = new Entry
            {
                Key = key,
                BlurredDc = blurDc,
                BlurredBmp = blurBmp,
                BlurredOldBmp = blurOld,
                Width = wa.Width,
                Height = wa.Height,
                PreviewBmp = previewBmp,
                PreviewBits = previewBits,
                PreviewW = previewW,
                PreviewH = previewH,
                BackgroundColorRef = key.BackgroundColorRef,
            };
            blurDc = blurBmp = blurOld = previewBmp = 0;
            return entry;
        }
        finally
        {
            if (blurDc != 0 && blurOld != 0) NativeMethods.SelectObject(blurDc, blurOld);
            if (blurBmp != 0) NativeMethods.DeleteObject(blurBmp);
            if (blurDc != 0) NativeMethods.DeleteDC(blurDc);
            if (previewBmp != 0) NativeMethods.DeleteObject(previewBmp);
            NativeMethods.ReleaseDC(0, sdc);
        }
    }

    private static bool RenderWallpaperToDc(
        nint dstDc, int w, int h, WallpaperCacheKey key, PixelRect bounds, PixelRect wa, PixelRect virtualBounds)
    {
        // 1. 背景色を下塗り（単色背景・Center/Fit 余白・透過 PNG すべてに対応）
        var bgBrush = NativeMethods.CreateSolidBrush(key.BackgroundColorRef);
        if (bgBrush != 0)
        {
            try
            {
                var rc = new NativeMethods.RECT(0, 0, w, h);
                NativeMethods.FillRect(dstDc, ref rc, bgBrush);
            }
            finally
            {
                NativeMethods.DeleteObject(bgBrush);
            }
        }
        else
        {
            NativeMethods.PatBlt(dstDc, 0, 0, w, h, NativeMethods.BLACKNESS);
        }

        if (string.IsNullOrWhiteSpace(key.EffectiveImagePath)) return true;

        // 2. WIC 優先でデコード（WebP / スポットライト / 拡張子なし TranscodedWallpaper / EXIF 回転対応）
        var wic = Win32DesktopWallpaper.DecodeImageWithWic(key.EffectiveImagePath, out var imgW, out var imgH, out var bgra);
        if (wic == WicDecodeResult.Ok)
        {
            return DrawDecodedBgraToDc(dstDc, bgra, imgW, imgH, key.Position, bounds, wa, virtualBounds);
        }
        if (wic == WicDecodeResult.TooLarge)
        {
            // OOM 防御: 上限超過画像は GDI+ フォールバックへ流さない
            return false;
        }

        // 3. GDI+ フォールバック（同じ解像度・画素数上限チェックあり）
        return DrawViaGdiPlusFallback(dstDc, key.EffectiveImagePath, key.Position, bounds, wa, virtualBounds);
    }

    private static bool DrawDecodedBgraToDc(
        nint dstDc, byte[] bgra, int imgW, int imgH, WallpaperPosition position,
        PixelRect bounds, PixelRect wa, PixelRect virtualBounds)
    {
        var rects = WallpaperLayoutCalculator.ComputeDrawRects(position, imgW, imgH, bounds, wa, virtualBounds);
        if (rects.Count == 0) return false;

        nint g = 0, img = 0;
        var handle = GCHandle.Alloc(bgra, GCHandleType.Pinned);
        try
        {
            var scan0 = handle.AddrOfPinnedObject();
            if (NativeMethods.GdipCreateBitmapFromScan0(imgW, imgH, imgW * 4, NativeMethods.PIXEL_FORMAT_32BPP_ARGB, scan0, out img) != 0 || img == 0)
            {
                return false;
            }
            if (NativeMethods.GdipCreateFromHDC(dstDc, out g) != 0 || g == 0) return false;
            NativeMethods.GdipSetInterpolationMode(g, NativeMethods.INTERPOLATION_HIGH_QUALITY_BICUBIC);
            NativeMethods.GdipSetPixelOffsetMode(g, 4);
            var ok = false;
            foreach (var r in rects)
            {
                if (NativeMethods.GdipDrawImageRectI(g, img, r.X, r.Y, r.Width, r.Height) == 0) ok = true;
            }
            NativeMethods.GdipFlush(g, NativeMethods.FlushIntentionSync);
            return ok;
        }
        finally
        {
            if (g != 0) NativeMethods.GdipDeleteGraphics(g);
            if (img != 0) NativeMethods.GdipDisposeImage(img);
            handle.Free();
        }
    }

    private static bool DrawViaGdiPlusFallback(
        nint dstDc, string filePath, WallpaperPosition position,
        PixelRect bounds, PixelRect wa, PixelRect virtualBounds)
    {
        nint img = 0, g = 0;
        try
        {
            if (NativeMethods.GdipLoadImageFromFile(filePath, out img) != 0 || img == 0) return false;
            if (NativeMethods.GdipGetImageWidth(img, out var uw) != 0 || NativeMethods.GdipGetImageHeight(img, out var uh) != 0 || uw == 0 || uh == 0)
            {
                return false;
            }
            if (uw > Win32DesktopWallpaper.MaxDecodedDimension || uh > Win32DesktopWallpaper.MaxDecodedDimension ||
                (long)uw * uh > Win32DesktopWallpaper.MaxDecodedPixels)
            {
                return false;
            }
            var rects = WallpaperLayoutCalculator.ComputeDrawRects(position, (int)uw, (int)uh, bounds, wa, virtualBounds);
            if (rects.Count == 0) return false;

            if (NativeMethods.GdipCreateFromHDC(dstDc, out g) != 0 || g == 0) return false;
            NativeMethods.GdipSetInterpolationMode(g, NativeMethods.INTERPOLATION_HIGH_QUALITY_BICUBIC);
            NativeMethods.GdipSetPixelOffsetMode(g, 4);
            var ok = false;
            foreach (var r in rects)
            {
                if (NativeMethods.GdipDrawImageRectI(g, img, r.X, r.Y, r.Width, r.Height) == 0) ok = true;
            }
            NativeMethods.GdipFlush(g, NativeMethods.FlushIntentionSync);
            return ok;
        }
        finally
        {
            if (g != 0) NativeMethods.GdipDeleteGraphics(g);
            if (img != 0) NativeMethods.GdipDisposeImage(img);
        }
    }

    private static void CreateMiniPreview(
        nint refDc, nint srcDc, int srcW, int srcH,
        out nint bmp, out nint bits, out int tw, out int th)
    {
        bmp = bits = 0;
        tw = th = 0;
        var scale = Math.Min(1.0, Math.Min(MaxPreviewW / (double)srcW, MaxPreviewH / (double)srcH));
        var w = Math.Max(1, (int)Math.Round(srcW * scale));
        var h = Math.Max(1, (int)Math.Round(srcH * scale));

        nint dc = 0, createdBmp = 0, old = 0;
        try
        {
            if (!AllocDib(refDc, w, h, out dc, out createdBmp, out old, out var createdBits)) return;
            if (!HalftoneStretch(dc, w, h, srcDc, srcW, srcH)) return;
            NativeMethods.SelectObject(dc, old);
            old = 0;
            NativeMethods.DeleteDC(dc);
            dc = 0;
            NativeMethods.GdiFlush();
            bmp = createdBmp;
            bits = createdBits;
            tw = w;
            th = h;
            createdBmp = 0; // 所有権移譲
        }
        finally
        {
            if (dc != 0 && old != 0) NativeMethods.SelectObject(dc, old);
            if (createdBmp != 0) NativeMethods.DeleteObject(createdBmp);
            if (dc != 0) NativeMethods.DeleteDC(dc);
        }
    }

    private static bool AllocDib(nint sdc, int w, int h, out nint dc, out nint bmp, out nint oldBmp) =>
        AllocDib(sdc, w, h, out dc, out bmp, out oldBmp, out _);

    private static bool AllocDib(nint sdc, int w, int h, out nint dc, out nint bmp, out nint oldBmp, out nint bits)
    {
        dc = bmp = oldBmp = bits = 0;
        dc = NativeMethods.CreateCompatibleDC(sdc);
        if (dc == 0) return false;
        var bmi = new NativeMethods.BITMAPINFO();
        bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
        bmi.bmiHeader.biWidth = w;
        bmi.bmiHeader.biHeight = -h;
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;
        bmi.bmiHeader.biCompression = NativeMethods.BI_RGB;
        bmp = NativeMethods.CreateDIBSection(dc, ref bmi, NativeMethods.DIB_RGB_COLORS, out bits, 0, 0);
        if (bmp == 0 || bits == 0)
        {
            if (bmp != 0) NativeMethods.DeleteObject(bmp);
            NativeMethods.DeleteDC(dc);
            dc = bmp = bits = 0;
            return false;
        }
        oldBmp = NativeMethods.SelectObject(dc, bmp);
        if (oldBmp == 0)
        {
            NativeMethods.DeleteObject(bmp);
            NativeMethods.DeleteDC(dc);
            dc = bmp = bits = 0;
            return false;
        }
        return true;
    }

    /// <summary>
    /// 縮小した画像を強くぼかし、元の大きさへなめらかに引き伸ばして <paramref name="dstBits"/> へ書く。
    /// <paramref name="srcDc"/> と <paramref name="dstDc"/> は同じでもよい。
    /// </summary>
    internal static unsafe void ApplySmoothBlur(nint sdc, nint srcDc, nint dstDc, nint dstBits, int w, int h)
    {
        if (sdc == 0 || srcDc == 0 || dstDc == 0 || dstBits == 0 || w <= 0 || h <= 0) return;
        var (sw, sh) = WallpaperBlur.WorkingSize(w, h);
        nint workDc = 0, workBmp = 0, workOld = 0;
        try
        {
            if (!AllocDib(sdc, sw, sh, out workDc, out workBmp, out workOld, out var workBits) || !HalftoneStretch(workDc, sw, sh, srcDc, w, h))
            {
                if (srcDc != dstDc) NativeMethods.BitBlt(dstDc, 0, 0, w, h, srcDc, 0, 0, NativeMethods.SRCCOPY);
                return;
            }
            NativeMethods.GdiFlush();
            var small = new Span<byte>((void*)workBits, checked(sw * sh * 4)).ToArray();
            WallpaperBlur.GaussianBlurBgra32(small, sw, sh, WallpaperBlur.WorkingRadius);
            WallpaperBlur.Enlarge(small, sw, sh, dstBits, w, h);
        }
        finally
        {
            if (workDc != 0 && workOld != 0) NativeMethods.SelectObject(workDc, workOld);
            if (workBmp != 0) NativeMethods.DeleteObject(workBmp);
            if (workDc != 0) NativeMethods.DeleteDC(workDc);
        }
    }

    private static bool HalftoneStretch(nint dstDc, int dw, int dh, nint srcDc, int sw, int sh)
    {
        NativeMethods.SetStretchBltMode(dstDc, NativeMethods.HALFTONE);
        NativeMethods.SetBrushOrgEx(dstDc, 0, 0, 0);
        return NativeMethods.StretchBlt(dstDc, 0, 0, dw, dh, srcDc, 0, 0, sw, sh, NativeMethods.SRCCOPY);
    }

    private static void FreeEntry(Entry e)
    {
        if (e.BlurredDc != 0 && e.BlurredOldBmp != 0) NativeMethods.SelectObject(e.BlurredDc, e.BlurredOldBmp);
        if (e.BlurredBmp != 0) NativeMethods.DeleteObject(e.BlurredBmp);
        if (e.BlurredDc != 0) NativeMethods.DeleteDC(e.BlurredDc);
        if (e.PreviewBmp != 0) NativeMethods.DeleteObject(e.PreviewBmp);
        e.BlurredDc = e.BlurredBmp = e.BlurredOldBmp = e.PreviewBmp = e.PreviewBits = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var e in _entries.Values) FreeEntry(e);
        _entries.Clear();
        if (_gdipStarted)
        {
            _gdipStarted = false;
            NativeMethods.GdiplusShutdown(_gdipToken);
        }
    }
}

/// <summary>
/// 32bpp BGRA ピクセル配列に対する滑らかな 3-pass 分離型ガウス近似ぼかし（OS 非依存・単体テスト可能）。
/// </summary>
public static class WallpaperBlur
{
    /// <summary>ぼかす作業をする画像の高さ。画面の解像度によらず、見た目のぼけ具合をそろえる。</summary>
    private const int WorkingHeight = 135;

    /// <summary>作業用の画像でのぼかし半径（3 回掛けて、画面の高さの約 1/24 の広がりになる）。</summary>
    public const int WorkingRadius = 5;

    public static (int Width, int Height) WorkingSize(int width, int height)
    {
        var h = Math.Clamp(height, 1, WorkingHeight);
        return (Math.Max(1, (int)Math.Round(width * (double)h / height)), h);
    }

    /// <summary>
    /// 双線形で引き伸ばす。暗くなだらかな面は 8 ビットでは縞に見えるので、四捨五入の代わりに細かいむらで端数を散らす。
    /// </summary>
    public static unsafe void Enlarge(byte[] small, int sw, int sh, nint dst, int width, int height)
    {
        if (dst == 0 || width <= 0 || height <= 0 || small.Length < sw * sh * 4) return;
        var columns = new (int Left, int Right, int Weight)[width];
        for (var x = 0; x < width; x++) columns[x] = Sample(x, width, sw);

        Parallel.For(0, height, y =>
        {
            var (top, bottom, wy) = Sample(y, height, sh);
            var row = (byte*)dst + (long)y * width * 4;
            fixed (byte* src = small)
            {
                byte* a = src + top * sw * 4, b = src + bottom * sw * 4;
                for (var x = 0; x < width; x++)
                {
                    var (l, r, wx) = columns[x];
                    var noise = Noise(x, y);
                    for (var c = 0; c < 3; c++)
                    {
                        var upper = a[l * 4 + c] * (256 - wx) + a[r * 4 + c] * wx;
                        var lower = b[l * 4 + c] * (256 - wx) + b[r * 4 + c] * wx;
                        row[x * 4 + c] = (byte)((upper * (256 - wy) + lower * wy + noise) >> 16);
                    }
                    row[x * 4 + 3] = 255;
                }
            }
        });
    }

    /// <summary>暗幕を掛けたあとの、壁紙の明るいほうの面の明るさ（0〜255）。白い文字との明るさの比がおよそ 4.5 になる。</summary>
    private const double ReadableLevel = 104;

    /// <summary>
    /// ぼかした壁紙の上に白い文字を置ける、暗幕の濃さ。暗い壁紙では <paramref name="veilArgb"/> のまま、明るい壁紙でだけ濃くする。
    /// </summary>
    public static unsafe uint ReadableVeil(nint bits, int width, int height, uint veilArgb)
    {
        if (bits == 0 || width <= 0 || height <= 0) return veilArgb;
        const int columns = 48, rows = 27;
        Span<double> levels = stackalloc double[columns * rows];
        for (var i = 0; i < levels.Length; i++)
        {
            var x = (int)((i % columns + 0.5) * width / columns);
            var y = (int)((i / columns + 0.5) * height / rows);
            levels[i] = Level(*(uint*)(bits + ((long)y * width + x) * 4));
        }
        levels.Sort();
        var bright = levels[levels.Length * 3 / 4];
        var veil = Level(veilArgb);
        if (bright <= ReadableLevel) return veilArgb;
        var alpha = (uint)Math.Ceiling((bright - ReadableLevel) / (bright - veil) * 255);
        return Math.Max(veilArgb >> 24, alpha) << 24 | (veilArgb & 0x00FFFFFFu);

        static double Level(uint rgb) => 0.2126 * ((rgb >> 16) & 0xFF) + 0.7152 * ((rgb >> 8) & 0xFF) + 0.0722 * (rgb & 0xFF);
    }

    private static (int From, int To, int Weight) Sample(int at, int length, int smallLength)
    {
        var p = Math.Clamp((at + 0.5) * smallLength / length - 0.5, 0, smallLength - 1);
        var from = (int)p;
        return (from, Math.Min(from + 1, smallLength - 1), (int)((p - from) * 256));
    }

    /// <summary>0〜65535 の、隣どうしが似ないむら（interleaved gradient noise）。</summary>
    private static int Noise(int x, int y)
    {
        var f = 0.06711056 * x + 0.00583715 * y;
        f = 52.9829189 * (f - Math.Floor(f));
        return (int)((f - Math.Floor(f)) * 65535);
    }

    /// <summary>
    /// 3-pass の水平＋垂直スライディングウィンドウ・ボックスブラーを in-place で適用する。
    /// 端ピクセル複製（クランプ）で外縁の黒ずみを防ぎ、出力アルファは 255（不透明）へ揃える。
    /// </summary>
    public static void GaussianBlurBgra32(Span<byte> bgra, int width, int height, int radius, int passes = 3)
    {
        if (width <= 0 || height <= 0 || radius <= 0 || passes <= 0) return;
        var byteLen = checked(width * height * 4);
        if (bgra.Length < byteLen) return;
        if (width == 1 && height == 1)
        {
            bgra[3] = 255;
            return;
        }

        var temp = new byte[byteLen];
        var rx = width > 1 ? Math.Min(radius, width - 1) : 0;
        var ry = height > 1 ? Math.Min(radius, height - 1) : 0;
        var divX = rx * 2 + 1;
        var halfX = divX / 2;
        var divY = ry * 2 + 1;
        var halfY = divY / 2;
        var stride = width * 4;

        for (var pass = 0; pass < passes; pass++)
        {
            // 1. 水平パス: bgra -> temp
            if (rx > 0)
            {
                for (var y = 0; y < height; y++)
                {
                    var row = y * stride;
                    int sumB = bgra[row] * (rx + 1);
                    int sumG = bgra[row + 1] * (rx + 1);
                    int sumR = bgra[row + 2] * (rx + 1);
                    for (var k = 1; k <= rx; k++)
                    {
                        var sx = Math.Min(k, width - 1);
                        var idx = row + sx * 4;
                        sumB += bgra[idx];
                        sumG += bgra[idx + 1];
                        sumR += bgra[idx + 2];
                    }

                    for (var x = 0; x < width; x++)
                    {
                        var dst = row + x * 4;
                        temp[dst] = (byte)((sumB + halfX) / divX);
                        temp[dst + 1] = (byte)((sumG + halfX) / divX);
                        temp[dst + 2] = (byte)((sumR + halfX) / divX);
                        temp[dst + 3] = 255;

                        var addX = Math.Min(x + rx + 1, width - 1);
                        var remX = Math.Max(x - rx, 0);
                        var addIdx = row + addX * 4;
                        var remIdx = row + remX * 4;
                        sumB += bgra[addIdx] - bgra[remIdx];
                        sumG += bgra[addIdx + 1] - bgra[remIdx + 1];
                        sumR += bgra[addIdx + 2] - bgra[remIdx + 2];
                    }
                }
            }
            else
            {
                bgra[..byteLen].CopyTo(temp);
            }

            // 2. 垂直パス: temp -> bgra
            if (ry > 0)
            {
                for (var x = 0; x < width; x++)
                {
                    var col = x * 4;
                    int sumB = temp[col] * (ry + 1);
                    int sumG = temp[col + 1] * (ry + 1);
                    int sumR = temp[col + 2] * (ry + 1);
                    for (var k = 1; k <= ry; k++)
                    {
                        var sy = Math.Min(k, height - 1);
                        var idx = sy * stride + col;
                        sumB += temp[idx];
                        sumG += temp[idx + 1];
                        sumR += temp[idx + 2];
                    }

                    for (var y = 0; y < height; y++)
                    {
                        var dst = y * stride + col;
                        bgra[dst] = (byte)((sumB + halfY) / divY);
                        bgra[dst + 1] = (byte)((sumG + halfY) / divY);
                        bgra[dst + 2] = (byte)((sumR + halfY) / divY);
                        bgra[dst + 3] = 255;

                        var addY = Math.Min(y + ry + 1, height - 1);
                        var remY = Math.Max(y - ry, 0);
                        var addIdx = addY * stride + col;
                        var remIdx = remY * stride + col;
                        sumB += temp[addIdx] - temp[remIdx];
                        sumG += temp[addIdx + 1] - temp[remIdx + 1];
                        sumR += temp[addIdx + 2] - temp[remIdx + 2];
                    }
                }
            }
            else
            {
                temp.AsSpan(0, byteLen).CopyTo(bgra);
            }
        }
    }
}
