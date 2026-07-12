using EconomySim.Characters;
using EconomySim.Clans;
using EconomySim.Core;
using EconomySim.Cultivation;
using EconomySim.Economy;
using EconomySim.Sim;
using EconomySim.World;

namespace EconomySim.Worldgen;

public sealed class WorldGenerator
{
    private readonly Random _rng;
    private readonly NameGenerator _names;
    private readonly TechniqueGenerator _techGen;

    public int RegionCount { get; init; } = 7;
    public int TilesPerRegionSide { get; init; } = 10;
    public int SettlementsPerRegionMin { get; init; } = 4;
    public int SettlementsPerRegionMax { get; init; } = 8;
    // Bumped families/settlement 2-5 → 3-7 to seed more active clans at worldgen. At 30 regions
    // × ~6 settlements × avg 5 families this lands near 900 starting clans (was ~630), giving
    // more political churn (merges, splits, banditry rivalries) and dampening early-game
    // bottlenecks where a single clan dies and stalls a whole settlement.
    public int FamiliesPerSettlementMin { get; init; } = 3;
    public int FamiliesPerSettlementMax { get; init; } = 7;
    // Bumped 100-150 → 500-750 for the abstracted-mortals model. With ~870 families × ~625
    // avg members ≈ 540k starting pop (was ~109k). Mortals are now stored as MortalPop
    // counts not per-Character objects, so 5× the pop is essentially free at runtime —
    // most of the per-Character overhead got eliminated when we abstracted.
    // Bumped 500-750 → 1500-2250 (3×) to seed a larger starting pop on the path toward 100M.
    // MortalPop is abstract so per-char overhead is unchanged; only the demographic engine
    // operates on larger counts. Starting pop ≈ 1.8M, projected to scale toward 100M over a
    // long sim given the unchanged growth rate.
    public int MembersPerFamilyMin { get; init; } = 1500;
    public int MembersPerFamilyMax { get; init; } = 2250;
    // Bumped elite families 2 → 6 (and members 20 → 35) so the cultivation economy has more
    // seed nodes — these are the high-talent clans that drive Foundation+ progression.
    public int EliteFamilyCount { get; init; } = 6;
    public int EliteFamilyMemberCount { get; init; } = 70;
    public int InitialTechniqueCatalogSize { get; init; } = 80;

    // Region layout is generated dynamically per world — see GenerateSlots(int n).
    // Replaces the legacy hardcoded "stack of 7" vertical strip with a proper 2D grid
    // sized to whatever RegionCount the world wants. World dimensions are fixed
    // (WorldCanvasWidth × WorldCanvasHeight) so adjacency + visualization stay stable;
    // cell size scales as 1/sqrt(N).
    public const float WorldCanvasWidth = 1800f;
    public const float WorldCanvasHeight = 1400f;

    /// <summary>Generate a square-ish 2D grid of region slots for any region count.
    /// Cells fill the canvas; the last (partial) row is centered horizontally so
    /// the bottom doesn't look amputated when N isn't a clean cols × rows product.</summary>
    public static (float x, float y, float w, float h)[] GenerateSlots(int n)
    {
        if (n <= 0) return Array.Empty<(float, float, float, float)>();
        int cols = (int)Math.Ceiling(Math.Sqrt(n));
        int rows = (int)Math.Ceiling((double)n / cols);
        float cellW = WorldCanvasWidth / cols;
        float cellH = WorldCanvasHeight / rows;
        var slots = new (float x, float y, float w, float h)[n];
        for (int i = 0; i < n; i++)
        {
            int col = i % cols;
            int row = i / cols;
            // Last row may be partial — center its slots horizontally.
            int colsInThisRow = (row == rows - 1) ? (n - row * cols) : cols;
            float rowOffsetX = (cols - colsInThisRow) * cellW / 2f;
            slots[i] = (col * cellW + rowOffsetX, row * cellH, cellW, cellH);
        }
        return slots;
    }

    // Terrain assignment is now position-aware — see AssignSlotTerrains() below.
    // The old fixed-cycle RegionThemes array was removed because it placed coasts in
    // the middle of the continent regardless of slot position.

    public WorldGenerator(int seed = 0)
    {
        _rng = seed == 0 ? new Random() : new Random(seed);
        _names = new NameGenerator(_rng);
        _techGen = new TechniqueGenerator(_rng);
    }

    public GameWorld GenerateWorld(InGameDate now)
    {
        var world = new GameWorld();
        ItemCatalogSeeder.Seed(world);
        RecipeLibrary.Populate(world);
        GenerateRegions(world);
        GenerateSettlements(world);
        GenerateResourceNodes(world);
        InitializeMarkets(world);
        _techGen.Populate(world, InitialTechniqueCatalogSize);
        GenerateNpcFamilies(world, now);
        return world;
    }

    public int AddPlayerClan(GameWorld world, InGameDate now, string surName)
    {
        GeneratePlayerClan(world, now, surName);
        return world.PlayerClanId;
    }

    public GameWorld Generate(InGameDate now, string playerSurName = "Zhao")
    {
        var world = GenerateWorld(now);
        AddPlayerClan(world, now, playerSurName);
        return world;
    }

