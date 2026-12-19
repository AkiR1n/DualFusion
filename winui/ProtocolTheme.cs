using System;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace DualFusion;

internal enum GlassLevel
{
    Ultra = 0,
    High = 1,
    Solid = 2
}

internal enum GlassRole
{
    Hud,
    Flyout,
    Workbench,
    Radial
}

internal static class ProtocolTheme
{
    // Material Design 3 Expressive (MD3E) Flat / Soft-Matte Tonal Palette:
    // Dark theme uses high-craft expressive pastel-tonal fills with deep harmonious glyph ink (WCAG AAA);
    // Light theme uses balanced matte mid-tones with crisp white ink. Zero plastic gloss, zero harsh neon.
    internal static readonly Color DS5 = Rgb(0x7A, 0xB5, 0xFF);
    internal static readonly Color DS5Hi = Rgb(0xA6, 0xCE, 0xFF);
    internal static readonly Color DS5Light = Rgb(0x3D, 0x82, 0xEB);
    internal static readonly Color DS5DarkText = Rgb(0x25, 0x63, 0xC6);
    internal static readonly Color DS5OnDark = Rgb(0x0A, 0x22, 0x46);

    internal static readonly Color DSE = Rgb(0xC6, 0x9C, 0xFF);
    internal static readonly Color DSEHi = Rgb(0xDC, 0xC0, 0xFF);
    internal static readonly Color DSELight = Rgb(0x87, 0x58, 0xE8);
    internal static readonly Color DSEDarkText = Rgb(0x6D, 0x3D, 0xCE);
    internal static readonly Color DSEOnDark = Rgb(0x25, 0x0F, 0x4A);

    internal static readonly Color XInput = Rgb(0x6D, 0xD5, 0x8C);
    internal static readonly Color XInputHi = Rgb(0x9E, 0xE8, 0xB4);
    internal static readonly Color XInputLight = Rgb(0x2A, 0x9D, 0x5C);
    internal static readonly Color XInputDarkText = Rgb(0x1C, 0x7D, 0x46);
    internal static readonly Color XInputOnDark = Rgb(0x07, 0x2B, 0x15);

    internal static readonly Color DS4 = Rgb(0xFF, 0x8F, 0xA3);
    internal static readonly Color DS4Hi = Rgb(0xFF, 0xB8, 0xC6);
    internal static readonly Color DS4Light = Rgb(0xDC, 0x5D, 0x73);
    internal static readonly Color DS4DarkText = Rgb(0xBF, 0x3E, 0x55);
    internal static readonly Color DS4OnDark = Rgb(0x3D, 0x0B, 0x18);

    internal static readonly Color Keyboard = Rgb(0xFF, 0xB8, 0x6B);
    internal static readonly Color KeyboardHi = Rgb(0xFF, 0xD2, 0x9E);
    internal static readonly Color KeyboardLight = Rgb(0xD9, 0x82, 0x2B);
    internal static readonly Color KeyboardDarkText = Rgb(0xB3, 0x63, 0x12);
    internal static readonly Color KeyboardOnDark = Rgb(0x38, 0x1C, 0x00);

    internal static readonly Color MutedGray = Rgb(0x8D, 0x91, 0x9B);
    internal static readonly Color MutedGrayHi = Rgb(0xB4, 0xB8, 0xC2);
    internal static readonly Color MutedGrayLight = Rgb(0x7B, 0x80, 0x8D);
    internal static readonly Color MutedGrayDarkText = Rgb(0x5A, 0x60, 0x6D);
    internal static readonly Color MutedOnDark = Rgb(0x1C, 0x1E, 0x24);

    internal static readonly Color AmberWarn = Rgb(0xF5, 0xB4, 0x4C);
    internal static readonly Color AmberWarnDarkText = Rgb(0xB4, 0x5E, 0x09);

    internal static readonly Color DeepInk = Rgb(0x16, 0x17, 0x1B);
    internal static readonly Color ShadowInk = Rgb(0x0E, 0x0F, 0x12);
    internal static readonly Color ContactInk = Rgb(0x14, 0x15, 0x19);

    // Unified light direction kept only for legacy helper compatibility.
    internal const double LightX = -0.6;
    internal const double LightY = -0.8;

    internal static readonly OutputMode[] AllModes =
    [
        OutputMode.XInput,
        OutputMode.DS4,
        OutputMode.DS5,
        OutputMode.Direct,
        OutputMode.DSE,
        OutputMode.Keyboard
    ];

