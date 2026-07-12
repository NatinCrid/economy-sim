namespace EconomySim.Sim;

/// <summary>
/// Abstracted mortal population — replaces per-character Character objects for the 95%
/// of the world that's mortal-tier flavor (farmers, weavers, idle clansmen with no
/// cultivation potential). Tracked as integer counts per age bracket instead of
/// individual character objects.
///
/// Rationale: in xianxia, mortals are background. They breed, work farms, die in
/// plagues — but they don't have individual stories. Tracking 700k+ Character objects
/// for them across 10k-year sims burns CPU and memory for no narrative payoff. Replacing
/// them with bracket counts (4 ints) per clan + per settlement is functionally equivalent
/// for everything downstream (births, plague mortality, food consumption, basic-business
/// output) while letting cultivator-level systems retain individual character objects.
///
/// What's NOT in here: cultivators. The moment a mortal child is identified as a cultivation
/// talent (Earth+ tier), they're materialized as a real Character object and removed from
/// the mortal pop. Cultivators keep all per-character state — sins, opinions, marriage,
/// breakthrough progress, etc. — because their individual lives are the actual narrative
/// layer.
///
/// Age brackets match the existing plague death-rate brackets (PlagueSystem.DeathChance)
/// so plague math ports over cleanly. Brackets are wide enough that intra-bracket age
/// is treated as uniform.
/// </summary>
public sealed class MortalPop
{
    /// <summary>Ages 0-12. High plague mortality, no marriage, no work output.
    /// Born here each year; aged into Adolescent at year-end aging tick.</summary>
    public int Child { get; set; }

    /// <summary>Ages 13-17. Marriage-eligible at 16+ (modeled as half-bracket), low
    /// plague mortality (lowest of any bracket), partial work output. Age into Adult.</summary>
    public int Adolescent { get; set; }

    /// <summary>Ages 18-59. The economic backbone — full work output, fertile (women up
    /// to 45 modeled within bracket), low plague mortality. Age into Elder at ~60.</summary>
    public int Adult { get; set; }

    /// <summary>Ages 60+. High plague mortality, no births, reduced work output. Die
    /// out naturally at the aging tick (NaturalDeathAge ~65 for mortals, modeled as
    /// elder bracket attrition rate).</summary>
    public int Elder { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public int Total => Child + Adolescent + Adult + Elder;

    /// <summary>The fraction of the pop currently in their fertile years (women 18-45).
    /// Roughly half the Adult bracket (women) × ~3/4 of Adult years are fertile
    /// (18-45 out of 18-59 = 27/41 ≈ 0.66). So 0.5 × 0.66 ≈ 0.33 of Adult are fertile women.
    /// Used by batched birth calculations as the divisor for "how many potential mothers
    /// are there." This is a population-level approximation — not exact for tiny pops.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int FertileWomenEstimate => (int)(Adult * 0.33);

    /// <summary>The fraction of the pop currently of full working age (Adult bracket).
    /// Used by basic-business auto-production: a Farm with 4 mortal workers needs at
    /// least 4 Adults nearby to operate at full capacity. Adolescents and Elders count
    /// at reduced productivity (modeled at the consumption site, not here).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int WorkingAge => Adult + (Adolescent / 2) + (Elder / 4);

    public MortalPop() { }

    public MortalPop(int child, int adolescent, int adult, int elder)
    {
        Child = child;
        Adolescent = adolescent;
        Adult = adult;
        Elder = elder;
    }

    /// <summary>Add a single mortal to a specific bracket. Used when materializing a
    /// failed-talent character back into the abstract pop, or when adopting members in
    /// during marriage/migration.</summary>
    public void Add(MortalAgeBracket bracket, int count = 1)
    {
        if (count <= 0) return;
        switch (bracket)
        {
            case MortalAgeBracket.Child:      Child      += count; break;
            case MortalAgeBracket.Adolescent: Adolescent += count; break;
            case MortalAgeBracket.Adult:      Adult      += count; break;
            case MortalAgeBracket.Elder:      Elder      += count; break;
        }
    }

    /// <summary>Subtract from a bracket, clamped at 0. Used for plague deaths, marriage
    /// migration outflow, ad-hoc removals. Returns the actual number removed (in case
    /// the request exceeded the current count).</summary>
    public int Remove(MortalAgeBracket bracket, int count)
    {
        if (count <= 0) return 0;
        int before;
        int actual;
        switch (bracket)
        {
            case MortalAgeBracket.Child:
                before = Child; actual = System.Math.Min(before, count);
                Child = before - actual; return actual;
            case MortalAgeBracket.Adolescent:
                before = Adolescent; actual = System.Math.Min(before, count);
                Adolescent = before - actual; return actual;
            case MortalAgeBracket.Adult:
                before = Adult; actual = System.Math.Min(before, count);
                Adult = before - actual; return actual;
            case MortalAgeBracket.Elder:
                before = Elder; actual = System.Math.Min(before, count);
                Elder = before - actual; return actual;
        }
        return 0;
    }

    /// <summary>Annual aging — shifts each bracket forward by 1/N where N is the bracket
    /// width in years. Child (13 yrs wide) ages 1/13 of its members forward each year on
    /// average; Adolescent (5 yrs) → 1/5; Adult (42 yrs) → 1/42; Elder bracket loses
    /// 1/N to natural death rather than promotion (handled via separate death batch, not
    /// here — this method only handles upward aging). Use this method once per sim year.</summary>
    public void AgeOneYear()
    {
        // Compute outflows from each bracket before applying any (avoid double-counting
        // a kid who'd otherwise age through Adolescent→Adult in a single tick).
        int childToAdolescent      = Child      / 13;     // 13y bracket
        int adolescentToAdult      = Adolescent / 5;      //  5y bracket
        int adultToElder           = Adult      / 42;     // 42y bracket
        // Elder attrition is handled by the deaths batch, not aging.

        Child      -= childToAdolescent;
        Adolescent += childToAdolescent;
        Adolescent -= adolescentToAdult;
        Adult      += adolescentToAdult;
        Adult      -= adultToElder;
        Elder      += adultToElder;
    }

    /// <summary>Add another pop's brackets into this one. Used when merging clans or
    /// transferring mortal population on absorption/conquest.</summary>
    public void Absorb(MortalPop other)
    {
        if (other == null) return;
        Child      += other.Child;
        Adolescent += other.Adolescent;
        Adult      += other.Adult;
        Elder      += other.Elder;
    }

    /// <summary>Map a precise age to the bracket it falls into. Used when materializing
    /// a character (cultivator who reverted to mortal) back into the abstract pop.</summary>
    public static MortalAgeBracket BracketForAge(int age)
    {
        if (age < 13) return MortalAgeBracket.Child;
        if (age < 18) return MortalAgeBracket.Adolescent;
        if (age < 60) return MortalAgeBracket.Adult;
        return MortalAgeBracket.Elder;
    }
}

public enum MortalAgeBracket
{
    Child = 0,
    Adolescent = 1,
    Adult = 2,
    Elder = 3,
}