    private void GenerateRegions(GameWorld world)
    {
        int slotsToUse = Math.Max(1, RegionCount);
        var slots = GenerateSlots(slotsToUse);
        // Edge-aware terrain assignment — coasts on the map edge, rivers chaining inward
        // toward coast, mountains in chains, then forest/plains.
        var themes = AssignSlotTerrains(slots);
        for (int r = 0; r < slotsToUse; r++)
        {
            var slot = slots[r];
            var theme = themes[r];
            var region = new Region(world.NewRegionId(), _names.Region())
            {
                MapX = slot.x, MapY = slot.y, MapW = slot.w, MapH = slot.h,
                DominantTerrain = theme,
                TileGridW = TilesPerRegionSide,
                TileGridH = TilesPerRegionSide,
            };
            world.Regions[region.Id] = region;

            for (int y = 0; y < TilesPerRegionSide; y++)
            for (int x = 0; x < TilesPerRegionSide; x++)
            {
                var tile = new Tile(world.NewTileId(), region.Id, x, y)
                {
                    Terrain = PickTerrainForTheme(theme),
                };
                world.Tiles[tile.Id] = tile;
                region.TileIds.Add(tile.Id);
            }
        }
        DisambiguateRegionNames(world);
        ComputeRegionAdjacency(world);
    }

    /// <summary>Populate <see cref="Region.NeighborRegionIds"/> for every region.
    /// Two regions are neighbors if their slot centers are within 1.05× the max cell
    /// dimension — for a square-ish grid this catches cardinal neighbors (cellW or cellH
    /// apart) without bridging diagonals (sqrt(cellW²+cellH²) apart). Threshold scales
    /// automatically as cell size changes with region count. Symmetric: A→B iff B→A.</summary>
    private static void ComputeRegionAdjacency(GameWorld world)
    {
        var regions = world.Regions.Values.ToList();
        if (regions.Count == 0) return;
        // Derive threshold from the actual slot sizes — works for any region count.
        float maxCell = 0;
        foreach (var r in regions)
        {
            if (r.MapW > maxCell) maxCell = r.MapW;
            if (r.MapH > maxCell) maxCell = r.MapH;
        }
        float adjThreshold = maxCell * 1.05f;
        float adjThresholdSq = adjThreshold * adjThreshold;
        foreach (var a in regions)
        {
            float ax = a.MapX + a.MapW / 2f;
            float ay = a.MapY + a.MapH / 2f;
            foreach (var b in regions)
            {
                if (b.Id == a.Id) continue;
                float bx = b.MapX + b.MapW / 2f;
                float by = b.MapY + b.MapH / 2f;
                float dx = ax - bx;
                float dy = ay - by;
                if (dx * dx + dy * dy <= adjThresholdSq)
                    a.NeighborRegionIds.Add(b.Id);
            }
        }
    }

