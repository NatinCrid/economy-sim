using EconomySim.Characters;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.World;
using Raylib_cs;
using System.Numerics;

namespace EconomySim.UI.Tabs;

public static class FamilyTab
{
    public static void Draw(Rectangle area, GameWorld world, GameClock clock, UiState ui)
    {
        Widgets.Panel(area);
        var clan = world.PlayerClan;

        int top = (int)area.Y + 10;
        int left = (int)area.X + 16;
        UiFonts.Draw($"Clan {clan.SurName} - Family", left, top, 22, UiTheme.Accent);

        DrawSubTabBar(area, ui);

        var content = new Rectangle(area.X + 8, area.Y + 80, area.Width - 16, area.Height - 88);
        switch (ui.FamilyTabMode)
        {
            case FamilySubTab.Overview: DrawOverview(content, world, clock); break;
            case FamilySubTab.Tree:     DrawTree(content, world, clock, ui); break;
            case FamilySubTab.Roster:   DrawRoster(content, world, clock, ui); break;
            case FamilySubTab.Deceased: DrawDeceased(content, world); break;
        }
    }

    private static void DrawSubTabBar(Rectangle area, UiState ui)
    {
        var entries = new (FamilySubTab id, string label)[]
        {
            (FamilySubTab.Overview, "Overview"),
            (FamilySubTab.Tree,     "Tree"),
            (FamilySubTab.Roster,   "Roster"),
            (FamilySubTab.Deceased, "Deceased"),
        };
        int x = (int)area.X + 16;
        int y = (int)area.Y + 44;
        foreach (var (id, label) in entries)
        {
            var rect = new Rectangle(x, y, 110, 28);
            if (Widgets.Button(rect, label, active: ui.FamilyTabMode == id, textSize: 14))
            {
                ui.FamilyTabMode = id;
            }
            x += 116;
        }
    }

    // -------- Overview --------

    private static void DrawOverview(Rectangle area, GameWorld world, GameClock clock)
    {
        Widgets.Panel(area, UiTheme.PanelDeep);
        var clan = world.PlayerClan;
        var members = world.CharactersOf(clan.Id).ToList();
        var living = members.Where(m => m.IsAlive).ToList();
        var dead = members.Where(m => !m.IsAlive).ToList();

        int x = (int)area.X + 16;
        int y = (int)area.Y + 16;

        UiFonts.Draw($"Living: {living.Count}     Deceased: {dead.Count}     Total ever: {members.Count}", x, y, 16, UiTheme.Text); y += 28;

        // Gender split
        int males = living.Count(m => m.Gender == Gender.Male);
        int females = living.Count(m => m.Gender == Gender.Female);
        UiFonts.Draw($"Male: {males}    Female: {females}", x, y, 14, UiTheme.TextDim); y += 22;

        // Marital status
        int married = living.Count(m => m.IsMarried);
        int singleAdults = living.Count(m => !m.IsMarried && m.StageIn(clock.Now) >= LifeStage.Adult);
        UiFonts.Draw($"Married: {married}    Unmarried adults: {singleAdults}", x, y, 14, UiTheme.TextDim); y += 22;

        // Life stage breakdown
        var byStage = living.GroupBy(m => m.StageIn(clock.Now)).OrderBy(g => (int)g.Key);
        y += 6;
        UiFonts.Draw("Life stages:", x, y, 14, UiTheme.Text); y += 20;
        foreach (var g in byStage)
        {
            UiFonts.Draw($"  {g.Key,-12} {g.Count(),3}", x, y, 13, UiTheme.TextDim);
            y += 18;
        }

        // Talent distribution
        y += 8;
        UiFonts.Draw("Talent tiers:", x, y, 14, UiTheme.Text); y += 20;
        var byTier = living.GroupBy(m => m.TalentTier).OrderByDescending(g => (int)g.Key);
        foreach (var g in byTier)
        {
            UiFonts.Draw($"  {g.Key,-12} {g.Count(),3}", x, y, 13, UiTheme.TextDim);
            y += 18;
        }
    }

    // -------- Tree --------

