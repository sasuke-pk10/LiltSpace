using LiltSpace.Core.Settings;

namespace LiltSpace.Win32;

public readonly record struct Rgb(byte R, byte G, byte B);
public readonly record struct IconBand(Rgb Top, Rgb Bottom);

public sealed record ThemeSpec(
    string Id,
    string DisplayName,
    IconBand IconLeft,
    IconBand IconCenter,
    IconBand IconRight,
    uint AccentArgb,
    uint AccentBrightArgb,
    uint AccentSoftArgb,
    uint AccentFillArgb,
    uint AccentFgArgb,
    uint DangerArgb,
    uint DangerFillArgb,
    uint TextPrimaryArgb,
    uint TextSecondaryArgb,
    uint HudBgArgb,
    uint HudBorderArgb,
    uint HudInactiveBarArgb,
    uint OverviewBarBgArgb,
    uint OverviewBarBorderArgb);

/// <summary>
/// Windows 11 ダーク Fluent 調の共通ニュートラル面トークンと精選 6 カラーテーマ（Python v1.4.1 完全準拠）。
/// </summary>
public static class ThemeCatalog
{
    public const string DefaultThemeId = AppSettings.DefaultTheme;

    // 全テーマ共通ニュートラル面・UI トークン (win32/theme.py と完全一致)
    public const uint SurfaceCanvasArgb = 0xFF202020;
    public const uint SurfaceCardArgb = 0xFF2B2B2B;
    public const uint SurfaceCardHoverArgb = 0xFF323232;
    public const uint SurfaceButtonArgb = 0xFF343434;
    public const uint SurfaceButtonHoverArgb = 0xFF3C3C3C;
    public const uint SurfaceMenuArgb = 0xF42C2C2C;
    public const uint MenuBorderArgb = 0xFF444444;
    public const uint HairlineArgb = 0xFF383838;
    public const uint HoverWashArgb = 0x14FFFFFF;
    public const uint HudSurfaceArgb = 0xE61B1F26;
    public const uint HudBorderArgb = 0x2EFFFFFF;
    public const uint HudInactiveBarArgb = 0x4DFFFFFF;
    public const uint DangerHoverArgb = 0x2AE85858;
    public const uint DangerArgb = 0xFFF28686;
    public const uint DangerFillArgb = 0xFFB84C4C;
    public const uint TextPrimaryArgb = 0xFFF3F3F3;
    public const uint TextSecondaryArgb = 0xFFA6A6AA;
    public const uint OverviewVeilArgb = 0x6B0C1018;
    public const uint OverviewBarBgArgb = 0x4D0C1018;
    public const uint OverviewBarBorderArgb = 0x14FFFFFF;
    public const uint OverviewLabelArgb = 0xFFE3E6EA;
    public const uint OverviewPanelArgb = 0xB8161A20;
    public const uint CaptionColorRef = 0x00202020; // COLORREF (0x00BBGGRR)
    public const uint BorderColorRef = 0x003D3D3D;

    public static readonly IReadOnlyList<string> Order =
        ["cobalt", "forest", "matcha", "violet", "plum", "slate"];

    private static uint MixArgb(uint baseArgb, uint accentArgb, double ratio)
    {
        var br = (baseArgb >> 16) & 0xFF;
        var bg = (baseArgb >> 8) & 0xFF;
        var bb = baseArgb & 0xFF;
        var ar = (accentArgb >> 16) & 0xFF;
        var ag = (accentArgb >> 8) & 0xFF;
        var ab = accentArgb & 0xFF;
        var r = (byte)Math.Clamp((int)Math.Round(br + (ar - br) * ratio), 0, 255);
        var g = (byte)Math.Clamp((int)Math.Round(bg + (ag - bg) * ratio), 0, 255);
        var b = (byte)Math.Clamp((int)Math.Round(bb + (ab - bb) * ratio), 0, 255);
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
    }