    /// <summary>Assign a <see cref="Terrain"/> theme to each region slot using position-aware
    /// rules so the resulting world is geographically sensible:
    ///   1. Coast can only live on slots that touch the world's outer boundary (top/bottom
    ///      row or leftmost/rightmost column of their row). Never in the interior.
    ///   2. Rivers chain inward from Coast (or other Rivers), so river regions connect to
    ///      the sea instead of floating in the middle of the continent.
    ///   3. Mountains form 2-3 ranges, each grown by walking from a random interior seed
    ///      into one of its neighbors. Avoids scattered single peaks.
    ///   4. Forests fill remaining slots that do not touch a mountain.
    ///   5. Plains fills whatever's left (especially next to rivers — fertile valleys).
    /// Uses the WorldGenerator's seeded <see cref="_rng"/> so the same seed produces the
    /// same terrain layout across runs.</summary>
    private List<Terrain> AssignSlotTerrains((float x, float y, float w, float h)[] slots)
    {
        int slotCount = slots.Length;
        var themes = new Terrain?[slotCount];

        // ── Slot centers + world bounds ──
        var cx = new float[slotCount];
        var cy = new float[slotCount];
        float minX = float.MaxValue, maxX = 0, minY = float.MaxValue, maxY = 0;
        float maxCellW = 0, maxCellH = 0;
        for (int i = 0; i < slotCount; i++)
        {
            var s = slots[i];
            cx[i] = s.x + s.w / 2f;
            cy[i] = s.y + s.h / 2f;
            if (s.x < minX) minX = s.x;
            if (s.x + s.w > maxX) maxX = s.x + s.w;
            if (s.y < minY) minY = s.y;
            if (s.y + s.h > maxY) maxY = s.y + s.h;
            if (s.w > maxCellW) maxCellW = s.w;
            if (s.h > maxCellH) maxCellH = s.h;
        }
        // 4-neighbor adjacency: threshold scales with cell size so any N works.
        // For a clean grid, cardinal neighbors are exactly cellW or cellH apart, while
        // diagonals are sqrt(cellW² + cellH²) further. 1.05× max keeps cardinals in,
        // diagonals out.
        float adjThreshold = Math.Max(maxCellW, maxCellH) * 1.05f;
        float adjThresholdSq = adjThreshold * adjThreshold;
        var neighbors = new List<int>[slotCount];
        for (int i = 0; i < slotCount; i++) neighbors[i] = new List<int>();
        for (int i = 0; i < slotCount; i++)
        for (int j = i + 1; j < slotCount; j++)
        {
            float dx = cx[i] - cx[j];
            float dy = cy[i] - cy[j];
            if (dx * dx + dy * dy <= adjThresholdSq)
            {
                neighbors[i].Add(j);
                neighbors[j].Add(i);
            }
        }
        // Edge detection: a slot is "edge" if its bounding box touches the world boundary
        // (within ~10% of cell size). Catches top/bottom row + leftmost/rightmost columns.
        float edgeMargin = Math.Min(maxCellW, maxCellH) * 0.1f;
        var isEdge = new bool[slotCount];
        for (int i = 0; i < slotCount; i++)
        {
            var s = slots[i];
            isEdge[i] = s.x <= minX + edgeMargin
                     || s.x + s.w >= maxX - edgeMargin
                     || s.y <= minY + edgeMargin
                     || s.y + s.h >= maxY - edgeMargin;
        }

        // ── Terrain budget (tuned for ~30-region worlds) ──
        int total = slotCount;
        int wantCoast    = Math.Max(3, (int)Math.Round(total * 0.22));
        int wantRiver    = Math.Max(3, (int)Math.Round(total * 0.15));
        int wantMountain = Math.Max(4, (int)Math.Round(total * 0.22));
        int wantForest   = Math.Max(3, (int)Math.Round(total * 0.18));
        // Plains fills the rest.

        // ── 1. Coast on a spread-out subset of edge slots ──
        var edgeIdx = new List<int>();
        for (int i = 0; i < total; i++) if (isEdge[i]) edgeIdx.Add(i);
        Shuffle(edgeIdx);
        int coastsPlaced = 0;
        foreach (var idx in edgeIdx)
        {
            if (coastsPlaced >= wantCoast) break;
            bool touchesCoast = neighbors[idx].Any(nb => themes[nb] == Terrain.Coast);
            if (touchesCoast && _rng.NextDouble() < 0.6) continue;
            themes[idx] = Terrain.Coast; coastsPlaced++;
        }
        foreach (var idx in edgeIdx)
        {
            if (coastsPlaced >= wantCoast) break;
            if (themes[idx] == null) { themes[idx] = Terrain.Coast; coastsPlaced++; }
        }

        // ── 2. Rivers chain inward from Coast ──
        var frontier = new List<int>();
        for (int i = 0; i < total; i++)
            if (themes[i] == Terrain.Coast)
                foreach (var nb in neighbors[i]) if (themes[nb] == null) frontier.Add(nb);
        int riversPlaced = 0;
        while (riversPlaced < wantRiver && frontier.Count > 0)
        {
            int pick = _rng.Next(frontier.Count);
            int idx = frontier[pick];
            frontier.RemoveAt(pick);
            if (themes[idx] != null) continue;
            themes[idx] = Terrain.River;
            riversPlaced++;
            foreach (var nb in neighbors[idx]) if (themes[nb] == null) frontier.Add(nb);
        }

        // ── 3. Mountain ranges ──
        int chainSeeds = Math.Max(2, (int)Math.Round(wantMountain / 3.5));
        int mountainsPlaced = 0;
        for (int s = 0; s < chainSeeds && mountainsPlaced < wantMountain; s++)
        {
            var pool = new List<int>();
            for (int i = 0; i < total; i++) if (themes[i] == null && !isEdge[i]) pool.Add(i);
            if (pool.Count == 0) break;
            int cur = pool[_rng.Next(pool.Count)];
            themes[cur] = Terrain.Mountain; mountainsPlaced++;
            int chainLen = Math.Min(4, wantMountain - mountainsPlaced + 1);
            for (int step = 0; step < chainLen && mountainsPlaced < wantMountain; step++)
            {
                var open = neighbors[cur].Where(nb => themes[nb] == null).ToList();
                if (open.Count == 0) break;
                cur = open[_rng.Next(open.Count)];
                themes[cur] = Terrain.Mountain; mountainsPlaced++;
            }
        }

        // ── 4. Forest in non-mountain-adjacent slots first, then top up ──
        var forestPool = new List<int>();
        var forestSecondary = new List<int>();
        for (int i = 0; i < total; i++)
        {
            if (themes[i] != null) continue;
            bool touchesMountain = neighbors[i].Any(nb => themes[nb] == Terrain.Mountain);
            (touchesMountain ? forestSecondary : forestPool).Add(i);
        }
        Shuffle(forestPool);
        Shuffle(forestSecondary);
        int forestsPlaced = 0;
        foreach (var idx in forestPool.Concat(forestSecondary))
        {
            if (forestsPlaced >= wantForest) break;
            if (themes[idx] == null) { themes[idx] = Terrain.Forest; forestsPlaced++; }
        }

        // ── 5. Plains fills the rest ──
        for (int i = 0; i < total; i++) if (themes[i] == null) themes[i] = Terrain.Plains;

        var result = new List<Terrain>(total);
        for (int i = 0; i < total; i++) result.Add(themes[i]!.Value);
        return result;
    }

    private void Shuffle<T>(IList<T> list)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    /// <summary>The region name pool is small and randomly drawn — duplicates are common in
    /// a 7-region world. To keep the UI/JSON unambiguous, append "#1", "#2", … (in region-id
    /// order) to every name that appears more than once. Single-occurrence names are left alone.</summary>
    private static void DisambiguateRegionNames(GameWorld world)
    {
        var orderedRegions = world.Regions.Values.OrderBy(r => r.Id).ToList();
        var counts = new Dictionary<string, int>();
        foreach (var r in orderedRegions)
            counts[r.Name] = counts.GetValueOrDefault(r.Name) + 1;
        var seen = new Dictionary<string, int>();
        foreach (var r in orderedRegions)
        {
            if (counts[r.Name] <= 1) continue;
            int idx = seen.GetValueOrDefault(r.Name) + 1;
            seen[r.Name] = idx;
            r.Name = $"{r.Name} #{idx}";
        }
    }