    private static void DrawTree(Rectangle area, GameWorld world, GameClock clock, UiState ui)
    {
        Widgets.Panel(area, UiTheme.PanelDeep);
        var clan = world.PlayerClan;
        var members = world.CharactersOf(clan.Id).ToList();
        if (members.Count == 0) return;

        var generations = AssignGenerations(members);
        if (generations.Count == 0)
        {
            UiFonts.Draw("No tree to display yet.", (int)area.X + 16, (int)area.Y + 16, 14, UiTheme.TextDim);
            return;
        }

        // Layout constants
        const int nodeW = 140;
        const int nodeH = 64;
        const int colGap = 12;
        const int rowGap = 70;
        int padding = 24;

        // Position each character.
        var positions = new Dictionary<int, Vector2>();
        int maxRowWidth = 0;
        foreach (var (gen, list) in generations.OrderBy(kv => kv.Key))
        {
            var sorted = list.OrderBy(m => m.BirthDate.TotalDays).ToList();
            int rowWidth = sorted.Count * (nodeW + colGap) - colGap;
            if (rowWidth > maxRowWidth) maxRowWidth = rowWidth;
        }

        float originX = area.X + Math.Max(padding, (area.Width - maxRowWidth) / 2f);
        float originY = area.Y + padding;

        foreach (var (gen, list) in generations.OrderBy(kv => kv.Key))
        {
            var sorted = list.OrderBy(m => m.BirthDate.TotalDays).ToList();
            int rowWidth = sorted.Count * (nodeW + colGap) - colGap;
            float xStart = area.X + (area.Width - rowWidth) / 2f;
            float y = originY + gen * (nodeH + rowGap);
            for (int i = 0; i < sorted.Count; i++)
            {
                positions[sorted[i].Id] = new Vector2(xStart + i * (nodeW + colGap), y);
            }
        }

        // Draw edges first so they sit under nodes
        var edgeColor = new Color(140, 120, 100, 200);
        foreach (var m in members)
        {
            if (!positions.TryGetValue(m.Id, out var mp)) continue;
            // Parent-child edges
            if (m.FatherId is int fid && positions.TryGetValue(fid, out var fp))
                DrawTreeEdge(fp, mp, nodeW, nodeH, edgeColor);
            if (m.MotherId is int mid && positions.TryGetValue(mid, out var motherP))
                DrawTreeEdge(motherP, mp, nodeW, nodeH, edgeColor);

            // Spouse edge (horizontal connector)
            if (m.SpouseId is int sid && sid > m.Id && positions.TryGetValue(sid, out var sp))
            {
                float y = mp.Y + nodeH / 2f;
                float x1 = Math.Min(mp.X, sp.X) + nodeW;
                float x2 = Math.Max(mp.X, sp.X);
                if (Math.Abs(mp.Y - sp.Y) < 2) // same generation row
                {
                    Raylib.DrawLineEx(new Vector2(x1, y), new Vector2(x2, y), 2, UiTheme.Warning);
                }
            }
        }

        // Draw nodes
        foreach (var m in members)
        {
            if (!positions.TryGetValue(m.Id, out var p)) continue;
            DrawTreeNode((int)p.X, (int)p.Y, nodeW, nodeH, m, clock, ui);
        }
    }

    private static void DrawTreeEdge(Vector2 parent, Vector2 child, int nodeW, int nodeH, Color color)
    {
        float px = parent.X + nodeW / 2f;
        float py = parent.Y + nodeH;
        float cx = child.X + nodeW / 2f;
        float cy = child.Y;
        float midY = (py + cy) / 2f;
        Raylib.DrawLineEx(new Vector2(px, py), new Vector2(px, midY), 2, color);
        Raylib.DrawLineEx(new Vector2(px, midY), new Vector2(cx, midY), 2, color);
        Raylib.DrawLineEx(new Vector2(cx, midY), new Vector2(cx, cy), 2, color);
    }

