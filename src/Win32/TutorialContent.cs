using LiltSpace.Core.Settings;
using LiltSpace.Core.Tutorial;

namespace LiltSpace.Win32;

/// <summary>案内のカードにあるボタンの働き。</summary>
public enum TutorialCommand
{
    Start,

    /// <summary>案内全体をやめる。</summary>
    Skip,

    /// <summary>いまの手順の操作を代わりに行って、次の手順へ進む。</summary>
    Next,
    OpenSettings,
    Close,
}

/// <summary>案内のカードに出す内容のもと。</summary>
/// <param name="Action">いま押してほしいショートカット。寄り道していれば、先に練習の場所へ戻るための操作になる。</param>
/// <param name="Done">その手順ができたことを見せている間。</param>
/// <param name="Unavailable">ほかのアプリに取られていて使えないショートカット。</param>
/// <param name="SwitchesAtCursor">モニターが 2 台以上あり、キーで動くのはマウスカーソルのある画面だけになる。</param>
public sealed record TutorialView(
    TutorialStep Step,
    HotkeyAction? Action,
    bool Done,
    bool OverviewOpen,
    IReadOnlyDictionary<HotkeyAction, Hotkey> Hotkeys,
    IReadOnlySet<HotkeyAction> Unavailable,
    bool SwitchesAtCursor = false);

public enum TutorialButtonStyle
{
    Quiet,
    Normal,
    Primary,
}

public readonly record struct TutorialButton(TutorialCommand Command, string Label, TutorialButtonStyle Style);

/// <param name="VirtualKeys">押しているかを確かめる仮想キー。左右があるキーはどちらでもよい。</param>
public sealed record TutorialKeyCap(string Label, IReadOnlyList<int> VirtualKeys);

