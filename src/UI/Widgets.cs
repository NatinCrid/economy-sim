using Raylib_cs;
using System.Numerics;

namespace EconomySim.UI;

public static class Widgets
{
    // Widget bounds come in design-space (1280x720). For DRAWING we multiply by
    // (UiScale × Supersample) — that's the actual position in the RT (which is supersampled).
    // For HIT-TESTING we multiply by UiScale only — the mouse is mapped into design-space, so
    // hit bounds need to match that space. The supersample factor cancels out of hit-testing
    // entirely (it's a quality knob, not a layout knob).
    private static Rectangle VisualRect(Rectangle r)
    {
        float s = UiSettings.UiScale * UiSettings.Supersample;
        return new Rectangle(r.X * s, r.Y * s, r.Width * s, r.Height * s);
    }

    private static Rectangle HitRect(Rectangle r)
    {
        float s = UiSettings.UiScale;
        return new Rectangle(r.X * s, r.Y * s, r.Width * s, r.Height * s);
    }

    public static bool Button(Rectangle bounds, string label, bool active = false, bool hoverable = true, int textSize = 16)
    {
        var visual = VisualRect(bounds);
        var hit = HitRect(bounds);
        var mouse = Raylib.GetMousePosition();
        bool hover = hoverable && Raylib.CheckCollisionPointRec(mouse, hit);
        var bg = active ? UiTheme.AccentDim : (hover ? UiTheme.Panel : UiTheme.PanelDeep);
        var border = active ? UiTheme.Accent : UiTheme.Border;
        Raylib.DrawRectangleRec(visual, bg);
        Raylib.DrawRectangleLinesEx(visual, 1, border);
        int textWidth = UiFonts.Measure(label, textSize);
        int tx = (int)(bounds.X + (bounds.Width - textWidth) / 2);
        int ty = (int)(bounds.Y + (bounds.Height - textSize) / 2);
        UiFonts.Draw(label, tx, ty, textSize, UiTheme.Text);
        return hover && Raylib.IsMouseButtonPressed(MouseButton.Left);
    }

    public static void Panel(Rectangle bounds, Color? bg = null)
    {
        var visual = VisualRect(bounds);
        Raylib.DrawRectangleRec(visual, bg ?? UiTheme.Panel);
        Raylib.DrawRectangleLinesEx(visual, 1, UiTheme.Border);
    }

    public static void Header(int x, int y, string text, int size = 20, Color? color = null)
    {
        UiFonts.Draw(text, x, y, size, color ?? UiTheme.Text);
    }

    public static void Line(int x, int y, string text, int size = 14, Color? color = null)
    {
        UiFonts.Draw(text, x, y, size, color ?? UiTheme.TextDim);
    }

    public static bool ListItem(Rectangle bounds, string text, bool selected, int textSize = 14)
    {
        var visual = VisualRect(bounds);
        var hit = HitRect(bounds);
        var mouse = Raylib.GetMousePosition();
        bool hover = Raylib.CheckCollisionPointRec(mouse, hit);
        var bg = selected ? UiTheme.AccentDim : (hover ? UiTheme.Panel : UiTheme.PanelDeep);
        Raylib.DrawRectangleRec(visual, bg);
        Raylib.DrawRectangleLinesEx(visual, 1, selected ? UiTheme.Accent : UiTheme.Border);
        int ty = (int)(bounds.Y + (bounds.Height - textSize) / 2);
        UiFonts.Draw(text, (int)bounds.X + 8, ty, textSize, UiTheme.Text);
        return hover && Raylib.IsMouseButtonPressed(MouseButton.Left);
    }

