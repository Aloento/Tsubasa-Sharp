namespace TsubasaSharp.Qr;

/// <summary>
/// Controls how <see cref="QrCodeRenderer.RenderTerminal"/> colours a QR code for terminal display.
/// </summary>
public enum TerminalQrStyle
{
    /// <summary>
    /// Uses ANSI colours to force black modules on a white background, independent of the terminal theme.
    /// This is the default and keeps the QR code readable on both dark and light terminals that support ANSI SGR.
    /// </summary>
    AnsiBlackOnWhite = 0,

    /// <summary>
    /// Emits no ANSI escapes: light modules are drawn with the terminal's default foreground (ink) and dark
    /// modules use the terminal background. Intended for terminals with a dark background and light text.
    /// </summary>
    LightInkOnDarkBackground = 1,

    /// <summary>
    /// Emits no ANSI escapes: dark modules are drawn with the terminal's default foreground (ink) and light
    /// modules use the terminal background. Intended for terminals with a light background and dark text.
    /// </summary>
    DarkInkOnLightBackground = 2,
}
