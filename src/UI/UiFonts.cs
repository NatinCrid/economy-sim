using Raylib_cs;
using System.Numerics;

namespace EconomySim.UI;

public static class UiFonts
{
    private static Font _regular;
    private static bool _loaded;
    private const int BaseSize = 32;

    public static void Load()
    {
        if (_loaded) return;

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "assets", "fonts", "ui.ttf"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "assets", "fonts", "ui.ttf"),
            @"C:\Windows\Fonts\segoeui.ttf",
            @"C:\Windows\Fonts\calibri.ttf",
            @"C:\Windows\Fonts\arial.ttf",
        };

        foreach (var p in candidates)
        {
            if (File.Exists(p))
            {
                _regular = Raylib.LoadFontEx(p, BaseSize, null, 0);
                Raylib.SetTextureFilter(_regular.Texture, TextureFilter.Bilinear);
                Console.WriteLine($"[font] loaded: {p}");
                _loaded = true;
                return;
            }
        }

        _regular = Raylib.GetFontDefault();
        Console.WriteLine("[font] WARNING: no TTF font found, using raylib default bitmap font.");
        _loaded = true;
    }

    public static void Unload()
    {
        if (!_loaded) return;
        if (_regular.GlyphCount > 0 && _regular.Texture.Id != 0)
        {
            // Don't unload the engine default font.
            if (_regular.Texture.Id != Raylib.GetFontDefault().Texture.Id)
                Raylib.UnloadFont(_regular);
        }
        _loaded = false;
    }

    // Callers pass design-space coords (1280x720) + design-space font sizes. We multiply by
    // (UiScale × Supersample) before drawing — Supersample fixes the raster at higher pixel
    // resolution (sharper text), UiScale is the user's visual zoom on top. Measure returns
    // design-space width so layout math in callers stays in 1280x720 coords.

    public static void Draw(string text, int x, int y, int size, Color color)
    {
        float s = UiSettings.UiScale * UiSettings.Supersample;
        Raylib.DrawTextEx(_regular, text, new Vector2(x * s, y * s), size * s, 1.0f * s, color);
    }

    public static void Draw(string text, float x, float y, int size, Color color)
    {
        float s = UiSettings.UiScale * UiSettings.Supersample;
        Raylib.DrawTextEx(_regular, text, new Vector2(x * s, y * s), size * s, 1.0f * s, color);
    }

    public static int Measure(string text, int size)
    {
        float s = UiSettings.UiScale * UiSettings.Supersample;
        var v = Raylib.MeasureTextEx(_regular, text, size * s, 1.0f * s);
        return (int)(v.X / s);
    }
}
