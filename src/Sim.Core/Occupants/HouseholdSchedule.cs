namespace Sim.Core.Occupants;

/// <summary>
/// The household schedule types <c>PLAN.md</c> 1.6 names.
/// <para>
/// These exist because <b>when a home is occupied decides when it is flexible</b>. A 9-to-5
/// household is empty all day, so its thermostat setback is long and its EV charges overnight; a
/// retired household is home throughout, so the same setback would be a comfort complaint and its
/// flexibility has to come from somewhere else. A VPP that assumed one pattern for every home would
/// mis-size its evening capacity badly.
/// </para>
/// <para>
/// <b>Values are a contract</b>, like <c>DrawPurpose</c>'s and <c>HomeArchetype.All</c>'s ordering:
/// the schedule index is part of a home's identity, so append but never reorder.
/// </para>
/// </summary>
public enum HouseholdSchedule
{
    /// <summary>
    /// Away on weekdays through the working day. The classic shape, and the one with the longest
    /// uninterrupted away window.
    /// </summary>
    NineToFive = 0,

    /// <summary>
    /// Away on a displaced shift - out in the afternoon, home in the small hours. Matters because
    /// its occupied hours overlap the evening peak differently from everyone else's, so a fleet of
    /// shift workers does not respond to an evening event the way the average home does.
    /// </summary>
    ShiftWork = 1,

    /// <summary>
    /// Home almost all day. Little setback opportunity, but a large and steady base load.
    /// </summary>
    WorkFromHome = 2,

    /// <summary>
    /// Home all day with occasional outings. Similar to work-from-home in occupancy but with lower
    /// appliance load and, in practice, tighter comfort expectations.
    /// </summary>
    Retired = 3,
}
