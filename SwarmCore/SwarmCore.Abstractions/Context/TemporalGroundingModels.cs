namespace SwarmCore.Abstractions.Context;

public sealed record TemporalGroundingInfo(
    DateTimeOffset Now,
    DateOnly Today,
    DateOnly LastWeekStart,
    DateOnly LastWeekEnd,
    DateOnly PreviousMonthStart,
    DateOnly PreviousMonthEnd,
    string TimeZoneDisplay)
{
    public string LastWeekIsoRange => $"{LastWeekStart:yyyy-MM-dd} through {LastWeekEnd:yyyy-MM-dd}";
    public string LastWeekDisplayRange => $"{LastWeekStart:MMM d} through {LastWeekEnd:MMM d, yyyy}";
    public string PreviousMonthIsoRange => $"{PreviousMonthStart:yyyy-MM-dd} through {PreviousMonthEnd:yyyy-MM-dd}";
    public string PreviousMonthDisplayRange => $"{PreviousMonthStart:MMMM yyyy}";
}

public sealed record TemporalRequestWindow(
    string Phrase,
    DateOnly Start,
    DateOnly End,
    string IsoRange,
    string DisplayRange,
    bool ShouldSearchNearbyPreviousMonth,
    bool IsStrict = false);
