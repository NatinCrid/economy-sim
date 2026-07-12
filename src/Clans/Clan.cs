using System.Text.Json.Serialization;
using EconomySim.Characters;
using EconomySim.Economy;
using EconomySim.Sim;

namespace EconomySim.Clans;

/// <summary>One settlement-related event in a clan's history — purchase, sale, conquest,
/// loss, or successful/failed defense. Capped at SettlementHistoryCap entries per clan so
/// save files stay small and the UI fits on one screen. If a clan hits the cap regularly
/// something's wrong with balance — these should be rare events.
///
/// Note: regular banditry RAIDS are NOT logged here (too frequent, noise). Only:
///   • Purchases (FirstClaim / Bought / Sold)
///   • Conquests (Conquered / LostToConquest / DefendedFromConquest / FailedConquest)
///
/// PartyClanIds: for conquest events, lists the clans on the DEFENDING side (allies who
/// participated in the defense) so the log can render "defenders: us + ally1, ally2".
/// Allies themselves DON'T get their own log entries for the defense — only the owner and
/// the attacker do, and they reference the full party for context.</summary>
public sealed record SettlementEvent(
    int Year,
    int SettlementId,
    SettlementEventKind Kind,
    int? CounterpartyClanId,
    long Amount,
    int CultivatorsLost,
    List<int>? PartyClanIds = null);

public enum SettlementEventKind
{
    /// <summary>Bought an unowned settlement at first-claim (Y100+). Counterparty is null.</summary>
    FirstClaim = 0,
    /// <summary>Bought a settlement from another clan (voluntary resale).</summary>
    Bought = 1,
    /// <summary>Sold a settlement to another clan (voluntary resale).</summary>
    Sold = 2,
    /// <summary>Took a settlement from another clan by force.</summary>
    Conquered = 3,
    /// <summary>Lost a settlement to another clan's conquest.</summary>
    LostToConquest = 4,
    /// <summary>Helped defend an allied settlement, attackers repelled. DEPRECATED — no longer
    /// logged (allies don't get their own log entry; only owner + attacker do). Enum value kept
    /// so deserialized old saves don't break.</summary>
    AlliedDefenseWon = 5,
    /// <summary>Helped defend an allied settlement, attackers won. DEPRECATED — see above.</summary>
    AlliedDefenseLost = 6,
    /// <summary>Owner successfully defended their settlement against a conquest attempt.
    /// PartyClanIds lists allies who participated in the defense.</summary>
    DefendedFromConquest = 7,
    /// <summary>Conqueror's failed conquest attempt — they attacked, defenders won. PartyClanIds
    /// lists the defending coalition (owner + allies) for context.</summary>
    FailedConquest = 8,

    /// <summary>This clan absorbed another clan (logged on the host). Counterparty is the
    /// absorbed clan. SettlementId may point to ONE of the inherited settlements, or 0 if the
    /// absorbed clan owned no settlements. Amount tracks members brought in.</summary>
    AbsorbedClan = 9,
    /// <summary>This clan was absorbed by another (logged on the absorbed side, frozen at
    /// merge time). Counterparty is the host clan. Amount tracks members transferred.</summary>
    MergedAway = 10,

    /// <summary>This clan successfully RAIDED someone else's settlement (logged on raider).
    /// Counterparty = owner clan. Amount = silver stolen. CultivatorsLost = defenders killed.</summary>
    RaidedSettlement = 11,
    /// <summary>This clan was RAIDED by bandits and lost (logged on settlement owner).
    /// Counterparty = raider clan. Amount = silver stolen. CultivatorsLost = own defenders killed.</summary>
    RaidedByBandits = 12,
    /// <summary>This clan successfully DEFENDED against a raid attempt (logged on owner).
    /// Counterparty = raider clan. CultivatorsLost = attackers slain (their loss, not ours).</summary>
    DefendedFromRaid = 13,
    /// <summary>This clan's raid attempt was REPELLED (logged on raider). Counterparty = owner.
    /// CultivatorsLost = own attackers slain.</summary>
    FailedRaid = 14,

    /// <summary>A plague outbreak hit a settlement and killed members of this clan. Amount =
    /// total deaths in this clan from the outbreak. SettlementId = where the plague occurred.
    /// Logged on every clan with members at the affected settlement.</summary>
    PlagueOutbreak = 15,

    /// <summary>A cultivation talent was discovered in this clan's mortal population — they
    /// materialize from MortalPop into an individual Character object. Amount = the talent's
    /// composite power (TalentTier << 16 | BaseTalent) for sorting. CounterpartyClanId is
    /// the character's ID (so reports can link to the cultivator). SettlementId = where they
    /// were discovered. Provides the narrative discovery moment for every cultivator —
    /// "Y6432: Wei was discovered to bear Heaven-grade affinity in Wu's Echeng settlement."</summary>
    TalentDiscovered = 16,
}

public sealed class Clan
{
    public int Id { get; }
    public string SurName { get; }

    public string StartingRegionName { get; set; } = "";

    public Dictionary<int, int> ReputationByRegion { get; set; } = new();
    public HashSet<int> OwnedTileIds { get; set; } = new();
    public HashSet<int> OwnedTechniqueIds { get; set; } = new();

    // Inventories keyed by tile id — items physically located on that tile (mined, farmed, stored).
    // Currency lives here too; "cash on hand" is sum across all tile-inventories.
    public Dictionary<int, Inventory> InventoriesByTile { get; set; } = new();

    /// <summary>If set, the day this clan died out (last member died). Assets were distributed
    /// to surviving clans and businesses demolished. The clan record stays in the world for
    /// historical reference (genealogy, "this house once stood here", etc.).</summary>
    public int? DissolvedDay { get; set; }

