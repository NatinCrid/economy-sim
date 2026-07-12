using EconomySim.Economy;
using EconomySim.Sim;
using EconomySim.World;
using Raylib_cs;
using System.Numerics;

namespace EconomySim.UI;

public static class MarketPanel
{
    public static void Draw(Rectangle area, GameSession session, int settlementId, UiState ui)
    {
        var world = session.World;
        if (!world.Settlements.TryGetValue(settlementId, out var settlement))
        {
            UiFonts.Draw("Settlement not found.", (int)area.X + 12, (int)area.Y + 12, 14, UiTheme.Danger);
            return;
        }

        Widgets.Panel(area, UiTheme.PanelDeep);
        int x = (int)area.X + 12;
        int y = (int)area.Y + 12;

        UiFonts.Draw($"{settlement.Name}", x, y, 18, UiTheme.Accent);
        UiFonts.Draw($"{settlement.Kind}", x + UiFonts.Measure(settlement.Name, 18) + 10, y + 4, 13, UiTheme.TextDim);
        y += 24;

        // Mode toggle: Trade | Slots
        var tradeBtn = new Rectangle(x, y, 80, 24);
        var slotsBtn = new Rectangle(x + 86, y, 80, 24);
        if (Widgets.Button(tradeBtn, "Trade", active: ui.MarketMode == MarketPanelMode.Trade, textSize: 13))
            ui.MarketMode = MarketPanelMode.Trade;
        if (Widgets.Button(slotsBtn, "Slots", active: ui.MarketMode == MarketPanelMode.Slots, textSize: 13))
            ui.MarketMode = MarketPanelMode.Slots;
        y += 30;

        var content = new Rectangle(area.X, y, area.Width, area.Height - (y - area.Y) - 6);
        if (ui.MarketMode == MarketPanelMode.Trade)
        {
            DrawTrade(content, session, settlement, ui);
        }
        else
        {
            DrawSlots(content, session, settlement, ui);
        }
    }

    // -------- Trade view --------

    private static void DrawTrade(Rectangle area, GameSession session, Settlement settlement, UiState ui)
    {
        var world = session.World;
        var clan = world.PlayerClan;
        int x = (int)area.X + 12;
        int y = (int)area.Y + 4;

        int silverTotal = clan.TotalCash(world.Core.Silver, world.Core.Gold);
        int silverHere = clan.GetOrCreateInventoryAt(settlement.TileId).Of(world.Core.Silver);
        UiFonts.Draw($"Treasury: {silverTotal} silver  ({silverHere} here)", x, y, 13, UiTheme.Warning); y += 22;

        // Qty controls
        int btnW = 28;
        UiFonts.Draw("Qty:", x, y + 4, 14, UiTheme.TextDim);
        var minus = new Rectangle(x + 38, y, btnW, 22);
        var plus = new Rectangle(x + 38 + btnW + 4, y, btnW, 22);
        if (Widgets.Button(minus, "-")) ui.TradeQty = Math.Max(1, ui.TradeQty - 1);
        if (Widgets.Button(plus, "+")) ui.TradeQty += 1;
        UiFonts.Draw(ui.TradeQty.ToString(), x + 38 + 2 * (btnW + 4) + 6, y + 4, 14, UiTheme.Text);
        if (Widgets.Button(new Rectangle(x + 38 + 2 * (btnW + 4) + 36, y, 34, 22), "+10")) ui.TradeQty += 10;
        if (Widgets.Button(new Rectangle(x + 38 + 2 * (btnW + 4) + 74, y, 34, 22), "max")) ui.TradeQty = 99;
        y += 30;

        UiFonts.Draw("Item                     Best ask   Avail   Yours   Sellers", x, y, 13, UiTheme.TextDim); y += 16;
        Raylib.DrawLine(x, y, (int)(area.X + area.Width - 12), y, UiTheme.Border);
        y += 4;

        int rowH = 22;
        int listBottom = (int)(area.Y + area.Height - 80);

        // Show every bulk item that has either listings or a tracked quote.
        var itemIds = settlement.Market.Quotes.Keys
            .Concat(settlement.Market.SellListingsByItem.Keys)
            .Distinct()
            .Where(id => world.ItemDefs.ContainsKey(id))
            .OrderBy(id => world.ItemDefs[id].Category)
            .ThenBy(id => world.ItemDefs[id].Name)
            .ToList();

        foreach (var itemId in itemIds)
        {
            if (y + rowH > listBottom) break;
            var def = world.ItemDefs[itemId];
            int yours = clan.GetOrCreateInventoryAt(settlement.TileId).Of(itemId);
            int? bestAsk = settlement.Market.BestAsk(itemId);
            int avail = settlement.Market.AvailableQty(itemId);
            int sellerCount = 0;
            foreach (var l in settlement.Market.ListingsFor(itemId)) if (l.Qty > 0) sellerCount++;
            string priceStr = bestAsk?.ToString() ?? "-";
            bool selected = ui.SelectedItemDefId == itemId;
            var row = new Rectangle(x, y, area.Width - 28, rowH);
            string line = $"{def.Name,-22}  {priceStr,7}   {avail,5}   {yours,5}   {sellerCount,7}";
            if (Widgets.ListItem(row, line, selected, textSize: 13))
                ui.SelectedItemDefId = itemId;
            y += rowH + 2;
        }

        if (ui.SelectedItemDefId is not null && world.ItemDefs.TryGetValue(ui.SelectedItemDefId.Value, out var selDef))
        {
            int btnY = (int)(area.Y + area.Height - 64);
            UiFonts.Draw($"Selected: {selDef.Name}  x{ui.TradeQty}", x, btnY, 13, UiTheme.Text);
            if (Widgets.Button(new Rectangle(x, btnY + 22, 90, 30), "Buy"))
            {
                var r = PlayerActions.BuyFromMarket(world, world.PlayerClanId, settlement.Id, selDef.Id, ui.TradeQty);
                session.SetMessage(r.Message);
            }
            if (Widgets.Button(new Rectangle(x + 96, btnY + 22, 90, 30), "Sell"))
            {
                var r = PlayerActions.SellToMarket(world, world.PlayerClanId, settlement.Id, selDef.Id, ui.TradeQty);
                session.SetMessage(r.Message);
            }
        }
        else
        {
            int hintY = (int)(area.Y + area.Height - 30);
            UiFonts.Draw("Click an item to buy or sell.", x, hintY, 12, UiTheme.TextMuted);
        }
    }

