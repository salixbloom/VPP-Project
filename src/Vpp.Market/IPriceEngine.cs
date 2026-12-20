namespace Vpp.Market;

/// <summary>PLAN-phase2.md 3.1: queries priced intervals. <see cref="HistoricalReplay"/> is the one implementation.</summary>
public interface IPriceEngine
{
    /// <summary>
    /// Every stored interval of <paramref name="product"/> whose span overlaps
    /// [<paramref name="fromUtc"/>, <paramref name="toUtc"/>), in ascending start order, returned
    /// exactly as stored - never clipped to the window, never interpolated or synthesized. Empty,
    /// not an error, when nothing is known about the product or none of it overlaps.
    /// </summary>
    IReadOnlyList<PriceInterval> Prices(PriceProduct product, DateTimeOffset fromUtc, DateTimeOffset toUtc);
}
