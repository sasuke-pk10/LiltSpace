namespace LiltSpace.Win32;
internal static class Slow
{
    public const int F = 1;
    public static long GetTimestamp() => System.Diagnostics.Stopwatch.GetTimestamp() / F;
    private static readonly List<nint> Wins = [];
    private static readonly Mutex Cap = new(false, "LS_CAP");
    private static int _depth;
    public static bool Exclude(nint h) { lock (Wins) Wins.Add(h); return true; }
    private static void Set(uint v) { lock (Wins) foreach (var h in Wins) NativeMethods.SetWindowDisplayAffinity(h, v); NativeMethods.DwmFlush(); NativeMethods.DwmFlush(); }
    public static void Begin() { if (_depth++ > 0) return; try { Cap.WaitOne(); } catch (AbandonedMutexException) { } Set(0x11); }
    public static void End() { if (--_depth > 0) return; Set(0); Cap.ReleaseMutex(); }
    public static bool Grab(Func<bool> f) { Begin(); try { return f(); } finally { End(); } }
}
