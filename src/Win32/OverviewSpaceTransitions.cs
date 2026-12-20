using System.Diagnostics;

namespace LiltSpace.Win32;

/// <summary>一覧表示中のスペース切替（横スライド）と、カードから広げて閉じる動き・閉じる前のクロスフェード下地の撮り直し。</summary>
internal sealed partial class Win32MonitorOverviewOverlay
{
    /// <summary>上部バーより下の、1 つのスペースの見た目。</summary>
    private sealed class SpaceFace
    {
        public nint Dc, Bmp, OldBmp;

        /// <summary>行き先でなくなった面が持ち続けるライブサムネイル。行き先の面は _thumbs を使う。</summary>
        public readonly List<FaceThumb> Thumbs = [];
    }

    private readonly record struct FaceThumb(nint Thumb, LayoutRect Dest, int SourceWidth, int SourceHeight);

    private OverviewSpaceSlide? _spaceSlide;
    private readonly Dictionary<int, SpaceFace> _spaceFaces = [];
    private SpaceFace? _outgoingFace;
    private int _faceTop;
    private double _shownCamera;
    private bool _redrawAfterSlide;
    private nint _hintDc, _hintBmp, _hintOldBmp;
    private LayoutRect _hintRect;

    private string SpaceSlideClockKey => $"overview_space_pan_{GetHashCode():x}";
    private string SpaceSlideFailsafeTimer => $"overview_space_pan_failsafe_{GetHashCode():x}";

    private static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    /// <summary>同じモニターのまま表示中のスペースが変わるなら、その向き（+1 / -1）。横スライドしないなら 0。</summary>
    private int SpaceSlideDirection(OverviewState next)
    {
        if (_state is null || _layout is null || _hwnd == 0 || _bufDc == 0) return 0;
        if (_animating || IsInteracting) return 0;
        if (_state.Monitor.Id != next.Monitor.Id || _state.Monitor.WorkArea != next.Monitor.WorkArea) return 0;
        var top = _layout.TopBarRect.Bottom;
        if (top <= 0 || top >= next.Monitor.WorkArea.Height - 1) return 0;

        var from = _state.Spaces.FirstOrDefault(s => s.IsActive);
        var to = next.Spaces.FirstOrDefault(s => s.IsActive);
        if (from is null || to is null || from.SpaceId == to.SpaceId) return 0;
        // 追加したばかりのスペースへ移るときは、バーの新カードの出現アニメを見せるため横スライドしない
        if (_state.Spaces.All(s => s.SpaceId != to.SpaceId)) return 0;
        var fromNow = next.Spaces.FirstOrDefault(s => s.SpaceId == from.SpaceId);
        return fromNow is null ? 0 : Math.Sign(to.Index - fromNow.Index);
    }

    /// <summary>状態を差し替える前に呼ぶ。今の面を切替元として残し、そのライブサムネイルも引き取る。</summary>
    private void PrepareOutgoingSpaceFace()
    {
        if (_spaceSlide is not null)
        {
            if (_spaceFaces.TryGetValue(_spaceSlide.TargetSlot, out var current)) AdoptLiveThumbnails(current, DrawHiddenWindows(current));
            return;
        }
        FreeOutgoingFace();
        _hover = new HitTarget("background", 0);
        var face = RenderSpaceFace();
        if (face is null) return;
        AdoptLiveThumbnails(face, DrawHiddenWindows(face));
        _outgoingFace = face;
    }

