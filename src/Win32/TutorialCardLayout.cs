namespace LiltSpace.Win32;

/// <summary>案内のカードの寸法（px）。座標はカードの左上から。</summary>
/// <param name="Done">「できました」と出す行。出している間はキーを並べない。</param>
public sealed record TutorialCardLayout(
    double Scale,
    bool Centered,
    int Width,
    int Height,
    LayoutRect? Scene,
    LayoutRect Title,
    IReadOnlyList<LayoutRect> Body,
    IReadOnlyList<LayoutRect> Keys,
    LayoutRect? Done,
    IReadOnlyList<LayoutRect> Shortcuts,
    IReadOnlyList<LayoutRect> Progress,
    IReadOnlyList<LayoutRect> Buttons)
{
    /// <summary>文字列を 1 行で描いたときの幅（px）を返す。大きさは px。</summary>
    public delegate int MeasureText(string text, double size, bool bold);

    public const double CornerRadius = 12;
    public const double SmallFontSize = 13;
    private const double Margin = 24;
    private const double MinScale = 0.5;

    public double TitleFontSize => (Centered ? 21 : 17) * Scale;
    public double BodyFontSize => (Centered && Scene is not null ? 14 : SmallFontSize) * Scale;

    public static TutorialCardLayout Compute(TutorialCardContent content, double scale, MeasureText measure)
    {
        int S(double dip) => (int)Math.Round(dip * scale);
        var centered = !content.IsPractice;
        var hasScene = content.Shortcuts.Count == 0;
        var width = S(centered ? 440 : 364);
        int left = S(20), right = width - S(20);
        var small = SmallFontSize * scale;

        LayoutRect? scene = hasScene ? new LayoutRect(0, 0, width, S(centered ? 170 : 132)) : null;
        var y = (scene?.Bottom ?? 0) + S(hasScene ? 18 : 22);
        LayoutRect Line(double height)
        {
            var line = new LayoutRect(left, y, right - left, S(height));
            y = line.Bottom;
            return line;
        }

        var title = Line(centered ? 30 : 24);

        var shortcuts = new List<LayoutRect>();
        if (content.Shortcuts.Count > 0) y += S(12);
        foreach (var _ in content.Shortcuts) shortcuts.Add(Line(34));

        y += S(content.Shortcuts.Count > 0 ? 12 : centered ? 8 : 6);
        var bodyTop = y;
        var lineHeight = centered && hasScene ? 24.5 : 22.75;
        var body = content.Body.Select(_ => Line(lineHeight)).ToList();

        var keys = new List<LayoutRect>();
        LayoutRect? done = null;
        if (content.IsPractice)
        {
            // 文が 1 行でも 2 行でも、キーとボタンの位置を動かさない
            y = Math.Max(y, bodyTop + S(46)) + S(14);
            var row = Line(34);
            if (content.DoneText is not null)
            {
                done = row;
            }
            else
            {
                var x = left;
                foreach (var cap in content.Keys)
                {
                    var w = Math.Max(S(34), measure(cap.Label, small, true) + S(16));
                    keys.Add(new LayoutRect(x, row.Y + S(1), w, S(32)));
                    x += w + S(6);
                }
            }
            y += S(2);
        }

        y += S(16);
        var buttons = new LayoutRect[content.Buttons.Count];
        var buttonRight = right;
        for (var i = buttons.Length - 1; i >= 0; i--)
        {
            var w = measure(content.Buttons[i].Label, small, false) + S(24);
            buttons[i] = new LayoutRect(buttonRight - w, y, w, S(32));
            buttonRight -= w + S(8);
        }

        var progress = new List<LayoutRect>();
        if (content.IsPractice)
        {
            for (var i = 0; i < TutorialCardContent.PracticeSteps; i++)
            {
                var h = S(i == content.StepIndex ? 19 : 10);
                progress.Add(new LayoutRect(left + i * (S(5) + S(4)), y + (S(32) - h) / 2, S(5), h));
            }
        }
        return new(scale, centered, width, y + S(32) + S(centered ? 20 : 16), scene, title, body, keys, done, shortcuts, progress, buttons);
    }

    /// <summary>画面の拡大率に合わせて組む。作業領域に入りきらない小さな画面では、入る大きさまで縮める。</summary>
    public static TutorialCardLayout Fit(TutorialCardContent content, double scale, PixelRect workArea, MeasureText measure)
    {
        var layout = Compute(content, scale, measure);
        for (var i = 0; i < 4 && layout.Scale > MinScale; i++)
        {
            var room = 2 * Margin * layout.Scale;
            var fit = Math.Min((workArea.Width - room) / layout.Width, (workArea.Height - room) / layout.Height);
            if (fit >= 1) break;
            layout = Compute(content, Math.Max(MinScale, layout.Scale * fit * 0.99), measure);
        }
        return layout;
    }

    /// <summary>操作の邪魔になりにくい左下。はじめと終わりは中央。</summary>
    public (int X, int Y) Place(PixelRect workArea)
    {
        if (Centered) return (workArea.Left + (workArea.Width - Width) / 2, workArea.Top + (workArea.Height - Height) / 2);
        var margin = (int)Math.Round(Margin * Scale);
        return (workArea.Left + margin, workArea.Bottom - margin - Height);
    }

    public TutorialCommand? HitTest(TutorialCardContent content, int x, int y)
    {
        for (var i = 0; i < Buttons.Count; i++)
        {
            if (Buttons[i].Contains(x, y)) return content.Buttons[i].Command;
        }
        return null;
    }
}
