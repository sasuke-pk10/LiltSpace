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
public sealed record TutorialView(
    TutorialStep Step,
    HotkeyAction? Action,
    bool Done,
    bool OverviewOpen,
    IReadOnlyDictionary<HotkeyAction, Hotkey> Hotkeys,
    IReadOnlySet<HotkeyAction> Unavailable);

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
        TutorialStep.Finished => new(
            view.Step,
            "準備ができました",
            ["画面右下の LiltSpace のアイコンを右クリックして", "「使い方を見る」を選ぶと、いつでも見直せます。"],
            [], false, null,
            [
                ("となりのスペースへ切り替え", Pair(view, HotkeyAction.SwitchLeft, HotkeyAction.SwitchRight)),
                ("ウィンドウを移す", Pair(view, HotkeyAction.MoveWindowLeft, HotkeyAction.MoveWindowRight)),
                ("スペース一覧", string.Join(" + ", Parts(view, HotkeyAction.ToggleMissionControl))),
                ("スペースの追加 / 削除", Pair(view, HotkeyAction.AddSpace, HotkeyAction.RemoveSpace)),
            ],
            [new(TutorialCommand.OpenSettings, "設定を開く", TutorialButtonStyle.Normal), new(TutorialCommand.Close, "閉じる", TutorialButtonStyle.Primary)]),
        _ => Practice(view),
    };

    private static TutorialCardContent Practice(TutorialView view)
    {
        var (title, body, done) = view.Step switch
        {
            TutorialStep.AddSpace => (
                "スペースを追加する", new[] { "まっさらな画面が、右どなりにもう1つできます。", "キーを押すか「次へ」を押すと、実際に動きます。" }, "スペースが2つになりました"),
            TutorialStep.GoBack => (
                "元のスペースへ戻る", ["さっきまでのウィンドウは、", "元のスペースにそのまま残っています。"], "戻ってきました"),
            TutorialStep.MoveWindow => (
                "ウィンドウを移す", ["使っているウィンドウを、右のスペースへ移します。"], "右のスペースへ移しました"),
            TutorialStep.FollowWindow => (
                "移した先を見に行く", ["右のスペースへ切り替えると、", "移したウィンドウが待っています。"], "ちゃんと移っています"),
            TutorialStep.Overview => (
                "全部をひと目で見る", ["すべてのスペースとウィンドウを見渡せる、", "スペース一覧を開きます。"], ""),
            _ => (
                "スペースを消す", ["中のウィンドウは消えません。", "となりのスペースへ移るだけです。"], "最初の状態に戻りました"),
        };
        var switching = view.Action is HotkeyAction.SwitchLeft or HotkeyAction.SwitchRight;
        var unavailable = !view.Done && view.Action is { } action && view.Unavailable.Contains(action);
        if (unavailable) body = ["このキーは、ほかのアプリが使っています。", "「次へ」を押すと、代わりに動かして先へ進みます。"];
        else if (view is { Step: TutorialStep.Overview, OverviewOpen: true }) body = ["ウィンドウは、上のスペースへドラッグで移せます。", "もう一度同じキーを押すと、一覧を閉じます。"];
        else if (view.Step == TutorialStep.MoveWindow && switching && !view.Done) body = ["先に、ウィンドウのあるスペースへ切り替えます。"];
        else if (view.Step == TutorialStep.RemoveSpace && switching && !view.Done) body = ["先に、いま足したスペースへ切り替えます。"];

        return new(
            view.Step, title, body, view.Action is { } a ? Caps(view, a) : [], unavailable, view.Done ? done : null, [],
            [new(TutorialCommand.Skip, "すべてスキップ", TutorialButtonStyle.Quiet), new(TutorialCommand.Next, "次へ", TutorialButtonStyle.Normal)]);
    }

    private static string[] Parts(TutorialView view, HotkeyAction action) =>
        view.Hotkeys.TryGetValue(action, out var hotkey) ? hotkey.DisplayText.Split('+') : [];

    private static string Pair(TutorialView view, HotkeyAction first, HotkeyAction second)
    {
        var (a, b) = (Parts(view, first), Parts(view, second));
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
