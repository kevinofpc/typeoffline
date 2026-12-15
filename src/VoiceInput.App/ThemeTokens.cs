using System.Windows;
using System.Windows.Media;

namespace VoiceInput.App;

/// <summary>
/// v1.8.0 豆包 PC 端风格全局视觉令牌（零外部依赖，预留深色扩展能力）。
/// 所有画刷均已 Freeze()，确保跨帧渲染零 GC 分配与最佳 WPF 合成性能。
/// </summary>
public sealed class ThemePalette
{
    public required SolidColorBrush SidebarBg { get; init; }
    public required SolidColorBrush SidebarActiveBg { get; init; }
    public required SolidColorBrush SidebarHoverBg { get; init; }
    public required SolidColorBrush CanvasBg { get; init; }
    public required SolidColorBrush CardBg { get; init; }
    public required SolidColorBrush CardBorder { get; init; }
    public required SolidColorBrush Divider { get; init; }
    public required SolidColorBrush ControlFill { get; init; }
    public required SolidColorBrush ControlHoverFill { get; init; }
    public required SolidColorBrush ControlBorder { get; init; }

    public required SolidColorBrush Accent { get; init; }
    public required SolidColorBrush AccentHover { get; init; }
    public required SolidColorBrush AccentPressed { get; init; }
    public required SolidColorBrush AccentSoft { get; init; }
    public required SolidColorBrush AccentBorder { get; init; }

    public required SolidColorBrush TextPrimary { get; init; }
    public required SolidColorBrush TextSecondary { get; init; }
    public required SolidColorBrush TextMuted { get; init; }

    public required SolidColorBrush Success { get; init; }
    public required SolidColorBrush SuccessSoft { get; init; }
    public required SolidColorBrush SuccessBorder { get; init; }
    public required SolidColorBrush SuccessText { get; init; }

    public required SolidColorBrush WarningSoft { get; init; }
    public required SolidColorBrush WarningBorder { get; init; }
    public required SolidColorBrush WarningText { get; init; }

    public required SolidColorBrush Danger { get; init; }
    public required SolidColorBrush DangerSoft { get; init; }
    public required SolidColorBrush SwitchOff { get; init; }

    public required Color DwmCaptionColor { get; init; }
    public required Color DwmBorderColor { get; init; }
    public required bool IsDark { get; init; }
}

/// <summary>全局视觉设计常量（色彩、圆角、字号、间距与豆包深黑悬浮胶囊色板）。</summary>
public static class ThemeTokens
{
    public static readonly FontFamily UiFont = new("Microsoft YaHei UI, Segoe UI Variable, Segoe UI");

    // 统一圆角规范
    public static readonly CornerRadius RadiusCard = new(12);
    public static readonly CornerRadius RadiusControl = new(8);
    public static readonly CornerRadius RadiusNavPill = new(10);
    public static readonly CornerRadius RadiusChip = new(6);

    // 浅色默认主题（深度对齐豆包 PC 端：柔灰侧栏 #F3F4F6 + 亮白画布 #FAFAFB + 纯白浮起卡片 #FFFFFF）
    public static readonly ThemePalette Light = new()
    {
        SidebarBg = Freeze(0xF3, 0xF4, 0xF6),
        SidebarActiveBg = Freeze(0xFF, 0xFF, 0xFF),
        SidebarHoverBg = Freeze(0xEA, 0xEC, 0xF0),
        CanvasBg = Freeze(0xFA, 0xFA, 0xFB),
        CardBg = Freeze(0xFF, 0xFF, 0xFF),
        CardBorder = Freeze(0xEC, 0xEE, 0xF2),
        Divider = Freeze(0xF2, 0xF3, 0xF6),
        ControlFill = Freeze(0xF2, 0xF3, 0xF5),
        ControlHoverFill = Freeze(0xE8, 0xEA, 0xEE),
        ControlBorder = Freeze(0xE5, 0xE7, 0xEB),

        Accent = Freeze(0x33, 0x70, 0xFF),
        AccentHover = Freeze(0x24, 0x5C, 0xE6),
        AccentPressed = Freeze(0x1D, 0x4E, 0xD8),
        AccentSoft = Freeze(0xEB, 0xF1, 0xFF),
        AccentBorder = Freeze(0xC7, 0xD9, 0xFF),

        TextPrimary = Freeze(0x1D, 0x21, 0x29),
        TextSecondary = Freeze(0x4E, 0x59, 0x69),
        TextMuted = Freeze(0x86, 0x90, 0x9C),

        Success = Freeze(0x16, 0xA3, 0x4A),
        SuccessSoft = Freeze(0xEC, 0xFD, 0xF5),
        SuccessBorder = Freeze(0xA7, 0xF3, 0xD0),
        SuccessText = Freeze(0x06, 0x5F, 0x46),

        WarningSoft = Freeze(0xFF, 0xFB, 0xEB),
        WarningBorder = Freeze(0xFD, 0xE6, 0x8A),
        WarningText = Freeze(0x92, 0x40, 0x0E),

        Danger = Freeze(0xE5, 0x39, 0x35),
        DangerSoft = Freeze(0xFE, 0xF2, 0xF2),
        SwitchOff = Freeze(0xE0, 0xE3, 0xE8),

        DwmCaptionColor = Color.FromRgb(0xFA, 0xFA, 0xFB),
        DwmBorderColor = Color.FromRgb(0xE5, 0xE7, 0xEB),
        IsDark = false,
    };

