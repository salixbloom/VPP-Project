namespace Vpp.Market;

/// <summary>
/// One of the four products PLAN-phase2.md 3.2 settles. <see cref="PriceInterval"/> carries price
/// as a plain <c>decimal</c> with no unit field of its own - the product is what tells a caller
/// how to read it, since each has a different real-world unit and interval shape.
/// </summary>
public enum PriceProduct
{
    /// <summary>Day-ahead hourly energy. $/MWh, one interval per clearing hour.</summary>
    DayAheadEnergy,

    /// <summary>Real-time energy. $/MWh, one interval per five-minute settlement interval.</summary>
    RealTimeEnergy,

    /// <summary>RPM capacity auction clearing price. $/MW-day, one interval per delivery year.</summary>
    Capacity,

    /// <summary>Synchronized reserve market clearing price. $/MWh, one interval per clearing hour.</summary>
    Reserves,
}
