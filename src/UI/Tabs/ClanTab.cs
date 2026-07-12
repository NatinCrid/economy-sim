using EconomySim.Characters;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.Economy;
using EconomySim.Sim;
using EconomySim.World;
using Raylib_cs;
using System.Numerics;

namespace EconomySim.UI.Tabs;

public static class ClanTab
{
    public static void Draw(Rectangle area, GameSession session, UiState ui)
    {
        var world = session.World;
        var clock = session.Clock;
        Widgets.Panel(area);
        var clan = world.PlayerClan;

        int margin = 12;
        int left = (int)area.X + margin;
        int top = (int)area.Y + margin;

        Widgets.Header(left, top, $"Clan {clan.SurName}", 22, UiTheme.Accent);
        top += 32;

        Widgets.Line(left, top, $"Members: {world.CharactersOf(clan.Id).Count(c => c.IsAlive)}");
        Widgets.Line(left + 140, top, $"Tiles: {clan.OwnedTileIds.Count}");
        Widgets.Line(left + 260, top, $"Businesses: {world.BusinessesOf(clan.Id).Count()}");
        Widgets.Line(left + 410, top, $"Techniques: {clan.OwnedTechniqueIds.Count}");
        int silver = clan.TotalCash(world.Core.Silver, world.Core.Gold);
        Widgets.Line(left + 560, top, $"Treasury: {silver} silver", 14, UiTheme.Warning);
        top += 28;

        // Sub-tab bar
        var subTabs = new (ClanSubTab id, string label)[]
        {
            (ClanSubTab.Members, "Members"),
            (ClanSubTab.Inventory, "Inventory"),
            (ClanSubTab.Businesses, "Businesses"),
        };
        int sx = left;
        foreach (var (id, label) in subTabs)
        {
            var rect = new Rectangle(sx, top, 120, 28);
            if (Widgets.Button(rect, label, active: ui.ClanTabMode == id, textSize: 14))
                ui.ClanTabMode = id;
            sx += 126;
        }
        top += 36;

        var content = new Rectangle(area.X + 8, top, area.Width - 16, area.Height - (top - area.Y) - 8);
        switch (ui.ClanTabMode)
        {
            case ClanSubTab.Members: DrawMembers(content, world, clock, ui); break;
            case ClanSubTab.Inventory: DrawInventory(content, session, ui); break;
            case ClanSubTab.Businesses: DrawBusinesses(content, session, ui); break;
        }
    }

    // -------- Members (the original split list + detail) --------

    private static void DrawMembers(Rectangle area, GameWorld world, GameClock clock, UiState ui)
    {
        Widgets.Panel(area, UiTheme.PanelDeep);
        var clan = world.PlayerClan;
        int margin = 8;
        int left = (int)area.X + margin;
        int top = (int)area.Y + margin;

        int half = (int)(area.Width / 2) - margin;
        var listY = top;
        var members = world.CharactersOf(clan.Id).Where(c => c.IsAlive).OrderBy(c => c.Id).ToList();
        foreach (var c in members)
        {
            if (listY + 32 > area.Y + area.Height - 8) break;
            var rect = new Rectangle(left, listY, half, 30);
            int age = c.AgeIn(clock.Now);
            string label = $"{c.FullName,-16}  {c.Gender,-6}  age {age,3}  {c.Role}";
            if (Widgets.ListItem(rect, label, ui.SelectedCharacterId == c.Id, textSize: 13))
                ui.SelectedCharacterId = c.Id;
            listY += 34;
        }

        var detail = new Rectangle(area.X + area.Width / 2 + 4, area.Y + margin,
            area.Width / 2 - 2 * margin, area.Height - 2 * margin);
        DrawDetail(detail, world, clock, ui);
    }

