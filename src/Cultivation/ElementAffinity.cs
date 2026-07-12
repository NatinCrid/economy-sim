namespace EconomySim.Cultivation;

public enum Element
{
    Metal = 0,
    Wood = 1,
    Water = 2,
    Fire = 3,
    Earth = 4,
}

[Flags]
public enum SpecialVariant : uint
{
    None = 0,
    Lightning = 1 << 0,
    Ice = 1 << 1,
    Void = 1 << 2,
    Light = 1 << 3,
    Dark = 1 << 4,
    Wind = 1 << 5,
    Time = 1 << 6,
    Space = 1 << 7,
    // Reserved slots through 1 << 31 for future variants.
}

public sealed class ElementAffinity
{
    public int Metal { get; set; }
    public int Wood { get; set; }
    public int Water { get; set; }
    public int Fire { get; set; }
    public int Earth { get; set; }

    public SpecialVariant Variants { get; set; } = SpecialVariant.None;

    public int GetElement(Element e) => e switch
    {
        Element.Metal => Metal,
        Element.Wood => Wood,
        Element.Water => Water,
        Element.Fire => Fire,
        Element.Earth => Earth,
        _ => 0,
    };

    public void SetElement(Element e, int v)
    {
        switch (e)
        {
            case Element.Metal: Metal = v; break;
            case Element.Wood: Wood = v; break;
            case Element.Water: Water = v; break;
            case Element.Fire: Fire = v; break;
            case Element.Earth: Earth = v; break;
        }
    }

    public Element DominantElement()
    {
        Element best = Element.Metal;
        int bestVal = Metal;
        if (Wood > bestVal) { best = Element.Wood; bestVal = Wood; }
        if (Water > bestVal) { best = Element.Water; bestVal = Water; }
        if (Fire > bestVal) { best = Element.Fire; bestVal = Fire; }
        if (Earth > bestVal) { best = Element.Earth; }
        return best;
    }
}