    internal static readonly OutputMode[] StandardModes =
    [
        OutputMode.XInput,
        OutputMode.Direct,
        OutputMode.Keyboard,
        OutputMode.DS4
    ];

    internal static readonly OutputMode[] EdgeModes =
    [
        OutputMode.XInput,
        OutputMode.Direct,
        OutputMode.Keyboard,
        OutputMode.DS4,
        OutputMode.DS5
    ];

    // Context-aware output modes:
    // - DualSense Edge connected -> 5 modes (allows downgrading DSE -> virtual DS5 for older games)
    // - Standard DualSense over Bluetooth -> 5 modes (unlocks virtual Composite DS5 for wireless HD haptics & audio!)
    // - Standard DualSense over USB -> 4 modes (Xbox / Direct / Keyboard / DS4; hides redundant DS5)
    // - Disconnected/waiting -> 4 modes unless the edited profile is already DS5
    internal static OutputMode[] ModesFor(string? model, OutputMode currentMode = OutputMode.Direct, bool bluetooth = false)
    {
        if (IsEdge(model) || bluetooth) return EdgeModes;
        if (string.IsNullOrEmpty(model) && currentMode == OutputMode.DS5) return EdgeModes;
        return StandardModes;
    }

    internal static Color Rgb(byte r, byte g, byte b) => Color.FromArgb(255, r, g, b);

    internal static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    internal static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(a.A + (b.A - a.A) * t),
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    internal static bool IsEdge(string? model) =>
        !string.IsNullOrEmpty(model) && model.Contains("Edge", StringComparison.OrdinalIgnoreCase);

    internal static Color InputColor(string? model, bool paused, bool waiting, bool dark = true) =>
        paused || waiting
            ? (dark ? MutedGray : MutedGrayLight)
            : IsEdge(model)
                ? (dark ? DSE : DSELight)
                : (dark ? DS5 : DS5Light);

    internal static Color InputHiColor(string? model, bool paused, bool waiting) =>
        paused || waiting ? MutedGrayHi : IsEdge(model) ? DSEHi : DS5Hi;

    internal static Color InputTextColor(string? model, bool paused, bool waiting, bool dark)
    {
        if (paused || waiting) return dark ? MutedGrayHi : MutedGrayDarkText;
        return IsEdge(model)
            ? (dark ? DSE : DSEDarkText)
            : (dark ? DS5 : DS5DarkText);
    }

    internal static Color OutputColor(OutputMode mode, string? model, bool paused, bool waiting, bool dark = true)
    {
        if (paused || waiting) return dark ? MutedGray : MutedGrayLight;
        return mode switch
        {
            OutputMode.XInput => dark ? XInput : XInputLight,
            OutputMode.DS4 => dark ? DS4 : DS4Light,
            OutputMode.DS5 => dark ? DS5 : DS5Light,
            OutputMode.DSE => dark ? DSE : DSELight,
            OutputMode.Keyboard => dark ? Keyboard : KeyboardLight,
            OutputMode.Direct => InputColor(model, false, false, dark),
            _ => dark ? MutedGray : MutedGrayLight
        };
    }

    internal static Color OutputGlyphInk(OutputMode mode, string? model, bool paused, bool waiting, bool dark)
    {
        if (!dark) return Rgb(0xFF, 0xFF, 0xFF);
        if (paused || waiting) return MutedOnDark;
        return mode switch
        {
            OutputMode.XInput => XInputOnDark,
            OutputMode.DS4 => DS4OnDark,
            OutputMode.DS5 => DS5OnDark,
            OutputMode.DSE => DSEOnDark,
            OutputMode.Keyboard => KeyboardOnDark,
            OutputMode.Direct => IsEdge(model) ? DSEOnDark : DS5OnDark,
            _ => MutedOnDark
        };
    }

    internal static Color OutputHiColor(OutputMode mode, string? model, bool paused, bool waiting)
    {
        if (paused || waiting) return MutedGrayHi;
        return mode switch
        {
            OutputMode.XInput => XInputHi,
            OutputMode.DS4 => DS4Hi,
            OutputMode.DS5 => DS5Hi,
            OutputMode.DSE => DSEHi,
            OutputMode.Keyboard => KeyboardHi,
            OutputMode.Direct => InputHiColor(model, false, false),
            _ => MutedGrayHi
        };
    }