    /// <summary>Archive of dead clan members, kept as compact stubs instead of full Character
    /// objects. Migration from List&lt;Character&gt; was driven by the long-run memory ceiling:
    /// at ~5M deaths over a 1000y/1M-pop sim, the full-Character storage swap-thrashed the
    /// 5000y test. Stub keeps name + dates + cause + parents/spouse + cultivation tier —
    /// enough for every current UI/report read post-death — at ~5-10× less memory. Old saves
    /// with List&lt;Character&gt; serialized here won't load, but we're early enough that
    /// breaking saves is acceptable.</summary>
    public List<DeceasedStub> DeceasedMembers { get; set; } = new();

    /// <summary>Abstracted mortal population — replaces per-character tracking for the 95% of
    /// the clan's members who are mortal-tier (no cultivation potential, no individual narrative).
    /// Tracked as bracket counts (Child/Adolescent/Adult/Elder) rather than Character objects.
    /// Cultivators (and talents being nurtured toward Qi Refining) stay as individual Character
    /// objects in GameWorld.Characters with AffiliationClanId set; this counter holds everyone else.
    ///
    /// Maintained authoritatively by BatchedDemographicsSystem (births, deaths, aging) and
    /// PlagueSystem (plague mortality). The shadow tracker is no longer needed once mortals
    /// are fully abstracted.</summary>
    public MortalPop MortalPop { get; set; } = new();

    /// <summary>Talent children rolled at batched births who haven't yet materialized as
    /// individual Character objects. They spawn at age 4-8 (per-talent random). Stored here
    /// rather than as anonymous tickets so a clan can also use this list to plan resource
    /// allocation (a clan with 8 pending Heaven talents knows future cultivator stock is healthy).</summary>
    public List<PendingTalent> PendingTalents { get; set; } = new();

    /// <summary>The House (political coalition) this Clan belongs to, if any. Null = the
    /// Clan is independent — a small family unit not yet part of any greater political
    /// structure. Most Clans stay independent their whole existence; only the powerful few
    /// found Houses (or get absorbed into one as branches/vassals).
    ///
    /// • If this Clan IS the ruling Clan of a House: <see cref="HouseId"/> points to that
    ///   House and <c>House.RulingClanId == this.Id</c>.
    /// • If this Clan is a BRANCH (blood split-off from the ruling line): HouseId points
    ///   to the parent House; <c>House.BranchClanIds.Contains(this.Id)</c>.
    /// • If this Clan is a VASSAL (sworn or conquered): HouseId points to the controlling
    ///   House; <c>House.VassalClanIds.Contains(this.Id)</c>.</summary>
    public int? HouseId { get; set; }

    /// <summary>If this Clan is a branch (split-off from a larger Clan), the original Clan
    /// it branched from. Null for non-branches. Used to track family lineage across splits
    /// and for the "reunite blood-branches" diplomatic action — clans with shared
    /// ParentClanId get bonus opinion + can voluntarily merge back.</summary>
    public int? ParentClanId { get; set; }

    // ── Clan structure / roles (Phase 1 — see CLAN_STRUCTURE_DESIGN.md) ──
    /// <summary>The clan head. Set at succession = the strongest living member at the prior
    /// patriarch's death, and then REIGNS (not re-picked while alive) — so this is path-dependent
    /// and SAVED (can't be recomputed from current strength alone). Null = vacant (filled next pass).</summary>
    public int? PatriarchId { get; set; }

    /// <summary>Top cultivators by combat strength (Foundation+), up to a clan-size-scaled slot count.
    /// War leadership + succession pool. Maintained by ClanRoleSystem; derivable as the current top-N,
    /// so NOT serialized — rebuilt on the next pass after load.</summary>
    [JsonIgnore]
    public List<int> ElderIds { get; set; } = new();

    /// <summary>Young high-talent cultivators in training (resource priority; the pipeline to Elder).
    /// Maintained by ClanRoleSystem; derivable → not serialized.</summary>
    [JsonIgnore]
    public List<int> DiscipleIds { get; set; } = new();

    /// <summary>Cached OFFENSIVE war-muster strength = Σ combat strength of the marching force
    /// (elders + Foundation+ disciples; NOT the patriarch, who defends only). Set by ClanRoleSystem;
    /// read by BanditrySystem so battles are fought by the muster, not every member. Derived → not
    /// serialized. Distinct from CombatStrength (the clan's TOTAL military power, used elsewhere).</summary>
    [JsonIgnore]
    public long MusterStrength { get; set; }

    // ── Mortal pop death counters (cumulative, per clan) ──
    // Per-clan attribution for abstracted-mortal deaths. World-level totals already exist
    // (GameWorld.CumulativeDeathsHunger/OldAge/Disease/Other) but those collapse all clans.
    // Per-clan lets reports show "Sun clan lost 60% of its mortal pop to plague during the
    // Long Famine" instead of just a world aggregate. Populated by:
    //   • BatchedDemographicsSystem — elder attrition writes to MortalDeathsOldAge
    //   • PlagueSystem (post-refactor) — outbreak deaths write to MortalDeathsDisease
    //   • Hunger pass (post-refactor) — famine deaths write to MortalDeathsHunger
    //   • Banditry settlement raids that kill mortal bystanders → MortalDeathsViolence
    public long MortalDeathsHunger { get; set; }
    public long MortalDeathsOldAge { get; set; }
    public long MortalDeathsDisease { get; set; }
    public long MortalDeathsViolence { get; set; }

