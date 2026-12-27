using LiltSpace.Core.Tutorial;

namespace LiltSpace.Win32;

/// <summary>
/// 案内のカードに出す小さな動く絵。スペースを机に見立てて横に並べ、いま見ている机を輪郭で囲む。
/// 数値は 100% 表示での大きさ。時刻は 1 回分を 0〜1 とする。
/// </summary>
internal static class TutorialScenes
{
    public const int LoopMs = 2800;

    /// <summary>動かさないときに見せる時刻。どの絵も、動きが終わった形になっている。</summary>
    public const double Still = 0.62;

    /// <summary>繰り返しの頭で、絵がはっきり見えるようになる時刻。</summary>
    public const double Appeared = 0.05;

    private const uint DeskTop = 0x29485A, DeskBottom = 0x41707C, Paper = 0xF4F6F8;

    private readonly struct Canvas(nint graphics, LayoutRect area, float scale, ThemeSpec theme)
    {
        public float Width => area.Width / scale;
        public float Height => area.Height / scale;
        public uint Left { get; } = ThemeCatalog.LogoBarArgb(theme, 0);
        public uint Center { get; } = ThemeCatalog.LogoBarArgb(theme, 1);
        public uint Right { get; } = ThemeCatalog.LogoBarArgb(theme, 2);

        private static uint Fade(uint rgb, double alpha) => (uint)Math.Round(255 * Math.Clamp(alpha, 0, 1)) << 24 | (rgb & 0x00FFFFFF);

        public void Desk(double x, double y, double w, double h, double alpha = 1)
        {
            if (alpha <= 0) return;
            GdiPlusHelper.FillRoundedGradient(graphics, X(x), Y(y), S(w), S(h), S(6), Fade(DeskTop, alpha), Fade(DeskBottom, alpha));
        }

        public void Window(double x, double y, double w, double h, uint color, double alpha = 1)
        {
            if (alpha <= 0) return;
            GdiPlusHelper.DrawRoundedBox(graphics, X(x), Y(y), S(w), S(h), S(3), Fade(Paper, alpha));
            GdiPlusHelper.FillTopRounded(graphics, X(x), Y(y), S(w), S(Math.Max(5, h * 0.2)), S(3), Fade(color, alpha));
        }

        public void Ring(double x, double y, double w, double h) =>
            GdiPlusHelper.DrawRoundedBox(graphics, X(x - 4), Y(y - 4), S(w + 8), S(h + 8), S(9), 0, theme.AccentArgb, S(2));

        public void Cover(uint argb, double alpha) =>
            GdiPlusHelper.DrawRoundedBox(graphics, X(12), Y(4), S(Width - 24), S(Height - 5), 0, Fade(argb, alpha));

        private float X(double dip) => area.X + (float)(dip * scale);
        private float Y(double dip) => area.Y + (float)(dip * scale);
        private float S(double dip) => (float)(dip * scale);
    }

    /// <summary>速く動き出して静かに止まる動きの、時刻 from から to までの進み具合。</summary>
    private static double Ease(double t, double from, double to)
    {
        var p = Math.Clamp((t - from) / (to - from), 0, 1);
        return 1 - Math.Pow(1 - p, 3);
    }

    /// <summary>前の絵を消して描き直す。角丸の外側には触れない。</summary>
    public static void Draw(nint graphics, TutorialStep step, double time, LayoutRect area, double scale, ThemeSpec theme)
    {
        var canvas = new Canvas(graphics, area, (float)scale, theme);
        canvas.Cover(ThemeCatalog.SurfaceCanvasArgb, 1);
        if (step == TutorialStep.Welcome) DrawWelcome(canvas, time);
        else DrawPractice(canvas, step, time);

        // 繰り返しの継ぎ目を目立たせない
        var shown = time > 0.93 ? 1 - (time - 0.93) / 0.07 : time < Appeared ? time / Appeared : 1;
        if (shown < 1) canvas.Cover(ThemeCatalog.SurfaceCanvasArgb, 1 - shown);
    }

