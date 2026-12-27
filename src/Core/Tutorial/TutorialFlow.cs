namespace LiltSpace.Core.Tutorial;

/// <summary>はじめての案内の手順。並び順がそのまま進む順になる。</summary>
public enum TutorialStep
{
    Welcome,
    AddSpace,
    GoBack,
    MoveWindow,
    FollowWindow,
    Overview,
    RemoveSpace,
    Finished,
}

/// <summary>案内から見た、いまのスペースの様子。「練習用」は、案内の中で足したスペース。</summary>
/// <param name="BackHome">練習用のスペースから見て、元のスペースのある側にいる。練習用のほかにも足していれば、離れただけでは戻ったことにならない。</param>
/// <param name="CanMoveWindow">元のスペースに、移せるウィンドウがある。</param>
public readonly record struct TutorialScene(
    bool HasPractice,
    bool OnPractice,
    bool BackHome,
    bool PracticeHasWindow,
    bool CanMoveWindow,
    bool OverviewVisible);

/// <summary>
/// 案内の進み具合。押されたキーの回数ではなく、スペースが実際にどうなったかで手順の完了を決める。
/// 続けて押されたり、トレイや一覧から操作されたりしても、もう済んだ操作を待ち続けない。
/// </summary>
public sealed class TutorialFlow
{
    private bool _overviewOpened;
    private bool _hadPractice;

    public TutorialStep Step { get; private set; } = TutorialStep.Welcome;

    public void Begin()
    {
        if (Step == TutorialStep.Welcome) Step = TutorialStep.AddSpace;
    }

    /// <summary>いまの様子を見て、済んだ手順を先へ進める。</summary>
    /// <returns>最後に済んだ手順。とばしただけのときや、進んでいないときは null。</returns>
    public TutorialStep? Observe(TutorialScene scene)
    {
        if (scene.HasPractice) Begin();
        if (Step == TutorialStep.Overview && scene.OverviewVisible) _overviewOpened = true;

        TutorialStep? completed = null;
        while (true)
        {
            if (IsDone(scene)) completed = Step;
            else if (!CannotBeDone(scene)) break;
            Step++;
        }
        _hadPractice = scene.HasPractice;
        return completed;
    }

    private bool IsDone(TutorialScene scene) => Step switch
    {
        TutorialStep.AddSpace => scene.HasPractice,
        TutorialStep.GoBack => scene.BackHome,
        TutorialStep.MoveWindow => scene.PracticeHasWindow,
        TutorialStep.FollowWindow => scene.OnPractice,
        TutorialStep.Overview => _overviewOpened && !scene.OverviewVisible,
        TutorialStep.RemoveSpace => _hadPractice && !scene.HasPractice,
        _ => false,
    };

    private bool CannotBeDone(TutorialScene scene) => Step switch
    {
        TutorialStep.GoBack => !scene.HasPractice,
        TutorialStep.MoveWindow => !scene.HasPractice || !scene.CanMoveWindow,
        TutorialStep.FollowWindow => !scene.HasPractice || !scene.PracticeHasWindow,
        TutorialStep.RemoveSpace => !_hadPractice && !scene.HasPractice,
        _ => false,
    };
}