    /// <summary>Clan sentiment, 0..100. The single number that captures how secure the family
    /// feels about its future — drives fertility decisions and (later) other risk-taking.
    ///
    /// Updated each tick during the hunger pass with an ASYMMETRIC response: a hungry month
    /// drops sentiment hard (~3 × coverage deficit), but a fed month only restores +0.3.
    /// That asymmetry means a single bad year takes years to recover from, so:
    ///   • A boom in population that triggers scarcity crashes sentiment and births immediately
    ///   • Even after food returns, fertility stays suppressed for years (memory of hardship)
    ///   • Population undershoots before sentiment fully recovers and growth resumes
    ///
    /// The result is realistic generational swings instead of a flat equilibrium.
    /// Initialized to 100 so the warmup pre-game world isn't fertility-starved.</summary>
    public double Sentiment { get; set; } = 100.0;

    // ── Settlement cashflow accounting (cumulative across whole sim) ──
    // Updated by BusinessSystem each month so reporting can show gross flows even when wages
    // immediately leak out via DistributeFeeToNeighbors. Three independent silver counters.
    public long CumulativeTaxRevenueSilver { get; set; }   // collected as settlement OWNER
    public long CumulativeTaxPaidSilver { get; set; }      // paid as settlement TENANT
    public long CumulativeWagesPaidSilver { get; set; }    // paid out by owner to staff

    /// <summary>Total silver this clan has SPENT buying items on markets (cumulative).</summary>
    public long CumulativeSilverSpentBuying { get; set; }
    /// <summary>Total silver this clan has EARNED selling items on markets (cumulative).</summary>
    public long CumulativeSilverEarnedSelling { get; set; }
    /// <summary>Per-item breakdown of silver earned selling. Lets the cashflow report show what
    /// goods this clan trades in (food vs cloth vs herbs vs pills). Keyed by ItemDefId.</summary>
    public Dictionary<int, long> CumulativeSilverEarnedByItem { get; set; } = new();
    /// <summary>Per-item breakdown of silver spent buying. Same shape as the earned-by-item dict
    /// but on the buyer's side. Keyed by ItemDefId.</summary>
    public Dictionary<int, long> CumulativeSilverSpentByItem { get; set; } = new();
    /// <summary>Cumulative silver paid out as wages to cross-clan workers in own businesses
    /// (separate from settlement governor/worker wages). Together with WagesPaid above, this
    /// covers ALL wage outflows.</summary>
    public long CumulativeBusinessWagesPaidSilver { get; set; }
    /// <summary>Cumulative silver earned as a hired worker at OTHER clans' businesses. Captures
    /// wage income flowing into this clan from outside.</summary>
    public long CumulativeWageIncomeSilver { get; set; }

    /// <summary>Total silver this clan has minted from its SilverMines (the one silver faucet
    /// in the economy). Counted as income for budget reporting since it's pure inflow.</summary>
    public long CumulativeSilverMinedSilver { get; set; }

    /// <summary>Silver received as a "neighbor share" from another clan's fees, wages, or rents
    /// flowing through RedistributeFee. Was the big invisible inflow making city-owning clans
    /// look unexplainably rich — now tracked so the cashflow display can show it.</summary>
    public long CumulativeSilverFromFeeShare { get; set; }
    /// <summary>Silver this clan paid out as build / claim / upgrade fees, redistributed to 4
    /// region-neighbors. Specifically excludes wages and rent — those have their own counters
    /// (CumulativeWagesPaidSilver, CumulativeRentPaid).</summary>
    public long CumulativeSilverPaidAsFee { get; set; }

    /// <summary>Monthly rent paid by this clan for its leased-slot businesses (Storefront,
    /// TradingPost, AlchemyShop, Inn). 1/4 goes to the settlement owner (guaranteed), 3/4
    /// fans out to region neighbors via DistributeFeeToNeighbors.</summary>
    public long CumulativeRentPaid { get; set; }

    /// <summary>Rent income received as settlement owner — the guaranteed 1/4 share of every
    /// leased-slot business's monthly rent in this clan's settlements. Was previously zero
    /// because rent went entirely through neighbor redistribution; now the owner explicitly
    /// collects their stake.</summary>
    public long CumulativeRentReceived { get; set; }

    /// <summary>Silver inherited from clans that dissolved with this clan among the beneficiaries.
    /// Sporadic windfalls — not steady — but historically untracked. Also receives the starting
    /// stake when this clan is born as a branch (the parent's matching outflow is
    /// CumulativeSilverGiftedToKin).</summary>
    public long CumulativeSilverInherited { get; set; }

    /// <summary>Silver this clan absorbed by MERGING in another clan (ClanMergeSystem) — the dead
    /// clan's whole treasury folds into the host. Big lump windfalls; previously untracked, which
    /// made conquering clans look like they earned millions from nowhere in the cashflow report.</summary>
    public long CumulativeSilverFromMerge { get; set; }
    /// <summary>Silver this clan handed to a newly-split-off branch as its starting stake
    /// (FamilySplitSystem). The branch's matching inflow is CumulativeSilverInherited.</summary>
    public long CumulativeSilverGiftedToKin { get; set; }

    /// <summary>Silver received from SELLING an asset — a settlement (resale) or a business
    /// (OfferToBuyBusiness). The buyer's matching outflow is CumulativeSilverSpentOnAssetBuy.</summary>
    public long CumulativeSilverFromAssetSale { get; set; }
    /// <summary>Silver spent BUYING an asset — a settlement (resale, not first-claim which is a
    /// fee) or a business. Matching seller inflow is CumulativeSilverFromAssetSale.</summary>
    public long CumulativeSilverSpentOnAssetBuy { get; set; }

    /// <summary>Consignment fee income: when another clan sells via THIS clan's Storefront, they
    /// pay a 5% fee that lands here.</summary>
    public long CumulativeSilverFromConsignFee { get; set; }
    /// <summary>Consignment fee outflow: when this clan sells via someone else's stall.</summary>
    public long CumulativeSilverPaidAsConsignFee { get; set; }