    /// <summary>
    /// 隠し方が「タスクバーからも隠す」だと、切替元の窓は切替の時点で非表示になり、ライブサムネイルが空になる。
    /// そうなった窓は、スペースの画面の記録から窓の範囲を切り出して面に描く。返すのはライブサムネイルを使わない窓。
    /// </summary>
    private HashSet<long> DrawHiddenWindows(SpaceFace face)
    {
        var hidden = new HashSet<long>();
        if (_layout is null || _state is null) return hidden;
        foreach (var card in _layout.WindowCards)
        {
            if (_thumbs.ContainsKey(card.Hwnd) && !NativeMethods.IsWindowVisible(new nint(card.Hwnd))) hidden.Add(card.Hwnd);
        }
        if (hidden.Count == 0) return hidden;

        var space = _state.Spaces.FirstOrDefault(s => s.IsActive);
        if (space is null) return hidden;
        var wa = _state.Monitor.WorkArea;
        var handles = space.WindowHandles ?? _state.Windows.Select(w => w.Hwnd).ToList();
        var imageDc = _cache.GetFreshFullDc(space.SpaceId, _state.Monitor.Id, wa, handles);
        int imageW = wa.Width, imageH = wa.Height;
        nint smallDc = 0, smallBmp = 0, smallOld = 0;
        try
        {
            // 等倍の記録がなければ（一覧の中で切り替えると縮小版だけになる）、縮小版から切り出す。
            // 縮小版は一覧の表示中に撮るので、一覧が撮影から除外できていないと一覧そのものが写っている。
            if (imageDc == 0 && _excludedFromCapture && _cache.GetFreshThumbnail(space.SpaceId, _state.Monitor.Id, wa, handles) is { } small)
            {
                var sdc = NativeMethods.GetDC(0);
                if (sdc != 0)
                {
                    try
                    {
                        if (AllocDibSurface(sdc, small.Width, small.Height, out smallDc, out smallBmp, out smallOld))
                        {
                            DrawDibStretched(smallDc, small.Width, small.Height, small);
                            (imageDc, imageW, imageH) = (smallDc, small.Width, small.Height);
                        }
                    }
                    finally
                    {
                        NativeMethods.ReleaseDC(0, sdc);
                    }
                }
            }
            if (imageDc == 0) return hidden;

            NativeMethods.SetStretchBltMode(face.Dc, NativeMethods.HALFTONE);
            NativeMethods.SetBrushOrgEx(face.Dc, 0, 0, 0);
            double sx = imageW / (double)wa.Width, sy = imageH / (double)wa.Height;
            foreach (var card in _layout.WindowCards)
            {
                if (!hidden.Contains(card.Hwnd)) continue;
                var win = _state.Windows.FirstOrDefault(w => w.Hwnd == card.Hwnd);
                if (win is null || win.IsMinimized || win.ScreenRect is not { Width: > 0, Height: > 0 } r) continue;
                var fit = FitForThumbnail(card.Hwnd, card.ThumbRect);
                var inWorkArea = new LayoutRect(r.Left - wa.Left, r.Top - wa.Top, r.Width, r.Height);
                if (ThumbnailClip.Clip(inWorkArea, fit.Width, fit.Height, new LayoutRect(0, 0, wa.Width, wa.Height)) is not { } clip) continue;
                var (crop, part) = clip;
                var x0 = (int)Math.Round(crop.X * sx);
                var y0 = (int)Math.Round(crop.Y * sy);
                var cw = Math.Max(1, (int)Math.Round(crop.Right * sx) - x0);
                var ch = Math.Max(1, (int)Math.Round(crop.Bottom * sy) - y0);
                NativeMethods.StretchBlt(face.Dc, fit.X + part.X, fit.Y + part.Y - _faceTop, part.Width, part.Height,
                    imageDc, x0, y0, cw, ch, NativeMethods.SRCCOPY);
            }
            return hidden;
        }
        finally
        {
            if (smallDc != 0 && smallOld != 0) NativeMethods.SelectObject(smallDc, smallOld);
            if (smallBmp != 0) NativeMethods.DeleteObject(smallBmp);
            if (smallDc != 0) NativeMethods.DeleteDC(smallDc);
        }
    }

    /// <summary>状態を差し替え、新しいサムネイルを登録したあとに呼ぶ。始められなければ false。</summary>
    private bool StartSpaceSlide(int direction)
    {
        if (_layout is null || _state is null || _bufW <= 0) return false;
        var chaining = _spaceSlide is not null;
        if (!chaining && _outgoingFace is null) return false;
        if (_layout.TopBarRect.Bottom != _faceTop) return false;

        // バーは毎フレーム _bufDc から写すので、バー内の出現アニメは最終形で止める
        StopAppearAnimation();
        var face = RenderSpaceFace();
        if (face is null) return false;
        RenderHintLayer();
        BlendHintLayer(_bufDc);

        var nowMs = NowMs();
        if (_spaceSlide is null)
        {
            _spaceSlide = new OverviewSpaceSlide(_bufW, SpaceGutter.Width(_layout.DpiScale), direction, nowMs);
            _spaceFaces[0] = _outgoingFace!;
            _outgoingFace = null;
            _shownCamera = 0;
        }
        else
        {
            _spaceSlide.Retarget(direction, nowMs, _shownCamera);
        }

        var slot = _spaceSlide.TargetSlot;
        if (_spaceFaces.Remove(slot, out var replaced)) FreeSpaceFace(replaced);
        _spaceFaces[slot] = face;
        var (min, max) = _spaceSlide.ReachableSlots(nowMs);
        foreach (var gone in _spaceFaces.Keys.Where(k => k < min || k > max).ToList())
        {
            FreeSpaceFace(_spaceFaces[gone]);
            _spaceFaces.Remove(gone);
        }

        _redrawAfterSlide = false;
        PresentSpaceSlideFrame(_shownCamera);
        _scheduler.SetOnce(SpaceSlideFailsafeTimer, OverviewSpaceSlide.DurationMs + 400, () => FinishSpaceSlide(present: true));
        _owner.Clock.Subscribe(SpaceSlideClockKey, OnSpaceSlideFrame, defersWork: true);
        return true;
    }