    private static void DrawDetail(Rectangle area, GameWorld world, GameClock clock, UiState ui)
    {
        Widgets.Panel(area, UiTheme.PanelDeep);
        int x = (int)area.X + 12;
        int y = (int)area.Y + 12;

        if (ui.SelectedCharacterId is null || !world.Characters.TryGetValue(ui.SelectedCharacterId.Value, out var c))
        {
            UiFonts.Draw("Click a member to see details.", x, y, 14, UiTheme.TextDim);
            return;
        }

        int age = c.AgeIn(clock.Now);
        var stage = c.StageIn(clock.Now);
        UiFonts.Draw(c.FullName, x, y, 20, UiTheme.Accent); y += 28;
        UiFonts.Draw($"{c.Gender}  age {age}  {stage}  {c.Role}", x, y, 14, UiTheme.Text); y += 22;
        UiFonts.Draw($"Vitality {c.Vitality}/{c.MaxVitality}    Health {c.Health}/{c.MaxHealth}    Mood {c.Mood}/{c.MaxMood}",
            x, y, 13, UiTheme.TextDim); y += 24;

        // Current job
        UiFonts.Draw("Job", x, y, 15, UiTheme.Text); y += 22;
        string jobLabel = c.Job.Kind switch
        {
            JobKind.Idle => "Idle (passive growth only)",
            JobKind.BusinessManager => $"Manager: {BizName(world, c.Job.BusinessId)}",
            JobKind.BusinessWorker => $"Worker: {BizName(world, c.Job.BusinessId)}",
            _ => c.Job.Kind.ToString(),
        };
        UiFonts.Draw(jobLabel, x, y, 13, c.Job.Kind == JobKind.Idle ? UiTheme.TextMuted : UiTheme.Success);
        y += 24;

        UiFonts.Draw("Cultivation", x, y, 15, UiTheme.Text); y += 22;
        UiFonts.Draw($"Realm: {CultivationRealms.DisplayShort(c.Realm, c.SubStage)}  prog {c.RealmProgress}/100", x, y, 13, UiTheme.TextDim); y += 18;
        UiFonts.Draw($"Talent: {Talents.Display(c.TalentTier, c.TalentSubTier)}  base {c.BaseTalent}  eff {c.EffectiveTalent():F1}", x, y, 13, UiTheme.TextDim); y += 18;
        UiFonts.Draw($"Path: {c.PrimaryPath}", x, y, 13, UiTheme.TextDim); y += 24;

        UiFonts.Draw("Affinity", x, y, 15, UiTheme.Text); y += 22;
        UiFonts.Draw($"Metal {c.Affinity.Metal,3}  Wood {c.Affinity.Wood,3}  Water {c.Affinity.Water,3}  Fire {c.Affinity.Fire,3}  Earth {c.Affinity.Earth,3}",
            x, y, 12, UiTheme.TextDim); y += 18;
        UiFonts.Draw($"Dominant: {c.Affinity.DominantElement()}    Variants: {c.Affinity.Variants}", x, y, 12, UiTheme.TextDim); y += 24;

        UiFonts.Draw("Family", x, y, 15, UiTheme.Text); y += 22;
        UiFonts.Draw($"Father: {NameOrDash(world, c.FatherId)}", x, y, 13, UiTheme.TextDim); y += 18;
        UiFonts.Draw($"Mother: {NameOrDash(world, c.MotherId)}", x, y, 13, UiTheme.TextDim); y += 18;
        UiFonts.Draw($"Spouse: {NameOrDash(world, c.SpouseId)}", x, y, 13, UiTheme.TextDim); y += 18;
        UiFonts.Draw($"Children: {c.ChildrenIds.Count}", x, y, 13, UiTheme.TextDim); y += 24;

        UiFonts.Draw("Location", x, y, 15, UiTheme.Text); y += 22;
        UiFonts.Draw(DescribeLocation(world, c), x, y, 13, UiTheme.TextDim);
    }

    public static string DescribeLocation(GameWorld world, Character c)
    {
        if (c.LocationSettlementId is int sid && world.Settlements.TryGetValue(sid, out var s))
        {
            var stile = world.Tiles[s.TileId];
            var sregion = world.Regions[stile.RegionId];
            return $"{s.Name} ({s.Kind}) - {sregion.Name}";
        }
        if (world.Tiles.TryGetValue(c.LocationTileId, out var tile))
        {
            var region = world.Regions[tile.RegionId];
            string owner = tile.OwnerClanId == c.AffiliationClanId ? "clan grounds" : "tile";
            return $"{owner} ({tile.X},{tile.Y}) in {region.Name}";
        }
        return "unknown";
    }

