using LiltSpace.Core.Settings;
using LiltSpace.Core.Tutorial;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class TutorialCardTests
{
    private static readonly IReadOnlyDictionary<HotkeyAction, Hotkey> Defaults = AppSettings.Defaults().Hotkeys;

    private static TutorialView View(
        TutorialStep step, HotkeyAction? action, bool done = false, bool overviewOpen = false,
        IReadOnlyDictionary<HotkeyAction, Hotkey>? hotkeys = null, params HotkeyAction[] unavailable) =>
        new(step, action, done, overviewOpen, hotkeys ?? Defaults, unavailable.ToHashSet());

    private static Hotkey Key(string text) => Hotkey.TryParse(text, out var hk, out _) ? hk! : throw new ArgumentException(text);

    /// <summary>全角の文字は大きさと同じ幅、半角は 6 割。実際の書体（かなが細い）より広めに見積もる。</summary>
    private static int WideMeasure(string text, double size, bool bold) =>
        (int)Math.Ceiling(text.Sum(c => c < 0x80 ? 0.6 : 1.0) * size + size / 3);

    public static TheoryData<TutorialStep, HotkeyAction?, bool, bool> EveryCard()
    {
        var data = new TheoryData<TutorialStep, HotkeyAction?, bool, bool>
        {
            { TutorialStep.Welcome, null, false, false },
            { TutorialStep.Overview, HotkeyAction.ToggleMissionControl, false, true },
            { TutorialStep.MoveWindow, HotkeyAction.SwitchLeft, false, false },
            { TutorialStep.RemoveSpace, HotkeyAction.SwitchRight, false, false },
            { TutorialStep.Finished, null, false, false },
        };
        foreach (var (step, action) in new[]
                 {
                     (TutorialStep.AddSpace, HotkeyAction.AddSpace), (TutorialStep.GoBack, HotkeyAction.SwitchLeft),
                     (TutorialStep.MoveWindow, HotkeyAction.MoveWindowRight), (TutorialStep.FollowWindow, HotkeyAction.SwitchRight),
                     (TutorialStep.Overview, HotkeyAction.ToggleMissionControl), (TutorialStep.RemoveSpace, HotkeyAction.RemoveSpace),
                 })
        {
            data.Add(step, action, false, false);
            if (step != TutorialStep.Overview) data.Add(step, action, true, false);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryCard))]
    public void Every_Line_Key_And_Button_Fits_Inside_The_Card_Without_Overlapping(TutorialStep step, HotkeyAction? action, bool done, bool overviewOpen)
    {
        foreach (var scale in new[] { 1.0, 1.25, 1.5, 2.0 })
        {
            var plain = View(step, action, done, overviewOpen);
            foreach (var view in new[] { plain, plain with { SwitchesAtCursor = true }, View(step, action, done, overviewOpen, unavailable: Enum.GetValues<HotkeyAction>()) })
            {
                var content = TutorialCardContent.From(view);
                var layout = TutorialCardLayout.Compute(content, scale, WideMeasure);
                var card = new LayoutRect(0, 0, layout.Width, layout.Height);

                Assert.True(WideMeasure(content.Title, layout.TitleFontSize, true) <= layout.Title.Width);
                foreach (var (line, rect) in content.Body.Zip(layout.Body))
                {
                    Assert.True(WideMeasure(line, layout.BodyFontSize, false) <= rect.Width, $"はみ出す: {line}");
                }
                foreach (var ((label, keys), rect) in content.Shortcuts.Zip(layout.Shortcuts))
                {
                    var small = TutorialCardLayout.SmallFontSize * scale;
                    Assert.True(WideMeasure(label, small, false) + WideMeasure(keys, small, false) <= rect.Width, $"重なる: {label} {keys}");
                }

                var pieces = new List<LayoutRect> { layout.Title };
                pieces.AddRange(layout.Body);
                pieces.AddRange(layout.Keys);
                pieces.AddRange(layout.Shortcuts);
                pieces.AddRange(layout.Progress);
                pieces.AddRange(layout.Buttons);
                if (layout.Scene is { } scene) pieces.Add(scene);
                if (layout.Done is { } ok) pieces.Add(ok);
                Assert.All(pieces, r => Assert.True(r.X >= card.X && r.Y >= card.Y && r.Right <= card.Right && r.Bottom <= card.Bottom));
                for (var i = 0; i < pieces.Count; i++)
                {
                    for (var j = i + 1; j < pieces.Count; j++)
                    {
                        var (a, b) = (pieces[i], pieces[j]);
                        Assert.False(a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom, $"重なり: {a} と {b}");
                    }
                }
                Assert.Equal(content.Buttons.Count, layout.Buttons.Count);
                Assert.Equal(done ? 0 : content.Keys.Count, layout.Keys.Count);
            }
        }
    }

    [Fact]
    public void The_Card_Shows_The_Shortcut_As_It_Is_Currently_Set()
    {
        var hotkeys = new Dictionary<HotkeyAction, Hotkey>(Defaults) { [HotkeyAction.AddSpace] = Key("Win+Shift+PageDown") };
        var content = TutorialCardContent.From(View(TutorialStep.AddSpace, HotkeyAction.AddSpace, hotkeys: hotkeys));

        Assert.Equal(["Win", "Shift", "PageDown"], content.Keys.Select(k => k.Label));
        Assert.Contains(0x22, content.Keys[2].VirtualKeys);
    }

    [Fact]
    public void A_Shortcut_Taken_By_Another_App_Points_To_The_Next_Button_Instead()
    {
        var content = TutorialCardContent.From(View(TutorialStep.AddSpace, HotkeyAction.AddSpace, unavailable: HotkeyAction.AddSpace));

        Assert.True(content.KeysUnavailable);
        Assert.Contains("ほかのアプリが使っています", string.Concat(content.Body));
        var next = Assert.Single(content.Buttons, b => b.Command == TutorialCommand.Next);
        Assert.Contains(next.Label, string.Concat(content.Body));
    }

    [Theory]
    [InlineData(TutorialStep.MoveWindow, HotkeyAction.SwitchLeft)]
    [InlineData(TutorialStep.RemoveSpace, HotkeyAction.SwitchRight)]
    public void A_Detour_Is_Explained_Rather_Than_Showing_The_Wrong_Key(TutorialStep step, HotkeyAction detour)
    {
        var usual = TutorialCardContent.From(View(step, step == TutorialStep.MoveWindow ? HotkeyAction.MoveWindowRight : HotkeyAction.RemoveSpace));
        var content = TutorialCardContent.From(View(step, detour));

        Assert.NotEqual(usual.Body, content.Body);
        Assert.StartsWith("先に", content.Body[0]);
    }

    [Fact]
    public void The_Summary_Joins_Pairs_Only_When_They_Share_The_Same_Modifiers()
    {
        string RowFor(IReadOnlyDictionary<HotkeyAction, Hotkey> hotkeys) =>
            TutorialCardContent.From(View(TutorialStep.Finished, null, hotkeys: hotkeys)).Shortcuts[0].Keys;

        Assert.Equal("Ctrl + Alt + ← / →", RowFor(Defaults));
        Assert.Equal("Win + H / Ctrl + Alt + →", RowFor(new Dictionary<HotkeyAction, Hotkey>(Defaults) { [HotkeyAction.SwitchLeft] = Key("Win+H") }));
    }

    [Fact]
    public void The_Summary_Marks_Only_The_Shortcuts_That_Do_Not_Work()
    {
        var content = TutorialCardContent.From(View(TutorialStep.Finished, null, unavailable: HotkeyAction.RemoveSpace));

        Assert.Equal("Ctrl + Alt + N / ※W", content.Shortcuts[^1].Keys);
        Assert.DoesNotContain("※", string.Concat(content.Shortcuts.SkipLast(1).Select(s => s.Keys)));
        Assert.StartsWith("※", content.Body[0]);
        Assert.DoesNotContain("※", string.Concat(TutorialCardContent.From(View(TutorialStep.Finished, null)).Body));
    }

    [Fact]
    public void Clicks_Land_On_The_Button_Under_The_Cursor_Only()
    {
        var content = TutorialCardContent.From(View(TutorialStep.GoBack, HotkeyAction.SwitchLeft));
        var layout = TutorialCardLayout.Compute(content, 1.5, WideMeasure);
        var skip = layout.Buttons[content.Buttons.ToList().FindIndex(b => b.Command == TutorialCommand.Skip)];

        Assert.Equal(TutorialCommand.Skip, layout.HitTest(content, skip.CenterX, skip.CenterY));
        Assert.Null(layout.HitTest(content, layout.Title.CenterX, layout.Title.CenterY));
    }

    [Fact]
    public void Practice_Cards_Sit_In_The_Bottom_Left_And_The_Others_In_The_Middle_Of_The_Work_Area()
    {
        var work = new PixelRect(1920, 100, 1920 + 1920, 1100);
        var practice = TutorialCardLayout.Compute(TutorialCardContent.From(View(TutorialStep.AddSpace, HotkeyAction.AddSpace)), 1, WideMeasure);
        Assert.Equal((1920 + 24, 1100 - 24 - practice.Height), practice.Place(work));

        var welcome = TutorialCardLayout.Compute(TutorialCardContent.From(View(TutorialStep.Welcome, null)), 1, WideMeasure);
        Assert.Equal((1920 + (1920 - welcome.Width) / 2, 100 + (1000 - welcome.Height) / 2), welcome.Place(work));
    }

    [Fact]
    public void On_A_Small_Screen_The_Card_Shrinks_Instead_Of_Being_Cut_Off()
    {
        var content = TutorialCardContent.From(View(TutorialStep.Finished, null));
        var work = new PixelRect(0, 0, 1024, 560);
        var layout = TutorialCardLayout.Fit(content, 2.0, work, WideMeasure);
        var (x, y) = layout.Place(work);

        Assert.True(x >= 0 && y >= 0 && x + layout.Width <= work.Right && y + layout.Height <= work.Bottom);
        Assert.True(layout.Scale is > 0.7 and < 2.0);
    }
}
