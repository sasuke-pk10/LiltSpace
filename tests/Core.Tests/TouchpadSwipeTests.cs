using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class TouchpadSwipeTests
{
    private const double FrameMs = 8;

    private static TouchpadFrame Frame(double ms, params (int Id, double X, double Y)[] fingers) =>
        new(ms, fingers.Select(f => new TouchContact(f.Id, f.X, f.Y)).ToList());

    /// <summary>20mm 間隔で並べた指を、同じだけ動かしたフレーム。</summary>
    private static TouchpadFrame Row(double ms, int fingers, double x, double y = 30) =>
        new(ms, Enumerable.Range(0, fingers).Select(i => new TouchContact(i, x + i * 20, y)).ToList());

    private static List<SwipeUpdate> Drag(SwipeRecognizer r, int fingers, double fromX, double toX, double durationMs, ref double ms)
    {
        var updates = new List<SwipeUpdate>();
        var steps = (int)(durationMs / FrameMs);
        for (var i = 0; i <= steps; i++, ms += FrameMs)
        {
            var u = r.Process(Row(ms, fingers, fromX + (toX - fromX) * i / steps));
            if (u.Phase != SwipePhase.None) updates.Add(u);
        }
        return updates;
    }

    // --- レポートの組み立て ---

    [Fact]
    public void A_Frame_Split_Over_Two_Reports_Is_Delivered_Once_With_Every_Finger()
    {
        var a = new TouchpadFrameAssembler();

        Assert.Null(a.Add(3, 100, [new(0, true, true, 10, 5), new(1, true, true, 30, 5)], 1000));
        var frame = a.Add(0, 100, [new(2, true, true, 50, 5), new(0, false, true, 0, 0)], 1001);

        Assert.NotNull(frame);
        Assert.Equal([0, 1, 2], frame.Contacts.Select(c => c.Id));
    }

    [Fact]
    public void Lifted_Fingers_And_Palms_Are_Not_Counted_As_Touching()
    {
        var a = new TouchpadFrameAssembler();

        var frame = a.Add(3, 0, [new(0, true, true, 10, 5), new(1, false, true, 30, 5), new(2, true, false, 50, 5)], 0);

        Assert.Equal([0], frame!.Contacts.Select(c => c.Id));
    }

    [Fact]
    public void Frame_Times_Follow_The_Device_Clock_So_Late_Messages_Do_Not_Distort_The_Speed()
    {
        var a = new TouchpadFrameAssembler();
        TouchSlot[] one = [new(0, true, true, 10, 5)];

        var t0 = a.Add(1, 65500, one, 1000)!.TimeMs;
        // 機器の時計（100µs 単位）は 65535 で一周する。到着は 40ms 遅れてまとめて届いた
        var t1 = a.Add(1, 44, one, 1048)!.TimeMs;
        var t2 = a.Add(1, 124, one, 1048)!.TimeMs;

        Assert.InRange(t1 - t0, 7.9, 8.2);
        Assert.InRange(t2 - t1, 7.9, 8.2);
    }

    [Theory]
    [InlineData(0)]     // 指の動きどおりに届く
    [InlineData(900)]   // 処理が 0.9 秒止まっていて、払い終わってからまとめて届く
    public void A_Flick_Keeps_Its_Speed_Even_When_All_Its_Reports_Arrive_At_Once(double stalledMs)
    {
        var a = new TouchpadFrameAssembler();
        var r = new SwipeRecognizer(3);
        a.Add(3, 0, Fingers(20, touching: true), 0);

        SwipeUpdate last = default;
        for (var i = 1; i <= 20; i++)
        {
            var ms = i * 8.0;
            var arrival = Math.Max(ms, stalledMs + i * 0.05);
            // 秒速 250mm で 40mm 払って離す
            var frame = a.Add(3, i * 80, Fingers(20 + 0.25 * ms, touching: i < 20), arrival);
            if (r.Process(frame!) is { Phase: not SwipePhase.None } update) last = update;
        }

        Assert.Equal(SwipePhase.End, last.Phase);
        Assert.Equal(250, last.VelocityMmPerSec, 0);

        static TouchSlot[] Fingers(double x, bool touching) =>
            [new(0, touching, true, x, 30), new(1, touching, true, x + 15, 30), new(2, touching, true, x + 30, 30)];
    }

    [Fact]
    public void Frame_Times_Are_Right_Again_After_The_Pad_Was_Left_Alone_For_Longer_Than_Its_Clock_Can_Count()
    {
        var a = new TouchpadFrameAssembler();
        TouchSlot[] one = [new(0, true, true, 10, 5)];
        a.Add(1, 0, one, 1000);
        a.Add(1, 80, one, 1008);

        // 30 秒休む間に、機器の時計（100µs 単位の 16bit）は 4 周以上している
        var frame = a.Add(1, (80 + 300_000) & 0xFFFF, one, 31_008);

        Assert.InRange(frame!.TimeMs, 31_000, 31_008);
    }

    [Fact]
    public void A_Device_Clock_That_Runs_Slow_Does_Not_Fall_Behind()
    {
        var clock = new DeviceClock();
        var random = new Random(1);
        double lag = 0;
        // 機器の 8ms が実際には 8.04ms で、到着は 0〜6ms 揺れる
        for (var i = 0; i < 5000; i++)
        {
            var actual = i * 8.04;
            lag = actual - clock.ToLocal(i * 8.0, actual + random.NextDouble() * 6);
        }

        Assert.InRange(lag, -3, 1);
    }

    [Theory]
    [InlineData(0, 10000, 0, 10000, 0x11u, 13u, 100.0)]  // 0.001cm 単位で 10cm
    [InlineData(0, 4095, 0, 400, 0x13u, 14u, 101.6)]     // 0.01inch 単位で 4inch
    [InlineData(0, 1000, 0, 0, 0u, 0u, 105.0)]           // 大きさを名乗らない
    public void The_Pad_Width_Is_Read_From_The_Device_Description(int min, int max, int pmin, int pmax, uint units, uint exp, double widthMm)
    {
        Assert.Equal(widthMm, TouchpadRawInput.MmPerUnit(min, max, pmin, pmax, units, exp) * (max - min), 1);
    }

    // --- スワイプの見分け ---

    [Theory]
    [InlineData(20, 60, 1)]
    [InlineData(60, 20, -1)]
    public void A_Horizontal_Drag_Reports_The_Distance_Travelled_After_It_Was_Recognized(double from, double to, int direction)
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;

        var updates = Drag(r, 3, from, to, 200, ref ms);
        var end = r.Process(Frame(ms));

        Assert.Equal(SwipePhase.Begin, updates[0].Phase);
        Assert.Equal(direction, updates[0].Direction);
        Assert.All(updates.Skip(1), u => Assert.Equal(SwipePhase.Move, u.Phase));
        Assert.Equal(SwipePhase.End, end.Phase);
        Assert.InRange(end.OffsetMm * direction, 40 - SwipeRecognizer.SlopMm - 2, 40);
        Assert.Equal(200 * direction, end.VelocityMmPerSec, 0);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void Another_Number_Of_Fingers_Is_Ignored(int fingers)
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;

        Assert.Empty(Drag(r, fingers, 10, 60, 200, ref ms));
    }

    [Fact]
    public void Fingers_May_Land_One_After_Another_While_Already_Moving()
    {
        var r = new SwipeRecognizer(3);
        r.Process(Frame(0, (0, 10, 30)));
        r.Process(Frame(8, (0, 14, 30), (1, 30, 30)));
        r.Process(Frame(16, (0, 18, 30), (1, 34, 30), (2, 50, 30)));

        Assert.Equal(SwipePhase.None, r.Process(Frame(24, (0, 20, 30), (1, 36, 30), (2, 52, 30))).Phase);
        Assert.Equal(SwipePhase.Begin, r.Process(Frame(32, (0, 22, 30), (1, 38, 30), (2, 54, 30))).Phase);
    }

    [Fact]
    public void A_Vertical_Drag_Is_Ignored_Until_The_Fingers_Are_Lifted()
    {
        var r = new SwipeRecognizer(3);
        for (var i = 0; i < 10; i++) Assert.Equal(SwipePhase.None, r.Process(Row(i * 8, 3, 20, 10 + i * 2)).Phase);
        for (var i = 0; i < 10; i++) Assert.Equal(SwipePhase.None, r.Process(Row(80 + i * 8, 3, 20 + i * 4, 30)).Phase);

        r.Process(Frame(200));
        var ms = 208.0;
        Assert.NotEmpty(Drag(r, 3, 20, 60, 100, ref ms));
    }

    [Fact]
    public void A_Pinch_Is_Not_A_Swipe()
    {
        var r = new SwipeRecognizer(3);
        for (var i = 0; i < 20; i++)
        {
            var u = r.Process(Frame(i * 8, (0, 40 - i, 30), (1, 60, 30 + i * 0.5), (2, 80 + i, 30)));
            Assert.Equal(SwipePhase.None, u.Phase);
        }
    }

    [Fact]
    public void Holding_Still_Before_Lifting_Ends_With_No_Speed()
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;
        Drag(r, 3, 20, 60, 200, ref ms);

        // 止めている間に報告を止める機種を想定し、フレームを送らない。画面はその場で待つ
        Assert.Equal(SwipePhase.None, r.Tick(ms + 3000).Phase);
        var end = r.Process(Frame(ms + 3000));

        Assert.Equal(SwipePhase.End, end.Phase);
        Assert.Equal(0, end.VelocityMmPerSec);
    }

    [Theory]
    [InlineData(64)]
    [InlineData(104)]
    [InlineData(400)]
    public void A_Short_Stop_Before_Lifting_Is_Not_A_Flick(int stoppedMs)
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;
        Drag(r, 3, 20, 60, 200, ref ms);
        for (var until = ms + stoppedMs; ms < until; ms += FrameMs) r.Process(Row(ms, 3, 60));

        var end = r.Process(Frame(ms));

        Assert.Equal(SwipePhase.End, end.Phase);
        Assert.Equal(0, end.VelocityMmPerSec);
    }

    [Fact]
    public void Fingers_That_Lift_Slightly_Apart_Keep_The_Speed_Of_The_Swipe()
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;
        Drag(r, 3, 20, 60, 200, ref ms);

        r.Process(Frame(ms, (0, 61.6, 30), (1, 81.6, 30)));
        Assert.Equal(SwipePhase.Move, r.Process(Frame(ms + 8, (0, 63.2, 31))).Phase);
        var end = r.Process(Frame(ms + 16));

        Assert.Equal(SwipePhase.End, end.Phase);
        Assert.Equal(200, end.VelocityMmPerSec, 0);
    }

    [Fact]
    public void A_Finger_Left_Resting_On_The_Pad_Does_Not_Hold_The_Swipe_Open()
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;
        Drag(r, 3, 20, 60, 200, ref ms);
        r.Process(Frame(ms, (0, 60, 30)));

        Assert.Equal(SwipePhase.None, r.Tick(ms + 30).Phase);
        Assert.Equal(SwipePhase.End, r.Tick(ms + SwipeRecognizer.LiftGraceMs).Phase);
        Assert.False(r.IsTracking);
    }

    [Fact]
    public void A_Finger_That_Flickers_Off_For_A_Moment_Does_Not_End_Or_Jump_The_Swipe()
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;
        var before = Drag(r, 3, 20, 40, 104, ref ms)[^1].OffsetMm;

        r.Process(Frame(ms, (0, 41, 30), (1, 61, 30)));
        // 戻ってきた指には別の番号が付くことがある
        r.Process(Frame(ms + 8, (0, 42, 30), (1, 62, 30), (7, 95, 30)));
        var back = r.Process(Frame(ms + 16, (0, 43, 30), (1, 63, 30), (7, 96, 30)));

        Assert.Equal(SwipePhase.Move, back.Phase);
        Assert.Equal(before + 3, back.OffsetMm, 6);
    }

    [Fact]
    public void After_Cancelling_Nothing_Starts_Until_The_Fingers_Are_Lifted()
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;
        Drag(r, 3, 20, 40, 100, ref ms);

        Assert.Equal(SwipePhase.Cancel, r.Cancel().Phase);
        Assert.Empty(Drag(r, 3, 40, 80, 100, ref ms));
        r.Process(Frame(ms));
        Assert.NotEmpty(Drag(r, 3, 20, 60, 100, ref ms));
    }

    [Fact]
    public void A_Lost_Lift_Report_Cancels_The_Swipe_Eventually()
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;
        Drag(r, 3, 20, 40, 100, ref ms);

        Assert.Equal(SwipePhase.Cancel, r.Tick(ms + SwipeRecognizer.SilenceMs).Phase);
    }

    [Fact]
    public void One_Finger_Losing_Contact_While_Holding_Keeps_The_Screen_Where_It_Is()
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;
        var held = Drag(r, 3, 20, 50, 160, ref ms)[^1].OffsetMm;

        for (var i = 0; i < 100; i++, ms += FrameMs)
        {
            r.Process(Frame(ms, (0, 50, 30), (2, 90, 30)));
            r.Tick(ms);
        }
        Assert.True(r.IsTracking);
        var moved = r.Process(Frame(ms, (0, 45, 30), (2, 85, 30)));

        Assert.Equal(held - 5, moved.OffsetMm, 6);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void A_Thumb_Resting_On_The_Pad_Does_Not_Get_In_The_Way(int fingers)
    {
        var r = new SwipeRecognizer(fingers);
        TouchContact thumb = new(9, 55, 70);
        var ms = 0.0;
        // 親指は置いたまま、スワイプを 2 回続ける
        for (var swipe = 0; swipe < 2; swipe++)
        {
            var phases = new List<SwipePhase>();
            for (var i = 0; i <= 20; i++, ms += FrameMs)
            {
                var row = Row(ms, fingers, 20 + i * 2);
                phases.Add(r.Process(row with { Contacts = [thumb, .. row.Contacts] }).Phase);
            }
            phases.Add(r.Process(Frame(ms, (9, 55, 70))).Phase);
            phases.Add(r.Tick(ms + SwipeRecognizer.LiftGraceMs).Phase);
            ms += 200;
            r.Process(Frame(ms, (9, 55, 70)));

            Assert.Single(phases, SwipePhase.Begin);
            Assert.Single(phases, SwipePhase.End);
        }
    }

    [Fact]
    public void A_Sideways_Swipe_Works_After_A_Vertical_One_While_The_Thumb_Stays_On_The_Pad()
    {
        var r = new SwipeRecognizer(3);
        TouchContact thumb = new(9, 55, 70);
        TouchpadFrame WithThumb(TouchpadFrame f) => f with { Contacts = [thumb, .. f.Contacts] };
        var ms = 0.0;
        for (var i = 0; i <= 20; i++, ms += FrameMs) Assert.Equal(SwipePhase.None, r.Process(WithThumb(Row(ms, 3, 40, 20 + i))).Phase);
        r.Process(WithThumb(Frame(ms)));

        var phases = new List<SwipePhase>();
        for (var i = 0; i <= 20; i++, ms += FrameMs) phases.Add(r.Process(WithThumb(Row(ms, 3, 20 + i))).Phase);

        Assert.Single(phases, SwipePhase.Begin);
    }

    [Fact]
    public void The_Next_Swipe_Works_Even_If_The_Report_Of_Lifting_Was_Lost()
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;
        for (var i = 0; i <= 10; i++, ms += FrameMs) r.Process(Row(ms, 3, 20 + i));
        r.Cancel();
        // 指はまだ載っているので、続きの動きでは始めない
        for (var i = 11; i <= 20; i++, ms += FrameMs) Assert.Equal(SwipePhase.None, r.Process(Row(ms, 3, 20 + i)).Phase);

        // 離した報告は届かず、しばらくして 3 本が同時に載る
        ms += 2000;
        var phases = new List<SwipePhase>();
        for (var i = 0; i <= 20; i++, ms += FrameMs) phases.Add(r.Process(Row(ms, 3, 20 + i)).Phase);

        Assert.Single(phases, SwipePhase.Begin);
    }

    [Fact]
    public void A_Cancelled_Swipe_Does_Not_Start_Again_After_The_App_Was_Frozen()
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;
        for (var i = 0; i <= 10; i++, ms += FrameMs) r.Process(Row(ms, 3, 20 + i));
        r.Cancel();

        // 指は動き続けていて、こちらが 2 秒止まっていたために、続きがまとめて遅れて届く
        for (var i = 11; i <= 40; i++, ms += FrameMs)
        {
            Assert.Equal(SwipePhase.None, r.Process(Row(ms + 2000, 3, 20 + i) with { DeviceMs = ms }).Phase);
        }
    }

    [Fact]
    public void A_Finger_That_Comes_Back_With_The_Number_Of_A_Lifted_Thumb_Is_Still_Followed()
    {
        var r = new SwipeRecognizer(3);
        var ms = 0.0;
        for (var i = 0; i <= 10; i++, ms += FrameMs) r.Process(Frame(ms, (0, 20 + i, 30), (1, 40 + i, 30), (2, 60 + i, 30), (9, 55, 70)));
        r.Process(Frame(ms, (0, 30, 30), (1, 50, 30)));
        r.Process(Frame(ms + 8, (0, 30, 30), (1, 50, 30), (9, 70, 30)));

        // 残りの 2 本が離れても、番号 9 の指と合わせて追い続ける
        Assert.Equal(SwipePhase.Move, r.Process(Frame(ms + 16, (0, 31, 30), (9, 71, 30))).Phase);
    }

    [Fact]
    public void Scrolling_With_Two_Fingers_Beside_A_Resting_Thumb_Is_Not_A_Three_Finger_Swipe()
    {
        var r = new SwipeRecognizer(3);
        for (var i = 0; i < 60; i++)
        {
            // 親指もわずかにずれていく
            Assert.Equal(SwipePhase.None, r.Process(Frame(i * 8, (0, 20 + i, 30), (1, 40 + i, 30), (9, 50 + i * 0.05, 70))).Phase);
        }
    }

    [Fact]
    public void A_Slightly_Slanted_Start_Waits_Until_The_Direction_Is_Clear()
    {
        var r = new SwipeRecognizer(3);
        // 指を置いた直後は縦に転がり、そのあと横へ動く
        r.Process(Row(0, 3, 20, 30));
        Assert.Equal(SwipePhase.None, r.Process(Row(8, 3, 21, 33.2)).Phase);
        Assert.Equal(SwipePhase.None, r.Process(Row(16, 3, 23, 33.5)).Phase);

        Assert.Equal(SwipePhase.Begin, r.Process(Row(24, 3, 26, 33.6)).Phase);
    }

    // --- 指の移動量から画面の位置へ ---

    private static SwipeMotion Motion(bool left = true, bool right = true, double start = 0) => new(60, start, left, right);

    [Theory]
    [InlineData(-30, 0.5)]
    [InlineData(30, -0.5)]
    [InlineData(-60, 1.0)]
    public void The_Screen_Moves_With_The_Fingers(double offsetMm, double camera)
    {
        Assert.Equal(camera, Motion().CameraFor(offsetMm), 9);
    }

    [Fact]
    public void Past_The_Last_Space_The_Screen_Resists_And_Never_Goes_Far()
    {
        var m = Motion(right: false);

        var small = m.CameraFor(-6);
        var large = m.CameraFor(-60);
        var huge = m.CameraFor(-600);

        Assert.InRange(small, 0.01, 0.1);
        Assert.InRange(large, small, SwipeMotion.EdgeLimit);
        Assert.InRange(huge, large, SwipeMotion.EdgeLimit);
        Assert.Equal(-0.5, m.CameraFor(30), 9);
    }

    [Fact]
    public void One_Swipe_Does_Not_Go_Past_The_Neighbour()
    {
        Assert.InRange(Motion().CameraFor(-300), 1.0, 1.0 + SwipeMotion.EdgeLimit);
        Assert.Equal(1, Motion().Release(-300, -900).Slot);
    }

    [Theory]
    [InlineData(-36, 0, 1)]      // 半分を越えて止めて離す
    [InlineData(-24, 0, 0)]      // 半分に届かず止めて離す
    [InlineData(-8, -200, 1)]    // 少しだけ素早く払う
    [InlineData(-40, 200, 0)]    // 進めたあと、戻る向きに払う
    [InlineData(8, 200, -1)]
    [InlineData(-24, -20, 0)]    // ゆっくり動かしながら離しただけでは払ったことにしない
    public void Release_Decides_By_Position_And_By_A_Flick(double offsetMm, double velocity, int slot)
    {
        Assert.Equal(slot, Motion().Release(offsetMm, velocity).Slot);
    }

    [Fact]
    public void A_Flick_Towards_A_Missing_Space_Comes_Back()
    {
        Assert.Equal(0, Motion(right: false).Release(-20, -500).Slot);
        Assert.Equal(0, Motion(left: false).Release(20, 500).Slot);
    }

    [Theory]
    [InlineData(0.35)]
    [InlineData(-0.6)]
    [InlineData(0.08)]
    public void A_Swipe_That_Catches_A_Moving_Screen_Starts_From_Where_It_Is(double start)
    {
        Assert.Equal(start, Motion(start: start).CameraFor(0), 9);
    }

    [Theory]
    [InlineData(0.08)]
    [InlineData(-0.13)]
    public void Catching_The_Screen_While_It_Springs_Back_From_The_Edge_Does_Not_Jump(double start)
    {
        Assert.Equal(start, new SwipeMotion(60, start, hasLeft: false, hasRight: false).CameraFor(0), 9);
    }

    // --- 離したあとの動き ---

    [Theory]
    [InlineData(0.6, 1, 0)]
    [InlineData(0.2, 1, 3.5)]
    [InlineData(0.9, 1, 5)]
    [InlineData(0.3, 0, 0.5)]
    [InlineData(-0.1, 0, -1)]
    public void The_Screen_Settles_Smoothly_Without_Overshooting(double from, int to, double velocity)
    {
        var s = new SwipeSettle(from, to, velocity, startMs: 100);
        const double dt = 1000.0 / 120;

        Assert.Equal(from, s.CameraAt(100), 9);
        // 離した瞬間の速さを引き継ぐ
        Assert.Equal(velocity, (s.CameraAt(100.01) - s.CameraAt(100)) / 0.00001, 0);

        var previous = Math.Abs(to - from);
        var towards = Math.Sign(to - from);
        var end = 100.0;
        for (var t = 100 + dt; !s.IsFinished(t); t += dt)
        {
            var rest = (to - s.CameraAt(t)) * towards;
            Assert.True(rest >= -1e-9, $"{t}ms で行き過ぎた");
            if (velocity * towards >= 0) Assert.True(rest <= previous + 1e-9);
            previous = rest;
            end = t;
        }
        Assert.InRange(end - 100, 100, 700);
        Assert.InRange(Math.Abs(previous), 0, 0.002);
        Assert.Equal(to, s.CameraAt(end + 100), 2);
    }

    [Fact]
    public void A_Very_Fast_Flick_Close_To_The_Goal_Still_Does_Not_Overshoot()
    {
        var s = new SwipeSettle(0.9, 1, 40, startMs: 0);

        for (var t = 0.0; t < 400; t += 4) Assert.InRange(s.CameraAt(t), 0.9, 1.0);
    }

    [Fact]
    public void Shifting_The_Slots_Keeps_The_Picture_Still()
    {
        var s = new SwipeSettle(0.4, 1, 3, startMs: 0);
        var shifted = s.Shift(-1);

        for (var t = 0.0; t < 400; t += 16) Assert.Equal(s.CameraAt(t) - 1, shifted.CameraAt(t), 9);
    }

    // --- つかむ・離す・続けて払う ---

    private static SwipeCamera Flick(SwipeCamera c, double mm, double velocity, double ms, out int slot)
    {
        c.Grab(ms - 40, ms - 40, 60, true, true);
        c.Drag(mm, ms - 20, ms - 20);
        slot = c.Release(mm, velocity, ms);
        if (slot != 0) c.Rebase(slot);
        return c;
    }

    [Fact]
    public void The_Picture_Does_Not_Jump_When_Released_Or_When_The_Switch_Is_Decided()
    {
        var c = new SwipeCamera();
        c.Grab(-100, -100, 60, true, true);
        c.Drag(-36, -90, -90);
        Assert.Equal(0.6, c.At(0), 9);

        Assert.Equal(1, c.Release(-36, 0, 0));
        Assert.Equal(0.6, c.At(0), 9);
        c.Rebase(1);

        Assert.Equal(-0.4, c.At(0), 9);
        Assert.False(c.IsSettled(50));
        Assert.True(c.IsSettled(2000));
        Assert.Equal(0, c.At(2000));
    }

    [Theory]
    [InlineData(-8, -300, 1)]
    [InlineData(8, 300, -1)]
    public void Each_Quick_Flick_Advances_One_Space_Even_Before_The_Last_One_Arrives(double mm, double velocity, int step)
    {
        var c = Flick(new SwipeCamera(), mm, velocity, 0, out var first);
        Flick(c, mm, velocity, 90, out var second);
        Flick(c, mm, velocity, 180, out var third);

        Assert.Equal([step, step, step], [first, second, third]);
    }

    [Fact]
    public void Flicking_Back_While_The_Screen_Is_Still_Moving_Returns_To_The_Previous_Space()
    {
        var c = Flick(new SwipeCamera(), -8, -300, 0, out _);
        Flick(c, 8, 300, 60, out var back);

        Assert.Equal(-1, back);
    }

    [Fact]
    public void A_Cancelled_Swipe_Glides_Back_To_The_Current_Space()
    {
        var c = new SwipeCamera();
        c.Grab(0, 0, 60, true, true);
        c.Drag(-40, 5, 5);
        c.Return(100);

        Assert.InRange(c.At(100), 0.6, 0.7);
        Assert.Equal(0, c.At(3000));
    }

    [Fact]
    public void Reports_That_Arrive_Late_In_A_Burst_Are_Caught_Up_Without_A_Jump()
    {
        var c = new SwipeCamera();
        c.Grab(0, 90, 80, true, true);
        Assert.Equal(0, c.At(90), 9);

        // 表示の準備をしていた 90ms の間の報告が、まとめて届く
        for (var t = 8; t <= 88; t += 8) c.Drag(-t * 0.2, t, 90);
        Assert.Equal(0, c.At(90), 9);
        var previous = 0.0;
        for (var now = 96; now <= 320; now += 8)
        {
            c.Drag(-now * 0.2, now, now);
            var at = c.At(now);
            Assert.InRange(at - previous, 0, 0.06);
            previous = at;
        }

        // 追いついたあとは、指の位置（報告 1 回分ほど前）と一致する
        Assert.InRange(previous - (320 - 10) * 0.2 / 80, -0.003, 0.003);
    }

    [Theory]
    [InlineData(8.0, 60)]
    [InlineData(8.0, 144)]
    [InlineData(11.0, 60)]
    [InlineData(16.0, 60)]
    public void A_Steady_Finger_Moves_The_Picture_By_The_Same_Amount_Every_Frame(double reportMs, double hz)
    {
        var c = new SwipeCamera();
        var random = new Random(2);
        c.Grab(0, 0, 80, true, true);
        var positions = new List<double>();
        var next = 1;
        for (var now = 0.0; now < 900; now += 1000 / hz)
        {
            // 報告は 0〜1.5ms 遅れて届く
            for (; next * reportMs + random.NextDouble() * 1.5 <= now; next++) c.Drag(-next * reportMs * 0.05, next * reportMs, now);
            // 報告の間隔をつかむまでの慣らしは除く
            if (now > 350) positions.Add(c.At(now));
        }

        var steps = positions.Zip(positions.Skip(1), (a, b) => b - a).ToList();
        var expected = 0.05 / 80 * 1000 / hz;
        Assert.All(steps, step => Assert.InRange(step, expected * 0.97, expected * 1.03));
    }

    [Fact]
    public void The_Picture_Stops_Where_The_Fingers_Stop_Even_If_Reports_Stop_Too()
    {
        var c = new SwipeCamera();
        c.Grab(0, 0, 80, true, true);
        for (var t = 8; t <= 160; t += 8) c.Drag(-t * 0.2, t, t);

        Assert.Equal(32 / 80.0, c.At(200), 9);
        Assert.Equal(32 / 80.0, c.At(5000), 9);
    }
}
