namespace EconomySim.Characters;

public enum DeathCause
{
    Unknown,
    OldAge,
    Injury,
    Tribulation,
    Disease,
    Violence,
    Hunger,
    /// <summary>Not a death — a high-realm cultivator TRANSCENDED out of the mortal world. Reuses the
    /// removal path (they leave the sim) but it's a graduation, not a demise. Bounds immortal
    /// accumulation. See CultivationSystem.AscensionChance.</summary>
    Ascension,
}