    private Terrain PickTerrainForTheme(Terrain theme)
    {
        double r = _rng.NextDouble();
        return theme switch
        {
            Terrain.Plains => r < 0.65 ? Terrain.Plains : r < 0.85 ? Terrain.Forest : r < 0.93 ? Terrain.River : Terrain.Mountain,
            Terrain.Forest => r < 0.65 ? Terrain.Forest : r < 0.85 ? Terrain.Plains : r < 0.93 ? Terrain.River : Terrain.Mountain,
            Terrain.Mountain => r < 0.65 ? Terrain.Mountain : r < 0.85 ? Terrain.Forest : r < 0.95 ? Terrain.Plains : Terrain.River,
            Terrain.River => r < 0.40 ? Terrain.River : r < 0.75 ? Terrain.Plains : r < 0.90 ? Terrain.Forest : Terrain.Mountain,
            Terrain.Coast => r < 0.45 ? Terrain.Coast : r < 0.75 ? Terrain.Plains : r < 0.90 ? Terrain.Forest : Terrain.River,
            _ => Terrain.Plains,
        };
    }

    private void GenerateSettlements(GameWorld world)
    {
        foreach (var region in world.Regions.Values)
        {
            int count = _rng.Next(SettlementsPerRegionMin, SettlementsPerRegionMax + 1);
            var candidateTiles = region.TileIds
                .Select(id => world.Tiles[id])
                .Where(t => t.Terrain != Terrain.Mountain)
                .OrderBy(_ => _rng.Next())
                .Take(count)
                .ToList();

            foreach (var tile in candidateTiles)
            {
                var kind = _rng.Next(10) switch
                {
                    < 6 => SettlementKind.Village,
                    < 9 => SettlementKind.Town,
                    _ => SettlementKind.City,
                };
                var settlement = new Settlement(world.NewSettlementId(), tile.Id, _names.Settlement(), kind);
                world.Settlements[settlement.Id] = settlement;
                tile.SettlementIds.Add(settlement.Id);
            }
        }
    }

    private void GenerateResourceNodes(GameWorld world)
    {
        foreach (var tile in world.Tiles.Values)
        {
            int nodeCount = RollNodeCount();
            for (int i = 0; i < nodeCount; i++)
            {
                var node = SpawnNodeForTile(world, tile);
                if (node is not null) tile.Nodes.Add(node);
            }
        }
    }

    private int RollNodeCount()
    {
        double r = _rng.NextDouble();
        return r switch
        {
            < 0.30 => 0,
            < 0.65 => 1,
            < 0.90 => 2,
            _ => 3,
        };
    }

    private ResourceNode? SpawnNodeForTile(GameWorld world, Tile tile)
    {
        ResourceNodeKind? kind = tile.Terrain switch
        {
            Terrain.Forest => _rng.Next(10) switch
            {
                < 6 => ResourceNodeKind.HerbPatch,
                < 9 => ResourceNodeKind.TimberStand,
                _ => ResourceNodeKind.SpiritHerbField,         // 10% in forests (was 20%)
            },
            Terrain.Mountain => _rng.Next(20) switch
            {
                < 10 => ResourceNodeKind.OreVein,
                < 14 => ResourceNodeKind.Quarry,
                < 18 => ResourceNodeKind.SpiritHerbField,     // 20% in mountains (NEW primary source)
                _ => ResourceNodeKind.SpiritStoneMine,
            },
            Terrain.Plains => _rng.Next(10) switch
            {
                < 7 => ResourceNodeKind.HerbPatch,
                _ => ResourceNodeKind.TimberStand,
            },
            Terrain.River => ResourceNodeKind.HerbPatch,
            Terrain.Coast => null,
            _ => null,
        };
        if (kind is null) return null;
        int produced = kind switch
        {
            ResourceNodeKind.HerbPatch => world.Core.CommonHerb,
            ResourceNodeKind.SpiritHerbField => world.Core.SpiritHerb,
            ResourceNodeKind.OreVein => world.Core.IronOre,
            ResourceNodeKind.SpiritStoneMine => world.Core.SpiritStoneLow,
            ResourceNodeKind.Quarry => world.Core.Timber,
            ResourceNodeKind.TimberStand => world.Core.Timber,
            ResourceNodeKind.Farm => world.Core.Food,
            _ => world.Core.CommonHerb,
        };
        var node = new ResourceNode(world.NewResourceNodeId(), tile.Id, kind.Value, produced);
        ConfigureNodeStock(node);
        return node;
    }

    private void ConfigureNodeStock(ResourceNode node)
    {
        switch (node.Kind)
        {
            case ResourceNodeKind.HerbPatch:
                node.StockCap = _rng.Next(200, 401); node.Stock = node.StockCap; node.RegenPerMonth = _rng.Next(8, 16); break;
            case ResourceNodeKind.SpiritHerbField:
                // Boosted to support a large cultivator population. Was 1-4 regen which gave
                // ~96 herbs/month world supply vs 9000+ monthly demand from cultivators.
                node.StockCap = _rng.Next(150, 301); node.Stock = node.StockCap; node.RegenPerMonth = _rng.Next(8, 16); break;
            case ResourceNodeKind.OreVein:
                node.StockCap = _rng.Next(500, 1501); node.Stock = node.StockCap; node.RegenPerMonth = 0; break;
            case ResourceNodeKind.SpiritStoneMine:
                node.StockCap = _rng.Next(100, 301); node.Stock = node.StockCap; node.RegenPerMonth = 0; break;
            case ResourceNodeKind.Quarry:
            case ResourceNodeKind.TimberStand:
                node.StockCap = _rng.Next(300, 801); node.Stock = node.StockCap; node.RegenPerMonth = _rng.Next(5, 12); break;
            case ResourceNodeKind.Farm:
                node.IsInfinite = true; node.StockCap = _rng.Next(60, 121); node.Stock = node.StockCap; node.RegenPerMonth = node.StockCap; break;
        }
    }

