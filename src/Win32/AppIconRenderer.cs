using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace LiltSpace.Win32;

/// <summary>
/// 案 W2 マット 3 本ウェーブアイコンの動的 RGBA 描画・PNG-in-ICO 生成・Win32 HICON 生成（Python v1.4.1 完全準拠）。
/// 白光沢・暗い縁取りを排した完全透過マット仕上げ。16px 実寸で各バー 4px 幅・バー間 1px 完全透過。
/// </summary>
public static unsafe class AppIconRenderer
{
    public static readonly int[] DefaultIcoSizes = [16, 24, 32, 48, 64, 128];
    public static readonly int[] EmbeddedIcoSizes = [16, 24, 32, 48, 64, 256];

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : (c >> 1);
            }
            table[n] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data, uint seed = 0xFFFFFFFFu)
    {
        var c = seed;
        foreach (var b in data)
        {
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        }
        return c ^ 0xFFFFFFFFu;
    }

    private static double SdfRoundedRect(double px, double py, double x, double y, double w, double h, double r)
    {
        var cx = x + w * 0.5;
        var cy = y + h * 0.5;
        var dx = Math.Abs(px - cx) - (w * 0.5 - r);
        var dy = Math.Abs(py - cy) - (h * 0.5 - r);
        var outside = Math.Sqrt(Math.Max(dx, 0.0) * Math.Max(dx, 0.0) + Math.Max(dy, 0.0) * Math.Max(dy, 0.0));
        var inside = Math.Min(Math.Max(dx, dy), 0.0);
        return outside + inside - r;
    }

    private static (double r, double g, double b, double a) Sample(double u, double v, ThemeSpec th)
    {
        ReadOnlySpan<(double x, double y, double w, double h, double r, IconBand band)> bars =
        [
            (2.0, 9.0, 8.0, 19.0, 4.0, th.IconLeft),
            (12.0, 3.0, 8.0, 24.0, 4.0, th.IconCenter),
            (22.0, 6.0, 8.0, 19.0, 4.0, th.IconRight),
        ];

        for (var i = 0; i < bars.Length; i++)
        {
            var b = bars[i];
            if (u < b.x || u > b.x + b.w || v < b.y || v > b.y + b.h) continue;
            var d = SdfRoundedRect(u, v, b.x, b.y, b.w, b.h, b.r);
            if (d > 0.0) continue;

            // 案 W2 マット仕上げ: 上端→下端の穏やかな線形グラデーションのみ（白光沢・暗縁取りなし）
            var t = Math.Clamp((v - b.y) / b.h, 0.0, 1.0);
            var c0 = b.band.Top;
            var c1 = b.band.Bottom;
            return (
                c0.R + (c1.R - c0.R) * t,
                c0.G + (c1.G - c0.G) * t,
                c0.B + (c1.B - c0.B) * t,
                1.0
            );
        }
        return (0, 0, 0, 0);
    }

    public static byte[] RenderRgba(int size = 32, int supersample = 4, string? themeId = null)
    {
        var th = ThemeCatalog.Get(themeId);
        var ss = Math.Max(1, supersample);
        var invSs2 = 1.0 / (ss * ss);
        var rgba = new byte[size * size * 4];
        var idx = 0;
        for (var py = 0; py < size; py++)
        {
            for (var px = 0; px < size; px++)
            {
                double ar = 0, ag = 0, ab = 0, aa = 0;
                for (var sy = 0; sy < ss; sy++)
                {
                    var v = ((py + (sy + 0.5) / ss) / size) * 32.0;
                    for (var sx = 0; sx < ss; sx++)
                    {
                        var u = ((px + (sx + 0.5) / ss) / size) * 32.0;
                        var (r, g, b, a) = Sample(u, v, th);
                        ar += r * a;
                        ag += g * a;
                        ab += b * a;
                        aa += a;
                    }
                }
                var alpha = aa * invSs2;
                if (alpha > 1e-6)
                {
                    rgba[idx] = (byte)Math.Clamp((int)Math.Round((ar * invSs2) / alpha), 0, 255);
                    rgba[idx + 1] = (byte)Math.Clamp((int)Math.Round((ag * invSs2) / alpha), 0, 255);
                    rgba[idx + 2] = (byte)Math.Clamp((int)Math.Round((ab * invSs2) / alpha), 0, 255);
                    rgba[idx + 3] = (byte)Math.Clamp((int)Math.Round(alpha * 255.0), 0, 255);
                }
                idx += 4;
            }
        }
        return rgba;
    }

    /// <summary>RGBA バッファから標準 32bpp RGBA PNG バイト列を生成する（外部ライブラリ不要）。</summary>
    public static byte[] EncodeRgbaToPng(byte[] rgba, int width, int height)
    {
        using var ms = new MemoryStream();
        ReadOnlySpan<byte> sig = [137, 80, 78, 71, 13, 10, 26, 10];
        ms.Write(sig);

        // IHDR
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WritePngChunk(ms, "IHDR"u8, ihdr);

        // IDAT (filter=0 per scanline)
        byte[] compressed;
        using (var compMs = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compMs, CompressionLevel.Optimal, leaveOpen: true))
            {
                var rowBytes = width * 4;
                for (var y = 0; y < height; y++)
                {
                    zlib.WriteByte(0);
                    zlib.Write(rgba, y * rowBytes, rowBytes);
                }
            }
            compressed = compMs.ToArray();
        }
        WritePngChunk(ms, "IDAT"u8, compressed);
        WritePngChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        stream.Write(lenBuf);
        stream.Write(type);
        stream.Write(data);

        var combined = new byte[4 + data.Length];
        type.CopyTo(combined);
        data.CopyTo(combined.AsSpan(4));
        var crc = ComputeCrc32(combined);
        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
        stream.Write(crcBuf);
    }

    /// <summary>マルチ解像度 PNG-in-ICO（32bpp RGBA）バイト列を生成する。</summary>
    public static byte[] BuildIcoBytes(string? themeId = null, IReadOnlyList<int>? sizes = null)
    {
        var list = sizes ?? DefaultIcoSizes;
        var pngs = new List<(int Size, byte[] Data)>(list.Count);
        foreach (var sz in list)
        {
            var ss = sz >= 128 ? 2 : 4;
            var rgba = RenderRgba(sz, ss, themeId);
            pngs.Add((sz, EncodeRgbaToPng(rgba, sz, sz)));
        }

        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(header[0..2], 0); // reserved
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..4], 1); // type = icon
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..6], (ushort)pngs.Count);
        ms.Write(header);

        var offset = 6 + pngs.Count * 16;
        Span<byte> entry = stackalloc byte[16];
        foreach (var (sz, data) in pngs)
        {
            entry.Clear();
            entry[0] = sz >= 256 ? (byte)0 : (byte)sz;
            entry[1] = sz >= 256 ? (byte)0 : (byte)sz;
            entry[2] = 0; // colors
            entry[3] = 0; // reserved
            BinaryPrimitives.WriteUInt16LittleEndian(entry[4..6], 1);  // planes
            BinaryPrimitives.WriteUInt16LittleEndian(entry[6..8], 32); // bpp
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..12], (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[12..16], (uint)offset);
            ms.Write(entry);
            offset += data.Length;
        }

        foreach (var (_, data) in pngs)
        {
            ms.Write(data);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// テーマ別アイコン（app-&lt;theme&gt;.ico）と互換用（app.ico）を原子的に書き出す。
    /// 書き出せたテーマ別 .ico のパスを返す（失敗時は null）。
    /// </summary>
    public static string? WriteThemeIcons(string dataDir, string? themeId = null)
    {
        var canonical = ThemeCatalog.Normalize(themeId);
        var themedPath = Path.Combine(dataDir, $"app-{canonical}.ico");
        var compatPath = Path.Combine(dataDir, "app.ico");
        try
        {
            Directory.CreateDirectory(dataDir);
            var bytes = BuildIcoBytes(canonical, DefaultIcoSizes);
            WriteAtomicBytes(themedPath, bytes);
            try { WriteAtomicBytes(compatPath, bytes); } catch { }
            return themedPath;
        }
        catch
        {
            return File.Exists(themedPath) ? themedPath : (File.Exists(compatPath) ? compatPath : null);
        }
    }

    private static void WriteAtomicBytes(string path, byte[] data)
    {
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(data, 0, data.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    public static nint CreateWin32HIcon(int size = 0, string? themeId = null)
    {
        var iconSize = size;
        if (iconSize <= 0)
        {
            var sm = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSMICON);
            iconSize = Math.Clamp(sm > 0 ? sm : 32, 16, 64);
        }

        var rgba = RenderRgba(iconSize, 4, themeId);
        var bgra = new byte[rgba.Length];
        for (var i = 0; i < rgba.Length; i += 4)
        {
            bgra[i] = rgba[i + 2];
            bgra[i + 1] = rgba[i + 1];
            bgra[i + 2] = rgba[i];
            bgra[i + 3] = rgba[i + 3];
        }

        var screenDc = NativeMethods.GetDC(0);
        if (screenDc == 0) return 0;

        nint colorBmp = 0;
        nint maskBmp = 0;
        try
        {
            var bmi = new NativeMethods.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = iconSize;
            bmi.bmiHeader.biHeight = -iconSize;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = NativeMethods.BI_RGB;

            colorBmp = NativeMethods.CreateDIBSection(screenDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out var bits, 0, 0);
            if (colorBmp == 0 || bits == 0) return 0;
            Marshal.Copy(bgra, 0, bits, bgra.Length);

            var maskStride = ((iconSize + 15) / 16) * 2;
            var maskRaw = new byte[maskStride * iconSize];
            for (var py = 0; py < iconSize; py++)
            {
                for (var px = 0; px < iconSize; px++)
                {
                    if (rgba[(py * iconSize + px) * 4 + 3] == 0)
                    {
                        maskRaw[py * maskStride + (px >> 3)] |= (byte)(0x80 >> (px & 7));
                    }
                }
            }
            fixed (byte* pMask = maskRaw)
            {
                maskBmp = NativeMethods.CreateBitmap(iconSize, iconSize, 1, 1, (nint)pMask);
            }
            if (maskBmp == 0) return 0;

            var info = new NativeMethods.ICONINFO
            {
                fIcon = true,
                hbmColor = colorBmp,
                hbmMask = maskBmp,
            };
            return NativeMethods.CreateIconIndirect(ref info);
        }
        finally
        {
            if (maskBmp != 0) NativeMethods.DeleteObject(maskBmp);
            if (colorBmp != 0) NativeMethods.DeleteObject(colorBmp);
            NativeMethods.ReleaseDC(0, screenDc);
        }
    }
}