    private static string NameOrDash(GameWorld world, int? id)
    {
        if (id is null) return "-";
        return world.Characters.TryGetValue(id.Value, out var c) ? c.FullName : $"#{id}";
    }

    private static string BizName(GameWorld world, int? id)
    {
        if (id is null) return "?";
        return world.Businesses.TryGetValue(id.Value, out var b) ? b.Name : $"#{id}";
    }

    // -------- Inventory (items per tile, plus totals) --------

    private static void DrawInventory(Rectangle area, GameSession session, UiState ui)
    {
        var world = session.World;
        Widgets.Panel(area, UiTheme.PanelDeep);
        var clan = world.PlayerClan;
        int leftW = (int)(area.Width * 0.58f);
        var listArea = new Rectangle(area.X + 4, area.Y + 4, leftW, area.Height - 8);
        var sideArea = new Rectangle(area.X + leftW + 12, area.Y + 4, area.Width - leftW - 16, area.Height - 8);

        DrawInventoryList(listArea, session, ui);
        DrawTransferPanel(sideArea, session, ui);
    }

    private static void DrawInventoryList(Rectangle area, GameSession session, UiState ui)
    {
        var world = session.World;
        var clan = world.PlayerClan;
        int x = (int)area.X + 8;
        int y = (int)area.Y + 8;

        UiFonts.Draw("Inventory by location", x, y, 16, UiTheme.Accent); y += 24;

        int areaBottom = (int)(area.Y + area.Height - 8);
        foreach (var (tileId, inv) in clan.InventoriesByTile.OrderBy(kv => kv.Key))
        {
            if (inv.Counts.Count == 0 && inv.UniqueItemIds.Count == 0) continue;
            if (y + 22 > areaBottom) break;
            string locName = LocationNameForTile(world, tileId);
            UiFonts.Draw(locName, x, y, 14, UiTheme.Text); y += 20;

            foreach (var (itemId, qty) in inv.Counts.OrderBy(kv => world.ItemDefs.TryGetValue(kv.Key, out var d) ? d.Category : ItemCategory.Other))
            {
                if (!world.ItemDefs.TryGetValue(itemId, out var def)) continue;
                if (y + 20 > areaBottom) break;
                UiFonts.Draw($"  {def.Name,-22} {qty,6}", x, y + 2, 12,
                    def.Category == ItemCategory.Currency ? UiTheme.Warning : UiTheme.TextDim);

                if (def.Category != ItemCategory.Currency && qty > 0)
                {
                    if (Widgets.Button(new Rectangle(area.X + area.Width - 70, y - 2, 60, 20), "Move", textSize: 11))
                    {
                        ui.TransferFromTileId = tileId;
                        ui.TransferItemDefId = itemId;
                        ui.TransferQty = Math.Min(qty, 1);
                    }
                }
                y += 22;
            }
            if (inv.UniqueItemIds.Count > 0)
            {
                if (y + 22 > areaBottom) break;
                bool expanded = ui.ExpandedPillsTiles.Contains(tileId);
                string caret = expanded ? "v" : ">";
                var hdrRect = new Rectangle(x, y, area.Width - 24, 20);
                if (Widgets.ListItem(hdrRect, $" {caret}  Pills + Manuals ({inv.UniqueItemIds.Count})", expanded, textSize: 12))
                {
                    if (expanded) ui.ExpandedPillsTiles.Remove(tileId);
                    else ui.ExpandedPillsTiles.Add(tileId);
                }
                y += 22;

                if (expanded)
                {
                    foreach (var instId in inv.UniqueItemIds)
                    {
                        if (y + 18 > areaBottom) break;
                        if (!world.ItemInstances.TryGetValue(instId, out var inst)) continue;
                        string label = $"      {inst.Name,-30} {inst.GradeDisplay()}";
                        UiFonts.Draw(label, x, y, 11, UiTheme.TextMuted);
                        y += 16;
                    }
                }
            }
            y += 4;
        }
    }