    private bool OnSpaceSlideFrame(long nowTicks)
    {
        if (_spaceSlide is null) return false;
        if (!_visible)
        {
            FinishSpaceSlide(present: false);
            return false;
        }
        var nowMs = nowTicks * 1000.0 / Stopwatch.Frequency;
        PresentSpaceSlideFrame(_spaceSlide.CameraAt(nowMs));
        if (!_spaceSlide.IsFinished(nowMs)) return true;
        FinishSpaceSlide(present: true);
        return false;
    }

    /// <summary>横スライドを最終位置で確定し、一時的な面とサムネイルを解放する。</summary>
    private void FinishSpaceSlide(bool present)
    {
        FreeOutgoingFace();
        if (_spaceSlide is null) return;
        _owner.Clock.Unsubscribe(SpaceSlideClockKey);
        _scheduler.Cancel(SpaceSlideFailsafeTimer);
        _spaceSlide = null;
        foreach (var face in _spaceFaces.Values) FreeSpaceFace(face);
        _spaceFaces.Clear();
        FreeHintLayer();
        ResetThumbnailSources();

        var redraw = _redrawAfterSlide;
        _redrawAfterSlide = false;
        if (!present || !_visible) return;
        PositionThumbnailsAtLayout(opacity: 255);
        if (redraw)
        {
            SyncMiniThumbnails();
            Redraw();
        }
        else
        {
            PresentBufferWithCrossfade();
        }
    }

