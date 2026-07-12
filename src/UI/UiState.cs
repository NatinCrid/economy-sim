namespace EconomySim.UI;

public enum WorldViewMode { Overview, RegionDetail }
public enum WorldSidebarMode { TileInfo, Market }
public enum MarketPanelMode { Trade, Slots }
public enum FamilySubTab { Overview, Tree, Roster, Deceased }
public enum ClanSubTab { Members, Inventory, Businesses }

public sealed class UiState
{
    public TabId ActiveTab { get; set; } = TabId.Clan;
    public int? SelectedCharacterId { get; set; }
    public int? SelectedSettlementId { get; set; }
    public int? SelectedRegionId { get; set; }
    public int? SelectedTileId { get; set; }
    public int? SelectedItemDefId { get; set; }
    public int TradeQty { get; set; } = 1;
    public WorldViewMode WorldView { get; set; } = WorldViewMode.Overview;
    public WorldSidebarMode WorldSidebar { get; set; } = WorldSidebarMode.TileInfo;
    public MarketPanelMode MarketMode { get; set; } = MarketPanelMode.Trade;
    public FamilySubTab FamilyTabMode { get; set; } = FamilySubTab.Overview;
    public ClanSubTab ClanTabMode { get; set; } = ClanSubTab.Members;
    public int? FamilyTreeRootId { get; set; }
    public int? SelectedBusinessId { get; set; }

    // Job assignment picker state. When AssigningBusinessId is non-null, the Businesses panel
    // shows an inline member picker. AssigningRole picks Manager vs Worker.
    public int? AssigningBusinessId { get; set; }
    public Sim.JobKind AssigningRole { get; set; } = Sim.JobKind.Idle;

    // Bill-editor: when non-null, the Businesses detail panel shows a recipe picker for this business.
    public int? BillEditorBusinessId { get; set; }

    // Transport flow state — when a "Move..." button is clicked in the Inventory tab, these
    // fields capture the source tile + item to move. The Inventory panel then shows a destination
    // picker + qty controls.
    public int? TransferFromTileId { get; set; }
    public int? TransferItemDefId { get; set; }
    public int TransferQty { get; set; } = 1;

    // Inventory display: per-tile, whether the "Pills" (unique items) group is expanded.
    public HashSet<int> ExpandedPillsTiles { get; set; } = new();
}
