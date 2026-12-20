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
    // Tactile Jewel Vivid (鲜活外设烤漆) Palette:
    // Clean, vivid anodized hardware hues with subtle 2-stop vertical ceramic depth,
    // crisp light-white glyph ink on both dark & light surfaces, and a dedicated cyan-teal
    // hue for Direct mode so wired/BT DualSense never clashes with virtual DS5.

    // DualSense Input (Vibrant Cobalt Blue)
    internal static readonly Color DS5 = Rgb(0x55, 0x9B, 0xFF);
    internal static readonly Color DS5Bot = Rgb(0x35, 0x77, 0xF0);
    internal static readonly Color DS5Hi = Rgb(0x80, 0xB6, 0xFF);
    internal static readonly Color DS5Light = Rgb(0x3E, 0x83, 0xF5);
    internal static readonly Color DS5LightBot = Rgb(0x25, 0x65, 0xDB);
    internal static readonly Color DS5DarkText = Rgb(0x25, 0x65, 0xDB);
    internal static readonly Color DS5OnDark = Rgb(0xF5, 0xF9, 0xFF);

    // Virtual DualSense Output (Vivid Indigo-Azure — distinct from Input & Direct)
    internal static readonly Color DS5Virtual = Rgb(0x66, 0x8E, 0xFF);
    internal static readonly Color DS5VirtualBot = Rgb(0x43, 0x6C, 0xF0);
    internal static readonly Color DS5VirtualHi = Rgb(0x8E, 0xB0, 0xFF);
    internal static readonly Color DS5VirtualLight = Rgb(0x4D, 0x75, 0xF2);
    internal static readonly Color DS5VirtualLightBot = Rgb(0x31, 0x58, 0xDA);
    internal static readonly Color DS5VirtualDarkText = Rgb(0x31, 0x58, 0xDA);

    // DualSense Edge (Vibrant Orchid Violet)
    internal static readonly Color DSE = Rgb(0xAC, 0x7B, 0xFF);
    internal static readonly Color DSEBot = Rgb(0x89, 0x52, 0xF2);
    internal static readonly Color DSEHi = Rgb(0xC6, 0xA3, 0xFF);
    internal static readonly Color DSELight = Rgb(0x94, 0x5C, 0xF2);
    internal static readonly Color DSELightBot = Rgb(0x75, 0x3E, 0xD9);
    internal static readonly Color DSEDarkText = Rgb(0x75, 0x3E, 0xD9);
    internal static readonly Color DSEOnDark = Rgb(0xF9, 0xF5, 0xFF);

    // Native Direct (Luminous Aurora Cyan-Teal — cleanly separated from DS5 blue)
    internal static readonly Color Direct = Rgb(0x30, 0xD0, 0xD6);
    internal static readonly Color DirectBot = Rgb(0x19, 0xA8, 0xB2);
    internal static readonly Color DirectHi = Rgb(0x5C, 0xE3, 0xE8);
    internal static readonly Color DirectLight = Rgb(0x15, 0xAA, 0xB3);
    internal static readonly Color DirectLightBot = Rgb(0x0C, 0x89, 0x92);
    internal static readonly Color DirectDarkText = Rgb(0x0C, 0x89, 0x92);
    internal static readonly Color DirectOnDark = Rgb(0xF2, 0xFF, 0xFF);

    // Xbox 360 / XInput (Vibrant Emerald)
    internal static readonly Color XInput = Rgb(0x38, 0xCC, 0x73);
    internal static readonly Color XInputBot = Rgb(0x22, 0xA8, 0x58);
    internal static readonly Color XInputHi = Rgb(0x60, 0xDF, 0x92);
    internal static readonly Color XInputLight = Rgb(0x24, 0xA8, 0x5B);
    internal static readonly Color XInputLightBot = Rgb(0x17, 0x8A, 0x47);
    internal static readonly Color XInputDarkText = Rgb(0x17, 0x8A, 0x47);
    internal static readonly Color XInputOnDark = Rgb(0xF5, 0xFF, 0xF8);

    // DualShock 4 (Vibrant Rose-Coral)
    internal static readonly Color DS4 = Rgb(0xF7, 0x65, 0x89);
    internal static readonly Color DS4Bot = Rgb(0xDC, 0x42, 0x69);
    internal static readonly Color DS4Hi = Rgb(0xFF, 0x8C, 0xA8);
    internal static readonly Color DS4Light = Rgb(0xE5, 0x4E, 0x73);
    internal static readonly Color DS4LightBot = Rgb(0xC6, 0x33, 0x58);
    internal static readonly Color DS4DarkText = Rgb(0xC6, 0x33, 0x58);
    internal static readonly Color DS4OnDark = Rgb(0xFF, 0xF4, 0xF7);

    // Keyboard & Mouse (Vibrant Warm Tangerine)
    internal static readonly Color Keyboard = Rgb(0xFF, 0xA2, 0x3D);
    internal static readonly Color KeyboardBot = Rgb(0xE3, 0x7F, 0x1C);
    internal static readonly Color KeyboardHi = Rgb(0xFF, 0xBC, 0x70);
    internal static readonly Color KeyboardLight = Rgb(0xEB, 0x88, 0x1E);
    internal static readonly Color KeyboardLightBot = Rgb(0xCA, 0x6D, 0x0E);
    internal static readonly Color KeyboardDarkText = Rgb(0xCA, 0x6D, 0x0E);
    internal static readonly Color KeyboardOnDark = Rgb(0xFF, 0xFA, 0xF2);

    // Neutral Muted (Paused / Waiting)
    internal static readonly Color MutedGray = Rgb(0x6B, 0x70, 0x7D);
    internal static readonly Color MutedGrayBot = Rgb(0x54, 0x59, 0x65);
    internal static readonly Color MutedGrayHi = Rgb(0xA0, 0xA6, 0xB4);
    internal static readonly Color MutedGrayLight = Rgb(0x77, 0x7C, 0x8A);
    internal static readonly Color MutedGrayLightBot = Rgb(0x5F, 0x64, 0x70);
    internal static readonly Color MutedGrayDarkText = Rgb(0x54, 0x59, 0x65);
    internal static readonly Color MutedOnDark = Rgb(0xE6, 0xE9, 0xF0);

    internal static readonly Color AmberWarn = Rgb(0xF5, 0xB4, 0x4C);
    internal static readonly Color AmberWarnDarkText = Rgb(0xB4, 0x5E, 0x09);
    internal static readonly Color ChargeGreen = Rgb(0x5C, 0xE0, 0x92);
    internal static readonly Color ChargeGreenLight = Rgb(0x1E, 0x8F, 0x50);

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
        OutputMode.DS5,
        OutputMode.Keyboard,
        OutputMode.DS4
    ];

    internal static readonly OutputMode[] EdgeModes = StandardModes;

    // Unified 5-mode output rail across wired DualSense, Bluetooth DualSense, and DualSense Edge:
    // Xbox / Direct / DS5 / Keyboard / DS4 (ordered by usage frequency; wired DS5 enables full remapping + native USB 0x02 passthrough).
    internal static OutputMode[] ModesFor(string? model, OutputMode currentMode = OutputMode.Direct, bool bluetooth = false) =>
        StandardModes;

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

    internal static (Color Top, Color Bottom) InputCeramicColors(string? model, bool paused, bool waiting, bool dark = true)
    {
        if (paused || waiting)
            return dark ? (MutedGray, MutedGrayBot) : (MutedGrayLight, MutedGrayLightBot);
        return IsEdge(model)
            ? (dark ? (DSE, DSEBot) : (DSELight, DSELightBot))
            : (dark ? (DS5, DS5Bot) : (DS5Light, DS5LightBot));
    }

    internal static (Color Top, Color Bottom) OutputCeramicColors(OutputMode mode, string? model, bool paused, bool waiting, bool dark = true)
    {
        if (paused || waiting)
            return dark ? (MutedGray, MutedGrayBot) : (MutedGrayLight, MutedGrayLightBot);
        return mode switch
        {
            OutputMode.XInput => dark ? (XInput, XInputBot) : (XInputLight, XInputLightBot),
            OutputMode.Direct => dark ? (Direct, DirectBot) : (DirectLight, DirectLightBot),
            OutputMode.Keyboard => dark ? (Keyboard, KeyboardBot) : (KeyboardLight, KeyboardLightBot),
            OutputMode.DS4 => dark ? (DS4, DS4Bot) : (DS4Light, DS4LightBot),
            OutputMode.DS5 => dark ? (DS5Virtual, DS5VirtualBot) : (DS5VirtualLight, DS5VirtualLightBot),
            OutputMode.DSE => dark ? (DSE, DSEBot) : (DSELight, DSELightBot),
            _ => dark ? (MutedGray, MutedGrayBot) : (MutedGrayLight, MutedGrayLightBot)
        };
    }

    internal static Color InputColor(string? model, bool paused, bool waiting, bool dark = true) =>
        InputCeramicColors(model, paused, waiting, dark).Top;

    internal static Color InputHiColor(string? model, bool paused, bool waiting) =>
        paused || waiting ? MutedGrayHi : IsEdge(model) ? DSEHi : DS5Hi;

    internal static Color InputTextColor(string? model, bool paused, bool waiting, bool dark)
    {
        if (paused || waiting) return dark ? MutedGrayHi : MutedGrayDarkText;
        return IsEdge(model)
            ? (dark ? DSEHi : DSEDarkText)
            : (dark ? DS5Hi : DS5DarkText);
    }

    internal static Color OutputColor(OutputMode mode, string? model, bool paused, bool waiting, bool dark = true) =>
        OutputCeramicColors(mode, model, paused, waiting, dark).Top;

    internal static Color OutputGlyphInk(OutputMode mode, string? model, bool paused, bool waiting, bool dark)
    {
        if (!dark) return Rgb(0xFF, 0xFF, 0xFF);
        if (paused || waiting) return MutedOnDark;
        return mode switch
        {
            OutputMode.XInput => XInputOnDark,
            OutputMode.Direct => DirectOnDark,
            OutputMode.Keyboard => KeyboardOnDark,
            OutputMode.DS4 => DS4OnDark,
            OutputMode.DS5 => DS5OnDark,
            OutputMode.DSE => DSEOnDark,
            _ => MutedOnDark
        };
    }

    internal static Color OutputHiColor(OutputMode mode, string? model, bool paused, bool waiting)
    {
        if (paused || waiting) return MutedGrayHi;
        return mode switch
        {
            OutputMode.XInput => XInputHi,
            OutputMode.Direct => DirectHi,
            OutputMode.Keyboard => KeyboardHi,
            OutputMode.DS4 => DS4Hi,
            OutputMode.DS5 => DS5VirtualHi,
            OutputMode.DSE => DSEHi,
            _ => MutedGrayHi
        };
    }

    internal static Color OutputTextColor(OutputMode mode, string? model, bool paused, bool waiting, bool dark)
    {
        if (paused || waiting) return dark ? MutedGrayHi : MutedGrayDarkText;
        return mode switch
        {
            OutputMode.XInput => dark ? XInputHi : XInputDarkText,
            OutputMode.Direct => dark ? DirectHi : DirectDarkText,
            OutputMode.Keyboard => dark ? KeyboardHi : KeyboardDarkText,
            OutputMode.DS4 => dark ? DS4Hi : DS4DarkText,
            OutputMode.DS5 => dark ? DS5VirtualHi : DS5VirtualDarkText,
            OutputMode.DSE => dark ? DSEHi : DSEDarkText,
            _ => dark ? MutedGrayHi : MutedGrayDarkText
        };
    }

    // ---- Tactile Jewel Ceramic Material Factories (Zero Plastic Gloss, Identical Resting & Iris Colors) ----

    internal static LinearGradientBrush CreateCeramicBrush(Color top, Color bottom)
    {
        var b = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0.0),
            EndPoint = new Point(0.5, 1.0)
        };
        b.GradientStops.Add(new GradientStop { Color = top, Offset = 0.0 });
        b.GradientStops.Add(new GradientStop { Color = bottom, Offset = 1.0 });
        return b;
    }

    internal static LinearGradientBrush CreateInputCeramicBrush(string? model, bool paused, bool waiting, bool dark)
    {
        var (top, bot) = InputCeramicColors(model, paused, waiting, dark);
        return CreateCeramicBrush(top, bot);
    }

    internal static LinearGradientBrush CreateOutputCeramicBrush(OutputMode mode, string? model, bool paused, bool waiting, bool dark)
    {
        var (top, bot) = OutputCeramicColors(mode, model, paused, waiting, dark);
        return CreateCeramicBrush(top, bot);
    }

    internal static SolidColorBrush CreateFaceBrush(Point center, double radius, Color baseColor, bool paused, bool dark) =>
        new(paused ? (dark ? MutedGray : MutedGrayLight) : baseColor);

    internal static SolidColorBrush CreateSwatchFaceBrush(Point center, double radius, Color baseColor, Color hiColor, bool paused, bool dark) =>
        new(paused ? (dark ? MutedGray : MutedGrayLight) : baseColor);

    internal static SolidColorBrush CreateDirectBandBrush(Point center, double radius, Color baseColor, Color hiColor, bool dark) =>
        new(baseColor);

    internal static SolidColorBrush CreateWaitingBandBrush(Point center, double radius, bool dark) =>
        new(dark ? Color.FromArgb(170, 0x8A, 0x90, 0x9E) : Color.FromArgb(165, 0x6E, 0x74, 0x82));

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