    /// <summary>今の状態をヒントなしで描き、バーより下を切り出す。</summary>
    private SpaceFace? RenderSpaceFace()
    {
        if (_layout is null) return null;
        RenderUiBuffer(drawHint: false);
        if (_bufDc == 0) return null;
        var top = _layout.TopBarRect.Bottom;
        var w = _bufW;
        var h = _bufH - top;
        if (w <= 0 || h <= 0) return null;

        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return null;
        var face = new SpaceFace();
        try
        {
            if (!AllocDibSurface(sdc, w, h, out face.Dc, out face.Bmp, out face.OldBmp)) return null;
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
        NativeMethods.BitBlt(face.Dc, 0, 0, w, h, _bufDc, 0, top, NativeMethods.SRCCOPY);
        _faceTop = top;
        return face;
    }

    /// <summary>今のレイアウトのライブサムネイルを面へ移す。移したものは _thumbs から外し、使わないものは解放する。</summary>
    private void AdoptLiveThumbnails(SpaceFace face, IReadOnlySet<long> skip)
    {
        if (_layout is not null)
        {
            foreach (var card in _layout.WindowCards)
            {
                if (skip.Contains(card.Hwnd) || !_thumbs.TryGetValue(card.Hwnd, out var thumb)) continue;
                var size = _thumbSourceSizes.GetValueOrDefault(card.Hwnd);
                face.Thumbs.Add(new FaceThumb(thumb, FitForThumbnail(card.Hwnd, card.ThumbRect), size.W, size.H));
                _thumbs.Remove(card.Hwnd);
            }
        }
        foreach (var rest in _thumbs.Values)
        {
            try { NativeMethods.DwmUnregisterThumbnail(rest); } catch { }
        }
        _thumbs.Clear();
        _thumbSourceSizes.Clear();
    }

    private void PresentSpaceSlideFrame(double camera)
    {
        if (_spaceSlide is null || _hwnd == 0 || _bufDc == 0 || _blendDc == 0) return;
        var w = _bufW;
        var top = _faceTop;
        var faceH = _bufH - top;
        var gap = _spaceSlide.Travel - w;

        NativeMethods.BitBlt(_blendDc, 0, 0, w, top, _bufDc, 0, 0, NativeMethods.SRCCOPY);
        foreach (var slot in OverviewSpaceSlide.VisibleSlots(camera))
        {
            var x = _spaceSlide.FaceX(slot, camera);
            if (_spaceFaces.TryGetValue(slot, out var face) && face.Dc != 0)
            {
                NativeMethods.BitBlt(_blendDc, x, top, w, faceH, face.Dc, 0, 0, NativeMethods.SRCCOPY);
            }
            else
            {
                NativeMethods.PatBlt(_blendDc, x, top, w, faceH, NativeMethods.BLACKNESS);
            }
            NativeMethods.PatBlt(_blendDc, x - gap, top, gap, faceH, NativeMethods.BLACKNESS);
            NativeMethods.PatBlt(_blendDc, x + w, top, gap, faceH, NativeMethods.BLACKNESS);
        }
        BlendHintLayer(_blendDc);

        var hdc = NativeMethods.GetDC(_hwnd);
        if (hdc != 0)
        {
            try { NativeMethods.BitBlt(hdc, 0, 0, w, _bufH, _blendDc, 0, 0, NativeMethods.SRCCOPY); }
            finally { NativeMethods.ReleaseDC(_hwnd, hdc); }
        }
        PositionSlideThumbnails(camera);
        _shownCamera = camera;
    }

    private void PositionSlideThumbnails(double camera)
    {
        if (_spaceSlide is null) return;
        var visible = new LayoutRect(0, _faceTop, _bufW, _bufH - _faceTop);
        foreach (var (slot, face) in _spaceFaces)
        {
            var x = _spaceSlide.FaceX(slot, camera);
            if (slot == _spaceSlide.TargetSlot)
            {
                if (_layout is null) continue;
                foreach (var card in _layout.WindowCards)
                {
                    if (!_thumbs.TryGetValue(card.Hwnd, out var thumb)) continue;
                    var size = _thumbSourceSizes.GetValueOrDefault(card.Hwnd);
                    PlaceClippedThumbnail(thumb, Shift(FitForThumbnail(card.Hwnd, card.ThumbRect), x), size.W, size.H, visible);
                }
                continue;
            }
            foreach (var t in face.Thumbs)
            {
                PlaceClippedThumbnail(t.Thumb, Shift(t.Dest, x), t.SourceWidth, t.SourceHeight, visible);
            }
        }
    }

    private static LayoutRect Shift(LayoutRect r, int dx) => new(r.X + dx, r.Y, r.Width, r.Height);

    private static void PlaceClippedThumbnail(nint thumb, LayoutRect dest, int sourceWidth, int sourceHeight, LayoutRect visible)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            var inside = dest.Right > visible.X && dest.X < visible.Right;
            UpdateDwmThumbnailDirect(thumb, dest, opacity: 255, visible: inside);
            return;
        }
        if (ThumbnailClip.Clip(dest, sourceWidth, sourceHeight, visible) is { } clip)
        {
            UpdateDwmThumbnailDirect(thumb, clip.Dest, opacity: 255, visible: true, clip.Source);
        }
        else
        {
            UpdateDwmThumbnailDirect(thumb, dest, opacity: 255, visible: false, new LayoutRect(0, 0, sourceWidth, sourceHeight));
        }
    }

    /// <summary>スライド中に切り詰めた元画像の範囲を、ウィンドウ全体へ戻す。</summary>
    private void ResetThumbnailSources()
    {
        foreach (var thumb in _thumbs.Values)
        {
            if (NativeMethods.DwmQueryThumbnailSourceSize(thumb, out var size) != 0 || size.cx <= 0 || size.cy <= 0) continue;
            var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = NativeMethods.DWM_TNP_RECTSOURCE,
                rcSource = new NativeMethods.RECT(0, 0, size.cx, size.cy),
            };
            NativeMethods.DwmUpdateThumbnailProperties(thumb, ref props);
        }
    }

    /// <summary>下部ヒントを透過付きで 1 回だけ描いておく。動く背景の上へ毎フレーム重ねる。</summary>
    private void RenderHintLayer()
    {
        FreeHintLayer();
        if (_layout is null || _state is null) return;
        var r = _layout.HintRect;
        if (r.Width <= 0 || r.Height <= 0) return;

        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return;
        nint bits;
        try
        {
            if (!AllocDibSurface(sdc, r.Width, r.Height, out _hintDc, out _hintBmp, out _hintOldBmp, out bits)) return;
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
        _hintRect = r;
        NativeMethods.PatBlt(_hintDc, 0, 0, r.Width, r.Height, NativeMethods.BLACKNESS);
        NativeMethods.GdiFlush();

        nint img = 0, g = 0, family = 0;
        try
        {
            if (NativeMethods.GdipCreateBitmapFromScan0(r.Width, r.Height, r.Width * 4, NativeMethods.PIXEL_FORMAT_32BPP_PARGB, bits, out img) != 0 || img == 0) return;
            if (NativeMethods.GdipGetImageGraphicsContext(img, out g) != 0 || g == 0) return;
            NativeMethods.GdipSetSmoothingMode(g, 4);
            NativeMethods.GdipSetTextRenderingHint(g, 4);
            family = GdiPlusHelper.CreateUiFontFamily();
            var activeNum = (_state.Spaces.FirstOrDefault(sp => sp.IsActive)?.Index ?? 0) + 1;
            GdiPlusHelper.DrawText(g, family, BuildContextualHint(activeNum), new LayoutRect(0, 0, r.Width, r.Height),
                11.5f * (float)_layout.DpiScale, ThemeCatalog.Get(_themeId).TextSecondaryArgb, bold: false, align: 1);
        }
        finally
        {
            if (family != 0) NativeMethods.GdipDeleteFontFamily(family);
            if (g != 0) NativeMethods.GdipDeleteGraphics(g);
            if (img != 0) NativeMethods.GdipDisposeImage(img);
        }
    }

    private void BlendHintLayer(nint dstDc)
    {
        if (_hintDc == 0 || dstDc == 0) return;
        var bf = new NativeMethods.BLENDFUNCTION(NativeMethods.AC_SRC_OVER, 0, 255, NativeMethods.AC_SRC_ALPHA);
        NativeMethods.GdiAlphaBlend(dstDc, _hintRect.X, _hintRect.Y, _hintRect.Width, _hintRect.Height,
            _hintDc, 0, 0, _hintRect.Width, _hintRect.Height, bf);
    }

    private void FreeHintLayer()
    {
        if (_hintDc != 0 && _hintOldBmp != 0) NativeMethods.SelectObject(_hintDc, _hintOldBmp);
        if (_hintBmp != 0) NativeMethods.DeleteObject(_hintBmp);
        if (_hintDc != 0) NativeMethods.DeleteDC(_hintDc);
        _hintDc = _hintBmp = _hintOldBmp = 0;
    }

    private void FreeOutgoingFace()
    {
        if (_outgoingFace is null) return;
        FreeSpaceFace(_outgoingFace);
        _outgoingFace = null;
    }

    private static void FreeSpaceFace(SpaceFace face)
    {
        foreach (var t in face.Thumbs)
        {
            try { NativeMethods.DwmUnregisterThumbnail(t.Thumb); } catch { }
        }
        face.Thumbs.Clear();
        if (face.Dc != 0 && face.OldBmp != 0) NativeMethods.SelectObject(face.Dc, face.OldBmp);
        if (face.Bmp != 0) NativeMethods.DeleteObject(face.Bmp);
        if (face.Dc != 0) NativeMethods.DeleteDC(face.Dc);
        face.Dc = face.Bmp = face.OldBmp = 0;
    }

    // --- カードから広げて閉じる（非表示中のスペースのカードをクリックしたとき）---

    private sealed class ExpandClose
    {
        public LayoutRect From;
        public PixelRect WorkArea;
        public float StartRadius;
        public float DpiScale;

        /// <summary>面の画像。大きい順に、半分ずつ縮めたもの（縮小しすぎてちらつかないよう、近い大きさから引き伸ばす）。</summary>
        public readonly List<(nint Dc, nint Bmp, nint OldBmp, int Width, int Height)> Levels = [];

        /// <summary>画像がないときに塗る色（カードの空デスクトップ面と同じ）。</summary>
        public nint FillBrush;

        public readonly List<(nint Thumb, PixelRect Window, int SourceWidth, int SourceHeight)> Thumbs = [];
        public nint ShadowDc, ShadowBmp, ShadowOldBmp;
    }

    /// <summary>カードの空デスクトップ面 #1A1E24（COLORREF 0x00BBGGRR）。</summary>
    private const uint EmptyFaceColorRef = 0x00241E1A;

    private ExpandClose? _expandClose;
    private bool _excludedFromCapture;
    private bool _sharpBgStale;

    public int AnimationDurationMs { get; private set; } = CloseAnimMs;

    /// <summary>
    /// クリックしたカードから切替先スペースの画面全体へ広げる閉じ方を準備する。準備できなければ false（通常の閉じ方にする）。
    /// <paramref name="next"/> は切替後の状態。一覧の表示はまだ切替前のまま。
    /// </summary>
    public bool PrepareExpandClose(OverviewState next, int spaceId)
    {
        if (!_visible || _layout is null || _state is null || _hwnd == 0) return false;
        if (next.Monitor.Id != _state.Monitor.Id || next.Monitor.WorkArea != _state.Monitor.WorkArea) return false;
        var card = _layout.SpaceCards.FirstOrDefault(sp => sp.SpaceId == spaceId);
        var info = next.Spaces.FirstOrDefault(sp => sp.SpaceId == spaceId);
        if (card is null || info is null || card.PreviewRect.Width <= 0 || card.PreviewRect.Height <= 0) return false;

        FinishSpaceSlide(present: false);
        FreeExpandClose();
        if (ResetDragState()) _owner.CancelAllDrags();
        ClearSpaceSlideState();
        StopAppearAnimation();
        UnregisterMiniThumbnails();
        _hover = new HitTarget("background", 0);
        _visibleCloseSpaceId = 0;
        RenderUiBuffer();
        if (_bufDc == 0 || _blendDc == 0) return false;

        var expand = new ExpandClose
        {
            From = card.PreviewRect,
            WorkArea = next.Monitor.WorkArea,
            DpiScale = (float)_layout.DpiScale,
            StartRadius = 4.5f * (float)_layout.DpiScale,
        };
        BuildExpandFace(expand, next, info);
        RegisterExpandThumbnails(expand, next);
        BuildExpandShadow(expand);
        _expandClose = expand;

        _animating = true;
        _animClosing = true;
        _animAlpha = 1.0;
        AnimationDurationMs = ExpandCloseGeometry.DurationMs;
        ApplyExpandCloseFrame(0.0);
        return true;
    }

    /// <summary>面の画像を、カードのプレビューと同じ優先順で選ぶ。</summary>
    private void BuildExpandFace(ExpandClose expand, OverviewState next, SpaceCardInfo info)
    {
        var wa = next.Monitor.WorkArea;
        var handles = info.WindowHandles ?? [];
        var fullDc = _cache.GetFreshFullDc(info.SpaceId, next.Monitor.Id, wa, handles);
        (nint Bits, int Width, int Height)? thumb = null;
        if (fullDc == 0 && info.WindowCount > 0)
        {
            thumb = _cache.GetFreshThumbnail(info.SpaceId, next.Monitor.Id, wa, handles);
            // ウィンドウの位置が分かるときは、無地の面にライブサムネイルを重ねる（カードの実配置投影と同じ見た目）
            if (thumb is null && info.WindowRects is not { Count: > 0 }) thumb = _cache.GetThumbnail(info.SpaceId);
        }
        if (fullDc == 0 && thumb is null)
        {
            thumb = _owner.Wallpapers.GetMiniPreview(next.Monitor.Id);
        }
        if (fullDc == 0 && thumb is null)
        {
            expand.FillBrush = NativeMethods.CreateSolidBrush(EmptyFaceColorRef);
            return;
        }

        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0)
        {
            expand.FillBrush = NativeMethods.CreateSolidBrush(EmptyFaceColorRef);
            return;
        }
        try
        {
            var w = wa.Width;
            var h = wa.Height;
            if (!AllocDibSurface(sdc, w, h, out var dc, out var bmp, out var old))
            {
                expand.FillBrush = NativeMethods.CreateSolidBrush(EmptyFaceColorRef);
                return;
            }
            expand.Levels.Add((dc, bmp, old, w, h));
            if (fullDc != 0)
            {
                NativeMethods.BitBlt(dc, 0, 0, w, h, fullDc, 0, 0, NativeMethods.SRCCOPY);
            }
            else
            {
                DrawDibStretched(dc, w, h, thumb!.Value);
            }

            // カードの大きさ近くまで半分ずつ縮めた画像を用意する
            var minWidth = Math.Max(16, expand.From.Width / 2);
            while (expand.Levels.Count < 5)
            {
                var prev = expand.Levels[^1];
                var lw = prev.Width / 2;
                var lh = prev.Height / 2;
                if (lw < minWidth || lh < 8) break;
                if (!AllocDibSurface(sdc, lw, lh, out var ldc, out var lbmp, out var lold)) break;
                HalftoneStretch(ldc, lw, lh, prev.Dc, prev.Width, prev.Height);
                expand.Levels.Add((ldc, lbmp, lold, lw, lh));
            }
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
    }

    private static void DrawDibStretched(nint dstDc, int w, int h, (nint Bits, int Width, int Height) src)
    {
        nint img = 0, g = 0;
        try
        {
            if (NativeMethods.GdipCreateBitmapFromScan0(src.Width, src.Height, src.Width * 4, NativeMethods.PIXEL_FORMAT_32BPP_RGB, src.Bits, out img) != 0 || img == 0) return;
            if (NativeMethods.GdipCreateFromHDC(dstDc, out g) != 0 || g == 0) return;
            NativeMethods.GdipSetInterpolationMode(g, NativeMethods.INTERPOLATION_HIGH_QUALITY_BICUBIC);
            NativeMethods.GdipSetPixelOffsetMode(g, 4);
            NativeMethods.GdipDrawImageRectI(g, img, 0, 0, w, h);
        }
        finally
        {
            if (g != 0) NativeMethods.GdipDeleteGraphics(g);
            if (img != 0) NativeMethods.GdipDisposeImage(img);
        }
    }

    /// <summary>切替先スペースのウィンドウを、背面から順にライブサムネイルとして登録する（前面化するウィンドウを最後に）。</summary>
    private void RegisterExpandThumbnails(ExpandClose expand, OverviewState next)
    {
        var shown = next.Windows.Where(w => !w.IsMinimized && w.ScreenRect is { Width: > 0, Height: > 0 }).ToList();
        foreach (var win in shown.Where(w => !w.IsFocused).Reverse().Concat(shown.Where(w => w.IsFocused)))
        {
            if (NativeMethods.DwmRegisterThumbnail(_hwnd, new nint(win.Hwnd), out var thumb) != 0 || thumb == 0) continue;
            var size = NativeMethods.DwmQueryThumbnailSourceSize(thumb, out var sz) == 0 ? sz : default;
            expand.Thumbs.Add((thumb, win.ScreenRect!.Value, size.cx, size.cy));
        }
    }

    private static void BuildExpandShadow(ExpandClose expand)
    {
        var sdc = NativeMethods.GetDC(0);
        if (sdc == 0) return;
        try
        {
            if (AllocDibSurface(sdc, 1, 1, out expand.ShadowDc, out expand.ShadowBmp, out expand.ShadowOldBmp))
            {
                NativeMethods.PatBlt(expand.ShadowDc, 0, 0, 1, 1, NativeMethods.BLACKNESS);
            }
        }
        finally
        {
            NativeMethods.ReleaseDC(0, sdc);
        }
    }

    private void ApplyExpandCloseFrame(double progress)
    {
        var expand = _expandClose;
        if (expand is null || _hwnd == 0 || _bufDc == 0 || _blendDc == 0) return;
        var w = _bufW;
        var h = _bufH;
        var e = ExpandCloseGeometry.Ease(progress);
        var face = ExpandCloseGeometry.FaceRect(expand.From, w, h, e);
        var radius = ExpandCloseGeometry.CornerRadius(expand.StartRadius, e);

        // 面の下に隠れる範囲は描かない（1 フレームが重いと、ライブサムネイルの移動が面から遅れて見える）
        var inset = (int)Math.Ceiling(radius) + 1;
        var faceOpaque = expand.Levels.Count > 0 || expand.FillBrush != 0;
        if (faceOpaque && face.Width > inset * 2 && face.Height > inset * 2)
        {
            NativeMethods.ExcludeClipRect(_blendDc, face.X + inset, face.Y + inset, face.Right - inset, face.Bottom - inset);
        }
        if (_bgDc != 0 && _bgW == w && _bgH == h)
        {
            NativeMethods.BitBlt(_blendDc, 0, 0, w, h, _bgDc, 0, 0, NativeMethods.SRCCOPY);
        }
        else
        {
            NativeMethods.PatBlt(_blendDc, 0, 0, w, h, NativeMethods.BLACKNESS);
        }
        var uiAlpha = ExpandCloseGeometry.OverviewAlpha(e);
        if (uiAlpha == 255)
        {
            NativeMethods.BitBlt(_blendDc, 0, 0, w, h, _bufDc, 0, 0, NativeMethods.SRCCOPY);
        }
        else if (uiAlpha > 0)
        {
            var bf = new NativeMethods.BLENDFUNCTION(NativeMethods.AC_SRC_OVER, 0, uiAlpha, 0);
            NativeMethods.GdiAlphaBlend(_blendDc, 0, 0, w, h, _bufDc, 0, 0, w, h, bf);
        }

        DrawExpandShadow(expand, face, e);
        NativeMethods.SelectClipRgn(_blendDc, 0);
        DrawExpandFace(expand, face, radius);

        // 旧スペースのサムネイルを先に薄めておく。DWM は呼び出しの途中でも合成するため、
        // 面を出してから薄めると、広がった面の上に旧スペースの窓が 1 コマ残ることがある。
        var outgoing = ExpandCloseGeometry.OutgoingThumbnailOpacity(e);
        foreach (var thumb in _thumbs.Values)
        {
            var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = NativeMethods.DWM_TNP_OPACITY | NativeMethods.DWM_TNP_VISIBLE,
                opacity = outgoing,
                fVisible = outgoing > 0 ? 1 : 0,
            };
            NativeMethods.DwmUpdateThumbnailProperties(thumb, ref props);
        }

        var hdc = NativeMethods.GetDC(_hwnd);
        if (hdc != 0)
        {
            try { NativeMethods.BitBlt(hdc, 0, 0, w, h, _blendDc, 0, 0, NativeMethods.SRCCOPY); }
            finally { NativeMethods.ReleaseDC(_hwnd, hdc); }
        }

        foreach (var t in expand.Thumbs)
        {
            PlaceClippedThumbnail(t.Thumb, ExpandCloseGeometry.ProjectWindow(t.Window, expand.WorkArea, face), t.SourceWidth, t.SourceHeight, face);
        }
    }

    private void DrawExpandShadow(ExpandClose expand, LayoutRect face, double e)
    {
        if (expand.ShadowDc == 0 || e >= 1.0) return;
        var s = expand.DpiScale;
        var fade = 1 - e;
        // 面の外にはみ出す帯だけを描く（内側は直後に面で覆われるので、広い面積を合成しない）
        var spread = (int)Math.Round(3 * s);
        var top = (int)Math.Round(face.Y + 5 * s);
        var bottom = (int)Math.Round(face.Bottom + 10 * s);
        Shadow(face.X - spread, top, spread, bottom - top, 0x20);
        Shadow(face.Right, top, spread, bottom - top, 0x20);
        Shadow(face.X, face.Bottom, face.Width, bottom - face.Bottom, 0x20);
        Shadow(face.X, face.Bottom, face.Width, (int)Math.Round(2 * s), 0x36);

        void Shadow(int x, int y, int sw, int sh, int alpha)
        {
            var a = (byte)Math.Round(alpha * fade);
            if (a == 0 || sw <= 0 || sh <= 0) return;
            var bf = new NativeMethods.BLENDFUNCTION(NativeMethods.AC_SRC_OVER, 0, a, 0);
            NativeMethods.GdiAlphaBlend(_blendDc, x, y, sw, sh, expand.ShadowDc, 0, 0, 1, 1, bf);
        }
    }

    private void DrawExpandFace(ExpandClose expand, LayoutRect face, float radius)
    {
        nint rgn = 0;
        if (radius >= 0.75f)
        {
            var d = (int)Math.Round(radius * 2);
            rgn = NativeMethods.CreateRoundRectRgn(face.X, face.Y, face.Right + 1, face.Bottom + 1, d, d);
            if (rgn != 0) NativeMethods.SelectClipRgn(_blendDc, rgn);
        }
        try
        {
            if (expand.Levels.Count == 0)
            {
                if (expand.FillBrush == 0) return;
                var rc = new NativeMethods.RECT(face.X, face.Y, face.Right, face.Bottom);
                NativeMethods.FillRect(_blendDc, ref rc, expand.FillBrush);
                return;
            }
            var level = expand.Levels[0];
            foreach (var candidate in expand.Levels)
            {
                if (candidate.Width < face.Width || candidate.Height < face.Height) break;
                level = candidate;
            }
            NativeMethods.SetStretchBltMode(_blendDc, NativeMethods.COLORONCOLOR);
            NativeMethods.StretchBlt(_blendDc, face.X, face.Y, face.Width, face.Height, level.Dc, 0, 0, level.Width, level.Height, NativeMethods.SRCCOPY);
        }
        finally
        {
            if (rgn != 0)
            {
                NativeMethods.SelectClipRgn(_blendDc, 0);
                NativeMethods.DeleteObject(rgn);
            }
        }
    }

    private void FreeExpandClose()
    {
        var expand = _expandClose;
        if (expand is null) return;
        _expandClose = null;
        foreach (var t in expand.Thumbs)
        {
            try { NativeMethods.DwmUnregisterThumbnail(t.Thumb); } catch { }
        }
        expand.Thumbs.Clear();
        foreach (var (dc, bmp, old, _, _) in expand.Levels)
        {
            if (dc != 0 && old != 0) NativeMethods.SelectObject(dc, old);
            if (bmp != 0) NativeMethods.DeleteObject(bmp);
            if (dc != 0) NativeMethods.DeleteDC(dc);
        }
        expand.Levels.Clear();
        if (expand.FillBrush != 0) NativeMethods.DeleteObject(expand.FillBrush);
        if (expand.ShadowDc != 0 && expand.ShadowOldBmp != 0) NativeMethods.SelectObject(expand.ShadowDc, expand.ShadowOldBmp);
        if (expand.ShadowBmp != 0) NativeMethods.DeleteObject(expand.ShadowBmp);
        if (expand.ShadowDc != 0) NativeMethods.DeleteDC(expand.ShadowDc);
    }

    /// <summary>
    /// 一覧の中でスペースを切り替えたあとに閉じるとき、クロスフェードの下地を切替先の画面へ撮り直す。
    /// 鮮度の合うキャッシュがあればそれを、なければ一覧の下の実画面を撮る（一覧は撮影から除外されているときだけ）。
    /// </summary>
    private void RefreshCrossfadeSourceAfterSwitch()
    {
        if (!_sharpBgStale || _state is null || _sharpBgDc == 0) return;
        var wa = _state.Monitor.WorkArea;
        if (_bgW != wa.Width || _bgH != wa.Height) return;
        var active = _state.Spaces.FirstOrDefault(sp => sp.IsActive);
        if (active is null) return;

        var handles = active.WindowHandles ?? _state.Windows.Select(w => w.Hwnd).ToList();
        var fullDc = _cache.GetFreshFullDc(active.SpaceId, _state.Monitor.Id, wa, handles);
        if (fullDc != 0)
        {
            NativeMethods.BitBlt(_sharpBgDc, 0, 0, wa.Width, wa.Height, fullDc, 0, 0, NativeMethods.SRCCOPY);
        }
        else
        {
            if (!_excludedFromCapture) return;
            var sdc = NativeMethods.GetDC(0);
            if (sdc == 0) return;
            try { NativeMethods.BitBlt(_sharpBgDc, 0, 0, wa.Width, wa.Height, sdc, wa.Left, wa.Top, NativeMethods.SRCCOPY); }
            finally { NativeMethods.ReleaseDC(0, sdc); }
        }
        _sharpBgStale = false;
        _crossfadeEnabled = true;
    }
}