    private static void DrawTransferPanel(Rectangle area, GameSession session, UiState ui)
    {
        var world = session.World;
        Widgets.Panel(area, UiTheme.PanelDeep);
        int x = (int)area.X + 12;
        int y = (int)area.Y + 12;
        UiFonts.Draw("Transport", x, y, 16, UiTheme.Accent); y += 24;

        if (ui.TransferFromTileId is null || ui.TransferItemDefId is null
            || !world.ItemDefs.TryGetValue(ui.TransferItemDefId.Value, out var def))
        {
            UiFonts.Draw("Click 'Move' on any item to start.", x, y, 13, UiTheme.TextDim); y += 20;
            UiFonts.Draw($"Cost: {PlayerActions.TransportSilverPerItemSameRegion} silver/item same region.", x, y, 12, UiTheme.TextMuted); y += 16;
            UiFonts.Draw($"      {PlayerActions.TransportSilverPerItemCrossRegion} silver/item cross region.", x, y, 12, UiTheme.TextMuted);
            return;
        }

        int fromTile = ui.TransferFromTileId.Value;
        var clan = world.PlayerClan;
        var fromInv = clan.GetOrCreateInventoryAt(fromTile);
        int have = fromInv.Of(def.Id);

        UiFonts.Draw($"Item: {def.Name}", x, y, 13, UiTheme.Text); y += 18;
        UiFonts.Draw($"From: {LocationNameForTile(world, fromTile)}", x, y, 12, UiTheme.TextDim); y += 18;
        UiFonts.Draw($"You have: {have}", x, y, 12, UiTheme.TextDim); y += 22;

        // Qty controls
        if (Widgets.Button(new Rectangle(x, y, 28, 22), "-")) ui.TransferQty = Math.Max(1, ui.TransferQty - 1);
        if (Widgets.Button(new Rectangle(x + 32, y, 28, 22), "+")) ui.TransferQty = Math.Min(have, ui.TransferQty + 1);
        if (Widgets.Button(new Rectangle(x + 64, y, 32, 22), "+10", textSize: 11)) ui.TransferQty = Math.Min(have, ui.TransferQty + 10);
        if (Widgets.Button(new Rectangle(x + 100, y, 40, 22), "all", textSize: 11)) ui.TransferQty = Math.Max(1, have);
        UiFonts.Draw($"Qty: {ui.TransferQty}", x + 150, y + 4, 13, UiTheme.Text);
        y += 28;

        UiFonts.Draw("Destination (your tile inventories):", x, y, 12, UiTheme.TextDim); y += 18;

        int areaBottom = (int)(area.Y + area.Height - 8);
        // List all of the player's tiles that aren't the source.
        foreach (var tid in clan.InventoriesByTile.Keys.Concat(clan.OwnedTileIds).Distinct().OrderBy(t => t))
        {
            if (tid == fromTile) continue;
            if (y + 30 > areaBottom) break;
            int cost = PlayerActions.TransportCost(world, fromTile, tid, ui.TransferQty);
            string label = $"{LocationNameForTile(world, tid)}  ({cost}s)";
            if (Widgets.Button(new Rectangle(x, y, area.Width - 32, 24), label, textSize: 12))
            {
                var r = PlayerActions.TransferBetweenTiles(world, world.PlayerClanId, fromTile, tid, def.Id, ui.TransferQty);
                session.SetMessage(r.Message);
                if (r.Success)
                {
                    ui.TransferFromTileId = null;
                    ui.TransferItemDefId = null;
                    return;
                }
            }
            y += 26;
        }

        if (Widgets.Button(new Rectangle(x, y + 4, 100, 22), "Cancel", textSize: 12))
        {
            ui.TransferFromTileId = null;
            ui.TransferItemDefId = null;
        }
    }