    // 预留深色扩展主题（供未来外观切换复用）
    public static readonly ThemePalette Dark = new()
    {
        SidebarBg = Freeze(0x14, 0x16, 0x1B),
        SidebarActiveBg = Freeze(0x20, 0x24, 0x2D),
        SidebarHoverBg = Freeze(0x1C, 0x1F, 0x27),
        CanvasBg = Freeze(0x18, 0x1A, 0x20),
        CardBg = Freeze(0x1F, 0x22, 0x2A),
        CardBorder = Freeze(0x2B, 0x30, 0x3B),
        Divider = Freeze(0x27, 0x2B, 0x35),
        ControlFill = Freeze(0x28, 0x2C, 0x36),
        ControlHoverFill = Freeze(0x32, 0x37, 0x44),
        ControlBorder = Freeze(0x35, 0x3B, 0x48),

        Accent = Freeze(0x4C, 0x82, 0xFF),
        AccentHover = Freeze(0x33, 0x70, 0xFF),
        AccentPressed = Freeze(0x24, 0x5C, 0xE6),
        AccentSoft = Freeze(0x1E, 0x2B, 0x45),
        AccentBorder = Freeze(0x2E, 0x46, 0x78),

        TextPrimary = Freeze(0xF3, 0xF4, 0xF6),
        TextSecondary = Freeze(0xC9, 0xCE, 0xD8),
        TextMuted = Freeze(0x8C, 0x95, 0xA4),

        Success = Freeze(0x22, 0xC5, 0x5E),
        SuccessSoft = Freeze(0x13, 0x2A, 0x1E),
        SuccessBorder = Freeze(0x1D, 0x4D, 0x34),
        SuccessText = Freeze(0x86, 0xEF, 0xAC),

        WarningSoft = Freeze(0x2B, 0x22, 0x12),
        WarningBorder = Freeze(0x5A, 0x44, 0x19),
        WarningText = Freeze(0xFD, 0xE6, 0x8A),

        Danger = Freeze(0xF8, 0x71, 0x71),
        DangerSoft = Freeze(0x32, 0x18, 0x1B),
        SwitchOff = Freeze(0x3B, 0x41, 0x4E),

        DwmCaptionColor = Color.FromRgb(0x18, 0x1A, 0x20),
        DwmBorderColor = Color.FromRgb(0x2B, 0x30, 0x3B),
        IsDark = true,
    };

    public static ThemePalette Current { get; private set; } = Light;

    // ---- 豆包深黑悬浮录音胶囊专属冻结画刷（60fps 零 GC 分配） ----
    public static readonly SolidColorBrush CapsuleBg = FreezeArgb(0xF6, 0x07, 0x08, 0x0B);
    public static readonly SolidColorBrush CapsuleRim = FreezeArgb(0x28, 0xFF, 0xFF, 0xFF);
    public static readonly SolidColorBrush CapsuleText = Freeze(0xF8, 0xFA, 0xFC);
    public static readonly SolidColorBrush CapsuleDotCyan = Freeze(0x14, 0xC9, 0xC9);
    public static readonly SolidColorBrush CapsuleDotSky = Freeze(0x2E, 0x9B, 0xFF);
    public static readonly SolidColorBrush CapsuleDotRoyal = Freeze(0x55, 0x75, 0xFF);
    public static readonly SolidColorBrush CapsuleErrorDot = Freeze(0xF8, 0x71, 0x71);
    public static readonly SolidColorBrush CapsuleErrorHalo = FreezeArgb(0x38, 0xF8, 0x71, 0x71);
    public static readonly SolidColorBrush CapsuleSuccessDot = Freeze(0x22, 0xC5, 0x5E);
    public static readonly SolidColorBrush CapsuleSuccessHalo = FreezeArgb(0x38, 0x22, 0xC5, 0x5E);
    public static readonly SolidColorBrush CapsuleNeutralDot = Freeze(0x94, 0xA3, 0xB8);
    public static readonly SolidColorBrush CapsuleNeutralHalo = FreezeArgb(0x30, 0x94, 0xA3, 0xB8);

    /// <summary>生成 20 根青(#10C8C6) → 天蓝(#2D9BFF) → 宝蓝(#5575FF) 横向渐变冻结画刷数组。</summary>
    public static SolidColorBrush[] BuildDoubaoWaveBrushes(int count)
    {
        var list = new SolidColorBrush[count];
        for (int i = 0; i < count; i++)
        {
            double t = count <= 1 ? 0.5 : (double)i / (count - 1);
            byte r, g, b;
            if (t < 0.5)
            {
                double k = t * 2.0;
                r = (byte)Math.Round(16 + (45 - 16) * k);
                g = (byte)Math.Round(200 + (155 - 200) * k);
                b = (byte)Math.Round(198 + (255 - 198) * k);
            }
            else
            {
                double k = (t - 0.5) * 2.0;
                r = (byte)Math.Round(45 + (85 - 45) * k);
                g = (byte)Math.Round(155 + (117 - 155) * k);
                b = 255;
            }
            list[i] = Freeze(r, g, b);
        }
        return list;
    }

    public static SolidColorBrush Freeze(byte r, byte g, byte b) => FreezeArgb(0xFF, r, g, b);

    public static SolidColorBrush FreezeArgb(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }
}
