using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class ParkingAndFollowTests
{
    private static readonly PixelRect Mon1 = new(0, 0, 1920, 1080);
    private static readonly PixelRect Mon2Right = new(1920, 0, 3840, 1080);
    private static readonly PixelRect Mon3Left = new(-1920, 0, 0, 1080);
    private static readonly PixelRect Mon4Bottom = new(0, 1080, 1920, 2160);
    private static readonly PixelRect Mon5Top = new(0, -1080, 1920, 0);

    [Fact]
    public void IsOnAnyMonitor_Detects_Inside_And_Outside_Correctly()
    {
        var monitors = new[] { Mon1, Mon2Right };
        Assert.True(ParkingGeometry.IsOnAnyMonitor(new PixelRect(100, 100, 500, 500), monitors));
        Assert.False(ParkingGeometry.IsOnAnyMonitor(new PixelRect(3840, 100, 4200, 500), monitors));
        Assert.False(ParkingGeometry.IsOnAnyMonitor(new PixelRect(4040, 100, 4640, 500), monitors));
    }

    [Fact]
    public void NearestMonitorIndex_Finds_Containing_Or_Closest_Monitor()
    {
        var monitors = new[] { Mon1, Mon2Right };
        Assert.Equal(0, ParkingGeometry.NearestMonitorIndex(new PixelRect(100, 100, 500, 500), monitors));
        Assert.Equal(1, ParkingGeometry.NearestMonitorIndex(new PixelRect(4100, 100, 4500, 500), monitors));
        Assert.Equal(0, ParkingGeometry.NearestMonitorIndex(new PixelRect(-800, 100, -200, 500), monitors));
        Assert.Null(ParkingGeometry.NearestMonitorIndex(new PixelRect(0, 0, 100, 100), []));
    }

    [Fact]
    public void ParkPosition_SingleMonitor_Places_Outside_With_ParkGap()
    {
        var win = new PixelRect(200, 150, 1000, 750);
        var pos = ParkingGeometry.ParkPosition(win, [Mon1], home: 0);
        Assert.NotNull(pos);
        var (px, py) = pos!.Value;
        var parked = new PixelRect(px, py, px + win.Width, py + win.Height);
        Assert.False(ParkingGeometry.IsOnAnyMonitor(parked, [Mon1]));
        // 真下優先: x=rect.Left, y=vBottom + ParkGap
        Assert.Equal(win.Left, px);
        Assert.Equal(Mon1.Bottom + ParkingGeometry.ParkGap, py);
    }

    [Fact]
    public void ParkPosition_DualHorizontal_Avoids_Neighbor_Monitor_And_Keeps_Nearest_Home()
    {
        var monitors = new[] { Mon1, Mon2Right };
        var winLeft = new PixelRect(200, 150, 1000, 750);
        var posLeft = ParkingGeometry.ParkPosition(winLeft, monitors, home: 0);
        Assert.NotNull(posLeft);
        var parkedLeft = new PixelRect(posLeft!.Value.X, posLeft.Value.Y, posLeft.Value.X + winLeft.Width, posLeft.Value.Y + winLeft.Height);
        Assert.False(ParkingGeometry.IsOnAnyMonitor(parkedLeft, monitors));
        Assert.Equal(0, ParkingGeometry.NearestMonitorIndex(parkedLeft, monitors));

        var winRight = new PixelRect(2100, 150, 2900, 750);
        var posRight = ParkingGeometry.ParkPosition(winRight, monitors, home: 1);
        Assert.NotNull(posRight);
        var parkedRight = new PixelRect(posRight!.Value.X, posRight.Value.Y, posRight.Value.X + winRight.Width, posRight.Value.Y + winRight.Height);
        Assert.False(ParkingGeometry.IsOnAnyMonitor(parkedRight, monitors));
        Assert.Equal(1, ParkingGeometry.NearestMonitorIndex(parkedRight, monitors));
    }

    [Fact]
    public void ParkPosition_SurroundedMonitor_Falls_Back_Outside_VirtualDesktop()
    {
        var monitors = new[] { Mon1, Mon2Right, Mon3Left, Mon4Bottom, Mon5Top };
        var win = new PixelRect(200, 200, 1000, 700);
        var pos = ParkingGeometry.ParkPosition(win, monitors, home: 0);
        Assert.NotNull(pos);
        var parked = new PixelRect(pos!.Value.X, pos.Value.Y, pos.Value.X + win.Width, pos.Value.Y + win.Height);
        Assert.False(ParkingGeometry.IsOnAnyMonitor(parked, monitors));
    }

    [Fact]
    public void BringBackRect_Clamps_Offscreen_And_Oversized_Window_To_WorkArea()
    {
        var workArea = new PixelRect(1920, 0, 3840, 1040);

        var brought = ParkingGeometry.BringBackRect(new PixelRect(4100, 120, 4900, 720), workArea);
        Assert.True(brought.Left >= workArea.Left && brought.Right <= workArea.Right);
        Assert.True(brought.Top >= workArea.Top && brought.Bottom <= workArea.Bottom);
        Assert.Equal(800, brought.Width);
        Assert.Equal(600, brought.Height);

        var huge = ParkingGeometry.BringBackRect(new PixelRect(5000, 2000, 9000, 5000), workArea);
        Assert.Equal(workArea.Width, huge.Width);
        Assert.Equal(workArea.Height, huge.Height);
    }
}