    private static string LocationNameForTile(GameWorld world, int tileId)
    {
        if (!world.Tiles.TryGetValue(tileId, out var t)) return $"Tile #{tileId}";
        var region = world.Regions.GetValueOrDefault(t.RegionId);
        if (t.SettlementIds.Count > 0)
        {
            var s = world.Settlements[t.SettlementIds[0]];
            return $"{s.Name} ({region?.Name ?? "?"})";
        }
        return $"Tile ({t.X},{t.Y}) in {region?.Name ?? "?"}";
    }

    // -------- Businesses (list + detail with staffing) --------

    private static void DrawBusinesses(Rectangle area, GameSession session, UiState ui)
    {
        var world = session.World;
        var clock = session.Clock;
        Widgets.Panel(area, UiTheme.PanelDeep);
        var clan = world.PlayerClan;
        var biz = world.BusinessesOf(clan.Id).OrderBy(b => b.Id).ToList();

        if (biz.Count == 0)
        {
            int xe = (int)area.X + 12; int ye = (int)area.Y + 12;
            UiFonts.Draw("You don't own any businesses yet.", xe, ye, 14, UiTheme.TextDim); ye += 22;
            UiFonts.Draw("To build one:", xe, ye, 13, UiTheme.TextDim); ye += 18;
            UiFonts.Draw("- Claim a tile (World > region > unowned tile > Claim)", xe, ye, 12, UiTheme.TextMuted); ye += 16;
            UiFonts.Draw("- Then on that tile, pick a Build option.", xe, ye, 12, UiTheme.TextMuted); ye += 16;
            UiFonts.Draw("Or lease a slot (World > region > settlement tile > Open Market > Slots).", xe, ye, 12, UiTheme.TextMuted);
            return;
        }

        int margin = 8;
        int listW = (int)(area.Width * 0.42f);
        var listRect = new Rectangle(area.X + margin, area.Y + margin, listW, area.Height - 2 * margin);
        var detailRect = new Rectangle(area.X + margin + listW + 6, area.Y + margin,
            area.Width - listW - 3 * margin - 6, area.Height - 2 * margin);

        DrawBizList(listRect, world, biz, ui);
        DrawBizDetail(detailRect, session, ui);
    }

    private static void DrawBizList(Rectangle area, GameWorld world, List<Business> biz, UiState ui)
    {
        int x = (int)area.X + 4;
        int y = (int)area.Y + 4;
        UiFonts.Draw($"Your {biz.Count} business(es)", x + 4, y, 13, UiTheme.TextDim);
        y += 22;
        foreach (var b in biz)
        {
            if (y + 32 > area.Y + area.Height - 4) break;
            string where = b.LocationKind == BusinessLocationKind.OwnedTile
                ? $"Tile #{b.LocationTileId}"
                : (world.Settlements.TryGetValue(b.LocationSettlementId ?? 0, out var s) ? s.Name : "?");
            int staffed = (b.ManagerCharacterId.HasValue ? 1 : 0) + b.WorkerCharacterIds.Count;
            string staffStr = b.ManagerCharacterId.HasValue
                ? $"{staffed} staff"
                : "NO MGR";
            string line = $"{BusinessKinds.Display(b.Kind),-12} {where,-18} {staffStr}";

            var rect = new Rectangle(x, y, area.Width - 8, 28);
            if (Widgets.ListItem(rect, line, ui.SelectedBusinessId == b.Id, textSize: 12))
                ui.SelectedBusinessId = b.Id;
            y += 32;
        }
    }

