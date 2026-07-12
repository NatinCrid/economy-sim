using EconomySim.Characters;
using EconomySim.World;

namespace EconomySim.Sim;

public static class Marriage
{
    public const int FertilityMinAge = 16;
    public const int FertilityMaxAge = 45;

    public static void Wed(GameWorld world, Character a, Character b, Core.InGameDate today)
    {
        // Diplomatic opinion bump for inter-clan marriages — symmetric, both sides +20.
        // Captured BEFORE ResolveSurname mutates affiliations (which would make both sides
        // appear same-clan and skip the bump). Same-clan marriages produce no opinion change.
        // Also feeds SinDrift virtue event: -Pride, -Wrath on both sides.
        int? clanA = a.AffiliationClanId;
        int? clanB = b.AffiliationClanId;
        if (clanA is int caId && clanB is int cbId && caId != cbId
            && world.Clans.TryGetValue(caId, out var ca)
            && world.Clans.TryGetValue(cbId, out var cb))
        {
            ca.AdjustOpinionOf(cbId, +20);
            cb.AdjustOpinionOf(caId, +20);
            // Sin-drift virtue only fires for the FIRST few marriages between this pair —
            // bond-forming once you exchange daughters a few times stops being novel. With
            // the cap on InteractionsWith at 10, gating at < 3 means only the first three
            // significant exchanges count as relationship-defining; later ones are routine.
            // Without this gate, marriage spam (thousands per year world-wide) crushes Pride
            // and Wrath to the floor across every clan.
            int caInteractions = ca.InteractionsWith.GetValueOrDefault(cbId);
            if (caInteractions < 3)
                SinDrift.OnMarriageBetweenClans(ca, cb);
            ca.BumpInteractionsWith(cbId);
            cb.BumpInteractionsWith(caId);
        }

        a.SpouseId = b.Id;
        b.SpouseId = a.Id;

        ResolveSurname(world, a, b);

        a.NextMarriageCheckDay = int.MaxValue;
        b.NextMarriageCheckDay = int.MaxValue;

        // Place the wife into next year's no-baby slot so the annual scheduler picks her up
        // and runs ScheduleNextWindow on her at year-rollover. We can't run the full schedule
        // here (it needs per-tick housing precompute), so we just queue her for review.
        // The "+1 year" delay is the same as the old NextPregnancyCheckDay = today + 360 idiom.
        var wife = a.Gender == Gender.Female ? a : (b.Gender == Gender.Female ? b : null);
        if (wife is not null
            && wife.Age >= FertilityMinAge && wife.Age <= FertilityMaxAge)
        {
            world.ScheduleForNoBaby(wife, today.Year + 1);
        }
    }

    private static void ResolveSurname(GameWorld world, Character a, Character b)
    {
        bool aClan = a.AffiliationClanId is not null;
        bool bClan = b.AffiliationClanId is not null;

        if (aClan && !bClan)
        {
            ChangeClanAndLocation(world, b, newClanId: a.AffiliationClanId, newSurname: a.SurName,
                newTileId: a.LocationTileId, newSettlementId: a.LocationSettlementId);
            return;
        }
        if (!aClan && bClan)
        {
            ChangeClanAndLocation(world, a, newClanId: b.AffiliationClanId, newSurname: b.SurName,
                newTileId: b.LocationTileId, newSettlementId: b.LocationSettlementId);
            return;
        }

        if (!aClan && !bClan)
        {
            var (husband, wife) = (a.Gender == Gender.Male) ? (a, b) : (b, a);
            ChangeClanAndLocation(world, wife, newClanId: wife.AffiliationClanId, newSurname: husband.SurName,
                newTileId: husband.LocationTileId, newSettlementId: husband.LocationSettlementId);
            return;
        }

        // Both clan members from different clans: patrilineal default — wife leaves her family
        // and joins husband's family (takes his surname + clan + location). If same clan, nothing
        // changes (this shouldn't happen because the matcher filters close relatives, but kept
        // defensive in case).
        if (a.AffiliationClanId == b.AffiliationClanId) return;
        var (h, w) = a.Gender == Gender.Male ? (a, b) : (b, a);
        ChangeClanAndLocation(world, w, newClanId: h.AffiliationClanId, newSurname: h.SurName,
            newTileId: h.LocationTileId, newSettlementId: h.LocationSettlementId);
        world.LogEvent($"{w.GivenName} married {h.FullName} and joined the {h.SurName} family.");
    }

    /// <summary>Mutates the character's clan affiliation and physical location together while
    /// keeping the world's incremental indices consistent.</summary>
    private static void ChangeClanAndLocation(GameWorld world, Character c, int? newClanId,
        string newSurname, int newTileId, int? newSettlementId)
    {
        int? oldClanId = c.AffiliationClanId;
        int oldTileId = c.LocationTileId;
        int? oldSettlementId = c.LocationSettlementId;

        c.AffiliationClanId = newClanId;
        c.SurName = newSurname;
        c.LocationTileId = newTileId;
        c.LocationSettlementId = newSettlementId;

        world.UpdateClanMembership(c, oldClanId, newClanId);
        world.UpdateLocation(c, oldSettlementId, newSettlementId, oldTileId, newTileId);
    }
}