    private void InitializeMarkets(GameWorld world)
    {
        foreach (var settlement in world.Settlements.Values)
        {
            foreach (var item in world.ItemDefs.Values)
            {
                if (item.Category == ItemCategory.Pill || item.Category == ItemCategory.Manual) continue;
                var q = settlement.Market.GetOrInit(item.Id, item.BasePrice);
                int regionalSkew = _rng.Next(-15, 16);
                q.CurrentPrice = Math.Max(1, item.BasePrice * (100 + regionalSkew) / 100);
                q.LocalStock = _rng.Next(5, 41);
                q.LocalDemand = _rng.Next(5, 25);
            }

            // (Old SilverFloat / PublicTreasury seeding removed — settlements no longer hold
            // money or stock; everything is family-owned and trades happen via Market.SellListings.)
        }
    }

    /// <summary>Generates NPC FAMILIES (clans) populating settlements. Each NPC family is
    /// structurally identical to the player's clan — it has members, an inventory, silver, and
    /// will later run businesses. Settlements no longer have raw "loose NPCs"; everyone belongs
    /// to a family.</summary>
    private void GenerateNpcFamilies(GameWorld world, InGameDate now)
    {
        foreach (var settlement in world.Settlements.Values)
        {
            int familyCount = _rng.Next(FamiliesPerSettlementMin, FamiliesPerSettlementMax + 1);
            for (int f = 0; f < familyCount; f++)
            {
                CreateNpcFamily(world, settlement, now);
            }
        }

        // Spawn a fixed number of "elite" families — large dynasties with deep starting wealth,
        // placed in the biggest settlements. They give the world a stable economic backbone so
        // worker hiring, trade, and luxury demand has someone to anchor early.
        var citySettlements = world.Settlements.Values
            .Where(s => s.Kind == SettlementKind.City)
            .OrderBy(_ => _rng.Next())
            .ToList();
        var fallback = world.Settlements.Values
            .Where(s => s.Kind == SettlementKind.Town)
            .OrderBy(_ => _rng.Next())
            .ToList();
        var elitePool = citySettlements.Concat(fallback).ToList();
        for (int i = 0; i < EliteFamilyCount && i < elitePool.Count; i++)
        {
            CreateEliteNpcFamily(world, elitePool[i], now);
        }
    }

    private void CreateNpcFamily(GameWorld world, Settlement settlement, InGameDate now)
    {
        var clan = new Clan(world.NewClanId(), _names.SurName());
        clan.RiskTolerance = 0.5 + _rng.NextDouble(); // 0.5..1.5
        clan.StartingRegionName = LookupRegionName(world, settlement);
        // Stagger diplomacy ticks: each clan rolls a first-tick offset 1..10 years, so the
        // ring-buffer load is spread evenly across years instead of all clans deciding at once.
        clan.NextDiplomacyTickYear = now.Year + _rng.Next(1, 11);
        RollSinsForClan(clan);
        world.Clans[clan.Id] = clan;

        AssignStartingInventory(world, clan, settlement);

        int memberCount = _rng.Next(MembersPerFamilyMin, MembersPerFamilyMax + 1);
        PopulateFamily(world, clan, settlement, now, memberCount);
    }

    private void CreateEliteNpcFamily(GameWorld world, Settlement settlement, InGameDate now)
    {
        var clan = new Clan(world.NewClanId(), _names.SurName());
        clan.RiskTolerance = 0.5 + _rng.NextDouble(); // 0.5..1.5
        clan.StartingRegionName = LookupRegionName(world, settlement);
        clan.NextDiplomacyTickYear = now.Year + _rng.Next(1, 11);
        RollSinsForClan(clan);
        world.Clans[clan.Id] = clan;

        AssignStartingInventory(world, clan, settlement);

        PopulateFamily(world, clan, settlement, now, EliteFamilyMemberCount);
        world.LogEvent($"The great house of {clan.SurName} establishes itself in {settlement.Name}.");
    }

    private static string LookupRegionName(GameWorld world, Settlement settlement)
    {
        if (world.Tiles.TryGetValue(settlement.TileId, out var tile)
            && world.Regions.TryGetValue(tile.RegionId, out var region))
            return region.Name;
        return "";
    }

    /// <summary>Phase 1 economy: NPC clans start with random-uniform silver + resources only.
    /// No biz, no settlements, no owned tiles. All wealth differentiation is silver/resource roll
    /// at worldgen; clans bootstrap their economic position by building over the sim. Silver is
    /// FINITE in the new model — total worldgen silver across all clans is the supply ceiling
    /// until SilverMines come online.</summary>
    private void AssignStartingInventory(GameWorld world, Clan clan, Settlement settlement)
    {
        // Random uniform per spec: silver 200k-800k, food 800-3000, cloth 200-1000.
        int silver = _rng.Next(200_000, 800_001);
        int food = _rng.Next(800, 3_001);
        int cloth = _rng.Next(200, 1_001);
        int herb = _rng.Next(20, 121);
        int timber = _rng.Next(20, 201);

        var inv = clan.GetOrCreateInventoryAt(settlement.TileId);
        inv.Add(world.Core.Silver, silver);
        inv.Add(world.Core.Food, food);
        inv.Add(world.Core.Cloth, cloth);
        inv.Add(world.Core.CommonHerb, herb);
        inv.Add(world.Core.Timber, timber);
    }