    private static void DrawBizDetail(Rectangle area, GameSession session, UiState ui)
    {
        var world = session.World;
        var clock = session.Clock;
        Widgets.Panel(area, UiTheme.PanelDeep);
        if (ui.SelectedBusinessId is null || !world.Businesses.TryGetValue(ui.SelectedBusinessId.Value, out var b))
        {
            UiFonts.Draw("Select a business to view staffing.", (int)area.X + 12, (int)area.Y + 12, 14, UiTheme.TextDim);
            return;
        }

        int x = (int)area.X + 12;
        int y = (int)area.Y + 12;

        UiFonts.Draw(b.Name, x, y, 18, UiTheme.Accent); y += 24;
        string where = b.LocationKind == BusinessLocationKind.OwnedTile
            ? $"Tile #{b.LocationTileId}"
            : (world.Settlements.TryGetValue(b.LocationSettlementId ?? 0, out var s) ? $"{s.Name} (slot #{b.LocationSlotIndex})" : "?");
        UiFonts.Draw($"{BusinessKinds.Display(b.Kind)}  at  {where}", x, y, 13, UiTheme.TextDim); y += 20;
        if (b.MonthlyRent > 0)
        {
            UiFonts.Draw($"Rent: {b.MonthlyRent} silver / month", x, y, 13, UiTheme.Warning);
            y += 18;
        }
        string status = b.ManagerCharacterId is null ? "NO MANAGER (idle)" : (b.Active ? "active" : "disabled");
        UiFonts.Draw($"Status: {status}", x, y, 13, b.ManagerCharacterId is null ? UiTheme.Danger : UiTheme.Success);
        y += 20;
        UiFonts.Draw($"Level: {b.Level}/{BusinessKinds.MaxLevel(b.Kind)}", x, y, 13, UiTheme.Text);
        if (b.Level < BusinessKinds.MaxLevel(b.Kind))
        {
            int cost = BusinessKinds.UpgradeCost(b.Kind, b.Level);
            if (Widgets.Button(new Rectangle(area.X + area.Width - 150, y - 2, 140, 22), $"Upgrade ({cost}s)", textSize: 12))
            {
                var r = PlayerActions.UpgradeBusiness(world, world.PlayerClanId, b.Id);
                session.SetMessage(r.Message);
            }
        }
        y += 26;

        // Manager row
        UiFonts.Draw("Manager", x, y, 14, UiTheme.Text); y += 20;
        if (b.ManagerCharacterId is int mid && world.Characters.TryGetValue(mid, out var mgr))
        {
            UiFonts.Draw($"  {mgr.FullName}  (age {mgr.AgeIn(clock.Now)})", x, y, 13, UiTheme.Text);
            if (Widgets.Button(new Rectangle(area.X + area.Width - 100, y - 2, 90, 22), "Unassign", textSize: 12))
            {
                var r = PlayerActions.UnassignFromBusiness(world, mgr.Id);
                session.SetMessage(r.Message);
            }
            y += 26;
        }
        else
        {
            UiFonts.Draw("  (none)", x, y, 13, UiTheme.TextMuted);
            if (Widgets.Button(new Rectangle(area.X + area.Width - 140, y - 2, 130, 22),
                ui.AssigningBusinessId == b.Id && ui.AssigningRole == JobKind.BusinessManager ? "Cancel" : "Assign Manager",
                textSize: 12))
            {
                if (ui.AssigningBusinessId == b.Id && ui.AssigningRole == JobKind.BusinessManager)
                {
                    ui.AssigningBusinessId = null;
                    ui.AssigningRole = JobKind.Idle;
                }
                else
                {
                    ui.AssigningBusinessId = b.Id;
                    ui.AssigningRole = JobKind.BusinessManager;
                }
            }
            y += 26;
        }

        // Workers
        int cap = BusinessKinds.WorkerCap(b.Kind, b.Level);
        UiFonts.Draw($"Workers ({b.WorkerCharacterIds.Count}/{cap})", x, y, 14, UiTheme.Text); y += 20;
        foreach (var wid in b.WorkerCharacterIds.ToList())
        {
            if (!world.Characters.TryGetValue(wid, out var w)) continue;
            UiFonts.Draw($"  {w.FullName}  (age {w.AgeIn(clock.Now)})", x, y, 13, UiTheme.Text);
            if (Widgets.Button(new Rectangle(area.X + area.Width - 100, y - 2, 90, 22), "Unassign", textSize: 12))
            {
                var r = PlayerActions.UnassignFromBusiness(world, w.Id);
                session.SetMessage(r.Message);
            }
            y += 24;
        }
        if (b.WorkerCharacterIds.Count < cap)
        {
            if (Widgets.Button(new Rectangle(x + 8, y, 130, 22),
                ui.AssigningBusinessId == b.Id && ui.AssigningRole == JobKind.BusinessWorker ? "Cancel" : "+ Add Worker",
                textSize: 12))
            {
                if (ui.AssigningBusinessId == b.Id && ui.AssigningRole == JobKind.BusinessWorker)
                {
                    ui.AssigningBusinessId = null;
                    ui.AssigningRole = JobKind.Idle;
                }
                else
                {
                    ui.AssigningBusinessId = b.Id;
                    ui.AssigningRole = JobKind.BusinessWorker;
                }
            }
            y += 28;
        }

        // Picker
        if (ui.AssigningBusinessId == b.Id && ui.AssigningRole != JobKind.Idle)
        {
            y += 8;
            DrawPicker(area, ref y, session, b, ui);
        }

        // Bills (only for crafting businesses)
        if (BusinessKinds.IsCrafting(b.Kind))
        {
            y += 8;
            DrawBillsSection(area, ref y, session, b, ui);
        }
    }