    internal static Color OutputTextColor(OutputMode mode, string? model, bool paused, bool waiting, bool dark)
    {
        if (paused || waiting) return dark ? MutedGrayHi : MutedGrayDarkText;
        return mode switch
        {
            OutputMode.XInput => dark ? XInput : XInputDarkText,
            OutputMode.DS4 => dark ? DS4 : DS4DarkText,
            OutputMode.DS5 => dark ? DS5 : DS5DarkText,
            OutputMode.DSE => dark ? DSE : DSEDarkText,
            OutputMode.Keyboard => dark ? Keyboard : KeyboardDarkText,
            OutputMode.Direct => InputTextColor(model, false, false, dark),
            _ => dark ? MutedGrayHi : MutedGrayDarkText
        };
    }

    // ---- MD3E Flat / Soft-Matte Material Factories (Identical Resting & Melt Colors => Zero Flash) ----

    internal static SolidColorBrush CreateFaceBrush(Point center, double radius, Color baseColor, bool paused, bool dark) =>
        new(paused ? (dark ? MutedGray : MutedGrayLight) : baseColor);

    internal static SolidColorBrush CreateSwatchFaceBrush(Point center, double radius, Color baseColor, Color hiColor, bool paused, bool dark) =>
        new(paused ? (dark ? MutedGray : MutedGrayLight) : baseColor);

    internal static SolidColorBrush CreateDirectBandBrush(Point center, double radius, Color baseColor, Color hiColor, bool dark) =>
        new(baseColor);

    internal static SolidColorBrush CreateWaitingBandBrush(Point center, double radius, bool dark) =>
        new(dark ? Color.FromArgb(170, 0x9A, 0x9F, 0xAB) : Color.FromArgb(165, 0x73, 0x78, 0x86));

    internal static SolidColorBrush CreateGlintBrush(Color hiColor, byte alpha) =>
        new(WithAlpha(Mix(hiColor, Rgb(255, 255, 255), 0.72), alpha));

    internal static Brush CreateLocalShadowBrush(Color baseColor, bool isFront, bool dark) =>
        new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

    internal static Brush CreateContactShadeBrush(Point outputCenter, double cutRadius, bool dark) =>
        new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

    internal static SolidColorBrush OrbGradient(Color baseColor, bool paused, bool dark = true) =>
        new(paused ? (dark ? MutedGray : MutedGrayLight) : baseColor);

    internal static string OutputShortName(OutputMode mode) => mode switch
    {
        OutputMode.XInput => "Xbox",
        OutputMode.Direct => L.T("直连", "Direct"),
        OutputMode.DS4 => "DS4",
        OutputMode.DS5 => "DS5",
        OutputMode.DSE => "DSE",
        OutputMode.Keyboard => L.T("键盘", "Keys"),
        _ => mode.ToString()
    };

    internal static string OutputFullName(OutputMode mode) => mode switch
    {
        OutputMode.XInput => "Xbox 360",
        OutputMode.Direct => L.T("原生直连", "Direct"),
        OutputMode.DS4 => "DualShock 4",
        OutputMode.DS5 => "DualSense",
        OutputMode.DSE => "DualSense Edge",
        OutputMode.Keyboard => L.T("键盘模式", "Keyboard"),
        _ => mode.ToString()
    };

    internal static string OutputGlyph(OutputMode mode) => mode switch
    {
        OutputMode.XInput => "A",
        OutputMode.Direct => "",
        OutputMode.DS4 => "○",
        OutputMode.DS5 => "△",
        OutputMode.DSE => "E",
        OutputMode.Keyboard => "K",
        _ => ""
    };

    internal static string TrayIconName(Status s, bool paused)
    {
        if (paused) return "Paused";
        if (!s.Connected) return "Waiting";
        if (s.Released) return IsEdge(s.Model) ? "DSE-Direct" : "Direct";
        if (s.Raw == null || s.Mode == OutputMode.Direct) return "Waiting";

        string suffix = s.Mode switch
        {
            OutputMode.XInput => "XInput",
            OutputMode.DS4 => "DS4",
            OutputMode.DS5 => "DS5",
            OutputMode.DSE => "DSE",
            OutputMode.Keyboard => "Keyboard",
            _ => ""
        };
        return suffix.Length == 0 ? "Waiting" : (IsEdge(s.Model) ? "DSE-" : "DS5-") + suffix;
    }
}
