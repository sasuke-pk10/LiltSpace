using System.Reflection;
using System.Runtime.InteropServices;
using LiltSpace.App;
using LiltSpace.Win32;

namespace LiltSpace.Core.Tests;

public sealed class NativeInteropTests
{
    [Fact]
    public void Every_DllImport_Entry_Point_Resolves_On_Windows()
    {
        if (!OperatingSystem.IsWindows()) return;

        var missing = new List<string>();
        foreach (var type in new[] { typeof(NativeMethods), typeof(PackageIdentity) })
        {
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            foreach (var m in methods)
            {
                var import = m.GetCustomAttribute<DllImportAttribute>();
                if (import is null) continue;
                if (!NativeLibrary.TryLoad(import.Value, out var lib))
                {
                    missing.Add($"{type.Name}.{m.Name}: {import.Value} を読み込めない");
                    continue;
                }
                var entry = import.EntryPoint ?? m.Name;
                var candidates = new List<string> { entry };
                if (!import.ExactSpelling)
                {
                    candidates.Add(entry + (import.CharSet == CharSet.Unicode ? "W" : "A"));
                }
                if (!candidates.Any(name => NativeLibrary.TryGetExport(lib, name, out _)))
                {
                    missing.Add($"{type.Name}.{m.Name}: {import.Value}!{entry}");
                }
            }
        }

        Assert.Empty(missing);
    }
}