    private void PopulateFamily(GameWorld world, Clan clan, Settlement settlement, InGameDate now, int memberCount)
    {
        // Widened the head couple's age range to spread the founder cohort across ~5 decades
        // instead of ~2. Before, every clan's patriarch was 28-50 → they all aged into terminal
        // old age in the same window, producing the Y200-300 demographic crash. Now some clans
        // start as young households, some middle-aged, some elderly — death waves stagger.
        var fatherAge = _rng.Next(22, 75);
        var motherAge = Math.Max(18, fatherAge - _rng.Next(0, 12));

        // The founder couple is always force-spawned as Character objects (narratively
        // anchors the lineage) — they get their talent rolled but exist as individuals
        // regardless. Their progeny + extras roll talent first and may end up in MortalPop.
        var father = AddCultivatorMember(world, clan, settlement.Id, now, fatherAge, Gender.Male, "Head");
        var mother = AddCultivatorMember(world, clan, settlement.Id, now, motherAge, Gender.Female, "Spouse");
        father.SpouseId = mother.Id;
        mother.SpouseId = father.Id;

        int extraMembers = memberCount - 2;

        // For large households the extras should include some adult relatives, in-laws, and
        // older offspring — not all toddlers. Older-couple families have more grown kids;
        // younger couples have fewer kids and more sibling/cousin kin.
        int maxOwnChildren = Math.Min(extraMembers, motherAge < 30 ? 4 : 10);
        int extraAdults = extraMembers - maxOwnChildren;

        for (int i = 0; i < maxOwnChildren; i++)
        {
            int childAgeCap = Math.Max(1, motherAge - 14);
            // Allow grown adult children for older parents (up to mother-14 capped at 50).
            int childAge = _rng.Next(0, Math.Min(childAgeCap, 50));
            var g = _rng.Next(2) == 0 ? Gender.Male : Gender.Female;
            // AddNpcFamilyMember now returns null if the child was Mortal-tier (absorbed into
            // the abstract pop). Only wire parent relationships if a Character object exists.
            var child = AddNpcFamilyMember(world, clan, settlement.Id, now, childAge, g, "Child");
            if (child is not null)
            {
                child.FatherId = father.Id;
                child.MotherId = mother.Id;
                father.ChildrenIds.Add(child.Id);
                mother.ChildrenIds.Add(child.Id);
            }
        }

        for (int i = 0; i < extraAdults; i++)
        {
            // Wider range so some families have grandparent figures and the broader adult
            // population isn't all 18-55 (which kept the founder cohort concentrated).
            int adultAge = _rng.Next(18, 80);
            var g = _rng.Next(2) == 0 ? Gender.Male : Gender.Female;
            AddNpcFamilyMember(world, clan, settlement.Id, now, adultAge, g, "Kin");
        }
    }

    /// <summary>Add a worldgen NPC. Returns the spawned Character if they're a tracked
    /// individual (Earth+ talent — they go through cultivation systems), or null if they
    /// rolled Mortal-tier and were absorbed into the clan's abstracted MortalPop instead.
    /// Founders and other narratively-important roles SHOULD use AddCultivatorMember which
    /// forces a Character spawn regardless of tier.</summary>
    private Character? AddNpcFamilyMember(GameWorld world, Clan clan, int settlementId, InGameDate now,
        int years, Gender gender, string role)
    {
        // Roll talent FIRST — determines whether this person is individually tracked or
        // absorbed into the abstract pool. Same distribution as AssignTalentAndAffinity uses,
        // extracted so we can decide before allocating a Character object.
        var (tier, subTier, baseTalent) = RollTalent();

        if (tier == TalentTier.Mortal)
        {
            // Mortal-tier: into the abstract pop. Bucket by age. Also bump the settlement-level
            // breakdown so plague/housing/forage can attribute mortals to their location.
            var bracket = MortalPop.BracketForAge(years);
            clan.MortalPop.Add(bracket);
            var sett = world.Settlements[settlementId];
            if (!sett.MortalPopByClan.TryGetValue(clan.Id, out var settPop))
            {
                settPop = new MortalPop();
                sett.MortalPopByClan[clan.Id] = settPop;
            }
            settPop.Add(bracket);
            return null;
        }

        // Earth+: tracked Character object. Pre-seed the talent so AssignStartingStats doesn't
        // re-roll it (it would land on Mortal 80% of the time and contradict our decision).
        var settlement = world.Settlements[settlementId];
        var birth = now.AddDays(-years * InGameDate.DaysPerYear - _rng.Next(0, InGameDate.DaysPerYear));
        var c = new Character(world.NewCharacterId(), _names.Given(gender), clan.SurName, gender, birth)
        {
            AffiliationClanId = clan.Id,
            LocationTileId = settlement.TileId,
            LocationSettlementId = settlementId,
            Role = role,
            Age = years,
            TalentTier = tier,
            TalentSubTier = subTier,
            BaseTalent = baseTalent,
            // Earth+ talents have 10-20 years from now to break through to Qi Refining.
            // Worldgen characters may already be older than 20; CultivationSystem still gives
            // them a fair window from today (not from birth) before voiding them.
            TalentDeadlineYear = now.Year + _rng.Next(10, 21),
            // For diagnostics: pretend they entered their current realm "now" — we don't have
            // a true historical record, so the duration tracker only captures forward-going
            // advancements from this point. First-100-years numbers will be missing the
            // worldgen seed's actual time-at-realm, that's fine.
            RealmEnteredYear = now.Year,
        };
        AssignStartingStatsExceptTalent(c);
        AssignAffinityOnly(c);
        ScheduleInitialMarriageCheck(c, now);
        world.RegisterLiving(c);
        return c;
    }

