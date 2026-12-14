using System.Buffers.Binary;
using System.Xml.Linq;
using LiltSpace.App;

namespace LiltSpace.Core.Tests;

public sealed class MsixPackagingTests
{
    [Fact]
    public void PackageIdentity_StartupTaskRegistryPathAndStates_MatchWindowsSpec()
    {
        var path = PackageIdentity.GetStartupTaskRegistryPath("sasuke-pk10.LiltSpace_1234567890abc");
        Assert.Equal(
            @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\sasuke-pk10.LiltSpace_1234567890abc\LiltSpaceStartup",
            path);

        Assert.False(PackageIdentity.IsStateEnabled(PackageIdentity.StartupStateDisabled));
        Assert.False(PackageIdentity.IsStateEnabled(PackageIdentity.StartupStateDisabledByUser));
        Assert.True(PackageIdentity.IsStateEnabled(PackageIdentity.StartupStateEnabled));
        Assert.False(PackageIdentity.IsStateEnabled(PackageIdentity.StartupStateDisabledByPolicy));
        Assert.True(PackageIdentity.IsStateEnabled(PackageIdentity.StartupStateEnabledByPolicy));

        Assert.Throws<ArgumentException>(() => PackageIdentity.GetStartupTaskRegistryPath(""));
        Assert.Throws<ArgumentException>(() => PackageIdentity.GetStartupTaskRegistryPath("pfn", ""));
    }

    [Fact]
    public void AppxManifest_HasRequiredStoreElementsAndMatchingAssets()
    {
        var repoRoot = FindRepoRoot();
        var msixDir = Path.Combine(repoRoot, "installer", "LiltSpace.Msix");
        var manifestPath = Path.Combine(msixDir, "AppxManifest.xml");
        Assert.True(File.Exists(manifestPath), $"Missing AppxManifest.xml at {manifestPath}");

        var doc = XDocument.Load(manifestPath);
        XNamespace ns = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
        XNamespace uap = "http://schemas.microsoft.com/appx/manifest/uap/windows10";
        XNamespace uap5 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/5";
        XNamespace uap10 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/10";
        XNamespace desktop = "http://schemas.microsoft.com/appx/manifest/desktop/windows10";
        XNamespace rescap = "http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities";

        var identity = doc.Root?.Element(ns + "Identity");
        Assert.NotNull(identity);
        Assert.Equal("x64", identity!.Attribute("ProcessorArchitecture")?.Value);

        var tdf = doc.Root?.Element(ns + "Dependencies")?.Element(ns + "TargetDeviceFamily");
        Assert.NotNull(tdf);
        Assert.Equal("Windows.Desktop", tdf!.Attribute("Name")?.Value);
        Assert.Equal("10.0.19041.0", tdf.Attribute("MinVersion")?.Value);

        var caps = doc.Root?.Element(ns + "Capabilities")?.Elements(rescap + "Capability").Select(e => e.Attribute("Name")?.Value).ToList();
        Assert.NotNull(caps);
        Assert.Contains("runFullTrust", caps!);

        var app = doc.Root?.Element(ns + "Applications")?.Element(ns + "Application");
        Assert.NotNull(app);
        Assert.Equal("LiltSpace.exe", app!.Attribute("Executable")?.Value);
        Assert.Equal("Windows.FullTrustApplication", app.Attribute("EntryPoint")?.Value);

        var startupExt = app.Element(ns + "Extensions")?.Elements(desktop + "Extension")
            .FirstOrDefault(e => e.Attribute("Category")?.Value == "windows.startupTask");
        Assert.NotNull(startupExt);
        Assert.Equal("--background", startupExt!.Attribute(uap10 + "Parameters")?.Value);

        var startupTask = startupExt.Element(desktop + "StartupTask");
        Assert.NotNull(startupTask);
        Assert.Equal(PackageIdentity.StartupTaskId, startupTask!.Attribute("TaskId")?.Value);

        var alias = app.Element(ns + "Extensions")?.Elements(uap5 + "Extension")
            .FirstOrDefault(e => e.Attribute("Category")?.Value == "windows.appExecutionAlias")
            ?.Element(uap5 + "AppExecutionAlias")
            ?.Element(uap5 + "ExecutionAlias");
        Assert.NotNull(alias);
        Assert.Equal("LiltSpace.exe", alias!.Attribute("Alias")?.Value);

        // 必須アセットの実在と PNG 寸法を全件検証
        var expectedAssets = new (string FileName, int Width, int Height)[]
        {
            ("StoreLogo.png", 50, 50),
            ("StoreLogo.scale-200.png", 100, 100),
            ("Square44x44Logo.png", 44, 44),
            ("Square44x44Logo.scale-200.png", 88, 88),
            ("Square44x44Logo.targetsize-48.png", 48, 48),
            ("Square44x44Logo.altform-unplated_targetsize-48.png", 48, 48),
            ("Square44x44Logo.targetsize-256.png", 256, 256),
            ("Square44x44Logo.altform-unplated_targetsize-256.png", 256, 256),
            ("SmallTile.png", 71, 71),
            ("SmallTile.scale-200.png", 142, 142),
            ("Square150x150Logo.png", 150, 150),
            ("Square150x150Logo.scale-200.png", 300, 300),
            ("Wide310x150Logo.png", 310, 150),
            ("Wide310x150Logo.scale-200.png", 620, 300),
            ("LargeTile.png", 310, 310),
            ("LargeTile.scale-200.png", 620, 620),
        };

        foreach (var (fileName, expW, expH) in expectedAssets)
        {
            var fullPath = Path.Combine(msixDir, "Assets", fileName);
            Assert.True(File.Exists(fullPath), $"Missing MSIX asset: {fileName}");
            var bytes = File.ReadAllBytes(fullPath);
            Assert.True(bytes.Length >= 24, $"Invalid PNG length: {fileName}");
            Assert.Equal((byte)0x89, bytes[0]);
            Assert.Equal((byte)'P', bytes[1]);
            Assert.Equal((byte)'N', bytes[2]);
            Assert.Equal((byte)'G', bytes[3]);
            var w = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
            var h = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
            Assert.Equal(expW, w);
            Assert.Equal(expH, h);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "LiltSpace.slnx"))) return dir;
            dir = Path.GetDirectoryName(dir) ?? "";
        }
        throw new DirectoryNotFoundException("Could not locate repository root (LiltSpace.slnx).");
    }
}
