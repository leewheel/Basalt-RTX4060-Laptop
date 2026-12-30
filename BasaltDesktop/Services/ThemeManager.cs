using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace BasaltDesktop.Services;

public sealed record ThemePalette(
    string Id, string Name, string Desc, bool IsLight,
    string Bg, string Sidebar, string Panel, string Panel2, string Panel3, string Input,
    string Border, string BorderStrong, string Text, string TextDim, string TextFaint,
    string Accent, string AccentInk, string Green, string Red, string Yellow, string Blue, string Violet, string CodeBg);

/// <summary>六套配色主题：所有界面颜色都由同一套语义画笔统一派生，切换时原地改色即可实时刷新整个 UI（含内嵌 Web 控制台）。</summary>
public static class ThemeManager
{
    public static readonly IReadOnlyList<ThemePalette> Palettes = new List<ThemePalette>
    {
        new("amber", "极夜橙", "默认 · 深空黑 + 余烬橙", false,
            "#0B0E13", "#0E1218", "#141922", "#1B222D", "#222B38", "#0D1117",
            "#232B37", "#2E3847", "#E8EDF3", "#8B95A7", "#7E8A9E",
            "#FF8A2A", "#1A0F04", "#3FB950", "#F85149", "#E3A83A", "#58A6FF", "#A78BFA", "#0A0D12"),
        new("ocean", "深海蓝", "冷冽深海 + 冰川蓝", false,
            "#07111C", "#0A1624", "#0E1D2E", "#13273C", "#1A3450", "#06101A",
            "#1B3550", "#274A6B", "#E8F2FB", "#90ABC4", "#7391AB",
            "#38BDF8", "#04141F", "#34D399", "#F87171", "#FBBF24", "#60A5FA", "#A78BFA", "#050E17"),
        new("aurora", "极光紫", "暮夜紫罗兰 + 极光紫", false,
            "#0C0917", "#110D20", "#17122A", "#211A3A", "#2E2450", "#0A0714",
            "#2F2550", "#493A76", "#F1ECFF", "#A99BC9", "#8D80AC",
            "#C084FC", "#1A0B2E", "#34D399", "#FB7185", "#FBBF24", "#818CF8", "#F0ABFC", "#080611"),
        new("emerald", "翡翠绿", "墨绿森林 + 翡翠绿", false,
            "#06110D", "#0A1813", "#0E211A", "#142D24", "#1D3E31", "#05100B",
            "#1F3D2F", "#2E5A46", "#E7F6EE", "#95B8A8", "#7A9C8D",
            "#34D399", "#04150F", "#4ADE80", "#F87171", "#FBBF24", "#60A5FA", "#A78BFA", "#040E0A"),
        new("crimson", "赤霞红", "暗夜酒红 + 珊瑚绯红", false,
            "#120A0B", "#180D0F", "#201216", "#2C1A1E", "#3A2328", "#0F0809",
            "#3C2329", "#57343C", "#F7EBED", "#C1A0A6", "#A4868D",
            "#FF7A8A", "#1F0A0D", "#4ADE80", "#FF6B6B", "#FBBF24", "#60A5FA", "#C084FC", "#0C0607"),
        new("dawn", "晨曦白", "浅色暖纸 + 陶土橙", true,
            "#F3F1EC", "#EAE6DD", "#FBFAF6", "#F1EEE6", "#E5E1D6", "#FFFFFF",
            "#D8D2C5", "#BDB5A6", "#20252D", "#59616E", "#5F6875",
            "#B63E0A", "#FFFFFF", "#166534", "#B91C1C", "#854D0E", "#1D4ED8", "#6D28D9", "#EFEBE1"),
    };

    public static string CurrentId { get; private set; } = "amber";
    public static ThemePalette Current => Palettes.FirstOrDefault(p => p.Id == CurrentId) ?? Palettes[0];
    public static event Action? Changed;