    /// <summary>Force-spawn a Character object for a worldgen role even if they rolled
    /// Mortal-tier. Used for player clan founders + narratively essential NPCs (clan heads,
    /// etc.) where we always want a named individual to anchor the lineage. The character
    /// will still roll their actual talent, just always exists as a Character object.</summary>
    private Character AddCultivatorMember(GameWorld world, Clan clan, int settlementId, InGameDate now,
        int years, Gender gender, string role)
    {
        var settlement = world.Settlements[settlementId];
        var birth = now.AddDays(-years * InGameDate.DaysPerYear - _rng.Next(0, InGameDate.DaysPerYear));
        var c = new Character(world.NewCharacterId(), _names.Given(gender), clan.SurName, gender, birth)
        {
            AffiliationClanId = clan.Id,
            LocationTileId = settlement.TileId,
            LocationSettlementId = settlementId,
            Role = role,
            Age = years,
        };
        AssignStartingStats(c);
        ScheduleInitialMarriageCheck(c, now);
        world.RegisterLiving(c);
        return c;
    }

    /// <summary>Extract talent + subtier + base value from the same distribution used by
    /// AssignTalentAndAffinity. Pulled out so callers can decide based on tier BEFORE allocating
    /// a Character object.</summary>
    private (TalentTier tier, TalentSubTier subTier, int baseTalent) RollTalent()
    {
        double r = _rng.NextDouble();
        var tier = r switch
        {
            < 0.80   => TalentTier.Mortal,
            < 0.95   => TalentTier.Earth,
            < 0.985  => TalentTier.Heaven,
            < 0.9975 => TalentTier.Immortal,
            < 0.9995 => TalentTier.Saint,
            _        => TalentTier.Divine,
        };
        var subTier = (TalentSubTier)_rng.Next(3);
        int baseTalent = _rng.Next(5, 51);
        return (tier, subTier, baseTalent);
    }

    private void AssignStartingStatsExceptTalent(Character c)
    {
        int baseMaxVitality = _rng.Next(90, 111);
        int baseMaxHealth = _rng.Next(90, 111);
        c.RecomputeMaxStats(baseMaxVitality, baseMaxHealth, baseMaxMood: 100);
        c.Vitality = c.MaxVitality;
        c.Health = c.MaxHealth;
        c.Mood = c.MaxMood;
        int baselineDeathAge = _rng.Next(50, 71);
        int minDeathAge = c.Age + _rng.Next(5, 16);
        c.NaturalDeathAge = Math.Max(baselineDeathAge, minDeathAge);
    }

    private void AssignAffinityOnly(Character c)
    {
        c.Affinity.Metal = _rng.Next(0, 101);
        c.Affinity.Wood = _rng.Next(0, 101);
        c.Affinity.Water = _rng.Next(0, 101);
        c.Affinity.Fire = _rng.Next(0, 101);
        c.Affinity.Earth = _rng.Next(0, 101);
        if (_rng.NextDouble() < 0.015)
        {
            var pool = new[]
            {
                SpecialVariant.Lightning, SpecialVariant.Ice, SpecialVariant.Void,
                SpecialVariant.Light, SpecialVariant.Dark, SpecialVariant.Wind,
                SpecialVariant.Time, SpecialVariant.Space,
            };
            c.Affinity.Variants = pool[_rng.Next(pool.Length)];
        }
    }

    private void ScheduleInitialMarriageCheck(Character c, InGameDate now)
    {
        int adultDays = 18 * InGameDate.DaysPerYear;
        int birthTotal = c.BirthDate.TotalDays;
        int earliest = birthTotal + adultDays;
        int firstCheck = Math.Max(earliest, now.TotalDays) + _rng.Next(0, 540);
        c.NextMarriageCheckDay = firstCheck;
    }

    /// <summary>Roll the seven sin dimensions for a new clan. Each is independent Gaussian
    /// (Box-Muller) with mean 50, stddev 15, clamped to [0,100]. Most clans land in the 35-65
    /// band; ~5% per sin go above 80 or below 20 — those become the "Wrathful house" or
    /// "Slothful family" standouts.</summary>
    private void RollSinsForClan(Clan clan)
    {
        clan.Pride    = RollGaussianClamped(50, 15);
        clan.Greed    = RollGaussianClamped(50, 15);
        clan.Lust     = RollGaussianClamped(50, 15);
        clan.Envy     = RollGaussianClamped(50, 15);
        clan.Gluttony = RollGaussianClamped(50, 15);
        clan.Wrath    = RollGaussianClamped(50, 15);
        clan.Sloth    = RollGaussianClamped(50, 15);
    }

    /// <summary>Box-Muller transform → Gaussian sample, clamped to [0,100].</summary>
    private int RollGaussianClamped(double mean, double stddev)
    {
        double u1 = 1.0 - _rng.NextDouble();   // avoid log(0)
        double u2 = 1.0 - _rng.NextDouble();
        double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        return Math.Clamp((int)Math.Round(mean + stddev * z), 0, 100);
    }

    private int RollWeightedAge()
    {
        double r = _rng.NextDouble();
        return r switch
        {
            < 0.20 => _rng.Next(0, 13),
            < 0.35 => _rng.Next(13, 18),
            < 0.75 => _rng.Next(18, 33),
            < 0.90 => _rng.Next(33, 50),
            _ => _rng.Next(50, 71),
        };
    }