    /// <summary>Hauler-hire income: when another clan uses THIS clan's spare caravan capacity to
    /// ship goods (same region or via TradingPost cross-region). Paid per weight unit shipped.</summary>
    public long CumulativeSilverFromHaulerFee { get; set; }
    /// <summary>Hauler-hire outflow: when this clan paid another clan to transport goods because
    /// its own caravan capacity was short.</summary>
    public long CumulativeSilverPaidAsHaulerFee { get; set; }

    /// <summary>Market-tax income — 7% of every silver transaction completed in a market
    /// the clan owns the SETTLEMENT for. This is the main income source from being a landlord
    /// (rent + flat tax produce only a trickle by comparison). Scales naturally with how
    /// active the settlement's market actually is.</summary>
    public long CumulativeSilverFromMarketTax { get; set; }
    /// <summary>Market-tax outflow — 7% taken off the top whenever this clan is the SELLER in
    /// a market belonging to someone else's settlement.</summary>
    public long CumulativeSilverPaidAsMarketTax { get; set; }

    /// <summary>Silver looted from successful banditry raids (settlement + caravan).</summary>
    public long CumulativeSilverFromBanditry { get; set; }
    /// <summary>Silver lost to banditry raids when this clan was the victim.</summary>
    public long CumulativeSilverLostToBanditry { get; set; }

    /// <summary>Cumulative tribute this clan has PAID to its liege as a vassal (HouseEconomySystem).
    /// Counts as an expense in revenue/profit accounting.</summary>
    public long CumulativeTributePaid { get; set; }
    /// <summary>Cumulative tribute this clan has RECEIVED from its vassals as a ruling clan.
    /// Counts as income.</summary>
    public long CumulativeTributeReceived { get; set; }

    /// <summary>Cumulative MYSTICAL HERBS this clan has discovered via foraging. Found herbs go into
    /// the clan's stores and are then bought/sold on the open market like any cultivation good
    /// (see NpcFamilyAiSystem). Tracked for reporting (production vs. market trade volume).</summary>
    public long CumulativeMysticalHerbsFound { get; set; }

    /// <summary>Year this clan first dropped to zero living cultivators while still holding a mortal
    /// population — the start of its rebuild "grace window." Null whenever it has living cultivators.
    /// HouseEconomySystem uses it to delay absorbing a memberless house branch so it gets time to
    /// regrow cultivators from its mortals (the ghost-clan-recruit path) instead of being folded in
    /// the instant its last cultivator dies.</summary>
    public int? MemberlessSinceYear { get; set; }

    /// <summary>Year-end snapshots of total cumulative income / expense, taken by
    /// HouseEconomySystem so the following year's tribute is levied on the ONE-YEAR delta
    /// (annual revenue / profit). Pure bookkeeping for the tribute diff — not meaningful alone.</summary>
    public long LastTributeIncomeSnapshot { get; set; }
    public long LastTributeExpenseSnapshot { get; set; }

    /// <summary>Diagnostic counter: number of raid attempts (settlement + caravan) this clan
    /// initiated, regardless of outcome (success, failure, or "couldn't find target"). Lets
    /// us see when a clan is being filtered BEFORE reaching the Attempt functions vs when
    /// it IS reaching them but failing. Counts EVERY entry into AttemptSettlementRaid /
    /// AttemptCaravanRaid — even ones that abort at target selection.</summary>
    public long CumulativeRaidAttempts { get; set; }

    /// <summary>Clan's karma score — positive (righteous) to negative (demonic). Currently only
    /// banditry shifts this: every raid the clan launches subtracts karma whether it succeeds
    /// or not. A purely tracking field for now; will gate future systems (demonic-path
    /// cultivation bonuses, righteous-sect alliances, divine-tribulation modifiers).</summary>
    public int Karma { get; set; }

    // ── SEVEN DEADLY SINS personality dimensions, 0-100 each, default 50 ────────────
    // Rolled at worldgen via Gaussian(50, 15) clamped, so most clans sit 35-65 with
    // occasional standouts at extremes (high 70s+ / low 20s-). Drift over time based on
    // observed actions (SinDrift static helper handles event-driven nudges) and slowly
    // regress toward 50 each year so no clan permanently locks at an extreme without
    // continued reinforcement. Daughter clans from splits inherit parent values.
    //
    //   Pride    — refuses alliances/sales easily; bigger insult reactions
    //   Greed    — hoards silver; harsh tax rates; targets wealth on raids
    //   Lust     — drives cultivation push; herb hoarding; breakthrough pressure
    //   Envy     — targets prosperous neighbors; resents others' success
    //   Gluttony — keeps oversized stockpiles of food/cloth beyond clan need
    //   Wrath    — quick to raid; slow to forgive (slower opinion decay)
    //   Sloth    — slow to build/upgrade/expand; passive AI overall
    public int Pride { get; set; } = 50;
    public int Greed { get; set; } = 50;
    public int Lust { get; set; } = 50;
    public int Envy { get; set; } = 50;
    public int Gluttony { get; set; } = 50;
    public int Wrath { get; set; } = 50;
    public int Sloth { get; set; } = 50;

    /// <summary>Per-clan interaction counter, asymmetric. Bumped when this clan engages
    /// another via raids/conquests, marriages, trades, alliance events. Used by
    /// PerceivedSinOf to gate how much the clan "knows" about another's true personality —
    /// strangers are seen as default 50; long-acquainted clans are read accurately.</summary>
    public Dictionary<int, int> InteractionsWith { get; set; } = new();

