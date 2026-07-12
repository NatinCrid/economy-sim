using EconomySim.Characters;

namespace EconomySim.Worldgen;

public sealed class NameGenerator
{
    private static readonly string[] MaleGivenNames =
        ["Wei", "Jin", "Hao", "Lei", "Tao", "Bo", "Kai", "Feng", "Liang", "Yu",
         "Chen", "Da", "Gang", "Ming", "Long", "Peng", "Sheng", "Tian", "Xu", "Zhi"];
    private static readonly string[] FemaleGivenNames =
        ["Mei", "Lin", "Yan", "Hua", "Xia", "Qing", "Ling", "Rou", "Yue", "Xin",
         "Fang", "Hong", "Jia", "Lan", "Min", "Ning", "Ping", "Shan", "Wan", "Ying"];
    private static readonly string[] SurNames =
        ["Zhao", "Qian", "Sun", "Li", "Zhou", "Wu", "Zheng", "Wang", "Feng", "Chen",
         "Yang", "Zhu", "Qin", "You", "Xu", "He", "Lu", "Shi", "Yuan", "Tang"];
    private static readonly string[] RegionNames =
        ["Cloud Sea", "Iron Mountain", "Verdant Plains", "Jade River", "Ember Vale", "Mist Hollow",
         "Azure Steppe", "Bronze Marches", "Stormwood", "Crimson Reach", "Whispering Forest",
         "Black Pine", "Sunward Hills", "Lotus Basin", "Frostbloom Ridge", "Goldgrass Expanse"];
    private static readonly string[] SettlementRoots =
        ["Yunlai", "Jinwen", "Tianshui", "Lingyun", "Baicheng", "Heshan", "Qingyuan",
         "Wuyang", "Mingyu", "Cangzhou", "Fengshan", "Xiangfu", "Anping", "Beihai",
         "Changning", "Dali", "Echeng", "Fuzhou", "Guangde", "Huaiyin", "Jianning",
         "Kunyang", "Liyang", "Meixian", "Ninghai", "Pingyao", "Quzhou", "Ruijin",
         "Shangrao", "Taicang", "Wenchang", "Xinhui", "Yongning", "Zhuji"];

    private readonly Random _rng;

    public NameGenerator(Random rng) { _rng = rng; }

    public string Given(Gender g) => Pick(g == Gender.Male ? MaleGivenNames : FemaleGivenNames);
    public string SurName() => Pick(SurNames);
    public string Region() => Pick(RegionNames) + " Region";
    public string Settlement() => Pick(SettlementRoots);

    private string Pick(string[] pool) => pool[_rng.Next(pool.Length)];
}