    private void GeneratePlayerClan(GameWorld world, InGameDate now, string surName)
    {
        var clan = new Clan(world.NewClanId(), surName);
        clan.NextDiplomacyTickYear = now.Year + _rng.Next(1, 11);
        RollSinsForClan(clan);
        world.Clans[clan.Id] = clan;
        world.PlayerClanId = clan.Id;

        var startingCity = world.Settlements.Values
            .Where(s => s.Kind == SettlementKind.City)
            .OrderBy(_ => _rng.Next())
            .FirstOrDefault()
            ?? world.Settlements.Values.OrderByDescending(s => (int)s.Kind).First();
        clan.StartingRegionName = LookupRegionName(world, startingCity);

        AddClanMember(world, clan, startingCity.Id, now, ageMin: 25, ageMax: 30, gender: Gender.Male, role: "Patriarch");
        AddClanMember(world, clan, startingCity.Id, now, ageMin: 18, ageMax: 24, gender: Gender.Male, role: "Brother");
        AddClanMember(world, clan, startingCity.Id, now, ageMin: 18, ageMax: 24, gender: Gender.Female, role: "Sister");
        for (int i = 0; i < 4; i++)
        {
            var g = _rng.Next(2) == 0 ? Gender.Male : Gender.Female;
            AddClanMember(world, clan, startingCity.Id, now, ageMin: 14, ageMax: 17, gender: g, role: "Junior Relative");
        }

        // DEV starting kit — generous for testing while no real tutorial exists.
        // Once the scripted tutorial lands it should override this with a proper opening (50 silver + a couple
        // basic goods to sell, per design).
        var inv = clan.GetOrCreateInventoryAt(startingCity.TileId);
        inv.Add(world.Core.Silver, 5000);
        inv.Add(world.Core.Gold, 20);
        inv.Add(world.Core.Food, 50);
        inv.Add(world.Core.Cloth, 30);
        inv.Add(world.Core.Timber, 30);
        inv.Add(world.Core.CommonHerb, 20);
    }

    private Character AddClanMember(GameWorld world, Clan clan, int settlementId, InGameDate now, int ageMin, int ageMax, Gender gender, string role)
    {
        int years = _rng.Next(ageMin, ageMax + 1);
        var birth = now.AddDays(-years * InGameDate.DaysPerYear - _rng.Next(0, InGameDate.DaysPerYear));
        var settlement = world.Settlements[settlementId];
        var c = new Character(world.NewCharacterId(), _names.Given(gender), clan.SurName, gender, birth)
        {
            AffiliationClanId = clan.Id,
            LocationTileId = settlement.TileId,
            LocationSettlementId = settlementId,
            Role = role,
            Age = years,
        };
        AssignStartingStats(c);
        world.RegisterLiving(c);
        return c;
    }

    private void AssignStartingStats(Character c)
    {
        int baseMaxVitality = _rng.Next(90, 111);
        int baseMaxHealth = _rng.Next(90, 111);
        AssignTalentAndAffinity(c);
        c.RecomputeMaxStats(baseMaxVitality, baseMaxHealth, baseMaxMood: 100);
        c.Vitality = c.MaxVitality;
        c.Health = c.MaxHealth;
        c.Mood = c.MaxMood;
        // Roll a baseline natural death age (50-70), then floor it against the character's
        // starting age + 5-15 years. This prevents founders generated old (60-80) from being
        // born "already past their death age" — without this, the widened age-spread caused
        // an instant Y0 death wave that wiped 30-40% of the initial population.
        int baselineDeathAge = _rng.Next(50, 71);
        int minDeathAge = c.Age + _rng.Next(5, 16);
        c.NaturalDeathAge = Math.Max(baselineDeathAge, minDeathAge);
    }

    private void AssignTalentAndAffinity(Character c)
    {
        c.BaseTalent = _rng.Next(5, 51);

        // Talent tier distribution — rebalanced so Saint/Divine are genuinely rare. Old version
        // had Saint and Immortal at the same 1% each, and Divine never seeded, which (combined
        // with long-lived Saint cultivators breeding for centuries) caused Saint pop to balloon
        // past Heaven/Immortal in steady-state. New shape: classic xianxia pyramid that tapers
        // sharply at the top — Saint is "legendary clan elder" rare, Divine is "once-in-an-era".
        double r = _rng.NextDouble();
        c.TalentTier = r switch
        {
            < 0.80   => TalentTier.Mortal,    // 80%
            < 0.95   => TalentTier.Earth,     // 15%
            < 0.985  => TalentTier.Heaven,    // 3.5%
            < 0.9975 => TalentTier.Immortal,  // 1.25%
            < 0.9995 => TalentTier.Saint,     // 0.2%
            _        => TalentTier.Divine,    // 0.05%
        };
        c.TalentSubTier = (TalentSubTier)_rng.Next(3);

        c.Affinity.Metal = _rng.Next(0, 101);
        c.Affinity.Wood = _rng.Next(0, 101);
        c.Affinity.Water = _rng.Next(0, 101);
        c.Affinity.Fire = _rng.Next(0, 101);
        c.Affinity.Earth = _rng.Next(0, 101);

        if (_rng.NextDouble() < 0.015)
        {
            var pool = new[]
            {
                SpecialVariant.Lightning, SpecialVariant.Ice, SpecialVariant.Void,
                SpecialVariant.Light, SpecialVariant.Dark, SpecialVariant.Wind,
                SpecialVariant.Time, SpecialVariant.Space,
            };
            c.Affinity.Variants = pool[_rng.Next(pool.Length)];
        }
    }
}