    /// <summary>Annual snapshots of cumulative income streams, captured at end of each
    /// diplomacy tick. Used by SinDrift trade-heavy check to compute this-year deltas:
    /// `delta_selling / delta_total_income ≥ 10%` → +1 Greed. Initialized to 0 so the
    /// first year's delta = current value, which is a reasonable approximation.</summary>
    public long LastYearCumEarnedSelling { get; set; }
    public long LastYearCumTotalIncome { get; set; }

    /// <summary>Rolling 10-year sentiment history (oldest at index 0). Updated annually by
    /// ClanDiplomacySystem. Used to detect when current sentiment is below the recent
    /// trend → fires +1 Wrath, +1 Greed. Captures "the clan feels worse than usual" as
    /// a driver of hostility and material desire.</summary>
    public List<double> RecentSentimentHistory { get; set; } = new();

    /// <summary>Bump the interaction counter with another clan (asymmetric; only this side
    /// updates). Caps at 10 since that's where familiarity saturates anyway — no point
    /// growing the int forever.</summary>
    public void BumpInteractionsWith(int otherClanId)
    {
        if (otherClanId == Id) return;
        int cur = InteractionsWith.TryGetValue(otherClanId, out var v) ? v : 0;
        if (cur >= 10) return;
        InteractionsWith[otherClanId] = cur + 1;
    }

    /// <summary>Familiarity-gated perception of another clan's sin score. New / unmet clans
    /// read as default 50 (no info). Heavily-interacted clans read close to true value.
    /// Smooth linear blend: familiarity = min(1, interactions / 10).</summary>
    public int PerceivedSinOf(Clan other, int trueValue)
    {
        if (other.Id == Id) return trueValue;
        int interactions = InteractionsWith.TryGetValue(other.Id, out var v) ? v : 0;
        double familiarity = Math.Min(1.0, interactions / 10.0);
        return (int)(trueValue * familiarity + 50.0 * (1.0 - familiarity));
    }

    /// <summary>Diplomatic opinion of OTHER clans, asymmetric (this clan's view; the other
    /// clan has its own dictionary). -100 to +100, missing entries = 0 (neutral). Mutated
    /// by events (raids, conquests, marriages, first-claim neighbors) and decayed annually
    /// by ClanDiplomacySystem. Read at decision-tick to evaluate ally/enemy promotions.</summary>
    public Dictionary<int, int> OpinionOf { get; set; } = new();

    /// <summary>Formal allies. Mutual: if X is in A.AlliedClans, A is in X.AlliedClans.
    /// Set by ClanDiplomacySystem at decision-tick (mutual-consent check); also seeded at
    /// settlement first-claim for the 4 nearest neighbors. Hard rule: allies don't raid
    /// each other; settlement defense pulls participating allies from this set.</summary>
    public HashSet<int> AlliedClans { get; set; } = new();

    /// <summary>Formal enemies. Mutual: if X is in A.EnemyClans, A is in X.EnemyClans.
    /// Set by ClanDiplomacySystem at decision-tick. Currently informational only; future
    /// war system reads this as the pool of legal war declaration targets.</summary>
    public HashSet<int> EnemyClans { get; set; } = new();

    /// <summary>Per-target consecutive-vote tracking for the 2-in-a-row tier change rule.
    /// Key: target clan id. Value: (intent code, consecutive count). Intent: 1=become ally,
    /// 2=become enemy, 0=become neutral (drop both ally and enemy tags). At each decision
    /// tick, if the current candidate matches the pending intent, count increments; on
    /// reaching 2, the formal status change fires. Mismatched candidate resets the entry.</summary>
    public Dictionary<int, (int Intent, int Count)> PendingTierVotes { get; set; } = new();

    /// <summary>Sim year when this clan's next diplomacy decision tick will fire. Set at
    /// worldgen to a random year 1-10, then rerolled to 2-10 years out after each tick.
    /// ClanDiplomacySystem maintains a ring-buffer index keyed by year-mod-10 for cheap
    /// lookup of "who ticks this year" instead of scanning all clans.</summary>
    public int NextDiplomacyTickYear { get; set; }

    /// <summary>Cached home region — refreshed annually in the aging pass. Used by trade actions
    /// to detect "foreign" trades (settlement region != home region). Stale by up to ~12 months
    /// which is fine since clans rarely shift home regions.</summary>
    public int HomeRegionId { get; set; } = -1;   // T2 fact: remembered home. Refreshed in RebuildIndices
                                                   // when a tile/member resolves; memberless+landless clans
                                                   // keep the saved value (can't be re-derived).

    /// <summary>Running silver value of all foreign trades (buy + sell) this year. Reset to 0
    /// at the annual aging pass after the 10% foreign-trade tax is collected. Drives the
    /// "yearly fee based on number of foreign trades" — the cost of being a merchant house.</summary>
    public long AnnualForeignTradeVolume { get; set; }

    /// <summary>Lifetime foreign-trade volume across all years. Lets the cashflow report show
    /// who's actually a cross-region trader vs purely local.</summary>
    public long CumulativeForeignTradeVolume { get; set; }

    /// <summary>Lifetime silver paid as the 10% annual foreign-trade fee. Outflow counter for
    /// the cashflow display.</summary>
    public long CumulativeSilverPaidAsForeignTradeFee { get; set; }

    /// <summary>Weight units consumed from this clan's caravan capacity in the current sim
    /// month. Reset to 0 at the start of each NpcFamilyAiSystem tick. PostSellListing increments
    /// this by qty × item_weight; the listing fails if it would exceed the clan's total caravan
    /// capacity. Models the supply-chain bottleneck: goods can only reach a Storefront if you
    /// have transport.</summary>
    public int MonthlyTransportUsedWeight { get; set; }