    private static void DrawBillsSection(Rectangle area, ref int y, GameSession session, Business b, UiState ui)
    {
        var world = session.World;
        int x = (int)area.X + 12;
        int areaBottom = (int)(area.Y + area.Height - 8);
        Raylib.DrawLine(x, y, (int)(area.X + area.Width - 12), y, UiTheme.Border);
        y += 6;
        UiFonts.Draw($"Bills ({b.BillRecipeIds.Count})", x, y, 14, UiTheme.Accent);

        if (Widgets.Button(new Rectangle(area.X + area.Width - 130, y - 2, 120, 22),
            ui.BillEditorBusinessId == b.Id ? "Close picker" : "+ Add Recipe", textSize: 12))
        {
            ui.BillEditorBusinessId = ui.BillEditorBusinessId == b.Id ? null : b.Id;
        }
        y += 24;

        // Existing bills
        for (int i = 0; i < b.BillRecipeIds.Count; i++)
        {
            if (y + 22 > areaBottom) break;
            int recipeId = b.BillRecipeIds[i];
            if (!world.Recipes.TryGetValue(recipeId, out var recipe)) continue;
            UiFonts.Draw($"{i + 1}. {recipe.Name}", x + 4, y + 2, 12, UiTheme.Text);

            int btnX = (int)(area.X + area.Width - 100);
            if (Widgets.Button(new Rectangle(btnX, y - 2, 22, 22), "^", textSize: 12))
                PlayerActions.MoveBill(world, world.PlayerClanId, b.Id, i, -1);
            if (Widgets.Button(new Rectangle(btnX + 26, y - 2, 22, 22), "v", textSize: 12))
                PlayerActions.MoveBill(world, world.PlayerClanId, b.Id, i, +1);
            if (Widgets.Button(new Rectangle(btnX + 52, y - 2, 38, 22), "del", textSize: 11))
                PlayerActions.RemoveBill(world, world.PlayerClanId, b.Id, i);
            y += 24;
        }

        // Picker
        if (ui.BillEditorBusinessId == b.Id)
        {
            y += 6;
            DrawBillPicker(area, ref y, session, b, ui);
        }
    }

