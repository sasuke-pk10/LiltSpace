namespace LiltSpace.Win32;

/// <summary>GDI+ 共通描画ヘルパー（全ハンドルを try/finally で厳密解放）。</summary>
internal static class GdiPlusHelper
{
    public const int SfFlagNoWrap = 0x00001000;
    public const int SfFlagLineLimit = 0x00002000;
    public const int TrimEllipsisChar = 3;

    public static bool AddRoundedRect(nint path, float x, float y, float w, float h, float r)
    {
        if (w <= 0f || h <= 0f) return false;
        var rad = Math.Max(0f, Math.Min(r, Math.Min(w * 0.5f, h * 0.5f)));
        if (rad <= 0.01f)
        {
            NativeMethods.GdipAddPathRectangle(path, x, y, w, h);
            return true;
        }
        var d = rad * 2f;
        NativeMethods.GdipAddPathArc(path, x, y, d, d, 180f, 90f);
        NativeMethods.GdipAddPathArc(path, x + w - d, y, d, d, 270f, 90f);
        NativeMethods.GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0f, 90f);
        NativeMethods.GdipAddPathArc(path, x, y + h - d, d, d, 90f, 90f);
        NativeMethods.GdipClosePathFigure(path);
        return true;
    }

    public static void DrawRoundedBox(
        nint graphics, float x, float y, float w, float h, float radius,
        uint fillArgb, uint borderArgb = 0, float borderWidth = 1f)
    {
        if (w <= 0f || h <= 0f) return;
        nint path = 0, brush = 0, pen = 0;
        try
        {
            NativeMethods.GdipCreatePath(0, out path);
            if (path == 0 || !AddRoundedRect(path, x, y, w, h, radius)) return;
            if (fillArgb != 0)
            {
                NativeMethods.GdipCreateSolidFill(fillArgb, out brush);
                if (brush != 0) NativeMethods.GdipFillPath(graphics, brush, path);
            }
            if (borderArgb != 0)
            {
                NativeMethods.GdipCreatePen1(borderArgb, borderWidth, 2, out pen);
                if (pen != 0) NativeMethods.GdipDrawPath(graphics, pen, path);
            }
        }
        finally
        {
            if (pen != 0) NativeMethods.GdipDeletePen(pen);
            if (brush != 0) NativeMethods.GdipDeleteBrush(brush);
            if (path != 0) NativeMethods.GdipDeletePath(path);
        }
    }

    public static void DrawRoundedBox(
        nint graphics, LayoutRect r, float radius, uint fillArgb, uint borderArgb = 0, float borderWidth = 1f) =>
        DrawRoundedBox(graphics, r.X, r.Y, r.Width, r.Height, radius, fillArgb, borderArgb, borderWidth);

    public static unsafe void DrawRoundedBoxDashed(
        nint graphics, float x, float y, float w, float h, float radius,
        uint fillArgb, uint borderArgb, float borderWidth = 1.5f)
    {
        if (w <= 0f || h <= 0f) return;
        nint path = 0, brush = 0, pen = 0;
        try
        {
            NativeMethods.GdipCreatePath(0, out path);
            if (path == 0 || !AddRoundedRect(path, x, y, w, h, radius)) return;
            if (fillArgb != 0)
            {
                NativeMethods.GdipCreateSolidFill(fillArgb, out brush);
                if (brush != 0) NativeMethods.GdipFillPath(graphics, brush, path);
            }
            if (borderArgb != 0)
            {
                NativeMethods.GdipCreatePen1(borderArgb, borderWidth, 2, out pen);
                if (pen != 0)
                {
                    float* pattern = stackalloc float[2];
                    pattern[0] = 4.0f;
                    pattern[1] = 3.0f;
                    NativeMethods.GdipSetPenDashArray(pen, pattern, 2);
                    NativeMethods.GdipDrawPath(graphics, pen, path);
                }
            }
        }
        finally
        {
            if (pen != 0) NativeMethods.GdipDeletePen(pen);
            if (brush != 0) NativeMethods.GdipDeleteBrush(brush);
            if (path != 0) NativeMethods.GdipDeletePath(path);
        }
    }

    /// <summary>Python v1.4.1 と完全同一の 32 単位比率によるマット 3 本ウェーブミニアイコン描画。</summary>
    public static void DrawMiniWaveIcon(nint graphics, float x, float y, float size, ThemeSpec theme)
    {
        var k = size / 32.0f;
        var r = 4.0f * k;
        DrawRoundedBox(graphics, x + 2.0f * k, y + 9.0f * k, 8.0f * k, 19.0f * k, r, ThemeCatalog.RgbToArgb(theme.IconLeft.Top));
        DrawRoundedBox(graphics, x + 12.0f * k, y + 3.0f * k, 8.0f * k, 24.0f * k, r, ThemeCatalog.RgbToArgb(theme.IconCenter.Top));
        DrawRoundedBox(graphics, x + 22.0f * k, y + 6.0f * k, 8.0f * k, 19.0f * k, r, ThemeCatalog.RgbToArgb(theme.IconRight.Top));
    }

    public static void DrawLine(nint graphics, float x1, float y1, float x2, float y2, uint argb, float width = 1.5f)
    {
        nint pen = 0;
        try
        {
            NativeMethods.GdipCreatePen1(argb, width, 2, out pen);
            if (pen != 0) NativeMethods.GdipDrawLine(graphics, pen, x1, y1, x2, y2);
        }
        finally
        {
            if (pen != 0) NativeMethods.GdipDeletePen(pen);
        }
    }

    public static void DrawArrow(nint graphics, float cx, float cy, float half, int direction, uint argb, float scale)
    {
        var head = half * 0.72f;
        var sw = Math.Max(1.3f, 1.6f * scale);
        var xStart = cx - half * direction;
        var xTip = cx + half * direction;
        DrawLine(graphics, xStart, cy, xTip, cy, argb, sw);
        DrawLine(graphics, xTip - head * direction, cy - head, xTip, cy, argb, sw);
        DrawLine(graphics, xTip - head * direction, cy + head, xTip, cy, argb, sw);
    }

    public static void DrawChevron(nint graphics, float cx, float cy, float size, int direction, uint argb, float scale)
    {
        var sw = Math.Max(1.4f, 1.8f * scale);
        var xBack = cx - size * 0.45f * direction;
        var xTip = cx + size * 0.45f * direction;
        DrawLine(graphics, xBack, cy - size, xTip, cy, argb, sw);
        DrawLine(graphics, xBack, cy + size, xTip, cy, argb, sw);
    }

    public static nint CreateUiFontFamily()
    {
        if (NativeMethods.GdipCreateFontFamilyFromName("Yu Gothic UI", 0, out var fam) == 0 && fam != 0) return fam;
        if (NativeMethods.GdipCreateFontFamilyFromName("Segoe UI", 0, out fam) == 0 && fam != 0) return fam;
        NativeMethods.GdipGetGenericFontFamilySansSerif(out fam);
        return fam;
    }

    public static void DrawText(
        nint graphics, nint family, string text, LayoutRect rect, float sizePx, uint argb,
        bool bold = false, int align = 0, int lineAlign = 1, bool singleLine = true)
    {
        if (rect.Width <= 2 || rect.Height <= 2 || string.IsNullOrEmpty(text) || family == 0) return;
        nint font = 0, fmt = 0, brush = 0;
        try
        {
            NativeMethods.GdipCreateFont(family, sizePx, bold ? 1 : 0, 2, out font);
            NativeMethods.GdipCreateStringFormat(0, 0, out fmt);
            if (font == 0 || fmt == 0) return;
            NativeMethods.GdipSetStringFormatAlign(fmt, align);
            NativeMethods.GdipSetStringFormatLineAlign(fmt, lineAlign);
            NativeMethods.GdipSetStringFormatFlags(fmt, singleLine ? SfFlagNoWrap : SfFlagLineLimit);
            NativeMethods.GdipSetStringFormatTrimming(fmt, TrimEllipsisChar);
            NativeMethods.GdipCreateSolidFill(argb, out brush);
            if (brush == 0) return;
            var rf = new NativeMethods.RectF(rect.X, rect.Y, rect.Width, rect.Height);
            NativeMethods.GdipDrawString(graphics, text, -1, font, ref rf, fmt, brush);
        }
        finally
        {
            if (brush != 0) NativeMethods.GdipDeleteBrush(brush);
            if (fmt != 0) NativeMethods.GdipDeleteStringFormat(fmt);
            if (font != 0) NativeMethods.GdipDeleteFont(font);
        }
    }

    public static bool DrawRoundedDibThumbnail(
        nint graphics, LayoutRect container, nint bitsPtr, int srcW, int srcH, float radius)
    {
        if (container.Width <= 0 || container.Height <= 0 || bitsPtr == 0 || srcW <= 0 || srcH <= 0) return false;
        var dst = OverviewLayoutCalculator.FitThumbnailRect(container, srcW, srcH);
        nint img = 0, clipPath = 0;
        var clipped = false;
        try
        {
            if (NativeMethods.GdipCreateBitmapFromScan0(srcW, srcH, srcW * 4, NativeMethods.PIXEL_FORMAT_32BPP_RGB, bitsPtr, out img) != 0 || img == 0)
            {
                return false;
            }
            NativeMethods.GdipCreatePath(0, out clipPath);
            if (clipPath == 0 || !AddRoundedRect(clipPath, dst.X, dst.Y, dst.Width, dst.Height, radius)) return false;
            NativeMethods.GdipSetClipPath(graphics, clipPath, 0);
            clipped = true;
            NativeMethods.GdipSetInterpolationMode(graphics, NativeMethods.INTERPOLATION_HIGH_QUALITY_BICUBIC);
            return NativeMethods.GdipDrawImageRectI(graphics, img, dst.X, dst.Y, dst.Width, dst.Height) == 0;
        }
        finally
        {
            if (clipped) NativeMethods.GdipResetClip(graphics);
            if (clipPath != 0) NativeMethods.GdipDeletePath(clipPath);
            if (img != 0) NativeMethods.GdipDisposeImage(img);
        }
    }

    /// <summary>角丸矩形いっぱいにアスペクト比を維持してカバー描画する（スペース小窓の壁紙下地用）。</summary>
    public static bool DrawRoundedDibCover(
        nint graphics, LayoutRect container, nint bitsPtr, int srcW, int srcH, float radius,
        uint borderArgb = 0, float borderWidth = 1f)
    {
        if (container.Width <= 0 || container.Height <= 0 || bitsPtr == 0 || srcW <= 0 || srcH <= 0) return false;
        var scale = Math.Max(container.Width / (double)srcW, container.Height / (double)srcH);
        var dw = Math.Max(container.Width, (int)Math.Round(srcW * scale));
        var dh = Math.Max(container.Height, (int)Math.Round(srcH * scale));
        var dx = container.X + (container.Width - dw) / 2;
        var dy = container.Y + (container.Height - dh) / 2;

        nint img = 0, clipPath = 0;
        var clipped = false;
        try
        {
            if (NativeMethods.GdipCreateBitmapFromScan0(srcW, srcH, srcW * 4, NativeMethods.PIXEL_FORMAT_32BPP_RGB, bitsPtr, out img) != 0 || img == 0)
            {
                return false;
            }
            NativeMethods.GdipCreatePath(0, out clipPath);
            if (clipPath == 0 || !AddRoundedRect(clipPath, container.X, container.Y, container.Width, container.Height, radius)) return false;
            NativeMethods.GdipSetClipPath(graphics, clipPath, 0);
            clipped = true;
            NativeMethods.GdipSetInterpolationMode(graphics, NativeMethods.INTERPOLATION_HIGH_QUALITY_BICUBIC);
            if (NativeMethods.GdipDrawImageRectI(graphics, img, dx, dy, dw, dh) != 0) return false;
        }
        finally
        {
            if (clipped) NativeMethods.GdipResetClip(graphics);
            if (clipPath != 0) NativeMethods.GdipDeletePath(clipPath);
            if (img != 0) NativeMethods.GdipDisposeImage(img);
        }
        if (borderArgb != 0)
        {
            DrawRoundedBox(graphics, container, radius, 0, borderArgb, borderWidth);
        }
        return true;
    }
}