    /// <summary>Weight units of goods this clan has consigned through OTHER clans' storefronts
    /// this month (paying a fee per listing). Capped at MonthlyConsignmentCapWeight (50). Big
    /// producers exceed this fast and must invest in their own Storefront + Caravan stack —
    /// consignment is for small-time sellers, not enterprise-scale operations.</summary>
    public int MonthlyConsignmentUsedWeight { get; set; }

    /// <summary>Random tolerance for financial risk, 0.5..1.5. Multiplies how aggressively the
    /// clan spends when making build/buy decisions: high-risk clans need a smaller silver buffer
    /// before committing to a Farm/Caravan/Storefront/Settlement purchase; low-risk clans hoard
    /// silver and only spend on essentials. Rolled at worldgen. Later this will be replaced by
    /// governor / patriarch personality traits that drive the same kind of variance.</summary>
    public double RiskTolerance { get; set; } = 1.0;

    /// <summary>Phase 4 — clan desire for vitality-restoring pills, 0..100. Updated annually
    /// after the avg-vitality recalc. Asymmetric (like Sentiment): grows fast when members are
    /// unwell, shrinks slowly even after vitality recovers — clans that lived through frailty
    /// keep stocking pills as a precaution. NpcFamilyAiSystem.DecideTrade reads this to decide
    /// whether (and how much) to buy MortalPill from market each month.</summary>
    public double PillDesire { get; set; } = 10.0;

    /// <summary>Cached average Vitality across living members, refreshed once per year by the
    /// NpcEventSystem annual aging pass. Cheap lookup driving PillDesire updates + reporting.</summary>
    [JsonIgnore] public double AvgVitality { get; set; } = 100.0;   // derived (State 3) — rebuilt in RebuildIndices

    /// <summary>Cached count of adult members at Earth+ talent (the potential cultivators).
    /// Refreshed annually during the same aging pass that updates AvgVitality. Used by
    /// DecideTrade to scale herb purchase decisions. Slightly stale (up to ~1 year old) but
    /// that's fine for trade scaling — the count moves slowly.</summary>
    [JsonIgnore] public int AdultCultivatorCount { get; set; }   // derived (State 3) — rebuilt in RebuildIndices

    /// <summary>Cached count of members at Foundation Establishment OR higher. Refreshed
    /// annually. Used by BanditrySystem to gate raid eligibility (must have a Foundation+
    /// cultivator to credibly raid) without iterating all clan members every tick. Pre-cache
    /// saved ~180M char reads on the per-clan loop scan.</summary>
    [JsonIgnore] public int FoundationPlusCount { get; set; }   // derived (State 3) — rebuilt in RebuildIndices

    /// <summary>Incrementally-maintained running sum of effective talent across all living
    /// Characters in this clan. Updated O(1) on RegisterLiving / MarkDead / UpdateClanMembership.
    /// Birth-time materialization filter combines this clan-level mean with the world-level
    /// mean (50y rolling average of each) to derive a threshold.</summary>
    [JsonIgnore] public double TalentSum { get; set; }          // derived (State 3) — rebuilt in RebuildIndices
    [JsonIgnore] public int TalentSampleCount { get; set; }      // derived (State 3) — rebuilt in RebuildIndices

    /// <summary>Ring buffer of the clan's per-year TalentMean snapshots over the last
    /// <see cref="TalentHistoryYears"/> years. Pushed once per year by
    /// BatchedDemographicsSystem; <see cref="TalentMean50YearAverage"/> reads it.</summary>
    public List<double> TalentMeanHistory { get; set; } = new();
    public const int TalentHistoryYears = 50;

    public void OnCharacterJoinedTalentStats(double effectiveTalent)
    {
        TalentSum += effectiveTalent;
        TalentSampleCount++;
    }

    public void OnCharacterLeftTalentStats(double effectiveTalent)
    {
        if (TalentSampleCount <= 0) return;
        TalentSum -= effectiveTalent;
        TalentSampleCount--;
        if (TalentSum < 0) TalentSum = 0;
    }

    /// <summary>Current mean effective talent across the clan's living characters.</summary>
    public double TalentMean => TalentSampleCount > 0 ? TalentSum / TalentSampleCount : 0;

    /// <summary>Average of the clan's TalentMean over the last 50 years. Smooths out
    /// year-to-year noise so the birth filter responds to lineage trends, not single
    /// random fluctuations.</summary>
    public double TalentMean50YearAverage
    {
        get
        {
            if (TalentMeanHistory.Count == 0) return TalentMean;
            double s = 0;
            foreach (var v in TalentMeanHistory) s += v;
            return s / TalentMeanHistory.Count;
        }
    }

    public void PushTalentMeanSnapshot()
    {
        TalentMeanHistory.Add(TalentMean);
        if (TalentMeanHistory.Count > TalentHistoryYears)
            TalentMeanHistory.RemoveAt(0);
    }

    /// <summary>Cached per-settlement forager bucket: how many of this clan's idle members live
    /// at each settlement, plus the anchor tile id to credit foraged food to. Refreshed annually
    /// in the aging pass alongside AdultCultivatorCount. Used by NpcFamilyAi.SettlementForage to
    /// skip the monthly per-character scan (~25s/1000y previously). Stale by up to ~12 months,
    /// which is fine for proportional food distribution since forager populations move slowly.
    /// Keyed by settlementId.</summary>
    [JsonIgnore]
    public Dictionary<int, (int Count, int AnchorTileId)> ForagersBySettlement { get; set; } = new();

    /// <summary>Subset of ForagersBySettlement — idle cultivators only (Earth+ talent, realm
    /// ≥ QiRefining, no job). They have a small monthly chance to find a Mystical Herb during
    /// foraging — high-value income for cash-strapped cultivator clans.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<int, (int Count, int AnchorTileId)> IdleCultivatorsBySettlement { get; set; } = new();