    /// <summary>Integer stepper: [-] value [+]. Hold Shift while clicking +/- for 10x step.
    /// If `id` is provided, the value display is also clickable — click it to enter
    /// text-edit mode and type a value directly (Enter to commit, Esc to cancel, click
    /// elsewhere also commits). The id must be unique per frame so we know which stepper
    /// holds focus; the form labels in MenuScreen are a natural choice.</summary>
    public static int NumberStepper(Rectangle bounds, int value, int min, int max, int step = 1, string? id = null)
    {
        int btnW = (int)Math.Min(28, bounds.Height);
        var dec = new Rectangle(bounds.X, bounds.Y, btnW, bounds.Height);
        var inc = new Rectangle(bounds.X + bounds.Width - btnW, bounds.Y, btnW, bounds.Height);
        var mid = new Rectangle(bounds.X + btnW, bounds.Y, bounds.Width - 2 * btnW, bounds.Height);

        bool shift = Raylib.IsKeyDown(KeyboardKey.LeftShift) || Raylib.IsKeyDown(KeyboardKey.RightShift);
        int effectiveStep = shift ? step * 10 : step;

        bool isEditing = id != null && _editingStepperId == id;

        // +/- buttons. Clicking them while editing this stepper commits any pending text.
        if (Button(dec, "-", textSize: 16))
        {
            if (isEditing) { CommitEditBuffer(ref value, min, max); isEditing = false; }
            value = Math.Max(min, value - effectiveStep);
        }
        if (Button(inc, "+", textSize: 16))
        {
            if (isEditing) { CommitEditBuffer(ref value, min, max); isEditing = false; }
            value = Math.Min(max, value + effectiveStep);
        }

        // Mid-area click: enter edit mode (only if id is provided so we have a focus key).
        var midHit = HitRect(mid);
        var mouse = Raylib.GetMousePosition();
        bool midPressed = Raylib.CheckCollisionPointRec(mouse, midHit)
                          && Raylib.IsMouseButtonPressed(MouseButton.Left);
        if (id != null && midPressed && !isEditing)
        {
            _editingStepperId = id;
            _editBuffer = value.ToString();
            isEditing = true;
        }

        // Click elsewhere while editing this stepper → commit.
        if (isEditing && Raylib.IsMouseButtonPressed(MouseButton.Left)
            && !Raylib.CheckCollisionPointRec(mouse, midHit))
        {
            CommitEditBuffer(ref value, min, max);
            isEditing = false;
        }

        // While editing, capture digit keys + Backspace + Enter + Esc.
        if (isEditing)
        {
            int ch;
            while ((ch = Raylib.GetCharPressed()) > 0)
            {
                if (ch >= '0' && ch <= '9' && _editBuffer.Length < 10)
                    _editBuffer += (char)ch;
                // Allow a single leading minus for ranges that go negative.
                else if (ch == '-' && _editBuffer.Length == 0 && min < 0)
                    _editBuffer += '-';
            }
            if (Raylib.IsKeyPressed(KeyboardKey.Backspace) && _editBuffer.Length > 0)
                _editBuffer = _editBuffer.Substring(0, _editBuffer.Length - 1);
            if (Raylib.IsKeyPressed(KeyboardKey.Enter) || Raylib.IsKeyPressed(KeyboardKey.KpEnter))
            {
                CommitEditBuffer(ref value, min, max);
                isEditing = false;
            }
            if (Raylib.IsKeyPressed(KeyboardKey.Escape))
            {
                _editingStepperId = null;
                isEditing = false;
            }
        }

        // Visual: highlight when focused for edit; show buffer + cursor instead of value.
        var midVis = VisualRect(mid);
        Raylib.DrawRectangleRec(midVis, isEditing ? UiTheme.AccentDim : UiTheme.PanelDeep);
        Raylib.DrawRectangleLinesEx(midVis, 1, isEditing ? UiTheme.Accent : UiTheme.Border);

        string display = isEditing ? _editBuffer + "_" : value.ToString();
        int textW = UiFonts.Measure(display, 16);
        int tx = (int)(mid.X + (mid.Width - textW) / 2);
        int ty = (int)(mid.Y + (mid.Height - 16) / 2);
        UiFonts.Draw(display, tx, ty, 16, UiTheme.Text);

        return Math.Clamp(value, min, max);
    }

    // ── NumberStepper editing state ──
    // Only one stepper holds focus at a time. The id passed by the caller distinguishes which.
    private static string? _editingStepperId;
    private static string _editBuffer = "";

    private static void CommitEditBuffer(ref int value, int min, int max)
    {
        if (int.TryParse(_editBuffer, out var parsed))
            value = Math.Clamp(parsed, min, max);
        _editingStepperId = null;
    }

    /// <summary>Toggle button — like Button but reflects on/off state visually.</summary>
    public static bool Toggle(Rectangle bounds, string label, bool value, int textSize = 16)
    {
        if (Button(bounds, label, active: value, textSize: textSize))
            return !value;
        return value;
    }

    /// <summary>Filled horizontal progress bar with a label centered on top.</summary>
    public static void ProgressBar(Rectangle bounds, double fraction, string label = "", Color? fillColor = null)
    {
        fraction = Math.Clamp(fraction, 0.0, 1.0);
        var outerVis = VisualRect(bounds);
        Raylib.DrawRectangleRec(outerVis, UiTheme.PanelDeep);
        Raylib.DrawRectangleLinesEx(outerVis, 1, UiTheme.Border);
        var inner = new Rectangle(bounds.X + 1, bounds.Y + 1, (float)((bounds.Width - 2) * fraction), bounds.Height - 2);
        Raylib.DrawRectangleRec(VisualRect(inner), fillColor ?? UiTheme.Accent);
        if (!string.IsNullOrEmpty(label))
        {
            int lw = UiFonts.Measure(label, 14);
            int tx = (int)(bounds.X + (bounds.Width - lw) / 2);
            int ty = (int)(bounds.Y + (bounds.Height - 14) / 2);
            UiFonts.Draw(label, tx, ty, 14, UiTheme.Text);
        }
    }
}
