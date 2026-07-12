using EconomySim.Economy;
using EconomySim.Sim;
using EconomySim.World;
using Raylib_cs;
using System.Numerics;

namespace EconomySim.UI.Tabs;

public static class WorldTab
{
    // Virtual canvas dims that match WorldGenerator.WorldCanvasWidth/Height.
    // Region slots are generated to fill exactly this canvas.
    private const float WorldCanvasW = Worldgen.WorldGenerator.WorldCanvasWidth;
    private const float WorldCanvasH = Worldgen.WorldGenerator.WorldCanvasHeight;

    private static readonly Color Parchment = new(46, 38, 30, 255);
    private static readonly Color ParchmentLight = new(72, 60, 48, 255);

    public static void Draw(Rectangle area, GameSession session, UiState ui)
    {
        var world = session.World;
        Widgets.Panel(area, Parchment);

        if (ui.WorldView == WorldViewMode.Overview || ui.SelectedRegionId is null)
        {
            DrawOverview(area, session, ui);
        }
        else
        {
            DrawRegionDetail(area, session, ui);
        }
    }

    // -------- Overview (House-of-Legacy style: regions on a 2D world map) --------

    private static void DrawOverview(Rectangle area, GameSession session, UiState ui)
    {
        var world = session.World;
        int titleY = (int)area.Y + 10;
        UiFonts.Draw("World", (int)area.X + 16, titleY, 24, UiTheme.Accent);
        UiFonts.Draw("Click a region to enter its tile map.", (int)area.X + 90, titleY + 6, 14, UiTheme.TextDim);

        var mapArea = new Rectangle(area.X + 16, area.Y + 48, area.Width - 32, area.Height - 64);

        // Fit virtual canvas into mapArea uniformly.
        float scale = Math.Min(mapArea.Width / WorldCanvasW, mapArea.Height / WorldCanvasH);
        float drawW = WorldCanvasW * scale;
        float drawH = WorldCanvasH * scale;
        float offX = mapArea.X + (mapArea.Width - drawW) / 2f;
        float offY = mapArea.Y + (mapArea.Height - drawH) / 2f;

        // Paper background
        Raylib.DrawRectangleRec(new Rectangle(offX - 8, offY - 8, drawW + 16, drawH + 16), ParchmentLight);
        Raylib.DrawRectangleLinesEx(new Rectangle(offX - 8, offY - 8, drawW + 16, drawH + 16), 2, new Color(110, 90, 70, 255));

        var mouse = Raylib.GetMousePosition();

        foreach (var region in world.Regions.Values)
        {
            var r = new Rectangle(offX + region.MapX * scale, offY + region.MapY * scale, region.MapW * scale, region.MapH * scale);
            bool hover = Raylib.CheckCollisionPointRec(mouse, r);

            var (fill, edge) = ColorsFor(region.DominantTerrain, hover);
            Raylib.DrawRectangleRec(r, fill);
            Raylib.DrawRectangleLinesEx(r, hover ? 3 : 2, edge);

            // Mark settlements as small dots inside the region.
            DrawSettlementDots(r, region, world);
            // Mark player-owned tiles with a small star icon cluster.
            DrawOwnershipIndicator(r, region, world);

            // Title
            int titleSize = 22;
            int tw = UiFonts.Measure(region.Name, titleSize);
            UiFonts.Draw(region.Name, (int)(r.X + (r.Width - tw) / 2), (int)(r.Y + 12), titleSize, UiTheme.Text);

            // Subtitle
            string sub = $"{region.DominantTerrain}  -  {region.TileIds.Count} tiles  -  {SettlementCount(region, world)} settlements";
            int sw = UiFonts.Measure(sub, 13);
            UiFonts.Draw(sub, (int)(r.X + (r.Width - sw) / 2), (int)(r.Y + r.Height - 28), 13, UiTheme.TextDim);

            // Reputation badge
            int rep = world.PlayerClan.ReputationIn(region.Id);
            if (rep != 0)
            {
                string rt = $"Rep {rep}";
                int rw = UiFonts.Measure(rt, 12);
                int padX = 6;
                var badge = new Rectangle(r.X + r.Width - rw - 16 - padX * 2, r.Y + 8, rw + padX * 2, 18);
                Raylib.DrawRectangleRec(badge, new Color(0, 0, 0, 120));
                UiFonts.Draw(rt, (int)badge.X + padX, (int)badge.Y + 3, 12, UiTheme.Warning);
            }

            if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left))
            {
                ui.SelectedRegionId = region.Id;
                ui.WorldView = WorldViewMode.RegionDetail;
                ui.SelectedTileId = null;
            }
        }
    }

    private static int SettlementCount(Region r, GameWorld world)
    {
        int n = 0;
        foreach (var tid in r.TileIds) n += world.Tiles[tid].SettlementIds.Count;
        return n;
    }

    private static void DrawSettlementDots(Rectangle r, Region region, GameWorld world)
    {
        // Lay settlements out in a small grid within the region box, just as visual flavor.
        var settlements = region.TileIds.SelectMany(id => world.Tiles[id].SettlementIds.Select(sid => world.Settlements[sid])).ToList();
        if (settlements.Count == 0) return;
        int margin = 28;
        var inner = new Rectangle(r.X + margin, r.Y + margin + 22, r.Width - 2 * margin, r.Height - 2 * margin - 44);
        int cols = (int)Math.Ceiling(Math.Sqrt(settlements.Count));
        int rows = (int)Math.Ceiling((double)settlements.Count / cols);
        float dx = inner.Width / Math.Max(1, cols);
        float dy = inner.Height / Math.Max(1, rows);
        for (int i = 0; i < settlements.Count; i++)
        {
            int col = i % cols;
            int row = i / cols;
            float cx = inner.X + dx * col + dx / 2;
            float cy = inner.Y + dy * row + dy / 2;
            var s = settlements[i];
            int radius = s.Kind switch { SettlementKind.City => 5, SettlementKind.Town => 4, _ => 3 };
            Raylib.DrawCircle((int)cx, (int)cy, radius + 1, new Color(0, 0, 0, 150));
            Raylib.DrawCircle((int)cx, (int)cy, radius, s.Kind == SettlementKind.City ? UiTheme.Accent : (s.Kind == SettlementKind.Town ? UiTheme.Warning : Color.RayWhite));
        }
    }

    private static void DrawOwnershipIndicator(Rectangle r, Region region, GameWorld world)
    {
        int owned = region.TileIds.Count(id => world.Tiles[id].OwnerClanId == world.PlayerClanId);
        if (owned == 0) return;
        string t = "* " + owned;
        int w = UiFonts.Measure(t, 14);
        var badge = new Rectangle(r.X + 8, r.Y + r.Height - 24, w + 12, 18);
        Raylib.DrawRectangleRec(badge, new Color(0, 0, 0, 130));
        UiFonts.Draw(t, (int)badge.X + 6, (int)badge.Y + 2, 14, UiTheme.Warning);
    }

    private static (Color fill, Color edge) ColorsFor(Terrain t, bool hover)
    {
        Color baseFill = t switch
        {
            Terrain.Plains => new Color(146, 162, 92, 255),
            Terrain.Forest => new Color(72, 110, 70, 255),
            Terrain.Mountain => new Color(118, 110, 102, 255),
            Terrain.River => new Color(94, 132, 178, 255),
            Terrain.Coast => new Color(196, 178, 130, 255),
            _ => new Color(120, 120, 120, 255),
        };
        if (hover)
        {
            baseFill = new Color(
                (byte)Math.Min(255, baseFill.R + 25),
                (byte)Math.Min(255, baseFill.G + 25),
                (byte)Math.Min(255, baseFill.B + 25),
                baseFill.A);
        }
        Color edge = new(38, 30, 22, 255);
        return (baseFill, edge);
    }

    // -------- Region detail (Scroll-of-Taiwu style: tile grid) --------

    private static void DrawRegionDetail(Rectangle area, GameSession session, UiState ui)
    {
        var world = session.World;
        if (ui.SelectedRegionId is null || !world.Regions.TryGetValue(ui.SelectedRegionId.Value, out var region))
        {
            ui.WorldView = WorldViewMode.Overview;
            ui.SelectedRegionId = null;
            DrawOverview(area, session, ui);
            return;
        }

        // Back button + title
        var backBtn = new Rectangle(area.X + 12, area.Y + 10, 130, 28);
        if (Widgets.Button(backBtn, "< World Map"))
        {
            ui.WorldView = WorldViewMode.Overview;
        }
        int titleSize = 22;
        UiFonts.Draw(region.Name, (int)area.X + 156, (int)area.Y + 14, titleSize, UiTheme.Accent);
        UiFonts.Draw($"{region.DominantTerrain}   {region.TileIds.Count} tiles", (int)area.X + 156 + UiFonts.Measure(region.Name, titleSize) + 12, (int)area.Y + 22, 14, UiTheme.TextDim);

        var content = new Rectangle(area.X + 12, area.Y + 48, area.Width - 24, area.Height - 60);
        int sidebarW = 320;
        var gridArea = new Rectangle(content.X, content.Y, content.Width - sidebarW - 12, content.Height);
        var sidebar = new Rectangle(content.X + content.Width - sidebarW, content.Y, sidebarW, content.Height);

        DrawTileGrid(gridArea, region, session, ui);
        DrawSidebar(sidebar, session, ui);
    }

    private static void DrawSidebar(Rectangle area, GameSession session, UiState ui)
    {
        if (ui.WorldSidebar == WorldSidebarMode.Market && ui.SelectedSettlementId is not null)
        {
            // Back button + market view
            var backBtn = new Rectangle(area.X + 8, area.Y + 8, 100, 24);
            if (Widgets.Button(backBtn, "< Back"))
            {
                ui.WorldSidebar = WorldSidebarMode.TileInfo;
            }
            var marketArea = new Rectangle(area.X, area.Y + 38, area.Width, area.Height - 38);
            MarketPanel.Draw(marketArea, session, ui.SelectedSettlementId.Value, ui);
            return;
        }
        DrawTileSidebar(area, session, ui);
    }

    private static void DrawTileGrid(Rectangle area, Region region, GameSession session, UiState ui)
    {
        var world = session.World;
        Raylib.DrawRectangleRec(area, ParchmentLight);
        Raylib.DrawRectangleLinesEx(area, 2, new Color(110, 90, 70, 255));

        int cols = region.TileGridW;
        int rows = region.TileGridH;
        int padding = 12;
        float availW = area.Width - 2 * padding;
        float availH = area.Height - 2 * padding;
        float cellSize = MathF.Min(availW / cols, availH / rows);
        float gap = 2f;
        float gridW = cellSize * cols + gap * (cols - 1);
        float gridH = cellSize * rows + gap * (rows - 1);
        float offX = area.X + (area.Width - gridW) / 2f;
        float offY = area.Y + (area.Height - gridH) / 2f;

        var mouse = Raylib.GetMousePosition();

        foreach (var tid in region.TileIds)
        {
            var t = world.Tiles[tid];
            float cx = offX + t.X * (cellSize + gap);
            float cy = offY + t.Y * (cellSize + gap);
            var rect = new Rectangle(cx, cy, cellSize, cellSize);
            bool hover = Raylib.CheckCollisionPointRec(mouse, rect);
            bool selected = ui.SelectedTileId == t.Id;

            Color cellColor = TileColor(t.Terrain);
            if (hover && !selected)
            {
                cellColor = new Color(
                    (byte)Math.Min(255, cellColor.R + 30),
                    (byte)Math.Min(255, cellColor.G + 30),
                    (byte)Math.Min(255, cellColor.B + 30), cellColor.A);
            }
            Raylib.DrawRectangleRec(rect, cellColor);
            Raylib.DrawRectangleLinesEx(rect, selected ? 3 : 1, selected ? UiTheme.Accent : new Color(30, 25, 20, 200));

            // Ownership indicator
            if (t.OwnerClanId == world.PlayerClanId)
            {
                Raylib.DrawRectangle((int)rect.X, (int)rect.Y, 6, (int)cellSize, UiTheme.Warning);
            }
            else if (t.OwnerClanId is not null)
            {
                Raylib.DrawRectangle((int)rect.X, (int)rect.Y, 6, (int)cellSize, new Color(180, 80, 80, 255));
            }

            // Settlement marker
            if (t.SettlementIds.Count > 0)
            {
                var s = world.Settlements[t.SettlementIds[0]];
                int radius = s.Kind switch { SettlementKind.City => 7, SettlementKind.Town => 5, _ => 4 };
                Color cdot = s.Kind == SettlementKind.City ? UiTheme.Accent : (s.Kind == SettlementKind.Town ? UiTheme.Warning : Color.RayWhite);
                Raylib.DrawCircle((int)(rect.X + cellSize / 2), (int)(rect.Y + cellSize / 2), radius + 1, new Color(0, 0, 0, 160));
                Raylib.DrawCircle((int)(rect.X + cellSize / 2), (int)(rect.Y + cellSize / 2), radius, cdot);
            }

            // Resource node indicator (small dots in corner)
            if (t.Nodes.Count > 0)
            {
                for (int i = 0; i < t.Nodes.Count; i++)
                {
                    Raylib.DrawCircle((int)(rect.X + cellSize - 8 - i * 8), (int)(rect.Y + cellSize - 8), 3, NodeColor(t.Nodes[i].Kind));
                }
            }

            if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left))
            {
                ui.SelectedTileId = t.Id;
            }
        }
    }

    private static Color TileColor(Terrain t) => t switch
    {
        Terrain.Plains => new Color(168, 184, 102, 255),
        Terrain.Forest => new Color(72, 122, 78, 255),
        Terrain.Mountain => new Color(130, 122, 112, 255),
        Terrain.River => new Color(82, 138, 192, 255),
        Terrain.Coast => new Color(214, 196, 148, 255),
        _ => new Color(120, 120, 120, 255),
    };

    private static Color NodeColor(ResourceNodeKind k) => k switch
    {
        ResourceNodeKind.HerbPatch => new Color(120, 220, 130, 255),
        ResourceNodeKind.SpiritHerbField => new Color(180, 240, 200, 255),
        ResourceNodeKind.OreVein => new Color(180, 180, 180, 255),
        ResourceNodeKind.SpiritStoneMine => new Color(160, 200, 255, 255),
        ResourceNodeKind.Quarry => new Color(200, 180, 140, 255),
        ResourceNodeKind.TimberStand => new Color(160, 110, 70, 255),
        ResourceNodeKind.Farm => new Color(240, 220, 140, 255),
        _ => Color.RayWhite,
    };

    private static void DrawTileSidebar(Rectangle area, GameSession session, UiState ui)
    {
        Widgets.Panel(area, UiTheme.PanelDeep);
        int x = (int)area.X + 12;
        int y = (int)area.Y + 12;

        if (ui.SelectedTileId is null || !session.World.Tiles.TryGetValue(ui.SelectedTileId.Value, out var tile))
        {
            UiFonts.Draw("Click a tile to inspect it.", x, y, 14, UiTheme.TextDim);
            return;
        }

        var world = session.World;
        UiFonts.Draw($"Tile ({tile.X},{tile.Y})", x, y, 18, UiTheme.Accent); y += 24;
        UiFonts.Draw($"Terrain: {tile.Terrain}", x, y, 14, UiTheme.TextDim); y += 20;

        string ownerStr = tile.OwnerClanId is null ? "unowned" :
            (tile.OwnerClanId == world.PlayerClanId ? "YOUR CLAN" : $"Clan #{tile.OwnerClanId}");
        UiFonts.Draw($"Owner: {ownerStr}", x, y, 14,
            tile.OwnerClanId == world.PlayerClanId ? UiTheme.Warning : UiTheme.TextDim);
        y += 28;

        if (tile.SettlementIds.Count > 0)
        {
            UiFonts.Draw("Settlements", x, y, 14, UiTheme.Text); y += 20;
            foreach (var sid in tile.SettlementIds)
            {
                var s = world.Settlements[sid];
                UiFonts.Draw($"{s.Name}  ({s.Kind})", x + 6, y + 4, 13, UiTheme.TextDim);
                var btn = new Rectangle(area.X + area.Width - 110, y, 90, 22);
                if (Widgets.Button(btn, "Open Market", textSize: 12))
                {
                    ui.SelectedSettlementId = sid;
                    ui.WorldSidebar = WorldSidebarMode.Market;
                }
                y += 26;
            }
            y += 6;
        }

        if (tile.Nodes.Count > 0)
        {
            UiFonts.Draw("Resource nodes", x, y, 14, UiTheme.Text); y += 20;
            foreach (var n in tile.Nodes)
            {
                var item = world.ItemDefs[n.ProducedItemDefId];
                string regen = n.IsInfinite ? "infinite" : (n.RegenPerMonth > 0 ? $"+{n.RegenPerMonth}/mo" : "finite");
                UiFonts.Draw($"  {n.Kind}", x, y, 13, NodeColor(n.Kind)); y += 16;
                UiFonts.Draw($"    {item.Name}  {n.Stock}/{n.StockCap}  ({regen})", x, y, 12, UiTheme.TextDim);
                y += 18;
            }
            y += 6;
        }

        if (tile.OwnerClanId is null && tile.SettlementIds.Count == 0)
        {
            int btnY = (int)(area.Y + area.Height - 60);
            UiFonts.Draw("Claim cost: 500 silver", x, btnY - 22, 13, UiTheme.Warning);
            if (Widgets.Button(new Rectangle(x, btnY, 160, 32), "Claim Tile"))
            {
                var result = PlayerActions.ClaimTile(world, world.PlayerClanId, tile.Id, 500);
                session.SetMessage(result.Message);
            }
        }
        else if (tile.OwnerClanId == world.PlayerClanId)
        {
            DrawTileBusinessSection(area, ref y, world, tile, session);
        }
    }

    private static readonly BusinessKind[] TileBuildables =
    {
        BusinessKind.Mine,
        BusinessKind.HerbGarden,
        BusinessKind.LumberCamp,
        BusinessKind.Farm,
        BusinessKind.Quarry,
        BusinessKind.SpiritFarm,
        BusinessKind.Smelter,
    };

    private static void DrawTileBusinessSection(Rectangle area, ref int y, GameWorld world, Tile tile, GameSession session)
    {
        int x = (int)area.X + 12;
        int areaBottom = (int)(area.Y + area.Height - 8);

        var existing = world.BusinessesOnTile(tile.Id).Where(b => b.OwnerClanId == world.PlayerClanId).ToList();
        UiFonts.Draw($"Your businesses ({existing.Count})", x, y, 14, UiTheme.Accent); y += 20;

        foreach (var b in existing)
        {
            if (y + 38 > areaBottom) break;
            UiFonts.Draw($"  {BusinessKinds.Display(b.Kind)}", x, y, 13, UiTheme.Text);
            if (Widgets.Button(new Rectangle(area.X + area.Width - 92, y - 2, 80, 22), "Demolish", textSize: 11))
            {
                var r = PlayerActions.DemolishBusiness(world, world.PlayerClanId, b.Id);
                session.SetMessage(r.Message);
            }
            y += 22;
            UiFonts.Draw($"    Level {b.Level}, {(b.Active ? "active" : "paused")}", x, y, 12, b.Active ? UiTheme.Success : UiTheme.Danger);
            y += 18;
        }

        y += 4;
        UiFonts.Draw("Build:", x, y, 13, UiTheme.TextDim); y += 18;
        int col = 0;
        foreach (var k in TileBuildables)
        {
            var (ok, reason) = BusinessKinds.ValidateTile(k, tile);
            if (!ok) continue;
            int cost = BusinessKinds.BuildCostSilver(k);
            string label = $"{BusinessKinds.Display(k)} ({cost}s)";
            int bx = x + (col % 2) * 152;
            int by = y + (col / 2) * 26;
            if (by + 24 > areaBottom) break;
            if (Widgets.Button(new Rectangle(bx, by, 144, 22), label, textSize: 11))
            {
                var r = PlayerActions.BuildTileBusiness(world, world.PlayerClanId, tile.Id, k);
                session.SetMessage(r.Message);
            }
            col++;
        }
    }
}
