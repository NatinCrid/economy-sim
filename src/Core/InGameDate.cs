namespace EconomySim.Core;

public readonly record struct InGameDate(int Year, int Month, int Day)
{
    public const int MonthsPerYear = 12;
    public const int DaysPerMonth = 30;
    public const int DaysPerYear = MonthsPerYear * DaysPerMonth;

    public int TotalDays => Year * DaysPerYear + (Month - 1) * DaysPerMonth + (Day - 1);

    public InGameDate AddDays(int days)
    {
        int total = TotalDays + days;
        int year = total / DaysPerYear;
        int rem = total % DaysPerYear;
        int month = rem / DaysPerMonth + 1;
        int day = rem % DaysPerMonth + 1;
        return new InGameDate(year, month, day);
    }

    public int DaysUntil(InGameDate other) => other.TotalDays - TotalDays;
    public int YearsUntil(InGameDate other) => DaysUntil(other) / DaysPerYear;

    public override string ToString() => $"Year {Year}, Month {Month:D2}, Day {Day:D2}";
}
