namespace EconomySim.UI;

/// <summary>
/// Window/display settings. All UI is drawn at a fixed internal resolution (1280×720) and
/// scaled up to fit the actual window via a render texture in Program.cs — that way every
/// existing draw call keeps its hardcoded coords, and the user can pick a bigger window
/// or go fullscreen without us refactoring layout math everywhere.
/// </summary>
public static class UiSettings
{
    public const int InternalW = 1280;
    public const int InternalH = 720;

    /// <summary>Always-on supersample factor for the render texture: RT is sized
    /// (Internal × Supersample). All visual draws also multiply by Supersample, so the
    /// rendered text is rasterized at higher pixel resolution before being downsampled to
    /// the window — yields noticeably sharper text without any user-visible scaling.
    /// Independent from UiScale (which is the user's zoom knob).</summary>
    public const float Supersample = 2.0f;

    public static bool Fullscreen { get; set; } = false;
    /// <summary>Selected windowed size when not in fullscreen. Auto-picked from
    /// WindowSizePresets at startup to fit the user's primary monitor.</summary>
    public static (int W, int H) WindowedSize { get; set; } = (1600, 900);

    /// <summary>Preset window sizes the user can rotate through. Keep these all at 16:9 so the
    /// internal 1280x720 buffer scales without letterbox bars showing inside the active area.</summary>
    public static readonly (int W, int H)[] WindowSizePresets =
    {
        (1280, 720),
        (1600, 900),
        (1920, 1080),
        (2560, 1440),
    };

    /// <summary>User zoom knob — multiplies visual size of text + widgets on top of the
    /// always-on Supersample. 1.0 = original layout (recommended), 1.25–1.5 = bigger UI but
    /// some edge content may clip, &gt; 2.0 = panels likely overflow the window. Hit-testing
    /// uses UiScale only (not multiplied by Supersample), so clicks land where you see them.</summary>
    public static float UiScale { get; set; } = 1.0f;

    public static readonly float[] UiScalePresets = { 1.0f, 1.25f, 1.5f, 1.75f, 2.0f, 2.5f, 3.0f };

    /// <summary>Pick windowed size + initial UI scale based on the user's monitor. Call once
    /// after InitWindow so Raylib knows which monitor it's on.</summary>
    public static void AutoConfigureForMonitor()
    {
        int mon = Raylib_cs.Raylib.GetCurrentMonitor();
        int monW = Raylib_cs.Raylib.GetMonitorWidth(mon);
        int monH = Raylib_cs.Raylib.GetMonitorHeight(mon);
        if (monW <= 0 || monH <= 0) return;   // Raylib couldn't detect — keep defaults.

        // Pick the largest window preset that fits with a small margin so OS chrome (taskbar,
        // window border) isn't blocking it. Iterate in reverse so we prefer bigger.
        var chosen = WindowSizePresets[0];
        for (int i = WindowSizePresets.Length - 1; i >= 0; i--)
        {
            var p = WindowSizePresets[i];
            if (p.W <= monW * 0.92 && p.H <= monH * 0.92)
            {
                chosen = p;
                break;
            }
        }
        WindowedSize = chosen;
    }
}