    private static void DrawWelcome(Canvas c, double t)
    {
        const double w = 112, h = 70, gap = 20;
        var y = (c.Height - h) / 2;
        var x0 = (c.Width - (3 * w + 2 * gap)) / 2;
        double X(double index) => x0 + index * (w + gap);

        for (var i = 0; i < 3; i++) c.Desk(X(i), y, w, h);
        c.Window(X(0) + w * 0.1, y + h * 0.14, w * 0.46, h * 0.5, c.Left);
        c.Window(X(0) + w * 0.36, y + h * 0.28, w * 0.5, h * 0.56, c.Right);
        c.Window(X(1) + w * 0.16, y + h * 0.18, w * 0.68, h * 0.62, c.Center);
        c.Window(X(2) + w * 0.12, y + h * 0.2, w * 0.36, h * 0.6, c.Left);
        c.Window(X(2) + w * 0.54, y + h * 0.2, w * 0.34, h * 0.6, c.Right);
        var at = t < 0.33 ? Ease(t, 0.12, 0.26) : t < 0.66 ? 1 + Ease(t, 0.42, 0.56) : 2 - 2 * Ease(t, 0.76, 0.94);
        c.Ring(X(at), y, w, h);
    }

    private static void DrawPractice(Canvas c, TutorialStep step, double t)
    {
        const double w = 104, h = 65, gap = 20;
        var y = (c.Height - h) / 2;
        var x0 = (c.Width - (2 * w + gap)) / 2;
        var middle = (c.Width - w) / 2;
        var second = x0 + w + gap;
        void Back(double x, double top) => c.Window(x + w * 0.1, top + h * 0.14, w * 0.46, h * 0.5, c.Left);
        void Front(double x, double top) => c.Window(x + w * 0.36, top + h * 0.28, w * 0.5, h * 0.56, c.Right);
        static double Mix(double a, double b, double p) => a + (b - a) * p;

        var p = Ease(t, 0.24, 0.46);
        switch (step)
        {
            case TutorialStep.AddSpace:
            {
                var x = Mix(middle, x0, p);
                c.Desk(x, y, w, h);
                Back(x, y);
                Front(x, y);
                var size = 0.7 + 0.3 * p;
                c.Desk(second + w * (1 - size) / 2, y + h * (1 - size) / 2, w * size, h * size, p);
                c.Ring(Mix(x, second, Ease(t, 0.4, 0.6)), y, w, h);
                break;
            }
            case TutorialStep.GoBack:
            case TutorialStep.FollowWindow:
            {
                var follow = step == TutorialStep.FollowWindow;
                c.Desk(x0, y, w, h);
                c.Desk(second, y, w, h);
                Back(x0, y);
                Front(follow ? second : x0, y);
                c.Ring(Mix(x0, second, follow ? p : 1 - p), y, w, h);
                break;
            }
            case TutorialStep.MoveWindow:
                c.Desk(x0, y, w, h);
                c.Desk(second, y, w, h);
                Back(x0, y);
                Front(Mix(x0, second, p), y - Math.Sin(Math.PI * p) * 9);
                c.Ring(x0, y, w, h);
                break;
            case TutorialStep.Overview:
            {
                var open = t < 0.7 ? Ease(t, 0.2, 0.42) : 1 - Ease(t, 0.78, 0.94);
                double size = 1 - 0.5 * open, dw = w * size, dh = h * size, dg = gap * (1 - 0.4 * open);
                double top = Mix(y, 12, open), first = (c.Width - (2 * dw + dg)) / 2, next = first + dw + dg;
                c.Desk(first, top, dw, dh);
                c.Desk(next, top, dw, dh);
                c.Window(first + dw * 0.1, top + dh * 0.14, dw * 0.46, dh * 0.5, c.Left);
                c.Window(next + dw * 0.36, top + dh * 0.28, dw * 0.5, dh * 0.56, c.Right);
                c.Ring(next, top, dw, dh);
                c.Window((c.Width - 96) / 2, 58 + 8 * (1 - open), 96, 60, c.Right, open);
                break;
            }
            case TutorialStep.RemoveSpace:
            {
                var gone = Ease(t, 0.3, 0.5);
                double x = Mix(x0, middle, gone), size = 1 - 0.3 * gone;
                c.Desk(second + w * (1 - size) / 2, y + h * (1 - size) / 2, w * size, h * size, 1 - gone);
                c.Desk(x, y, w, h);
                Back(x, y);
                Front(Mix(second, x, gone), y - Math.Sin(Math.PI * gone) * 9);
                c.Ring(Mix(second, x, gone), y, w, h);
                break;
            }
        }
    }
}