    /// <summary>Cached realm-weighted combat strength across all clan members. Refreshed
    /// annually in the aging pass. Used by BanditrySystem (raider vs defender) and future
    /// inter-clan conflict mechanics. Stale by up to ~12 months — fine for raid resolution
    /// because realm distributions move slowly. Replaces a monthly per-member scan that was
    /// burning ~27s/1000y in BanditrySystem.
    /// long-typed because high-realm cultivators contribute exponentially: a DaoLord-Peak
    /// is worth 300B raw strength, and a clan with several breaks past int.MaxValue.</summary>
    [JsonIgnore] public long CombatStrength { get; set; }   // derived (State 3) — rebuilt in RebuildIndices

    /// <summary>Months remaining of a "do not sell food" lockout after a hunger event. Set to
    /// 12 whenever monthly food intake drops below 50% of need (true famine); decremented each
    /// month otherwise. While &gt; 0 the NPC trade AI skips ALL food sell intents, even if the
    /// clan looks like it has surplus — protects against the oscillation pattern where a clan
    /// just survived a famine, briefly accumulates a buffer, dumps it on the market, then
    /// crashes again the next month when production dips. The 12-month memory means a clan
    /// needs a full year of plenty before it trusts the surplus enough to trade it away.</summary>
    public int FoodCrisisCooldownMonths { get; set; }

    /// <summary>"Planning population" anchor — latches up immediately on growth, decays toward
    /// current pop at ~50% per year on shrinkage. Used by NpcFamilyAi.GatherTradeIntents to
    /// size food/cloth thresholds on a SLOWER-MOVING baseline than instantaneous member count.
    /// Stops the oscillation pattern: when a clan briefly loses members (e.g., a few elder
    /// deaths in one year), the sell threshold doesn't crash with them — preventing the
    /// "panic-dump food, can't re-buy when pop rebounds" cycle that crashed long-lived clans.
    /// Refreshed annually in NpcEventSystem aging pass.</summary>
    public int RecentPeakPopulationCount { get; set; }

    /// <summary>Chronological log of settlement events for this clan (purchases, conquests, raids…).
    /// State-4 history: the DURABLE copy is the append-only journal (GlobalEventStore → events.bin.gz);
    /// this in-memory list is just a capped tail cache for the live HTML report, so it's [JsonIgnore]'d
    /// out of the State-2 save (recomputable/streamable from the journal, never gameplay-read).</summary>
    [JsonIgnore]
    public List<SettlementEvent> SettlementHistory { get; set; } = new();

    /// <summary>How many events have been pushed to disk + dropped from this clan's
    /// in-memory tail. Lets the UI render "(2,047 older events archived to disk)" so users
    /// know the in-memory list is just the most-recent slice. Also counts events that were
    /// flushed before the cap was hit (i.e. via global Flush() at sim end).</summary>
    public int SettlementHistoryDropped { get; set; }

    /// <summary>Static optional EventStore that all clans push to when set. Wired by the test
    /// harness / sim runner at startup. If null, events are only kept in memory (no disk
    /// archive). Static rather than per-clan field so we can change the destination per sim
    /// without restructuring every call site.</summary>
    [JsonIgnore]
    public static EconomySim.Sim.EventStore? GlobalEventStore { get; set; }

    /// <summary>Max in-memory settlement events kept per clan. Older events get archived to
    /// the EventStore (if wired) and dropped from this list. Keeps long-sim heap stable —
    /// without this, SettlementHistory was the dominant leak (3.1M entries by y500).</summary>
    private const int SettlementHistoryMemoryCap = 100;

    /// <summary>Append a SettlementEvent. The event is ALWAYS routed to the on-disk
    /// EventStore (if configured) and additionally kept in a fixed-size in-memory tail
    /// for the chart's "recent events" display. When the in-memory list exceeds the cap,
    /// the OLDEST event drops out (already preserved on disk).</summary>
    public void LogSettlementEvent(SettlementEvent ev)
    {
        GlobalEventStore?.WriteEvent(Id, ev);
        SettlementHistory.Add(ev);
        if (SettlementHistory.Count > SettlementHistoryMemoryCap)
        {
            SettlementHistory.RemoveAt(0);
            SettlementHistoryDropped++;
        }
    }

    [JsonConstructor]
    public Clan(int id, string surName)
    {
        Id = id;
        SurName = surName;
    }

    // Per-clan lock guarding multi-inventory ops (TotalOf, TotalCash, TryConsumeAggregate,
    // GetOrCreateInventoryAt). Lets concurrent systems read/write a clan's aggregate state
    // safely. Different clans don't share this lock, so per-clan parallelism stays uncontested.
    // [JsonIgnore] keeps it out of save files.
    [System.Text.Json.Serialization.JsonIgnore]
    private readonly object _aggLock = new();

    public Inventory GetOrCreateInventoryAt(int tileId)
    {
        // Fast path: lookup is mostly read-only. Only fall into the lock when we need to insert.
        if (InventoriesByTile.TryGetValue(tileId, out var inv)) return inv;
        lock (_aggLock)
        {
            if (!InventoriesByTile.TryGetValue(tileId, out inv))
            {
                inv = new Inventory();
                InventoriesByTile[tileId] = inv;
            }
            return inv;
        }
    }

    public int ReputationIn(int regionId) => ReputationByRegion.TryGetValue(regionId, out var r) ? r : 0;

    public void AdjustReputation(int regionId, int delta)
    {
        ReputationByRegion[regionId] = ReputationIn(regionId) + delta;
    }

