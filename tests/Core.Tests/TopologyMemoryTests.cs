using LiltSpace.Core.Recovery;
using LiltSpace.Core.Spaces;

namespace LiltSpace.Core.Tests;

public sealed class TopologyMemoryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "LiltSpaceTopo_" + Guid.NewGuid().ToString("N"));

    public TopologyMemoryTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static WindowRef W(long h) => new(h, (int)h + 1000, $"Class{h}");

    private static RememberedMonitorLayout Mon(string id, int active, params WindowRef[][] spaces) =>
        new(id, active, spaces.Select(ws => new RememberedSpace(null, ws)).ToList());

    private static TopologySnapshot Snapshot(string key, int rectX = 10, long? lastFocused = null) =>
        new(key,
        [
            new TopologyMonitor("stable-a", @"\\.\DISPLAY1", true, 0, 0, 1920, 1080, 0,
            [
                new TopologySpace(lastFocused, [new TopologyWindow(W(1), new SavedRect(rectX, 20, 800, 600), false)]),
            ]),
        ]);

    [Fact]
    public void Topology_Key_Ignores_Order_And_Case_And_Is_Absent_Without_Monitors()
    {
        Assert.Equal(TopologyKey.From(["B-Mon", "a-mon"]), TopologyKey.From(["A-MON", "b-mon"]));
        Assert.NotEqual(TopologyKey.From(["a"]), TopologyKey.From(["a", "b"]));
        Assert.Null(TopologyKey.From([]));
    }

    [Fact]
    public void Renumbered_Monitor_Keeps_Its_Spaces_Without_Merging()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var w2 = W(2);
        var w3 = W(3);
        var alive = new HashSet<WindowRef> { w1, w2, w3 };
        sm.Reconcile(["D1", "D2"], [new(w1, "D1"), new(w2, "D2")], alive.Contains, "D1",
            stableIds: new Dictionary<string, string> { ["D1"] = "laptop", ["D2"] = "external" });
        sm.AddSpace("D2");
        sm.Reconcile(["D1", "D2"], [new(w1, "D1"), new(w3, "D2")], alive.Contains, "D1",
            stableIds: new Dictionary<string, string> { ["D1"] = "laptop", ["D2"] = "external" });

        var plan = sm.Reconcile(["D1", "D5"], [new(w1, "D1"), new(w3, "D5")], alive.Contains, "D1",
            stableIds: new Dictionary<string, string> { ["D1"] = "laptop", ["D5"] = "external" });

        Assert.Equal(new SpaceStatus(2, 2), sm.GetStatus("D5"));
        Assert.Equal([w2], sm.GetMonitorSnapshot("D5").Spaces[0].Windows);
        Assert.Equal([w3], sm.GetMonitorSnapshot("D5").Spaces[1].Windows);
        Assert.Equal(new SpaceStatus(1, 1), sm.GetStatus("D1"));
        Assert.Empty(plan.Hide);
        Assert.Empty(plan.Show);
    }

    [Fact]
    public void Monitor_Reconnected_Under_A_New_Number_Gets_Its_Spaces_Back()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var w2 = W(2);
        var w3 = W(3);
        var alive = new HashSet<WindowRef> { w1, w2, w3 };
        var both = new Dictionary<string, string> { ["D1"] = "laptop", ["D2"] = "external" };
        sm.Reconcile(["D1", "D2"], [new(w1, "D1"), new(w2, "D2")], alive.Contains, "D1", stableIds: both);
        sm.AddSpace("D2");
        sm.Reconcile(["D1", "D2"], [new(w1, "D1"), new(w3, "D2")], alive.Contains, "D1", stableIds: both);

        sm.Reconcile(["D1"], [new(w1, "D1"), new(w3, "D1")], alive.Contains, "D1",
            stableIds: new Dictionary<string, string> { ["D1"] = "laptop" });
        Assert.Equal(3, sm.GetStatus("D1").Total);

        sm.Reconcile(["D1", "D7"], [new(w1, "D1"), new(w3, "D1")], alive.Contains, "D1",
            stableIds: new Dictionary<string, string> { ["D1"] = "laptop", ["D7"] = "external" });

        Assert.Equal(new SpaceStatus(1, 1), sm.GetStatus("D1"));
        Assert.Equal(2, sm.GetStatus("D7").Total);
        Assert.Contains(w2, sm.GetMonitorSnapshot("D7").Spaces.SelectMany(s => s.Windows));
        Assert.Contains(w3, sm.GetMonitorSnapshot("D7").Spaces.SelectMany(s => s.Windows));
    }

    [Fact]
    public void Another_Monitor_Taking_The_Same_Number_Does_Not_Get_The_Unplugged_Monitors_Spaces()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var w2 = W(2);
        var w3 = W(3);
        var alive = new HashSet<WindowRef> { w1, w2, w3 };
        var withX = new Dictionary<string, string> { ["D1"] = "laptop", ["D2"] = "monitor-x" };
        sm.Reconcile(["D1", "D2"], [new(w1, "D1"), new(w2, "D2")], alive.Contains, "D1", stableIds: withX);
        sm.AddSpace("D2");
        sm.Reconcile(["D1", "D2"], [new(w1, "D1"), new(w3, "D2")], alive.Contains, "D1", stableIds: withX);
        sm.Reconcile(["D1"], [new(w1, "D1"), new(w3, "D1")], alive.Contains, "D1",
            stableIds: new Dictionary<string, string> { ["D1"] = "laptop" });

        var plugY = sm.Reconcile(["D1", "D2"], [new(w1, "D1"), new(w3, "D1")], alive.Contains, "D1",
            stableIds: new Dictionary<string, string> { ["D1"] = "laptop", ["D2"] = "monitor-y" });

        Assert.Equal(new SpaceStatus(1, 1), sm.GetStatus("D2"));
        Assert.Empty(sm.GetMonitorSnapshot("D2").Spaces[0].Windows);
        Assert.DoesNotContain(plugY.EffectiveRelocate, r => r.TargetMonitorId == "D2");

        sm.Reconcile(["D1", "D2", "D3"], [new(w1, "D1"), new(w3, "D1")], alive.Contains, "D1",
            stableIds: new Dictionary<string, string> { ["D1"] = "laptop", ["D2"] = "monitor-y", ["D3"] = "monitor-x" });

        Assert.Equal([[w2], [w3]], sm.GetMonitorSnapshot("D3").Spaces.Select(s => s.Windows.ToArray()));
        Assert.Equal([w1], sm.GetMonitorSnapshot("D1").Spaces.Single().Windows);
    }

    [Fact]
    public void Two_Monitors_Swapping_Numbers_Keep_Their_Own_Spaces()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var w2 = W(2);
        var w3 = W(3);
        var alive = new HashSet<WindowRef> { w1, w2, w3 };
        var before = new Dictionary<string, string> { ["D1"] = "panel-a", ["D2"] = "panel-b" };
        sm.Reconcile(["D1", "D2"], [new(w1, "D1"), new(w2, "D2")], alive.Contains, "D1", stableIds: before);
        sm.AddSpace("D2");
        sm.Reconcile(["D1", "D2"], [new(w1, "D1"), new(w3, "D2")], alive.Contains, "D1", stableIds: before);

        var plan = sm.Reconcile(["D1", "D2"], [new(w1, "D2"), new(w3, "D1")], alive.Contains, "D2",
            stableIds: new Dictionary<string, string> { ["D1"] = "panel-b", ["D2"] = "panel-a" });

        Assert.Equal([[w2], [w3]], sm.GetMonitorSnapshot("D1").Spaces.Select(s => s.Windows.ToArray()));
        Assert.Equal(new SpaceStatus(2, 2), sm.GetStatus("D1"));
        Assert.Equal([w1], sm.GetMonitorSnapshot("D2").Spaces.Single().Windows);
        Assert.Empty(plan.Hide);
        Assert.Empty(plan.Show);
    }

    [Fact]
    public void Restored_Layout_Focuses_The_Window_Last_Used_In_The_Active_Space()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var w2 = W(2);
        var w3 = W(3);
        var alive = new HashSet<WindowRef> { w1, w2, w3 };
        sm.Reconcile(["M1"], [new(w1, "M1"), new(w2, "M1"), new(w3, "M1")], alive.Contains, "M1");

        var plan = sm.ApplyTopologyLayout(
            [new RememberedMonitorLayout("M1", 1, [new RememberedSpace(null, [w1]), new RememberedSpace(w3.Handle, [w2, w3])])],
            [new(w1, "M1"), new(w2, "M1"), new(w3, "M1")],
            alive.Contains,
            TopologyApplyMode.Startup);

        Assert.Equal(w3.Handle, plan.Focus);
        Assert.Equal(w3.Handle, sm.GetMonitorSnapshot("M1").Spaces[1].LastFocusedHandle);
    }

    [Fact]
    public void Remembered_Windows_Return_To_Their_Monitor_Space_And_Active_Space()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var w2 = W(2);
        var w3 = W(3);
        var alive = new HashSet<WindowRef> { w1, w2, w3 };
        sm.Reconcile(["M1", "M2"], [new(w1, "M1"), new(w2, "M1"), new(w3, "M1")], alive.Contains, "M1");

        var plan = sm.ApplyTopologyLayout(
            [Mon("M1", 0, [w1]), Mon("M2", 1, [w2], [w3])],
            [new(w1, "M1"), new(w2, "M1"), new(w3, "M1")],
            alive.Contains,
            TopologyApplyMode.Startup);

        Assert.Equal([w1], sm.ActiveWindows("M1"));
        Assert.Equal(new SpaceStatus(2, 2), sm.GetStatus("M2"));
        Assert.Equal([w2], sm.GetMonitorSnapshot("M2").Spaces[0].Windows);
        Assert.Equal([w3], sm.ActiveWindows("M2"));
        Assert.Equal([w2], plan.Hide);
        Assert.Contains(plan.EffectiveRelocate, r => r.Window == w2 && r.TargetMonitorId == "M2");
        Assert.Contains(plan.EffectiveRelocate, r => r.Window == w3 && r.TargetMonitorId == "M2");
        Assert.DoesNotContain(plan.EffectiveRelocate, r => r.Window == w1);
    }

    [Fact]
    public void Unremembered_Window_Moves_Together_With_Its_Space_Mates()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var w2 = W(2);
        var wNew = W(9);
        var alive = new HashSet<WindowRef> { w1, w2, wNew };
        sm.Reconcile(["M1", "M2"], [new(w1, "M1")], alive.Contains, "M1");
        sm.AddSpace("M1");
        sm.Reconcile(["M1", "M2"], [new(w2, "M1"), new(wNew, "M1")], alive.Contains, "M1");

        var plan = sm.ApplyTopologyLayout(
            [Mon("M1", 0, [w1]), Mon("M2", 0, [w2])],
            [new(w1, "M1"), new(w2, "M1"), new(wNew, "M1")],
            alive.Contains,
            TopologyApplyMode.DisplayChange);

        Assert.Equal([w2, wNew], sm.ActiveWindows("M2"));
        Assert.Contains(plan.EffectiveRelocate, r => r.Window == wNew && r.TargetMonitorId == "M2");
        Assert.Equal(new SpaceStatus(1, 1), sm.GetStatus("M1"));
    }

    [Fact]
    public void After_A_Display_Change_Remembered_Windows_Get_Their_Place_Back_Even_On_The_Same_Monitor()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var alive = new HashSet<WindowRef> { w1 };
        sm.Reconcile(["M1"], [new(w1, "M1")], alive.Contains, "M1");

        var plan = sm.ApplyTopologyLayout([Mon("M1", 0, [w1])], [new(w1, "M1")], alive.Contains, TopologyApplyMode.DisplayChange);

        Assert.Contains(plan.EffectiveRelocate, r => r.Window == w1 && r.TargetMonitorId == "M1");
        Assert.Empty(plan.Hide);
        Assert.Empty(plan.Show);
    }

    [Fact]
    public void At_Startup_Windows_Opened_While_Stopped_Join_The_Remembered_Active_Space_Of_Their_Monitor()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var w2 = W(2);
        var n1 = W(8);
        var alive = new HashSet<WindowRef> { w1, w2, n1 };
        sm.Reconcile(["M1"], [new(w1, "M1"), new(w2, "M1"), new(n1, "M1")], alive.Contains, "M1");

        var plan = sm.ApplyTopologyLayout([Mon("M1", 1, [w1, w2], [])], [new(w1, "M1"), new(w2, "M1"), new(n1, "M1")], alive.Contains, TopologyApplyMode.Startup);

        Assert.Equal(new SpaceStatus(2, 2), sm.GetStatus("M1"));
        Assert.Equal([n1], sm.ActiveWindows("M1"));
        Assert.Equal([w1, w2], plan.Hide);
        Assert.Empty(plan.EffectiveRelocate);
    }

    [Fact]
    public void Space_Of_Only_New_Windows_Stays_Whole_At_The_End_Instead_Of_Joining_The_Active_Space()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var n1 = W(8);
        var n2 = W(9);
        var alive = new HashSet<WindowRef> { w1, n1, n2 };
        sm.Reconcile(["M1"], [new(w1, "M1")], alive.Contains, "M1");
        sm.AddSpace("M1");
        sm.Reconcile(["M1"], [new(n1, "M1"), new(n2, "M1")], alive.Contains, "M1");

        sm.ApplyTopologyLayout([Mon("M1", 0, [w1])], [new(w1, "M1"), new(n1, "M1"), new(n2, "M1")], alive.Contains, TopologyApplyMode.DisplayChange);

        var spaces = sm.GetMonitorSnapshot("M1").Spaces;
        Assert.Equal(2, spaces.Count);
        Assert.Equal([w1], spaces[0].Windows);
        Assert.Equal([n1, n2], spaces[1].Windows);
        Assert.Equal(1, sm.GetStatus("M1").Current);
    }

    [Fact]
    public void Closed_Windows_Are_Dropped_And_Spaces_Left_Empty_Disappear()
    {
        var sm = new SpaceManager();
        var w1 = W(1);
        var w3 = W(3);
        var dead = W(2);
        var alive = new HashSet<WindowRef> { w1, w3 };
        sm.Reconcile(["M1"], [new(w1, "M1"), new(w3, "M1")], alive.Contains, "M1");

        sm.ApplyTopologyLayout([Mon("M1", 2, [w1], [dead], [w3])], [new(w1, "M1"), new(w3, "M1")], alive.Contains, TopologyApplyMode.DisplayChange);

        var spaces = sm.GetMonitorSnapshot("M1").Spaces;
        Assert.Equal(2, spaces.Count);
        Assert.Equal([w3], sm.ActiveWindows("M1"));
    }

    [Fact]
    public void Memory_Keeps_Only_The_16_Most_Recently_Used_Topologies()
    {
        var memory = new TopologyLayoutMemory();
        for (var i = 0; i < 17; i++) memory.Put(Snapshot($"key{i}"));
        memory.Get("key1");
        memory.Put(Snapshot("key17"));

        Assert.Equal(TopologyLayoutMemory.Capacity, memory.All.Count);
        Assert.Equal(["key17", "key1"], memory.All.Take(2).Select(s => s.Key));
        Assert.Null(memory.Get("key0"));
        Assert.Null(memory.Get("key2"));
        Assert.NotNull(memory.Get("key3"));
    }

    [Fact]
    public void A_Few_Pixels_Of_Drift_Does_Not_Count_As_A_Change()
    {
        var memory = new TopologyLayoutMemory();
        Assert.True(memory.Put(Snapshot("k", rectX: 10)));
        Assert.False(memory.Put(Snapshot("k", rectX: 13)));
        Assert.True(memory.Put(Snapshot("k", rectX: 40)));
    }

    [Fact]
    public void Saved_Monitors_Match_By_Stable_Id_Then_Device_Name_Then_Primary_And_Position()
    {
        TopologyMonitor Saved(string stable, string device, bool primary, int left) =>
            new(stable, device, primary, left, 0, 1920, 1080, 0, []);

        var byStable = TopologyMatcher.Match(
            [Saved("ext", @"\\.\DISPLAY2", false, 1920), Saved("lap", @"\\.\DISPLAY1", true, 0)],
            [new("D9", "lap", true, 0, 0), new("D5", "ext", false, 1920, 0)]);
        Assert.Equal("D5", byStable[0]);
        Assert.Equal("D9", byStable[1]);

        var byDevice = TopologyMatcher.Match(
            [Saved("old-a", "D1", true, 0), Saved("old-b", "D2", false, 1920)],
            [new("D2", "new-b", false, -1920, 0), new("D1", "new-a", true, 0, 0)]);
        Assert.Equal("D1", byDevice[0]);
        Assert.Equal("D2", byDevice[1]);

        var byPosition = TopologyMatcher.Match(
            [Saved("x", "X1", false, 1920), Saved("y", "X2", true, 0), Saved("z", "X3", false, -1920)],
            [new("A", "p", true, 0, 0), new("B", "q", false, -2560, 0), new("C", "r", false, 1920, 0)]);
        Assert.Equal("C", byPosition[0]);
        Assert.Equal("A", byPosition[1]);
        Assert.Equal("B", byPosition[2]);
    }

    [Fact]
    public void Layout_File_Keeps_Every_Topology_For_The_Same_Logon_Only()
    {
        var store = new SessionLayoutStore(Path.Combine(_tempDir, "session-layout.json"));
        var memory = new TopologyLayoutMemory();
        memory.Put(Snapshot("one"));
        memory.Put(Snapshot("two", rectX: 50, lastFocused: 1));

        Assert.True(store.SaveTopologies(memory.All, sessionId: 3, logonLuid: "00000000:00000001"));

        var loaded = store.Load(expectedSessionId: 3, expectedLogonLuid: "00000000:00000001");
        Assert.NotNull(loaded);
        var restored = SessionLayoutStore.ReadTopologies(loaded);
        Assert.Equal(["two", "one"], restored.Select(t => t.Key).ToArray());
        Assert.Equal(new SavedRect(50, 20, 800, 600), restored[0].Monitors[0].Spaces[0].Windows[0].Rect);
        Assert.Equal(1, restored[0].Monitors[0].Spaces[0].LastFocused);
        Assert.Null(store.Load(expectedSessionId: 4, expectedLogonLuid: "00000000:00000001"));
        Assert.Null(store.Load(expectedSessionId: 3, expectedLogonLuid: "00000000:00000002"));

        store.Clear();
        Assert.Null(store.Load(expectedSessionId: 3, expectedLogonLuid: "00000000:00000001"));
    }

    [Fact]
    public void Layout_File_From_The_Previous_Version_Is_Converted_For_The_Current_Monitors()
    {
        var path = Path.Combine(_tempDir, "session-layout.json");
        File.WriteAllText(path, """
        {
          "version": 1,
          "sessionId": 3,
          "savedAtUtc": "2026-12-01T00:00:00Z",
          "monitors": [
            { "monitorId": "\\\\.\\DISPLAY1", "activeIndex": 1,
              "spaces": [ { "windows": [ { "handle": 1, "processId": 1001, "className": "Class1" } ] },
                          { "windows": [ { "handle": 2, "processId": 1002, "className": "Class2" } ], "lastFocusedHandle": 2 } ] }
          ]
        }
        """);
        var store = new SessionLayoutStore(path);

        var loaded = store.Load(expectedSessionId: 3);
        Assert.NotNull(loaded);
        var converted = SessionLayoutStore.ConvertLegacy(loaded, [new(@"\\.\DISPLAY1", "lap", true, 0, 0)]);

        Assert.NotNull(converted);
        var monitor = Assert.Single(converted.Monitors);
        Assert.Equal("lap", monitor.StableId);
        Assert.Equal(1, monitor.ActiveIndex);
        Assert.Equal(W(2), monitor.Spaces[1].Windows[0].Window);
        Assert.Equal(2, monitor.Spaces[1].LastFocused);
        Assert.Equal(TopologyKey.From(["lap"]), converted.Key);
    }

    [Fact]
    public void Layout_File_From_The_Previous_Version_Still_Converts_When_Monitor_Numbers_Changed()
    {
        var path = Path.Combine(_tempDir, "session-layout.json");
        File.WriteAllText(path, """
        {
          "version": 1,
          "sessionId": 3,
          "savedAtUtc": "2026-12-01T00:00:00Z",
          "monitors": [
            { "monitorId": "\\\\.\\DISPLAY1", "activeIndex": 0, "spaces": [ { "windows": [ { "handle": 1, "processId": 1001, "className": "Class1" } ] } ] },
            { "monitorId": "\\\\.\\DISPLAY2", "activeIndex": 0, "spaces": [ { "windows": [ { "handle": 2, "processId": 1002, "className": "Class2" } ] } ] }
          ]
        }
        """);
        var loaded = new SessionLayoutStore(path).Load(expectedSessionId: 3);
        Assert.NotNull(loaded);

        var converted = SessionLayoutStore.ConvertLegacy(loaded, [new(@"\\.\DISPLAY5", "ext", false, 1920, 0), new(@"\\.\DISPLAY4", "lap", true, 0, 0)]);

        Assert.NotNull(converted);
        Assert.Equal(2, converted.Monitors.Count);
        Assert.Equal(["ext", "lap"], converted.Monitors.Select(m => m.StableId).Order().ToArray());
        Assert.Equal(TopologyKey.From(["lap", "ext"]), converted.Key);
    }
}
