namespace Sim.Core.Thermal;

/// <summary>
/// A class of home: its envelope, its thermal mass, its HVAC equipment and its thermostat
/// behaviour. This is what <c>PLAN.md</c> 1.3 means by "driven by the home's archetype".
/// <para>
/// <b>Why archetypes rather than per-home parameters.</b> At the million-home target, per-home R, C,
/// COP curves and schedules would be tens of megabytes of state that is really drawn from a handful
/// of distinct housing types. A few shared archetypes plus a per-home index costs 4 bytes a home,
/// keeps the parameters reviewable in one place, and means a calibration change in 1.13 edits a
/// table rather than regenerating every city. Per-home <i>variation</i> within an archetype is a
/// separate question and belongs with the city builder, which owns randomness with a pinned
/// generator (decision 0038).
/// </para>
/// <para>
/// <b>These numbers are conventions, not measurements.</b> The envelope figures correspond to
/// heat-loss coefficients of roughly 350, 200 and 120 W/°C, which bracket the US detached stock,
/// and the equipment figures to AHRI-published rating points for units on sale. Time constants come
/// out between 7 and 33 hours, which is the range real homes show. <c>PLAN.md</c> 1.13 is the item
/// that checks the resulting load shapes against actual Spokane data, and it is the one entitled to
/// move these; until then they are declared as assumptions rather than presented as facts.
/// </para>
/// </summary>
/// <param name="Name">A short stable name, used in golden files and failure messages.</param>
/// <param name="ResistanceCPerKw">Envelope thermal resistance R, °C/kW. Higher is better insulated.</param>
/// <param name="CapacityKwhPerC">Effective thermal capacitance C, kWh/°C. Higher is heavier construction.</param>
/// <param name="Equipment">The HVAC equipment this class of home has.</param>
/// <param name="Schedule">Its thermostat schedule.</param>
/// <param name="DeadbandC">Its thermostat deadband, °C.</param>
public sealed record HomeArchetype(
    string Name,
    float ResistanceCPerKw,
    float CapacityKwhPerC,
    HvacEquipment Equipment,
    ThermostatSchedule Schedule,
    float DeadbandC)
{
    /// <summary>
    /// The home's thermal time constant in hours, <c>R·C</c>. Reported because it is the single
    /// number that says how a home behaves: how long it coasts, and therefore how much demand
    /// flexibility a VPP can get out of it before comfort suffers.
    /// </summary>
    public float TimeConstantHours => ResistanceCPerKw * CapacityKwhPerC;

    /// <summary>
    /// Pre-1980 detached house, gas furnace, leaky envelope and light frame construction. The
    /// largest slice of the Spokane stock by age, and nearly invisible to the grid in winter.
    /// </summary>
    public static HomeArchetype OlderGasFurnace { get; } = new(
        "older-gas",
        ResistanceCPerKw: 2.9f,
        CapacityKwhPerC: 2.5f,
        Equipment: new HvacEquipment(
            HeatingKind.GasFurnace,
            HeatingCapacityKw: 17.6f,        // ~60 kBTU/h output
            CoolingCapacityKw: 7.0f,         // ~2 ton
            CoolingCop: 3.2f,
            CopAtHighRating: 0.0f,
            CopAtLowRating: 0.0f,
            CapacityFractionAtLowRating: 0.0f,
            BackupCutoffC: 0.0f,
            BackupCapacityKw: 0.0f,
            BlowerKw: 0.45f),
        Schedule: ThermostatSchedule.Conventional,
        DeadbandC: Thermostat.DefaultDeadbandC);

    /// <summary>
    /// Mid-century house on electric resistance heat - baseboards or a resistance furnace. The
    /// heaviest winter load per home, and the reason the Pacific Northwest has a winter peak at all.
    /// </summary>
    public static HomeArchetype ElectricResistance { get; } = new(
        "electric-resistance",
        ResistanceCPerKw: 3.6f,
        CapacityKwhPerC: 2.8f,
        Equipment: new HvacEquipment(
            HeatingKind.ElectricResistance,
            HeatingCapacityKw: 10.0f,
            CoolingCapacityKw: 5.3f,
            CoolingCop: 3.0f,
            CopAtHighRating: 0.0f,
            CopAtLowRating: 0.0f,
            CapacityFractionAtLowRating: 0.0f,
            BackupCutoffC: 0.0f,
            BackupCapacityKw: 0.0f,
            BlowerKw: 0.25f),
        Schedule: ThermostatSchedule.Conventional,
        DeadbandC: Thermostat.DefaultDeadbandC);

    /// <summary>
    /// Retrofit or 1990s-2000s house with a standard single-speed air-source heat pump and
    /// resistance backup. The capacity derate bites hard here, so backup carries a real share of a
    /// cold snap - which is the load shape a VPP most wants to shift.
    /// </summary>
    public static HomeArchetype StandardHeatPump { get; } = new(
        "standard-heat-pump",
        ResistanceCPerKw: 5.0f,
        CapacityKwhPerC: 3.0f,
        Equipment: new HvacEquipment(
            HeatingKind.HeatPump,
            HeatingCapacityKw: 10.5f,        // ~3 ton at the 8.33 C rating point
            CoolingCapacityKw: 10.5f,
            CoolingCop: 3.8f,
            CopAtHighRating: 3.4f,
            CopAtLowRating: 2.1f,
            CapacityFractionAtLowRating: 0.62f,
            BackupCutoffC: -12.0f,
            BackupCapacityKw: 10.0f,
            BlowerKw: 0.4f),
        Schedule: ThermostatSchedule.Conventional,
        DeadbandC: Thermostat.DefaultDeadbandC);

    /// <summary>
    /// New tight construction with a cold-climate inverter heat pump: better envelope, much flatter
    /// capacity derate, so backup is rare. Included because the difference between this and
    /// <see cref="StandardHeatPump"/> is the single biggest lever on the winter peak, and a model
    /// with only one heat pump type could not show it.
    /// </summary>
    public static HomeArchetype ColdClimateHeatPump { get; } = new(
        "cold-climate-heat-pump",
        ResistanceCPerKw: 8.3f,
        CapacityKwhPerC: 4.0f,
        Equipment: new HvacEquipment(
            HeatingKind.HeatPump,
            HeatingCapacityKw: 8.8f,
            CoolingCapacityKw: 8.8f,
            CoolingCop: 4.5f,
            CopAtHighRating: 4.0f,
            CopAtLowRating: 2.6f,
            CapacityFractionAtLowRating: 0.88f,
            BackupCutoffC: -25.0f,
            BackupCapacityKw: 7.5f,
            BlowerKw: 0.3f,
            Modulating: true),            // inverter-driven: the one archetype that genuinely modulates
        Schedule: ThermostatSchedule.Conventional,
        DeadbandC: Thermostat.DefaultDeadbandC);

    /// <summary>
    /// Every archetype, in a fixed order. The order is part of the contract: a per-home archetype
    /// index refers to a position here, so inserting rather than appending would silently
    /// reinterpret every stored city. Appending is safe; reordering is not.
    /// </summary>
    public static ReadOnlySpan<HomeArchetype> All =>
        new[] { OlderGasFurnace, ElectricResistance, StandardHeatPump, ColdClimateHeatPump };
}