    private static ThemeSpec Build(
        string id,
        string displayName,
        IconBand left,
        IconBand center,
        IconBand right,
        uint accentArgb,
        uint accentFgArgb)
    {
        var accentBright = MixArgb(accentArgb, 0xFFFFFFFFu, 0.28);
        var accentSoft = (accentArgb & 0x00FFFFFFu) | 0x80000000u;
        var accentFill = MixArgb(SurfaceCardArgb, accentArgb, 0.18);
        return new ThemeSpec(
            id,
            displayName,
            left,
            center,
            right,
            accentArgb,
            accentBright,
            accentSoft,
            accentFill,
            accentFgArgb,
            DangerArgb,
            DangerFillArgb,
            TextPrimaryArgb,
            TextSecondaryArgb,
            HudSurfaceArgb,
            HudBorderArgb,
            HudInactiveBarArgb,
            OverviewBarBgArgb,
            OverviewBarBorderArgb);
    }

    private static readonly Dictionary<string, ThemeSpec> Themes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cobalt"] = Build(
            "cobalt", "クラシック・ブルー",
            new(new(0x4A, 0xA8, 0xA0), new(0x38, 0x90, 0x8A)),
            new(new(0x40, 0x88, 0xE0), new(0x2E, 0x72, 0xC8)),
            new(new(0xDE, 0x98, 0x44), new(0xC6, 0x80, 0x30)),
            0xFF58A4F0, 0xFF0B1828),
        ["forest"] = Build(
            "forest", "フォレスト",
            new(new(0xDE, 0xAC, 0x4E), new(0xC6, 0x92, 0x38)),
            new(new(0x38, 0xAE, 0x70), new(0x28, 0x94, 0x5C)),
            new(new(0x52, 0x86, 0xB2), new(0x3E, 0x70, 0x9C)),
            0xFF4AC482, 0xFF081E12),
        ["matcha"] = Build(
            "matcha", "抹茶・和紙",
            new(new(0xE2, 0xDA, 0xC2), new(0xCA, 0xC0, 0xA6)),
            new(new(0x56, 0xAC, 0x66), new(0x42, 0x92, 0x52)),
            new(new(0xD4, 0x72, 0x4E), new(0xBC, 0x5C, 0x3A)),
            0xFF68C276, 0xFF0C1E10),
        ["violet"] = Build(
            "violet", "すみれ",
            new(new(0x60, 0x8E, 0xC2), new(0x4C, 0x76, 0xAA)),
            new(new(0x90, 0x68, 0xD6), new(0x78, 0x52, 0xC0)),
            new(new(0xDE, 0x7C, 0x70), new(0xC6, 0x64, 0x5A)),
            0xFFA47EE8, 0xFF180E2C),
        ["plum"] = Build(
            "plum", "プラム・ボタニカル",
            new(new(0xDA, 0xBA, 0x86), new(0xC2, 0xA0, 0x6C)),
            new(new(0xA2, 0x64, 0xAE), new(0x8A, 0x4E, 0x96)),
            new(new(0x58, 0xA2, 0x82), new(0x44, 0x8A, 0x6C)),
            0xFFBA7CC6, 0xFF220E26),
        ["slate"] = Build(
            "slate", "モノ・スレート",
            new(new(0xB8, 0xC0, 0xCA), new(0xA0, 0xA8, 0xB4)),
            new(new(0x7C, 0x86, 0x94), new(0x66, 0x70, 0x7E)),
            new(new(0x56, 0x5E, 0x6A), new(0x44, 0x4C, 0x58)),
            0xFFD4DAE4, 0xFF14161A),
    };

    public static string Normalize(string? id) => AppSettings.NormalizeTheme(id);

    public static ThemeSpec Get(string? id = null) => Themes[Normalize(id)];

    public static IReadOnlyList<ThemeSpec> All() => Order.Select(k => Themes[k]).ToList();

    /// <summary>
    /// ロゴの 3 本の棒の色を、左・中央・右の順に繰り返す。暗い面の上で沈む色は、見分けられる明るさまで白を混ぜる。
    /// </summary>
    public static uint LogoBarArgb(ThemeSpec theme, int index)
    {
        var c = (index % 3) switch { 0 => theme.IconLeft.Top, 1 => theme.IconCenter.Top, _ => theme.IconRight.Top };
        const double darkest = 120;
        var luma = 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
        return luma >= darkest ? RgbToArgb(c) : MixArgb(RgbToArgb(c), 0xFFFFFFFFu, (darkest - luma) / (255 - luma));
    }

    public static uint RgbToArgb(Rgb c, byte alpha = 255) =>
        ((uint)alpha << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
}