    private static readonly Dictionary<string, string> LegacyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["#0B0E13"] = "BgBrush", ["#0E1218"] = "SidebarBrush", ["#141922"] = "PanelBrush",
        ["#1B222D"] = "Panel2Brush", ["#222B38"] = "Panel3Brush", ["#0D1117"] = "InputBrush",
        ["#232B37"] = "BorderBrush", ["#2E3847"] = "BorderStrongBrush", ["#E8EDF3"] = "TextBrush",
        ["#8B95A7"] = "TextDimBrush", ["#7E8A9E"] = "TextFaintBrush", ["#FF8A2A"] = "AccentBrush",
        ["#80FF8A2A"] = "SelectionBrush", ["#C06A24"] = "FocusBorderBrush",
        ["#3FB950"] = "GreenBrush", ["#4CD06A"] = "GreenBrush", ["#34D399"] = "GreenBrush",
        ["#12261A"] = "GreenSoftBrush", ["#102018"] = "GreenSoftBrush", ["#234A2E"] = "GreenBorderBrush",
        ["#F85149"] = "RedBrush", ["#F87171"] = "RedBrush", ["#FF6B6B"] = "RedBrush",
        ["#2A1414"] = "RedSoftBrush", ["#FF8179"] = "DangerFgBrush", ["#FFB4AE"] = "DangerFgBrush",
        ["#221315"] = "DangerBgBrush", ["#5A2A2E"] = "DangerBorderBrush",
        ["#D29922"] = "YellowBrush", ["#E3A83A"] = "YellowBrush", ["#E3C07A"] = "NoteFgBrush",
        ["#2A2110"] = "YellowSoftBrush", ["#FFC48A"] = "WarnFgBrush", ["#FFB070"] = "WarnFgBrush",
        ["#FFB36B"] = "DetailTaglineBrush",
        ["#58A6FF"] = "BlueBrush", ["#13202E"] = "BlueSoftBrush", ["#A78BFA"] = "VioletBrush",
        ["#AEB9C9"] = "TextDimBrush", ["#C9D2DE"] = "TextSoftBrush", ["#C7D0DC"] = "TextSoftBrush",
        ["#D6DFEA"] = "TextBrush", ["#E6EDF5"] = "TextBrush", ["#EEF3F9"] = "TextBrush",
        ["#93A1B7"] = "DetailSubBrush", ["#6E7A8C"] = "TextFaintBrush", ["#9AA6B8"] = "TimestampBrush",
        ["#161D28"] = "EmptyIconBgBrush", ["#171E29"] = "ModelPillBrush", ["#10151D"] = "ControlBgBrush",
        ["#0F141C"] = "ListRowBrush", ["#1E2632"] = "ListRowBorderBrush", ["#0B121B"] = "RowHoverBrush",
        ["#24364D"] = "RowHoverBorderBrush", ["#101B29"] = "ListRowSelBrush", ["#3E5E86"] = "ListRowSelBorderBrush",
        ["#1B2431"] = "HighlightBorderBrush", ["#1A1710"] = "NoteCardBgBrush", ["#3B3018"] = "NoteCardBorderBrush",
        ["#1A212B"] = "LineSoftBrush", ["#121822"] = "SideStatusBgBrush", ["#151C26"] = "PillBgBrush",
        ["#1B2330"] = "CodeHeaderBrush", ["#1D2531"] = "CodeInlineBgBrush",
        ["#1D2C42"] = "UserBubbleBrush", ["#2C405C"] = "UserBubbleBorderBrush",
        ["#0F141B"] = "AssistantBubbleBrush", ["#2A1C10"] = "AccentSoftBrush",
    };

    public static Brush Brush(string key)
    {
        if (Live.TryGetValue(key, out var b)) return b;
        if (Application.Current?.TryFindResource(key) is Brush res) return res;
        return Brushes.Transparent;
    }

    /// <summary>把旧代码里写死的色值映射为当前主题的共享画笔（共享对象会随主题切换原地改色）。</summary>
    public static Brush BrushFromLegacy(string hex)
    {
        if (!string.IsNullOrEmpty(hex) && LegacyMap.TryGetValue(hex.Trim(), out var key))
            return Brush(key);
        try
        {
            if (ColorConverter.ConvertFromString(hex) is Color c)
            {
                var b = new SolidColorBrush(c);
                b.Freeze();
                return b;
            }
        }
        catch { }
        return Brushes.Transparent;
    }

    public static Color LegacyColor(string hex) => ColorConverter.ConvertFromString(hex) is Color c ? c : Colors.Transparent;

    private static readonly Dictionary<string, SolidColorBrush> Live = new();

    private static void Put(string key, Color color)
    {
        var b = new SolidColorBrush(color);
        Live[key] = b;
        if (Application.Current != null) Application.Current.Resources[key] = b;
    }

    /// <summary>启动时调用（早于任何窗口创建）：用当前主题色创建整套共享画笔并挂到应用资源顶层。</summary>
    public static void Initialize(string id)
    {
        Apply(id, notify: false);
    }

    public static void Apply(string id, bool notify = true)
    {
        var p = Palettes.FirstOrDefault(x => x.Id == id) ?? Palettes[0];
        CurrentId = p.Id;
        Live.Clear();
        foreach (var kv in BuildColors(p)) Put(kv.Key, kv.Value);
        if (notify) Changed?.Invoke();
    }

    public static Dictionary<string, Color> BuildColors(ThemePalette p)
    {
        Color bg = C(p.Bg), sidebar = C(p.Sidebar), panel = C(p.Panel), panel2 = C(p.Panel2), panel3 = C(p.Panel3);
        Color input = C(p.Input), border = C(p.Border), borderStrong = C(p.BorderStrong), text = C(p.Text);
        Color textDim = C(p.TextDim), textFaint = C(p.TextFaint), accent = C(p.Accent), accentInk = C(p.AccentInk);
        Color green = C(p.Green), red = C(p.Red), yellow = C(p.Yellow), blue = C(p.Blue), violet = C(p.Violet);
        Color codeBg = C(p.CodeBg);
        Color white = Colors.White, black = Colors.Black;
        bool light = p.IsLight;
        Color softBase = light ? panel : bg;

        var d = new Dictionary<string, Color>
        {
            ["BgBrush"] = bg, ["SidebarBrush"] = sidebar, ["PanelBrush"] = panel, ["Panel2Brush"] = panel2,
            ["Panel3Brush"] = panel3, ["InputBrush"] = input, ["BorderBrush"] = border, ["BorderStrongBrush"] = borderStrong,
            ["TextBrush"] = text, ["TextDimBrush"] = textDim, ["TextFaintBrush"] = textFaint,
            ["AccentBrush"] = accent, ["AccentInkBrush"] = accentInk,
            ["AccentHoverBrush"] = light ? Mix(accent, black, 0.12) : Mix(accent, white, 0.18),
            ["AccentPressBrush"] = light ? Mix(accent, black, 0.24) : Mix(accent, black, 0.16),
            ["AccentSoftBrush"] = Mix(panel, accent, light ? 0.11 : 0.14),
            ["GreenBrush"] = green, ["RedBrush"] = red, ["YellowBrush"] = yellow, ["BlueBrush"] = blue,
            ["VioletBrush"] = violet, ["CodeBgBrush"] = codeBg,
            ["SelectionBrush"] = WithAlpha(accent, 0x80),
            ["ScrollThumbBrush"] = Mix(panel3, text, 0.12),
            ["ScrollThumbHoverBrush"] = Mix(panel3, text, 0.26),
            ["ProgressTrackBrush"] = panel3,
            ["MenuHoverBrush"] = Mix(panel2, text, 0.08),
            ["BtnHoverBrush"] = Mix(panel2, text, 0.06),
            ["BtnPressBrush"] = Mix(panel2, text, 0.11),
            ["DangerFgBrush"] = Mix(red, text, 0.25),
            ["DangerBgBrush"] = Mix(softBase, red, light ? 0.10 : 0.14),
            ["DangerBorderBrush"] = Mix(panel, red, 0.35),
            ["DangerHoverBrush"] = Mix(softBase, red, 0.20),
            ["DangerPressBrush"] = Mix(softBase, red, 0.28),
            ["NavHoverBrush"] = Mix(sidebar, text, 0.05),
            ["NavSelectedBrush"] = Mix(sidebar, text, 0.09),
            ["ConvHoverBrush"] = Mix(panel, text, 0.05),
            ["ConvSelectedBrush"] = Mix(panel, text, 0.09),
            ["ControlBgBrush"] = Mix(bg, panel, 0.45),
            ["InputBorderBrush"] = Mix(border, borderStrong, 0.5),
            ["FocusBorderBrush"] = Mix(accent, panel, 0.25),
            ["KnobBrush"] = textDim,
            ["SwitchTrackBrush"] = borderStrong,
            ["SliderThumbBrush"] = light ? panel : text,
            ["DotIdleBrush"] = Mix(textFaint, borderStrong, 0.5),
            ["WarnFgBrush"] = Mix(accent, text, 0.45),
            ["WarnBorderBrush"] = Mix(panel, accent, 0.30),
            ["GreenSoftBrush"] = Mix(softBase, green, light ? 0.12 : 0.18),
            ["RedSoftBrush"] = Mix(softBase, red, light ? 0.12 : 0.18),
            ["YellowSoftBrush"] = Mix(softBase, yellow, light ? 0.12 : 0.18),
            ["BlueSoftBrush"] = Mix(softBase, blue, light ? 0.12 : 0.18),
            ["GreenBorderBrush"] = Mix(panel, green, 0.32),
            ["TextSoftBrush"] = Mix(text, textDim, 0.35),
            ["CodeHeaderBrush"] = panel3,
            ["CodeInlineBgBrush"] = Mix(panel2, accent, 0.14),
            ["UserBubbleBrush"] = Mix(panel2, accent, 0.22),
            ["UserBubbleBorderBrush"] = Mix(panel2, accent, 0.42),
            ["AssistantBubbleBrush"] = Mix(panel, bg, 0.5),
            ["TimestampBrush"] = textDim,
            ["ModelPillBrush"] = panel2,
            ["EmptyIconBgBrush"] = panel2,
            ["HighlightBorderBrush"] = border,
            ["NoteCardBgBrush"] = Mix(panel, yellow, 0.10),
            ["NoteCardBorderBrush"] = Mix(panel, yellow, 0.32),
            ["NoteFgBrush"] = Mix(yellow, text, 0.35),
            ["DetailSubBrush"] = textDim,
            ["DetailTaglineBrush"] = Mix(accent, text, 0.45),
            ["LineSoftBrush"] = Mix(bg, panel, 0.5),
            ["ListRowBrush"] = Mix(bg, panel, 0.45),
            ["ListRowSelBrush"] = Mix(Mix(bg, panel, 0.45), blue, 0.16),
            ["ListRowBorderBrush"] = border,
            ["ListRowSelBorderBrush"] = Mix(borderStrong, blue, 0.55),
            ["RowHoverBrush"] = Mix(bg, panel, 0.25),
            ["RowHoverBorderBrush"] = Mix(borderStrong, blue, 0.35),
            ["SideStatusBgBrush"] = Mix(sidebar, panel, 0.5),
            ["PillBgBrush"] = panel2,
        };
        return d;
    }

    public static string BuildWebCss(ThemePalette? palette = null)
    {
        var p = palette ?? Current;
        var d = BuildColors(p);
        string H(string key) => Hex(d[key]);
        string Rgb(string key) { var c = d[key]; return $"{c.R}, {c.G}, {c.B}"; }
        string Rgba(string key, double a) => $"rgba({Rgb(key)}, {a.ToString("0.##", CultureInfo.InvariantCulture)})";
        var accent = d["AccentBrush"]; var blue = d["BlueBrush"];
        var sb = new StringBuilder();
        sb.Append(":root, html[data-theme=\"dark\"], html[data-theme=\"light\"] {");
        void V(string name, string val) => sb.Append($"--{name}: {val} !important;");
        V("basalt-950", H("BgBrush")); V("basalt-900", H("PanelBrush")); V("basalt-800", H("Panel2Brush"));
        V("basalt-700", H("Panel3Brush")); V("basalt-500", H("TextDimBrush")); V("basalt-300", H("TextDimBrush"));
        V("bg", H("BgBrush")); V("surface", H("PanelBrush")); V("surface-alt", H("Panel2Brush"));
        V("surface-hov", H("ConvHoverBrush")); V("raised", H("Panel3Brush")); V("code-bg", H("CodeBgBrush"));
        V("pop-bg", H("Panel2Brush")); V("line", H("BorderBrush")); V("line-soft", H("LineSoftBrush"));
        V("line-strong", H("BorderStrongBrush"));
        V("shell-bg", H("SidebarBrush")); V("shell-fg", H("TextBrush")); V("shell-fg-2", H("TextDimBrush"));
        V("shell-fg-3", H("TextFaintBrush")); V("shell-rule", H("BorderBrush")); V("shell-pill", H("Panel2Brush"));
        V("fg", H("TextBrush")); V("fg-2", H("TextDimBrush")); V("fg-3", H("TextFaintBrush"));
        V("accent", H("AccentBrush")); V("accent-soft", Rgba("AccentBrush", 0.14)); V("accent-line", Rgba("AccentBrush", 0.42));
        V("accent-ink", H("AccentInkBrush"));
        V("copper", H("AccentBrush")); V("copper-soft", Rgba("AccentBrush", 0.14)); V("copper-line", Rgba("AccentBrush", 0.42));
        V("cobalt", H("BlueBrush")); V("cobalt-soft", Rgba("BlueBrush", 0.14));
        V("warn", H("YellowBrush")); V("warn-soft", Rgba("YellowBrush", 0.14));
        V("err", H("RedBrush")); V("err-soft", Rgba("RedBrush", 0.14)); V("ok", H("GreenBrush"));
        V("ember", H("AccentBrush")); V("ember-hot", H("AccentHoverBrush")); V("ember-deep", H("AccentPressBrush"));
        V("olivine", H("GreenBrush")); V("sulfur", H("YellowBrush")); V("garnet", H("RedBrush")); V("glass", H("BlueBrush"));
        V("t-vram", H("GreenBrush")); V("t-vram-dim", H("GreenSoftBrush")); V("t-peer", H("BlueBrush"));
        V("t-bus", H("BlueBrush")); V("t-cpu", H("TextDimBrush")); V("t-ram-bg", H("BgBrush"));
        V("heat", $"linear-gradient(90deg, {Hex(d["BgBrush"])} 0%, {Hex(d["GreenBrush"])} 42%, {Hex(d["AccentBrush"])} 76%, {Hex(d["AccentHoverBrush"])} 92%, {Hex(d["TextBrush"])} 100%)");
        sb.Append($"color-scheme: {(p.IsLight ? "light" : "dark")} !important;");
        sb.Append("}");
        sb.Append(".top .theme-btn { display: none !important; }");
        sb.Append($"body {{ background: {Hex(d["BgBrush"])} !important; color: {Hex(d["TextBrush"])} !important; }}");
        sb.Append($".top {{ background: {Hex(d["SidebarBrush"])} !important; color: {Hex(d["TextBrush"])} !important; border-bottom-color: {Hex(d["BorderBrush"])} !important; }}");
        sb.Append($".top::before {{ background: linear-gradient(90deg, {Hex(d["AccentBrush"])} 0%, {Hex(d["BlueBrush"])} 100%) !important; }}");
        sb.Append(".top .tb[aria-expanded=\"true\"], .top .tb:hover { color: " + Hex(d["AccentBrush"]) + " !important; }");
        sb.Append(".top .theme-btn:hover { border-color: " + Hex(d["AccentBrush"]) + " !important; }");
        return sb.ToString();
    }

    public static string WebThemeScript() => BuildWebCss();
    public static string WebThemeJsonLiteral() => System.Text.Json.JsonSerializer.Serialize(BuildWebCss());

    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex)!;
    private static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
    private static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb((byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));
    }
    private static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}