    // -------- Slots view (lease + build settlement businesses) --------

    private static readonly BusinessKind[] SettlementBuildables =
    {
        BusinessKind.Storefront,
        BusinessKind.TradingPost,
        // Inn deprecated until travel exists — services don't fit the producer/market model.
        BusinessKind.AlchemyShop,
    };

    private static void DrawSlots(Rectangle area, GameSession session, Settlement settlement, UiState ui)
    {
        var world = session.World;
        int clanId = world.PlayerClanId;
        int x = (int)area.X + 12;
        int y = (int)area.Y + 4;

        int yoursLeased = settlement.LeasedSlots.Values.Count(v => v == clanId);
        int free = settlement.FreeSlotCount();
        UiFonts.Draw($"Slots: {settlement.LeasedSlots.Count}/{settlement.SlotCount} leased  -  {free} free  -  you own {yoursLeased}",
            x, y, 13, UiTheme.Text);
        y += 22;

        // Lease one button
        if (free > 0)
        {
            if (Widgets.Button(new Rectangle(x, y, 180, 26), "Lease a Slot (100s)", textSize: 13))
            {
                var r = PlayerActions.LeaseSlot(world, clanId, settlement.Id, 100);
                session.SetMessage(r.Message);
            }
        }
        else
        {
            UiFonts.Draw("No free slots available.", x, y + 4, 13, UiTheme.TextDim);
        }
        y += 32;

        Raylib.DrawLine(x, y, (int)(area.X + area.Width - 12), y, UiTheme.Border);
        y += 6;

        UiFonts.Draw("Your slots here", x, y, 14, UiTheme.Accent); y += 22;

        var yourSlots = settlement.LeasedSlots
            .Where(kv => kv.Value == clanId)
            .OrderBy(kv => kv.Key)
            .ToList();

        if (yourSlots.Count == 0)
        {
            UiFonts.Draw("(none)", x, y, 13, UiTheme.TextMuted);
            return;
        }

        int areaBottom = (int)(area.Y + area.Height - 8);

        foreach (var (slotIndex, _) in yourSlots)
        {
            if (y + 80 > areaBottom) break;
            Business? biz = null;
            foreach (var b in world.BusinessesAtSettlement(settlement.Id))
            {
                if (b.LocationSlotIndex == slotIndex) { biz = b; break; }
            }

            UiFonts.Draw($"Slot #{slotIndex}", x, y, 13, UiTheme.TextDim);
            if (Widgets.Button(new Rectangle(area.X + area.Width - 92, y - 2, 80, 22), "Release", textSize: 12))
            {
                var r = PlayerActions.ReleaseSlot(world, clanId, settlement.Id, slotIndex);
                session.SetMessage(r.Message);
            }
            y += 22;

            if (biz is null)
            {
                int btnY = y;
                int col = 0;
                foreach (var k in SettlementBuildables)
                {
                    int cost = BusinessKinds.BuildCostSilver(k);
                    int rent = BusinessKinds.MonthlyRent(k, settlement.Kind);
                    string label = $"{BusinessKinds.Display(k)} ({cost}s, {rent}/mo)";
                    var bx = x + (col % 2) * 178;
                    var by = btnY + (col / 2) * 28;
                    if (Widgets.Button(new Rectangle(bx, by, 170, 24), label, textSize: 11))
                    {
                        var r = PlayerActions.BuildSettlementBusiness(world, clanId, settlement.Id, slotIndex, k);
                        session.SetMessage(r.Message);
                    }
                    col++;
                }
                y = btnY + ((SettlementBuildables.Length + 1) / 2) * 28 + 8;
            }
            else
            {
                Color statusColor = biz.Active ? UiTheme.Success : UiTheme.Danger;
                string status = biz.Active ? "active" : "paused (no rent)";
                UiFonts.Draw($"  {biz.Name}", x, y, 13, UiTheme.Text); y += 16;
                UiFonts.Draw($"  rent {biz.MonthlyRent}/mo  -  {status}", x, y, 12, statusColor); y += 18;
                if (Widgets.Button(new Rectangle(x, y, 100, 22), "Demolish", textSize: 12))
                {
                    var r = PlayerActions.DemolishBusiness(world, clanId, biz.Id);
                    session.SetMessage(r.Message);
                }
                y += 28;
            }
            y += 6;
        }
    }
}