    /// <summary>Asymmetric opinion mutation. Adds delta to this clan's opinion of `targetId`,
    /// clamped to [-100, +100]. Removes the entry if it ends near 0 to keep the dict sparse.</summary>
    public void AdjustOpinionOf(int targetId, int delta)
    {
        if (targetId == Id || delta == 0) return;
        int cur = OpinionOf.TryGetValue(targetId, out var v) ? v : 0;
        int next = Math.Clamp(cur + delta, -100, 100);
        if (next == 0) OpinionOf.Remove(targetId);
        else OpinionOf[targetId] = next;
    }

    public int OpinionFor(int targetId) =>
        OpinionOf.TryGetValue(targetId, out var v) ? v : 0;

    public int TotalCash(int silverItemDefId, int goldItemDefId, int goldToSilver = 100)
    {
        lock (_aggLock)
        {
            int total = 0;
            foreach (var inv in InventoriesByTile.Values)
            {
                total += inv.Of(silverItemDefId);
                total += inv.Of(goldItemDefId) * goldToSilver;
            }
            return total;
        }
    }

    /// <summary>Total qty of an item across all tile inventories.</summary>
    public int TotalOf(int itemDefId)
    {
        lock (_aggLock)
        {
            int total = 0;
            foreach (var inv in InventoriesByTile.Values) total += inv.Of(itemDefId);
            return total;
        }
    }

    /// <summary>Removes up to `qty` of an item from this clan's combined inventories. Returns
    /// how much was actually removed (may be less than qty if the clan is short).</summary>
    public int TryConsumeAggregate(int itemDefId, int qty)
    {
        if (qty <= 0) return 0;
        lock (_aggLock)
        {
            int consumed = 0;
            foreach (var inv in InventoriesByTile.Values)
            {
                int need = qty - consumed;
                if (need <= 0) break;
                int have = inv.Of(itemDefId);
                int take = Math.Min(have, need);
                if (take > 0) { inv.TryRemove(itemDefId, take); consumed += take; }
            }
            return consumed;
        }
    }

    /// <summary>AI seller disposition for OfferToBuySettlement. Sells under two conditions:
    ///   1. DISTRESS — clan has less than ~3 months of payroll-equivalent silver on hand.
    ///      Selling is a survival move; even at exact market value the clan accepts.
    ///   2. PREMIUM — offer is at least 1.5× the asking sellerPrice (≥ 165% of market value
    ///      against the standard 110% take). A sweetheart deal worth abandoning the asset for.
    ///
    /// Deferred (see design/settlement_economy.md): prosperity-scaled premium (very prosperous
    /// clans demand 5×+ before selling); strategic divestment (clan has &gt;3 settlements);
    /// far-from-home consolidation. For now only Distress + flat 1.5× Premium fire.</summary>
    public bool IsWillingToSellSettlement(EconomySim.World.GameWorld world, EconomySim.World.Settlement s, long offeredPrice)
    {
        // Premium check first (no dependency on world payroll math).
        long marketAsk = (long)(EconomySim.Sim.PlayerActions.SettlementMarketValue(s) * 1.10);
        if (marketAsk > 0 && offeredPrice >= marketAsk * 3 / 2) return true;

        // Distress — silver vs. ~3 months of governor + worker payroll across owned settlements.
        // Rough: 15s governor + 5s × workers per settlement, × 3 months. Cheap to estimate.
        int silver = TotalCash(world.Core.Silver, world.Core.Gold);
        int payrollMonth = 0;
        foreach (var sett in world.Settlements.Values)
        {
            if (sett.OwnerClanId != Id) continue;
            payrollMonth += 15 + 5 * sett.WorkerCharacterIds.Count;
        }
        if (payrollMonth > 0 && silver < payrollMonth * 3) return true;

        return false;
    }

    /// <summary>AI seller disposition for OfferToBuyBusiness. Mirrors the settlement check
    /// at smaller stakes — sells under DISTRESS (low silver vs 3 months of ongoing wage bill)
    /// or PREMIUM (offer ≥ 1.5× the ask). A clan whose business sits on a rented slot the
    /// buyer owns the settlement of will also sell more readily — they're paying rent to the
    /// buyer anyway, so letting it go isn't a strategic loss.</summary>
    public bool IsWillingToSellBusiness(EconomySim.World.GameWorld world, EconomySim.Economy.Business b, long offeredPrice)
    {
        long marketAsk = (long)(EconomySim.Sim.PlayerActions.BusinessMarketValue(world, b) * 1.20);
        if (marketAsk > 0 && offeredPrice >= marketAsk * 3 / 2) return true;

        // Distress: silver under 3 months of business wage bill across all this clan's businesses.
        int silver = TotalCash(world.Core.Silver, world.Core.Gold);
        int monthlyWageBill = 0;
        foreach (var owned in world.BusinessesOf(Id))
        {
            int wage = EconomySim.Economy.BusinessKinds.WageFor(owned.Kind);
            int hiredCount = 0;
            foreach (var wid in owned.WorkerCharacterIds)
            {
                if (!world.Characters.TryGetValue(wid, out var w) || !w.IsAlive) continue;
                if (w.AffiliationClanId == Id) continue;  // family workers unpaid
                hiredCount++;
            }
            monthlyWageBill += wage * hiredCount;
        }
        if (monthlyWageBill > 0 && silver < monthlyWageBill * 3) return true;

        // Tenant-on-buyer's-land — if the business sits in a settlement the buyer owns, the
        // seller is paying rent to them anyway; willing to part with it at market.
        if (b.LocationSettlementId is int sid
            && world.Settlements.TryGetValue(sid, out var sett)
            && sett.OwnerClanId is int settOwner
            && settOwner != Id  // settlement isn't ours
            && offeredPrice >= marketAsk)
            return true;

        return false;
    }
}
