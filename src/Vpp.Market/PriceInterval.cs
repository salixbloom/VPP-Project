namespace Vpp.Market;

/// <summary>
/// PLAN-phase2.md 3.1's normalized format: one priced interval of one product. Carries no
/// validation of its own - <see cref="NormalizedPriceFile"/> validates each field while parsing,
/// and <see cref="HistoricalReplay"/> validates the invariant that spans multiple intervals (no
/// two may overlap). A lone <see cref="PriceInterval"/> has nothing to check beyond its own
/// fields, which is why no constructor here duplicates what either of those already enforce.
/// </summary>
public sealed record PriceInterval(
    PriceProduct Product, DateTimeOffset IntervalStartUtc, TimeSpan IntervalLength, decimal Price)
{
    /// <summary>The instant after which this interval no longer applies.</summary>
    public DateTimeOffset IntervalEndUtc => IntervalStartUtc + IntervalLength;
}
