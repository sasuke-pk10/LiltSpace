using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class SlideCaptureGateTests
{
    [Fact]
    public void Captures_Only_After_All_Windows_Have_Stayed_Landed_For_The_Settle_Time()
    {
        var gate = new SlideCaptureGate(baseSettleMs: 0, restoresMinimized: false);

        Assert.Equal(SlideCaptureDecision.Wait, gate.Evaluate(16, allLanded: true));
        Assert.Equal(SlideCaptureDecision.Wait, gate.Evaluate(32, allLanded: true));
        Assert.Equal(SlideCaptureDecision.Capture, gate.Evaluate(48, allLanded: true));
    }

    [Fact]
    public void Never_Captures_Before_The_Base_Settle_Time_Even_If_Already_Landed()
    {
        var gate = new SlideCaptureGate(baseSettleMs: 75, restoresMinimized: false);

        Assert.Equal(SlideCaptureDecision.Wait, gate.Evaluate(16, allLanded: true));
        Assert.Equal(SlideCaptureDecision.Wait, gate.Evaluate(64, allLanded: true));
        Assert.Equal(SlideCaptureDecision.Capture, gate.Evaluate(80, allLanded: true));
    }

    [Fact]
    public void Restoring_A_Minimized_Window_Holds_The_Capture_Until_220ms()
    {
        var gate = new SlideCaptureGate(baseSettleMs: 75, restoresMinimized: true);

        Assert.Equal(SlideCaptureDecision.Wait, gate.Evaluate(80, allLanded: true));
        Assert.Equal(SlideCaptureDecision.Wait, gate.Evaluate(208, allLanded: true));
        Assert.Equal(SlideCaptureDecision.Capture, gate.Evaluate(224, allLanded: true));
    }

    [Fact]
    public void A_Window_That_Leaves_After_Landing_Restarts_The_Settle_Time()
    {
        var gate = new SlideCaptureGate(baseSettleMs: 0, restoresMinimized: false);

        Assert.Equal(SlideCaptureDecision.Wait, gate.Evaluate(16, allLanded: true));
        Assert.Equal(SlideCaptureDecision.Wait, gate.Evaluate(32, allLanded: false));
        Assert.Equal(SlideCaptureDecision.Wait, gate.Evaluate(48, allLanded: true));
        Assert.Equal(SlideCaptureDecision.Wait, gate.Evaluate(64, allLanded: true));
        Assert.Equal(SlideCaptureDecision.Capture, gate.Evaluate(80, allLanded: true));
    }

    [Fact]
    public void Gives_Up_Waiting_At_280ms_And_Reports_The_Timeout()
    {
        var gate = new SlideCaptureGate(baseSettleMs: 75, restoresMinimized: false);

        for (var t = 16; t < SlideCaptureGate.MaxWaitMs; t += 16)
        {
            Assert.Equal(SlideCaptureDecision.Wait, gate.Evaluate(t, allLanded: false));
        }
        Assert.Equal(280, SlideCaptureGate.MaxWaitMs);
        Assert.Equal(SlideCaptureDecision.CaptureTimedOut, gate.Evaluate(SlideCaptureGate.MaxWaitMs, allLanded: false));
    }
}