    private static void DrawTreeNode(int x, int y, int w, int h, Character c, GameClock clock, UiState ui)
    {
        bool selected = ui.SelectedCharacterId == c.Id;
        var bounds = new Rectangle(x, y, w, h);
        var mouse = Raylib.GetMousePosition();
        bool hover = Raylib.CheckCollisionPointRec(mouse, bounds);

        Color genderTint = c.Gender == Gender.Male ? new Color(70, 90, 140, 255) : new Color(140, 70, 110, 255);
        Color fill = c.IsAlive ? genderTint : new Color(70, 60, 60, 255);
        if (hover) fill = new Color((byte)Math.Min(255, fill.R + 25), (byte)Math.Min(255, fill.G + 25), (byte)Math.Min(255, fill.B + 25), fill.A);

        Raylib.DrawRectangleRec(bounds, fill);
        Raylib.DrawRectangleLinesEx(bounds, selected ? 3 : 1, selected ? UiTheme.Accent : UiTheme.Border);

        // Name
        int age = c.AgeIn(clock.Now);
        UiFonts.Draw(c.FullName, x + 6, y + 4, 14, c.IsAlive ? UiTheme.Text : UiTheme.TextMuted);
        UiFonts.Draw($"{c.Gender}  age {age}", x + 6, y + 22, 12, UiTheme.TextDim);
        UiFonts.Draw($"{Talents.Display(c.TalentTier, c.TalentSubTier)}", x + 6, y + 38, 11, UiTheme.TextMuted);

        if (!c.IsAlive)
        {
            UiFonts.Draw("(deceased)", x + 6, y + h - 14, 11, UiTheme.Danger);
        }
        else if (c.IsMarried)
        {
            UiFonts.Draw("married", x + w - 60, y + h - 14, 11, UiTheme.Warning);
        }

        if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left))
        {
            ui.SelectedCharacterId = c.Id;
        }
    }

    /// <summary>
    /// Assigns a generation depth to each clan member. Founders (no parents in clan) = 0.
    /// Children of generation N are placed at N+1. Married-in spouses inherit their partner's gen.
    /// </summary>
    private static Dictionary<int, List<Character>> AssignGenerations(List<Character> members)
    {
        var memberIds = new HashSet<int>(members.Select(m => m.Id));
        var gen = new Dictionary<int, int>();

        // Pass 1: identify founders.
        var queue = new Queue<int>();
        foreach (var m in members)
        {
            bool fatherInClan = m.FatherId is int f && memberIds.Contains(f);
            bool motherInClan = m.MotherId is int mo && memberIds.Contains(mo);
            if (!fatherInClan && !motherInClan)
            {
                gen[m.Id] = 0;
                queue.Enqueue(m.Id);
            }
        }

        // Pass 2: BFS by parent.
        while (queue.Count > 0)
        {
            int parentId = queue.Dequeue();
            int parentGen = gen[parentId];
            foreach (var c in members)
            {
                if (gen.ContainsKey(c.Id)) continue;
                if (c.FatherId == parentId || c.MotherId == parentId)
                {
                    gen[c.Id] = parentGen + 1;
                    queue.Enqueue(c.Id);
                }
            }
        }

        // Pass 3: married-in spouses inherit their partner's generation.
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var m in members)
            {
                if (gen.ContainsKey(m.Id)) continue;
                if (m.SpouseId is int sid && gen.TryGetValue(sid, out int sg))
                {
                    gen[m.Id] = sg;
                    changed = true;
                }
            }
        }

        // Unassigned (rare): drop them in their own row above 0.
        foreach (var m in members)
        {
            if (!gen.ContainsKey(m.Id)) gen[m.Id] = -1;
        }

        return members.GroupBy(m => gen[m.Id]).ToDictionary(g => g.Key, g => g.ToList());
    }

    // -------- Roster --------

    private static void DrawRoster(Rectangle area, GameWorld world, GameClock clock, UiState ui)
    {
        Widgets.Panel(area, UiTheme.PanelDeep);
        var clan = world.PlayerClan;
        var members = world.CharactersOf(clan.Id).Where(m => m.IsAlive).OrderBy(m => m.Id).ToList();

        int x = (int)area.X + 12;
        int y = (int)area.Y + 12;

        UiFonts.Draw("Name              Gender  Age  Stage       Talent          Vital  Health  Role", x, y, 12, UiTheme.TextDim);
        y += 18;
        Raylib.DrawLine(x, y, (int)(area.X + area.Width - 12), y, UiTheme.Border);
        y += 4;

        foreach (var c in members)
        {
            if (y + 22 > area.Y + area.Height - 8) break;
            int age = c.AgeIn(clock.Now);
            var stage = c.StageIn(clock.Now);
            string talent = Talents.Display(c.TalentTier, c.TalentSubTier);
            string row = $"{c.FullName,-16}  {c.Gender,-6}  {age,3}  {stage,-10}  {talent,-14}  {c.Vitality,4}  {c.Health,4}    {c.Role}";
            var bounds = new Rectangle(x, y, area.Width - 24, 22);
            if (Widgets.ListItem(bounds, row, ui.SelectedCharacterId == c.Id, textSize: 12))
            {
                ui.SelectedCharacterId = c.Id;
            }
            y += 24;
        }
    }

    // -------- Deceased --------

    private static void DrawDeceased(Rectangle area, GameWorld world)
    {
        Widgets.Panel(area, UiTheme.PanelDeep);
        var clan = world.PlayerClan;
        // Deceased members live in the per-clan ghost archive (compact stubs, not full
        // Character objects) — no scan of world.Characters needed.
        var dead = clan.DeceasedMembers
            .OrderByDescending(m => m.DeathDate.TotalDays).ToList();

        int x = (int)area.X + 12;
        int y = (int)area.Y + 12;

        UiFonts.Draw($"Deceased ({dead.Count})", x, y, 18, UiTheme.Accent); y += 26;
        UiFonts.Draw("Name              Died age  Cause           Date", x, y, 12, UiTheme.TextDim); y += 18;
        Raylib.DrawLine(x, y, (int)(area.X + area.Width - 12), y, UiTheme.Border);
        y += 4;

        foreach (var c in dead)
        {
            if (y + 20 > area.Y + area.Height - 8) break;
            int age = c.AgeIn(c.DeathDate);
            string row = $"{c.FullName,-16}  {age,8}  {c.DeathCause,-14}  {c.DeathDate}";
            UiFonts.Draw(row, x, y, 13, UiTheme.TextDim);
            y += 20;
        }
    }
}