    private static void DrawBillPicker(Rectangle area, ref int y, GameSession session, Business b, UiState ui)
    {
        var world = session.World;
        int x = (int)area.X + 12;
        int areaBottom = (int)(area.Y + area.Height - 8);
        UiFonts.Draw("Available recipes (lit = ready, dim = missing inputs/realm):", x, y, 12, UiTheme.Accent);
        y += 18;

        Character? mgr = b.ManagerCharacterId is int mid && world.Characters.TryGetValue(mid, out var m) ? m : null;
        var inv = world.Clans[b.OwnerClanId].GetOrCreateInventoryAt(b.LocationTileId);

        foreach (var recipe in RecipeLibrary.ForBusiness(world, b.Kind))
        {
            if (y + 30 > areaBottom) break;

            bool realmOk = mgr is not null && (int)mgr.Realm >= (int)recipe.RequiredManagerRealm;
            bool inputsOk = CraftingSystem.CanCraft(inv, recipe);
            bool ready = realmOk && inputsOk;

            var rect = new Rectangle(x + 4, y, area.Width - 32, 22);
            bool hover = Raylib.CheckCollisionPointRec(Raylib.GetMousePosition(), rect);
            Color bg = ready ? (hover ? UiTheme.Panel : UiTheme.PanelDeep) : UiTheme.PanelDeep;
            Raylib.DrawRectangleRec(rect, bg);
            Raylib.DrawRectangleLinesEx(rect, 1, ready ? UiTheme.Border : new Color(50, 50, 60, 255));

            Color text = ready ? UiTheme.Text : UiTheme.TextMuted;
            string label = recipe.Name;
            UiFonts.Draw(label, (int)rect.X + 6, (int)rect.Y + 3, 12, text);

            // Reason if not ready
            if (!ready)
            {
                string reason = !realmOk
                    ? $"needs {recipe.RequiredManagerRealm}+"
                    : "missing inputs";
                int rw = UiFonts.Measure(reason, 11);
                UiFonts.Draw(reason, (int)(rect.X + rect.Width - rw - 8), (int)rect.Y + 4, 11, UiTheme.TextMuted);
            }

            if (hover && Raylib.IsMouseButtonPressed(MouseButton.Left))
            {
                var r = PlayerActions.AddBill(world, world.PlayerClanId, b.Id, recipe.Id);
                session.SetMessage(r.Message);
            }
            y += 26;
        }
    }

    private static void DrawPicker(Rectangle area, ref int y, GameSession session, Business b, UiState ui)
    {
        var world = session.World;
        var clock = session.Clock;
        int x = (int)area.X + 12;
        Raylib.DrawLine(x, y, (int)(area.X + area.Width - 12), y, UiTheme.Border);
        y += 6;
        string roleName = ui.AssigningRole == JobKind.BusinessManager ? "Manager" : "Worker";
        UiFonts.Draw($"Pick a clan member to assign as {roleName}:", x, y, 13, UiTheme.Accent);
        y += 20;

        var minStage = ui.AssigningRole == JobKind.BusinessManager ? LifeStage.Adult : LifeStage.Adolescent;

        var candidates = world.CharactersOf(world.PlayerClanId)
            .Where(c => c.IsAlive)
            .Where(c => c.StageIn(clock.Now) >= minStage)
            .Where(c => c.Id != b.ManagerCharacterId && !b.WorkerCharacterIds.Contains(c.Id))
            .OrderBy(c => c.Job.Kind != JobKind.Idle)
            .ThenBy(c => c.Id)
            .ToList();

        if (candidates.Count == 0)
        {
            UiFonts.Draw("(no eligible clan members)", x + 8, y, 13, UiTheme.TextMuted);
            return;
        }

        int areaBottom = (int)(area.Y + area.Height - 4);
        foreach (var c in candidates)
        {
            if (y + 24 > areaBottom) break;
            string jobLabel = c.Job.Kind switch
            {
                JobKind.Idle => "idle",
                JobKind.BusinessManager => "manager elsewhere",
                JobKind.BusinessWorker => "worker elsewhere",
                _ => "",
            };
            string row = $"{c.FullName,-18} age {c.AgeIn(clock.Now),3}  ({jobLabel})";
            var rect = new Rectangle(x + 8, y, area.Width - 32, 22);
            if (Widgets.ListItem(rect, row, false, textSize: 12))
            {
                ActionResult res = ui.AssigningRole == JobKind.BusinessManager
                    ? PlayerActions.AssignManager(world, world.PlayerClanId, b.Id, c.Id)
                    : PlayerActions.AssignWorker(world, world.PlayerClanId, b.Id, c.Id);
                session.SetMessage(res.Message);
                ui.AssigningBusinessId = null;
                ui.AssigningRole = JobKind.Idle;
                return;
            }
            y += 24;
        }
    }
}
