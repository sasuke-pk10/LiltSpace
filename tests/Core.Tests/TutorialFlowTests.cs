using LiltSpace.Core.Tutorial;

namespace LiltSpace.Core.Tests;

public sealed class TutorialFlowTests
{
    private static readonly TutorialScene Before = new(HasPractice: false, OnPractice: false, BackHome: false, PracticeHasWindow: false, CanMoveWindow: true, OverviewVisible: false);
    private static readonly TutorialScene Added = Before with { HasPractice = true, OnPractice = true };
    private static readonly TutorialScene Back = Added with { OnPractice = false, BackHome = true };
    private static readonly TutorialScene Moved = Back with { PracticeHasWindow = true };
    private static readonly TutorialScene Followed = Moved with { OnPractice = true, BackHome = false };
    private static readonly TutorialScene Browsing = Followed with { OverviewVisible = true };

    private static TutorialFlow At(params TutorialScene[] scenes)
    {
        var flow = new TutorialFlow();
        flow.Begin();
        foreach (var s in scenes) flow.Observe(s);
        return flow;
    }

    [Fact]
    public void Doing_Each_Operation_Once_Walks_Through_Every_Step_In_Order()
    {
        var flow = new TutorialFlow();
        Assert.Equal(TutorialStep.Welcome, flow.Step);
        flow.Begin();

        var expected = new (TutorialScene Scene, TutorialStep? Completed, TutorialStep Next)[]
        {
            (Before, null, TutorialStep.AddSpace),
            (Added, TutorialStep.AddSpace, TutorialStep.GoBack),
            (Back, TutorialStep.GoBack, TutorialStep.MoveWindow),
            (Moved, TutorialStep.MoveWindow, TutorialStep.FollowWindow),
            (Followed, TutorialStep.FollowWindow, TutorialStep.Overview),
            (Browsing, null, TutorialStep.Overview),
            (Followed, TutorialStep.Overview, TutorialStep.RemoveSpace),
            (Before, TutorialStep.RemoveSpace, TutorialStep.Finished),
        };
        foreach (var (scene, completed, next) in expected)
        {
            Assert.Equal(completed, flow.Observe(scene));
            Assert.Equal(next, flow.Step);
        }
    }

    [Fact]
    public void Pressing_The_Add_Key_On_The_Welcome_Card_Starts_The_Guide()
    {
        var flow = new TutorialFlow();
        Assert.Null(flow.Observe(Before));
        Assert.Equal(TutorialStep.Welcome, flow.Step);

        Assert.Equal(TutorialStep.AddSpace, flow.Observe(Added));
        Assert.Equal(TutorialStep.GoBack, flow.Step);
    }

    [Fact]
    public void Running_Ahead_Of_The_Guide_Does_Not_Leave_It_Waiting_For_A_Key_That_Does_Nothing()
    {
        var flow = At();

        // 追加してすぐ左へ戻り、ウィンドウも移した
        Assert.Equal(TutorialStep.MoveWindow, flow.Observe(Moved));
        Assert.Equal(TutorialStep.FollowWindow, flow.Step);
    }

    [Fact]
    public void Leaving_The_Practice_Space_For_One_Further_Away_Is_Not_Going_Back()
    {
        var flow = At(Added);

        Assert.Null(flow.Observe(Added with { OnPractice = false }));
        Assert.Equal(TutorialStep.GoBack, flow.Step);
    }

    [Fact]
    public void Without_A_Window_To_Move_The_Guide_Goes_On_To_The_Overview()
    {
        var flow = At(Added);

        Assert.Equal(TutorialStep.GoBack, flow.Observe(Back with { CanMoveWindow = false }));
        Assert.Equal(TutorialStep.Overview, flow.Step);
    }

    [Fact]
    public void Removing_The_Practice_Space_Early_Skips_The_Steps_That_Need_It()
    {
        var flow = At(Added, Back);

        Assert.Null(flow.Observe(Before));
        Assert.Equal(TutorialStep.Overview, flow.Step);

        flow.Observe(Before with { OverviewVisible = true });
        Assert.Equal(TutorialStep.Overview, flow.Observe(Before));
        Assert.Equal(TutorialStep.Finished, flow.Step);
    }

    [Fact]
    public void The_Overview_Step_Waits_Until_The_Overview_Is_Closed_Again()
    {
        var flow = At(Added, Back, Moved, Followed);

        flow.Observe(Browsing);
        flow.Observe(Browsing);
        Assert.Equal(TutorialStep.Overview, flow.Step);
    }

    [Fact]
    public void Being_On_Another_Space_Does_Not_Count_As_Having_Removed_The_Practice_Space()
    {
        var flow = At(Added, Back, Moved, Followed, Browsing, Followed);

        Assert.Null(flow.Observe(Moved));
        Assert.Equal(TutorialStep.RemoveSpace, flow.Step);
    }
}
