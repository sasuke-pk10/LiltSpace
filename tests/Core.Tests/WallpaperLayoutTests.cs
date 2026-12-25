using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class WallpaperLayoutTests
{
    [Fact]
    public void ColorRefToArgb_Swaps_Red_And_Blue_Channels_Correctly()
    {
        Assert.Equal(0xFFFF0000u, WallpaperLayoutCalculator.ColorRefToArgb(0x000000FFu)); // Red
        Assert.Equal(0xFF00FF00u, WallpaperLayoutCalculator.ColorRefToArgb(0x0000FF00u)); // Green
        Assert.Equal(0xFF0000FFu, WallpaperLayoutCalculator.ColorRefToArgb(0x00FF0000u)); // Blue
        Assert.Equal(0xFF123456u, WallpaperLayoutCalculator.ColorRefToArgb(0x00563412u));
    }

    [Fact]
    public void ParseRegistryPosition_Handles_All_Windows_Styles()
    {
        Assert.Equal(WallpaperPosition.Tile, WallpaperLayoutCalculator.ParseRegistryPosition("0", "1"));
        Assert.Equal(WallpaperPosition.Center, WallpaperLayoutCalculator.ParseRegistryPosition("0", "0"));
        Assert.Equal(WallpaperPosition.Stretch, WallpaperLayoutCalculator.ParseRegistryPosition("2", "0"));
        Assert.Equal(WallpaperPosition.Fit, WallpaperLayoutCalculator.ParseRegistryPosition("6", "0"));
        Assert.Equal(WallpaperPosition.Fill, WallpaperLayoutCalculator.ParseRegistryPosition("10", "0"));
        Assert.Equal(WallpaperPosition.Span, WallpaperLayoutCalculator.ParseRegistryPosition("22", "0"));
        Assert.Equal(WallpaperPosition.Fill, WallpaperLayoutCalculator.ParseRegistryPosition(null, null));
    }

    [Fact]
    public void MatchMonitorDevicePath_Prefers_StableId_Then_Bounds()
    {
        var entries = new List<WallpaperMonitorEntry>
        {
            new(@"\\?\DISPLAY#DEL1234#1#{e6f07b5f}", new PixelRect(0, 0, 1920, 1080)),
            new(@"\\?\DISPLAY#SAM5678#2#{e6f07b5f}", new PixelRect(1920, 0, 3840, 1080)),
        };

        var byStable = new MonitorInfo(@"\\.\DISPLAY9", new PixelRect(100, 100, 1380, 820), new PixelRect(100, 100, 1380, 780),
            StableId: @"\\?\display#sam5678#2#{e6f07b5f}");
        Assert.Equal(@"\\?\DISPLAY#SAM5678#2#{e6f07b5f}", WallpaperLayoutCalculator.MatchMonitorDevicePath(byStable, entries));

        var byBounds = new MonitorInfo(@"\\.\DISPLAY1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040),
            StableId: null);
        Assert.Equal(@"\\?\DISPLAY#DEL1234#1#{e6f07b5f}", WallpaperLayoutCalculator.MatchMonitorDevicePath(byBounds, entries));

        var unmatched = new MonitorInfo(@"\\.\DISPLAY3", new PixelRect(-1280, 0, 0, 720), new PixelRect(-1280, 0, 0, 680));
        Assert.Null(WallpaperLayoutCalculator.MatchMonitorDevicePath(unmatched, entries));
    }

    [Fact]
    public void ResolveEffectiveImagePath_Distinguishes_SolidColor_From_Missing_Source_File()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\themes\TranscodedWallpaper" };
        bool Exists(string p) => existing.Contains(p);

        // 単色背景モードでは残留する TranscodedWallpaper を誤読しない
        var solid = new WallpaperDescriptor(IsSolidColor: true, ImagePath: null, WallpaperPosition.Fill, 0x00102030);
        Assert.Null(WallpaperLayoutCalculator.ResolveEffectiveImagePath(solid, @"C:\themes\TranscodedWallpaper", Exists));

        // 元画像が消えている場合のみ TranscodedWallpaper へフォールバックする
        var missingOrig = new WallpaperDescriptor(IsSolidColor: false, ImagePath: @"C:\deleted.jpg", WallpaperPosition.Fill, 0);
        Assert.Equal(@"C:\themes\TranscodedWallpaper",
            WallpaperLayoutCalculator.ResolveEffectiveImagePath(missingOrig, @"C:\themes\TranscodedWallpaper", Exists));

        // 元画像があれば元画像を優先する
        existing.Add(@"C:\wall.webp");
        var presentOrig = new WallpaperDescriptor(IsSolidColor: false, ImagePath: @"C:\wall.webp", WallpaperPosition.Fill, 0);
        Assert.Equal(@"C:\wall.webp",
            WallpaperLayoutCalculator.ResolveEffectiveImagePath(presentOrig, @"C:\themes\TranscodedWallpaper", Exists));

        // どちらも無ければ null（単色フォールバック）
        Assert.Null(WallpaperLayoutCalculator.ResolveEffectiveImagePath(missingOrig, @"C:\themes\Missing", Exists));

        // 元画像と TranscodedWallpaper が両方あるときは元画像→TranscodedWallpaper の順でフォールバック候補を返す
        var candidates = WallpaperLayoutCalculator.ResolveCandidateImagePaths(presentOrig, @"C:\themes\TranscodedWallpaper", Exists);
        Assert.Equal([@"C:\wall.webp", @"C:\themes\TranscodedWallpaper"], candidates);
    }

    [Fact]
    public void HkeyCurrentUser_Is_SignExtended_On_64Bit()
    {
        if (nint.Size == 8)
        {
            Assert.Equal(unchecked((long)0xFFFFFFFF80000001UL), NativeMethods.HKEY_CURRENT_USER.ToInt64());
        }
    }

    [Fact]
    public void ApplyExifOrientation_Transforms_All_Eight_Orientations_Correctly()
    {
        // 2x3 画像（各ピクセルに固有の B 値 1..6 を付与）
        // (0,0)=1, (1,0)=2
        // (0,1)=3, (1,1)=4
        // (0,2)=5, (1,2)=6
        var src = new byte[2 * 3 * 4];
        for (var i = 0; i < 6; i++) src[i * 4] = (byte)(i + 1);

        byte Px(byte[] buf, int w, int x, int y) => buf[(y * w + x) * 4];

        // 1: そのまま
        var o1 = WallpaperLayoutCalculator.ApplyExifOrientation(src, 2, 3, 1, out var w1, out var h1);
        Assert.Equal((2, 3), (w1, h1));
        Assert.Equal(1, Px(o1, w1, 0, 0));

        // 3: 180度回転 → (0,0) が 6、(1,2) が 1
        var o3 = WallpaperLayoutCalculator.ApplyExifOrientation(src, 2, 3, 3, out var w3, out var h3);
        Assert.Equal((2, 3), (w3, h3));
        Assert.Equal(6, Px(o3, w3, 0, 0));
        Assert.Equal(1, Px(o3, w3, 1, 2));

        // 6: 時計回り90度 → 3x2 になり、(0,0) が元(0,2)=5、(2,0) が元(0,0)=1、(0,1) が元(1,2)=6
        var o6 = WallpaperLayoutCalculator.ApplyExifOrientation(src, 2, 3, 6, out var w6, out var h6);
        Assert.Equal((3, 2), (w6, h6));
        Assert.Equal(5, Px(o6, w6, 0, 0));
        Assert.Equal(1, Px(o6, w6, 2, 0));
        Assert.Equal(6, Px(o6, w6, 0, 1));

        // 8: 反時計回り90度 → 3x2 になり、(0,0) が元(1,0)=2、(0,1) が元(0,0)=1
        var o8 = WallpaperLayoutCalculator.ApplyExifOrientation(src, 2, 3, 8, out var w8, out var h8);
        Assert.Equal((3, 2), (w8, h8));
        Assert.Equal(2, Px(o8, w8, 0, 0));
        Assert.Equal(1, Px(o8, w8, 0, 1));

        // 2(左右反転) / 4(上下反転) / 5 / 7 もサイズと代表点を確認
        var o2 = WallpaperLayoutCalculator.ApplyExifOrientation(src, 2, 3, 2, out var w2, out var h2);
        Assert.Equal((2, 3), (w2, h2));
        Assert.Equal(2, Px(o2, w2, 0, 0));
        var o4 = WallpaperLayoutCalculator.ApplyExifOrientation(src, 2, 3, 4, out var w4, out var h4);
        Assert.Equal((2, 3), (w4, h4));
        Assert.Equal(5, Px(o4, w4, 0, 0));
        var o5 = WallpaperLayoutCalculator.ApplyExifOrientation(src, 2, 3, 5, out var w5, out var h5);
        Assert.Equal((3, 2), (w5, h5));
        Assert.Equal(1, Px(o5, w5, 0, 0));
        Assert.Equal(3, Px(o5, w5, 1, 0));
        var o7 = WallpaperLayoutCalculator.ApplyExifOrientation(src, 2, 3, 7, out var w7, out var h7);
        Assert.Equal((3, 2), (w7, h7));
        Assert.Equal(6, Px(o7, w7, 0, 0));
    }

    [Fact]
    public void BuildCacheKey_Ignores_VirtualBounds_Unless_Span_Mode()
    {
        var bounds = new PixelRect(0, 0, 1920, 1080);
        var wa = new PixelRect(0, 0, 1920, 1040);
        var v1 = new PixelRect(0, 0, 1920, 1080);
        var v2 = new PixelRect(-1920, 0, 1920, 1080);

        var fill1 = WallpaperLayoutCalculator.BuildCacheKey("a.jpg", 10, 100, WallpaperPosition.Fill, 0, bounds, wa, v1);
        var fill2 = WallpaperLayoutCalculator.BuildCacheKey("a.jpg", 10, 100, WallpaperPosition.Fill, 0, bounds, wa, v2);
        Assert.Equal(fill1, fill2);

        var span1 = WallpaperLayoutCalculator.BuildCacheKey("a.jpg", 10, 100, WallpaperPosition.Span, 0, bounds, wa, v1);
        var span2 = WallpaperLayoutCalculator.BuildCacheKey("a.jpg", 10, 100, WallpaperPosition.Span, 0, bounds, wa, v2);
        Assert.NotEqual(span1, span2);

        var updatedFile = WallpaperLayoutCalculator.BuildCacheKey("a.jpg", 11, 100, WallpaperPosition.Fill, 0, bounds, wa, v1);
        Assert.NotEqual(fill1, updatedFile);
    }

    [Fact]
    public void ComputeDrawRects_Aligns_With_MonitorBounds_And_Crops_To_WorkArea_For_All_Six_Modes()
    {
        // 左タスクバー (幅 60px)・上タスクバー (高 40px) の作業領域
        var bounds = new PixelRect(0, 0, 1920, 1080);
        var wa = new PixelRect(60, 40, 1920, 1080);

        // Stretch: Bounds 全体に一致するので WorkArea 相対では (-60, -40, 1920, 1080)
        var stretch = Assert.Single(WallpaperLayoutCalculator.ComputeDrawRects(WallpaperPosition.Stretch, 800, 600, bounds, wa, bounds));
        Assert.Equal(new LayoutRect(-60, -40, 1920, 1080), stretch);

        // Center: 800x600 を 1920x1080 の中央 (560, 240) に置き、WorkArea 原点 (60, 40) を引く → (500, 200)
        var center = Assert.Single(WallpaperLayoutCalculator.ComputeDrawRects(WallpaperPosition.Center, 800, 600, bounds, wa, bounds));
        Assert.Equal(new LayoutRect(500, 200, 800, 600), center);

        // Fit: 1000x1000 を 1920x1080 に内接 → 1080x1080、Bounds 上 (420, 0) → WorkArea 上 (360, -40)
        var fit = Assert.Single(WallpaperLayoutCalculator.ComputeDrawRects(WallpaperPosition.Fit, 1000, 1000, bounds, wa, bounds));
        Assert.Equal(new LayoutRect(360, -40, 1080, 1080), fit);

        // Fill: 1000x1000 を 1920x1080 に外接 → 1920x1920。縦にはみ出す 840px は上を 1/3 だけ切るので Bounds 上 (0, -280) → WorkArea 上 (-60, -320)
        var fill = Assert.Single(WallpaperLayoutCalculator.ComputeDrawRects(WallpaperPosition.Fill, 1000, 1000, bounds, wa, bounds));
        Assert.Equal(new LayoutRect(-60, -320, 1920, 1920), fill);

        // Span: 負座標の左モニター (-1920..0) と右モニター (0..1920) を 3840x1080 画像で跨ぐ
        var virtualBounds = new PixelRect(-1920, 0, 1920, 1080);
        var leftWa = new PixelRect(-1920, 0, 0, 1040);
        var rightWa = new PixelRect(0, 0, 1920, 1040);
        var leftSpan = Assert.Single(WallpaperLayoutCalculator.ComputeDrawRects(WallpaperPosition.Span, 3840, 1080, new PixelRect(-1920, 0, 0, 1080), leftWa, virtualBounds));
        var rightSpan = Assert.Single(WallpaperLayoutCalculator.ComputeDrawRects(WallpaperPosition.Span, 3840, 1080, bounds, rightWa, virtualBounds));
        Assert.Equal(new LayoutRect(0, 0, 3840, 1080), leftSpan);
        Assert.Equal(new LayoutRect(-1920, 0, 3840, 1080), rightSpan);

        // Tile: 負座標 WorkArea (-500..0, 0..300) を 200x200 で隙間なく覆う
        var negWa = new PixelRect(-500, 0, 0, 300);
        var tiles = WallpaperLayoutCalculator.ComputeDrawRects(WallpaperPosition.Tile, 200, 200, negWa, negWa, negWa);
        Assert.Equal(6, tiles.Count); // X: -600,-400,-200 (3列) × Y: 0,200 (2行)
        Assert.Contains(new LayoutRect(-100, 0, 200, 200), tiles);
        Assert.Contains(new LayoutRect(300, 200, 200, 200), tiles);

        // 極小 1x1 タイルでも爆発せずフォールバックする
        var tinyTile = Assert.Single(WallpaperLayoutCalculator.ComputeDrawRects(WallpaperPosition.Tile, 1, 1, bounds, wa, bounds));
        Assert.Equal(new LayoutRect(0, 0, wa.Width, wa.Height), tinyTile);
    }

    /// <summary>Windows Server 2025 の 1024x768 で壁紙を実際に設定し、画面上の位置を測った値。</summary>
    [Theory]
    [InlineData(WallpaperPosition.Fill, 1000, 1000, 0, -85)]
    [InlineData(WallpaperPosition.Fill, 1080, 1920, 0, -351)]
    [InlineData(WallpaperPosition.Span, 1000, 1000, 0, -85)]
    [InlineData(WallpaperPosition.Fill, 1920, 1200, -102, 0)]
    [InlineData(WallpaperPosition.Fill, 2560, 1080, -398, 0)]
    [InlineData(WallpaperPosition.Fit, 1920, 1200, 0, 64)]
    [InlineData(WallpaperPosition.Center, 1920, 1200, -448, -216)]
    public void Wallpaper_Is_Placed_Where_Windows_Places_It(WallpaperPosition position, int imageW, int imageH, int x, int y)
    {
        var screen = new PixelRect(0, 0, 1024, 768);

        var placed = Assert.Single(WallpaperLayoutCalculator.ComputeDrawRects(position, imageW, imageH, screen, screen, screen));

        Assert.InRange(placed.X, x - 1, x + 1);
        Assert.InRange(placed.Y, y - 1, y + 1);
    }

    [Fact]
    public void WicDecoder_Decodes_Png_And_Extensionless_Files_Without_Locking_On_Windows()
    {
        if (!OperatingSystem.IsWindows()) return;

        // AppIconRenderer が生成するマルチ解像度 ICO の中から有効な PNG バイト列を抽出してテストする
        var ico = AppIconRenderer.BuildIcoBytes("cobalt", [32]);
        var imgSize = BitConverter.ToInt32(ico, 6 + 8);
        var imgOffset = BitConverter.ToInt32(ico, 6 + 12);
        var pngBytes = ico.AsSpan(imgOffset, imgSize).ToArray();

        var dir = Path.Combine(Path.GetTempPath(), $"liltspace_wic_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var name in new[] { "sample.png", "TranscodedWallpaper" })
            {
                var path = Path.Combine(dir, name);
                File.WriteAllBytes(path, pngBytes);
                var ok = Win32DesktopWallpaper.TryDecodeImageWithWic(path, out var w, out var h, out var pixels);
                Assert.True(ok, $"WIC failed to decode {name}");
                Assert.Equal(32, w);
                Assert.Equal(32, h);
                Assert.Equal(32 * 32 * 4, pixels.Length);
                Assert.Contains(pixels, b => b != 0);

                // デコード直後にファイルロックが残っていないことを確認
                File.Delete(path);
                Assert.False(File.Exists(path));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void QueryMonitorWallpaper_Does_Not_Throw_On_Windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var mon = new MonitorInfo(@"\\.\DISPLAY1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), IsPrimary: true);
        var desc = Win32DesktopWallpaper.QueryMonitorWallpaper(mon);
        Assert.InRange((int)desc.Position, 0, 5);
    }

    [Fact]
    public void Predefined_HkeyCurrentUser_Is_SignExtended_On_64Bit()
    {
        var expected = new nint(unchecked((int)0x80000001));
        Assert.Equal(expected, NativeMethods.HKEY_CURRENT_USER);
        Assert.Equal(expected, LiltSpace.App.PackageIdentity.HKEY_CURRENT_USER);
        if (IntPtr.Size == 8)
        {
            Assert.Equal(unchecked((long)0xFFFFFFFF80000001UL), NativeMethods.HKEY_CURRENT_USER.ToInt64());
            Assert.Equal(unchecked((long)0xFFFFFFFF80000001UL), LiltSpace.App.PackageIdentity.HKEY_CURRENT_USER.ToInt64());
        }
    }

    [Fact]
    public void WicDecoder_Applies_Exif_Orientation_And_Handles_Embedded_Thumbnail_On_Windows()
    {
        if (!OperatingSystem.IsWindows()) return;

        // 16x8 最小ベースライン JPEG に APP1 EXIF (Orientation=6: 右90度回転) と IFD1 埋め込み JPEG サムネイルを持たせる。
        // IWICBitmapFrameDecode::GetMetadataQueryReader (vtable[8]) が正しく呼ばれ、GetThumbnail (vtable[10]) を誤呼び出ししないことを検証する。
        var jpg = BuildMinimalGrayJpegWithExifOrientation6AndThumbnail(16, 8);
        var dir = Path.Combine(Path.GetTempPath(), $"liltspace_wic_exif_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "exif_orient6_thumb.jpg");
            File.WriteAllBytes(path, jpg);
            var ok = Win32DesktopWallpaper.TryDecodeImageWithWic(path, out var w, out var h, out var pixels);
            Assert.True(ok, "WIC failed to decode EXIF+thumbnail JPEG");
            // Orientation=6 (90° CW) により 16x8 → 8x16 へ回転される
            Assert.Equal(8, w);
            Assert.Equal(16, h);
            Assert.Equal(8 * 16 * 4, pixels.Length);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static byte[] BuildMinimalGrayJpeg(int width, int height, byte[]? app1 = null)
    {
        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]); // SOI
        if (app1 is not null) ms.Write(app1);

        // DQT (64 bytes of 16)
        ms.Write([0xFF, 0xDB, 0x00, 67, 0x00]);
        for (var i = 0; i < 64; i++) ms.WriteByte(16);

        // SOF0 (8-bit grayscale, 1 component)
        ms.Write([
            0xFF, 0xC0, 0x00, 11, 8,
            (byte)(height >> 8), (byte)(height & 0xFF),
            (byte)(width >> 8), (byte)(width & 0xFF),
            1, 1, 0x11, 0
        ]);

        // DHT DC table 0: code '0' -> diff category 0
        ms.Write([0xFF, 0xC4, 0x00, 20, 0x00, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x00]);
        // DHT AC table 0: code '0' -> EOB
        ms.Write([0xFF, 0xC4, 0x00, 20, 0x10, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x00]);

        // SOS
        ms.Write([0xFF, 0xDA, 0x00, 8, 1, 1, 0x00, 0, 63, 0]);

        // Entropy data: 2 zero bits per 8x8 MCU (DC=0, AC=EOB), pad remaining bits with 1
        var mcus = ((width + 7) / 8) * ((height + 7) / 8);
        var totalBits = mcus * 2;
        var nbytes = (totalBits + 7) / 8;
        var pad = nbytes * 8 - totalBits;
        ulong val = pad == 0 ? 0UL : ((1UL << pad) - 1UL);
        for (var i = nbytes - 1; i >= 0; i--)
        {
            ms.WriteByte((byte)((val >> (i * 8)) & 0xFF));
        }

        ms.Write([0xFF, 0xD9]); // EOI
        return ms.ToArray();
    }

    private static byte[] BuildMinimalGrayJpegWithExifOrientation6AndThumbnail(int width, int height)
    {
        var thumb = BuildMinimalGrayJpeg(8, 8);
        const uint ifd0Off = 8;
        const uint ifd1Off = 8 + 2 + 12 + 4;
        const uint thumbOff = ifd1Off + 2 + 24 + 4;

        using var tiff = new MemoryStream();
        using (var bw = new BinaryWriter(tiff, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            // Little-endian TIFF header
            bw.Write((byte)'I');
            bw.Write((byte)'I');
            bw.Write((ushort)42);
            bw.Write(ifd0Off);

            // IFD0: 1 entry (Orientation=6)
            bw.Write((ushort)1);
            bw.Write((ushort)0x0112); // Orientation
            bw.Write((ushort)3);      // SHORT
            bw.Write((uint)1);
            bw.Write((uint)6);        // 90° CW
            bw.Write(ifd1Off);

            // IFD1: embedded JPEG thumbnail
            bw.Write((ushort)2);
            bw.Write((ushort)0x0201); // JPEGInterchangeFormat
            bw.Write((ushort)4);      // LONG
            bw.Write((uint)1);
            bw.Write(thumbOff);
            bw.Write((ushort)0x0202); // JPEGInterchangeFormatLength
            bw.Write((ushort)4);      // LONG
            bw.Write((uint)1);
            bw.Write((uint)thumb.Length);
            bw.Write((uint)0);
            bw.Write(thumb);
        }

        var tiffBytes = tiff.ToArray();
        var payloadLen = 6 + tiffBytes.Length;
        var app1 = new byte[4 + payloadLen];
        app1[0] = 0xFF;
        app1[1] = 0xE1;
        app1[2] = (byte)((payloadLen + 2) >> 8);
        app1[3] = (byte)((payloadLen + 2) & 0xFF);
        System.Text.Encoding.ASCII.GetBytes("Exif\0\0", 0, 6, app1, 4);
        Buffer.BlockCopy(tiffBytes, 0, app1, 10, tiffBytes.Length);

        return BuildMinimalGrayJpeg(width, height, app1);
    }

    [Fact]
    public void GaussianBlurBgra32_Preserves_Constant_Color_And_Sets_Opaque_Alpha_Without_Edge_Darkening()
    {
        const int w = 64, h = 48;
        var buf = new byte[w * h * 4];
        for (var i = 0; i < buf.Length; i += 4)
        {
            buf[i] = 80;      // B
            buf[i + 1] = 160; // G
            buf[i + 2] = 220; // R
            buf[i + 3] = 0;   // GDI DIB の未設定アルファ (0) を模擬
        }

        WallpaperBlur.GaussianBlurBgra32(buf, w, h, radius: 6);

        for (var i = 0; i < buf.Length; i += 4)
        {
            Assert.Equal(80, buf[i]);
            Assert.Equal(160, buf[i + 1]);
            Assert.Equal(220, buf[i + 2]);
            Assert.Equal(255, buf[i + 3]);
        }
    }

    [Fact]
    public void GaussianBlurBgra32_Produces_Smooth_Monotonic_Transition_Across_Hard_Edge()
    {
        const int w = 64, h = 16;
        var buf = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var v = x < w / 2 ? (byte)0 : (byte)240;
                var idx = (y * w + x) * 4;
                buf[idx] = v;
                buf[idx + 1] = v;
                buf[idx + 2] = v;
                buf[idx + 3] = 255;
            }
        }

        WallpaperBlur.GaussianBlurBgra32(buf, w, h, radius: 6);

        var row = (h / 2) * w * 4;
        var values = Enumerable.Range(0, w).Select(x => (int)buf[row + x * 4]).ToArray();
        Assert.InRange(values[0], 0, 10);
        Assert.InRange(values[^1], 230, 240);
        // 境界付近が単調増加かつ滑らか（段差の急変がない）であること
        var maxStep = 0;
        for (var x = 1; x < w; x++)
        {
            Assert.True(values[x] >= values[x - 1], $"Non-monotonic at x={x}: {values[x - 1]} -> {values[x]}");
            maxStep = Math.Max(maxStep, values[x] - values[x - 1]);
        }
        Assert.InRange(maxStep, 1, 35);
    }

    [Fact]
    public void GaussianBlurBgra32_Handles_Tiny_And_Boundary_Dimensions()
    {
        var single = new byte[] { 10, 20, 30, 0 };
        WallpaperBlur.GaussianBlurBgra32(single, 1, 1, radius: 5);
        Assert.Equal([10, 20, 30, 255], single);

        var strip = new byte[8 * 4];
        for (var i = 0; i < strip.Length; i += 4) { strip[i] = 100; strip[i + 1] = 100; strip[i + 2] = 100; }
        WallpaperBlur.GaussianBlurBgra32(strip, 8, 1, radius: 12);
        Assert.All(Enumerable.Range(0, 8), i => Assert.Equal(255, strip[i * 4 + 3]));
    }

    [Theory]
    [InlineData(1920, 1040, 249, 135)]
    [InlineData(3840, 2120, 245, 135)]
    [InlineData(1080, 1880, 78, 135)]
    [InlineData(300, 2, 300, 2)]
    public void Blur_Works_On_A_Picture_Of_Fixed_Height(int w, int h, int smallW, int smallH) =>
        Assert.Equal((smallW, smallH), WallpaperBlur.WorkingSize(w, h));

    [Fact]
    public unsafe void Enlarging_Keeps_Flat_Colours_Exact_And_Spreads_Gradients_Without_Bands()
    {
        const int sw = 5, sh = 4, w = 400, h = 160;
        var flat = new byte[sw * sh * 4];
        for (var i = 0; i < flat.Length; i += 4) (flat[i], flat[i + 1], flat[i + 2]) = (37, 0, 255);
        var big = new byte[w * h * 4];
        fixed (byte* dst = big) WallpaperBlur.Enlarge(flat, sw, sh, (nint)dst, w, h);
        for (var i = 0; i < big.Length; i += 4) Assert.Equal((37, 0, 255, 255), ((int)big[i], (int)big[i + 1], (int)big[i + 2], (int)big[i + 3]));

        // 左 20 → 右 22 の、2 段しかない淡い傾き。同じ値が帯になって続かず、平均は傾きに沿う
        var ramp = new byte[sw * sh * 4];
        for (var y = 0; y < sh; y++)
            for (var x = 0; x < sw; x++) ramp[(y * sw + x) * 4] = (byte)(x < 2 ? 20 : x == 2 ? 21 : 22);
        fixed (byte* dst = big) WallpaperBlur.Enlarge(ramp, sw, sh, (nint)dst, w, h);
        double Mean(int x) => Enumerable.Range(0, h).Average(y => big[(y * w + x) * 4]);
        Assert.InRange(Mean(160), 20.3, 20.7);
        Assert.InRange(Mean(200), 20.8, 21.2);
        Assert.InRange(Mean(240), 21.3, 21.7);
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(100, false)]
    [InlineData(186, true)]
    [InlineData(250, true)]
    public unsafe void Veil_Darkens_Only_Wallpapers_Too_Bright_For_White_Text(byte level, bool darker)
    {
        const uint veil = 0x6B0C1018;
        const int w = 96, h = 54;
        var pixels = new uint[w * h];
        Array.Fill(pixels, 0xFF000000u | (uint)(level << 16 | level << 8 | level));

        uint result;
        fixed (uint* bits = pixels) result = WallpaperBlur.ReadableVeil((nint)bits, w, h, veil);

        Assert.Equal(veil & 0xFFFFFF, result & 0xFFFFFF);
        Assert.Equal(darker, result >> 24 > veil >> 24);
        var alpha = (result >> 24) / 255.0;
        Assert.InRange(level * (1 - alpha) + 0x10 * alpha, 0, 105);
    }
}