/// <summary>カードに出す文言・キー・ボタン。</summary>
/// <param name="Body">行の切れ目を文節に合わせるため、折り返した形で持つ。</param>
public sealed record TutorialCardContent(
    TutorialStep Step,
    string Title,
    IReadOnlyList<string> Body,
    IReadOnlyList<TutorialKeyCap> Keys,
    bool KeysUnavailable,
    string? DoneText,
    IReadOnlyList<(string Label, string Keys)> Shortcuts,
    IReadOnlyList<TutorialButton> Buttons)
{
    public const int PracticeSteps = TutorialStep.RemoveSpace - TutorialStep.AddSpace + 1;

    /// <summary>実際に操作する手順か。はじめと終わりのあいさつでは、カードを画面の中央に大きく出す。</summary>
    public bool IsPractice => Step is > TutorialStep.Welcome and < TutorialStep.Finished;

    /// <summary>何番目の手順か（0 から）。</summary>
    public int StepIndex => Step - TutorialStep.AddSpace;

    public static TutorialCardContent From(TutorialView view) => view.Step switch
    {
        TutorialStep.Welcome => new(
            view.Step,
            "LiltSpace へようこそ",
            ["作業ごとに画面を分けて、", "ショートカットキーですぐに行き来できます。", "実際に動かしながら、1分ほどで覚えられます。"],
            [], false, null, [],
            [new(TutorialCommand.Skip, "スキップ", TutorialButtonStyle.Quiet), new(TutorialCommand.Start, "はじめる", TutorialButtonStyle.Primary)]),
        TutorialStep.Finished => Finished(view),
        _ => Practice(view),
    };

    private static TutorialCardContent Finished(TutorialView view)
    {
        // Windows は、入れたばかりのアプリのアイコンを「^」の中へしまう
        string[] body = ["LiltSpace のアイコンは、画面右下か「^」の中にあります。", "右クリックして「使い方を見る」を選ぶと、見直せます。"];
        if (view.Unavailable.Count > 0) body = ["※ のキーは、ほかのアプリが使用中です。設定で変えられます。", .. body];
        return new(
            view.Step,
            "準備ができました",
            body,
            [], false, null,
            [
                ("となりのスペースへ切り替え", Pair(view, HotkeyAction.SwitchLeft, HotkeyAction.SwitchRight)),
                ("ウィンドウを移す", Pair(view, HotkeyAction.MoveWindowLeft, HotkeyAction.MoveWindowRight)),
                ("スペース一覧", string.Join(" + ", MarkedParts(view, HotkeyAction.ToggleMissionControl))),
                ("スペースの追加 / 削除", Pair(view, HotkeyAction.AddSpace, HotkeyAction.RemoveSpace)),
            ],
            [new(TutorialCommand.OpenSettings, "設定を開く", TutorialButtonStyle.Normal), new(TutorialCommand.Close, "閉じる", TutorialButtonStyle.Primary)]);
    }

    private static TutorialCardContent Practice(TutorialView view)
    {
        var (title, body, done) = view.Step switch
        {
            TutorialStep.AddSpace => (
                "スペースを追加する", new[] { "まっさらな画面が、右にもう1つできます。", "キーを押すか「次へ」を押すと、実際に動きます。" }, "新しいスペースができました"),
            TutorialStep.GoBack => (
                "左のスペースへ戻る", ["さっきまでのウィンドウは、", "元のスペースにそのまま残っています。"], "左のスペースへ戻りました"),
            TutorialStep.MoveWindow => (
                "ウィンドウを移す", ["使っているウィンドウを、右のスペースへ移します。"], "右のスペースへ移しました"),
            TutorialStep.FollowWindow => (
                "移した先を見に行く", ["右のスペースへ切り替えると、", "移したウィンドウが待っています。"], "ちゃんと移っています"),
            TutorialStep.Overview => (
                "全部をひと目で見る", ["すべてのスペースとウィンドウを見渡せる、", "スペース一覧を開きます。"], ""),
            _ => (
                "スペースを消す", ["中のウィンドウは消えません。", "となりのスペースへ移るだけです。"], "スペースを消しました"),
        };
        var switching = view.Action is HotkeyAction.SwitchLeft or HotkeyAction.SwitchRight;
        var unavailable = !view.Done && view.Action is { } action && view.Unavailable.Contains(action);
        if (unavailable) body = ["このキーは、ほかのアプリが使っています。", "「次へ」を押すと、代わりに動かして先へ進みます。"];
        else if (view is { Step: TutorialStep.Overview, OverviewOpen: true }) body = ["ウィンドウは、上のスペースへドラッグで移せます。", "もう一度同じキーを押すと、一覧を閉じます。"];
        else if (view is { Step: TutorialStep.GoBack, SwitchesAtCursor: true }) body = ["ウィンドウは、元のスペースに残っています。", "切り替わるのは、カーソルのある画面だけです。"];
        else if (view.Step == TutorialStep.MoveWindow && switching && !view.Done) body = ["先に、ウィンドウのあるスペースへ切り替えます。"];
        else if (view.Step == TutorialStep.RemoveSpace && switching && !view.Done) body = ["先に、いま足したスペースへ切り替えます。"];

        return new(
            view.Step, title, body, view.Action is { } a ? Caps(view, a) : [], unavailable, view.Done ? done : null, [],
            [new(TutorialCommand.Skip, "すべてスキップ", TutorialButtonStyle.Quiet), new(TutorialCommand.Next, "次へ", TutorialButtonStyle.Normal)]);
    }

    private static string[] Parts(TutorialView view, HotkeyAction action) =>
        view.Hotkeys.TryGetValue(action, out var hotkey) ? hotkey.DisplayText.Split('+') : [];

    /// <summary>ほかのアプリに取られているショートカットには、最後のキーに印を付ける。</summary>
    private static string[] MarkedParts(TutorialView view, HotkeyAction action)
    {
        var parts = Parts(view, action);
        if (parts.Length > 0 && view.Unavailable.Contains(action)) parts[^1] = "※" + parts[^1];
        return parts;
    }

    private static string Pair(TutorialView view, HotkeyAction first, HotkeyAction second)
    {
        var (a, b) = (MarkedParts(view, first), MarkedParts(view, second));
        var shared = a.Length > 0 && a.Length == b.Length && a[..^1].SequenceEqual(b[..^1]);
        return $"{string.Join(" + ", a)} / {(shared ? b[^1] : string.Join(" + ", b))}";
    }

    private static List<TutorialKeyCap> Caps(TutorialView view, HotkeyAction action)
    {
        var parts = Parts(view, action);
        return parts.Select((label, i) => new TutorialKeyCap(label, i == parts.Length - 1 ? [(int)view.Hotkeys[action].VirtualKey] : ModifierKeys(label))).ToList();
    }

    private static int[] ModifierKeys(string label) => label.ToLowerInvariant() switch
    {
        "ctrl" or "control" => [NativeMethods.VK_CONTROL],
        "alt" => [NativeMethods.VK_MENU],
        "shift" => [NativeMethods.VK_SHIFT],
        "win" => [NativeMethods.VK_LWIN, NativeMethods.VK_RWIN],
        _ => [],
    };
}
