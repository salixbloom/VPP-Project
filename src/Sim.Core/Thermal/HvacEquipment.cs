namespace Sim.Core.Thermal;

/// <summary>
/// How a home makes heat - <c>PLAN.md</c> 1.3's "gas furnace / electric resistance / AC variants,
/// driven by the home's archetype".
/// </summary>
public enum HeatingKind
{
    /// <summary>No heating equipment.</summary>
    None = 0,

    /// <summary>Air-source heat pump with resistance backup. Electrical, and derates with cold.</summary>
    HeatPump = 1,

    /// <summary>
    /// Gas furnace. Nearly invisible to the grid - only the blower draws power - which is exactly
    /// why the heating mix matters to a VPP rather than being a detail.
    /// </summary>
    GasFurnace = 2,

    /// <summary>Electric resistance. COP 1, no derate, and the heaviest winter load per degree.</summary>
    ElectricResistance = 3,
}

/// <summary>
/// What a home's HVAC did over one step.
/// </summary>
/// <param name="ThermalKw">
/// Net heat into the home, kW: positive heating, negative cooling. This is what
/// <see cref="ThermalModel.Step"/> consumes.
/// </param>
/// <param name="ElectricalKw">
/// Electrical draw, kW, always non-negative (decision 0001: positive draws from the grid). For a
/// gas furnace this is only the blower; the gas is not modelled as an electrical load because it
/// is not one.
/// </param>
/// <param name="BackupActive">
/// Whether resistance backup contributed. Tracked separately because it is the quantity that
/// matters to the grid - a city switching to backup at once is the winter peak - and because
/// <c>PLAN.md</c> 1.3 asks for a test that it engages only when it should.
/// </param>
public readonly record struct HvacOutput(float ThermalKw, float ElectricalKw, bool BackupActive)
{
    /// <summary>Nothing running.</summary>
    public static HvacOutput Idle { get; } = new(0.0f, 0.0f, BackupActive: false);
}

/// <summary>
/// A home's HVAC equipment: its sizes, its efficiencies and how it responds to a thermostat call.
/// <para>
/// A record rather than arrays because this is <b>per archetype, not per home</b> - a few distinct
/// instances shared across a million homes (see <see cref="HomeArchetype"/>), so there is no
/// per-home allocation and no reason to flatten it into struct-of-arrays. The per-home state that
/// does need flattening is indoor temperature and <see cref="HvacMode"/>, which live in the
/// engine's arrays.
/// </para>
/// </summary>
/// <param name="HeatingKind">What makes heat.</param>
/// <param name="HeatingCapacityKw">
/// Thermal output at <see cref="HeatPumpPerformance.HighRatingC"/> for a heat pump, or simply the
/// rated output for a furnace or resistance heat, kW.
/// </param>
/// <param name="CoolingCapacityKw">Thermal removal capacity, kW, as a positive magnitude. Zero means no cooling.</param>
/// <param name="CoolingCop">
/// Cooling coefficient of performance at 35 °C (95 °F) outdoors - roughly SEER/3.4. Derates as it
/// gets hotter, by the same linear treatment as heating.
/// </param>
/// <param name="CopAtHighRating">Heating COP at <see cref="HeatPumpPerformance.HighRatingC"/>. Heat pump only.</param>
/// <param name="CopAtLowRating">Heating COP at <see cref="HeatPumpPerformance.LowRatingC"/>. Heat pump only.</param>
/// <param name="CapacityFractionAtLowRating">Heating capacity at the low rating point as a fraction of nameplate.</param>
/// <param name="BackupCutoffC">
/// Outdoor temperature below which the compressor is locked out entirely and backup carries the
/// whole load. Real installations set this between -20 °C and -10 °C.
/// </param>
/// <param name="BackupCapacityKw">Resistance backup thermal output, kW. COP 1, so this is also its electrical draw.</param>
/// <param name="BlowerKw">Fan or blower draw whenever the equipment runs, kW.</param>
/// <param name="SecondStageDroopC">
/// How far indoor temperature may sit <i>below</i> the heating setpoint before resistance backup is
/// brought in, °C. This is how a real two-stage thermostat behaves, and modelling it is not
/// optional detail - without it the model understates recovery badly.
/// <para>
/// Found by inspecting the 48-hour golden trace, where the morning comfort window asked for 20 °C
/// and the home reached 17.96 °C. The cause was that "required heat" had been defined as the heat
/// to <i>hold</i> the target, which assumes the home is already at it: at -10 °C the compressor
/// delivers 6.11 kW against a 6.0 kW holding load, so the surplus closing the gap was 0.14 °C/h and
/// a 3 °C setback would have taken <b>16 hours</b> to recover. Real homes recover in one to three,
/// because the second stage comes in on droop. Holding demand still decides whether the compressor
/// can keep up in steady state; droop is what decides recovery.
/// </para>
/// </param>
/// <param name="Modulating">
/// Whether the equipment can match its output to the load, rather than running at full capacity
/// whenever the thermostat calls.
/// <para>
/// This distinction is load-bearing and was got wrong in the first draft of this file. A gas
/// furnace, resistance baseboard and single-speed heat pump are all <b>on/off</b>: they run flat
/// out and the thermostat's deadband is what stops them, so the home sweeps up through the band,
/// shuts off, drifts back down and restarts - real cycling. Equipment that instead modulated to
/// exactly the holding load would settle <i>at</i> the setpoint and never cycle at all, which would
/// make the deadband decorative and <c>PLAN.md</c> 1.3's "holds within its deadband" test pass
/// vacuously, since a home that never moves is trivially in band. Only an inverter-driven unit
/// genuinely modulates, so only <see cref="HomeArchetype.ColdClimateHeatPump"/> sets this.
/// </para>
/// </param>
public sealed record HvacEquipment(
    HeatingKind HeatingKind,
    float HeatingCapacityKw,
    float CoolingCapacityKw,
    float CoolingCop,
    float CopAtHighRating,
    float CopAtLowRating,
    float CapacityFractionAtLowRating,
    float BackupCutoffC,
    float BackupCapacityKw,
    float BlowerKw,
    float SecondStageDroopC = 1.1f,
    bool Modulating = false)
{
    /// <summary>Outdoor temperature the cooling COP is quoted at, 95 °F in °C.</summary>
    public const float CoolingRatingC = 35.0f;

    /// <summary>
    /// Produces the output for one step, given what the thermostat is calling for and how much heat
    /// the home actually needs.
    /// </summary>
    /// <param name="mode">The thermostat's call for this step.</param>
    /// <param name="outdoorC">Outdoor temperature, °C.</param>
    /// <param name="requiredThermalKw">
    /// The net heat that would hold the home at its setpoint, from
    /// <see cref="ThermalModel.HoldingHeatKw"/>: positive means heat is needed.
    /// <para>
    /// For <see cref="Modulating"/> equipment this caps the output. For on/off equipment - most of
    /// it - the output is the full derated capacity regardless, and this value is used only to
    /// decide whether the compressor can keep up and therefore whether backup is needed. Either
    /// way it is what makes the capacity derate <i>observable</i>: a home needing more than the
    /// compressor can deliver at this outdoor temperature is the definition of a capacity deficit.
    /// </para>
    /// </param>
    /// <param name="droopC">
    /// How far below the heating setpoint the home currently sits, °C; zero or negative when it is
    /// at or above. Only heating uses it, to decide the second stage.
    /// </param>
    /// <returns>The thermal and electrical result.</returns>
    public HvacOutput Run(
        HvacMode mode, float outdoorC, double requiredThermalKw, float droopC = 0.0f) => mode switch
        {
            HvacMode.Off => HvacOutput.Idle,
            HvacMode.Heating => Heat(outdoorC, requiredThermalKw, droopC),
            HvacMode.Cooling => Cool(outdoorC, requiredThermalKw),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown HVAC mode."),
        };

    /// <summary>
    /// Whether backup resistance heat is needed, and therefore the answer <c>PLAN.md</c> 1.3's
    /// backup test asks about.
    /// <para>
    /// Any one of three conditions, which is what PLAN's "below a cutoff and during setback recovery" means:
    /// </para>
    /// <list type="number">
    /// <item>
    /// Outdoor temperature is below <see cref="BackupCutoffC"/>, so the compressor is locked out.
    /// </item>
    /// <item>
    /// The compressor's <i>derated</i> capacity cannot meet the steady-state required heat, so the
    /// home cannot hold setpoint however long it runs.
    /// </item>
    /// <item>
    /// The home is drooping more than <see cref="SecondStageDroopC"/> below setpoint. This is the
    /// recovery condition, and it is stated as droop rather than as "the schedule just stepped up"
    /// deliberately: droop is observable physics, whereas a special case keyed on a schedule
    /// transition would both miss a home falling behind on a cold evening and fire spuriously on a
    /// recovery the compressor could manage alone.
    /// </item>
    /// </list>
    /// </summary>
    /// <param name="outdoorC">Outdoor temperature, °C.</param>
    /// <param name="requiredThermalKw">Heat required to hold setpoint, kW.</param>
    /// <param name="droopC">Degrees below setpoint the home currently sits; zero or less if at or above.</param>
    /// <returns><c>true</c> if backup should contribute.</returns>
    public bool NeedsBackup(float outdoorC, double requiredThermalKw, float droopC = 0.0f)
    {
        if (HeatingKind != HeatingKind.HeatPump || BackupCapacityKw <= 0.0f)
        {
            return false;
        }

        if (requiredThermalKw <= 0.0)
        {
            return false;
        }

        if (outdoorC < BackupCutoffC)
        {
            return true;
        }

        if (droopC > SecondStageDroopC)
        {
            return true;
        }

        return requiredThermalKw > CompressorCapacityKw(outdoorC);
    }

    /// <summary>
    /// The compressor's available heating output at an outdoor temperature, after the capacity
    /// derate and the cutoff lockout.
    /// </summary>
    /// <param name="outdoorC">Outdoor temperature, °C.</param>
    /// <returns>Available thermal output, kW.</returns>
    public float CompressorCapacityKw(float outdoorC)
    {
        if (HeatingKind != HeatingKind.HeatPump || outdoorC < BackupCutoffC)
        {
            return 0.0f;
        }

        return HeatingCapacityKw
            * HeatPumpPerformance.CapacityFraction(outdoorC, CapacityFractionAtLowRating);
    }

    /// <summary>
    /// Heating for one step.
    /// </summary>
    /// <param name="outdoorC">Outdoor temperature, °C.</param>
    /// <param name="requiredThermalKw">Heat required to hold setpoint, kW.</param>
    /// <param name="droopC">Degrees below setpoint the home currently sits; zero or less if at or above.</param>
    /// <returns>The thermal and electrical result.</returns>
    private HvacOutput Heat(float outdoorC, double requiredThermalKw, float droopC)
    {
        if (HeatingKind == HeatingKind.None || requiredThermalKw <= 0.0)
        {
            // Called for heat but either has none, or does not actually need any: the thermostat
            // can call for heat while the home is already above the point where it loses any,
            // which happens with internal gains. Running the blower alone would be a lie about
            // the load.
            return HvacOutput.Idle;
        }

        switch (HeatingKind)
        {
            case HeatingKind.GasFurnace:
                {
                    // Gas: the only electrical load is the blower. Gas consumption is not modelled -
                    // nothing downstream of 1.3 meters it, and inventing a therms figure nobody reads
                    // would be worse than its absence.
                    float thermal = Deliver(requiredThermalKw, HeatingCapacityKw);
                    return new HvacOutput(thermal, BlowerKw, BackupActive: false);
                }

            case HeatingKind.ElectricResistance:
                {
                    // COP 1: thermal equals electrical, plus the blower.
                    float thermal = Deliver(requiredThermalKw, HeatingCapacityKw);
                    return new HvacOutput(thermal, thermal + BlowerKw, BackupActive: false);
                }

            case HeatingKind.HeatPump:
                return HeatWithPump(outdoorC, requiredThermalKw, droopC);

            case HeatingKind.None:
            default:
                return HvacOutput.Idle;
        }
    }

    /// <summary>
    /// Heat pump heating, with the compressor carrying what it can and resistance backup making up
    /// the rest.
    /// </summary>
    /// <param name="outdoorC">Outdoor temperature, °C.</param>
    /// <param name="requiredThermalKw">Heat required to hold setpoint, kW.</param>
    /// <param name="droopC">Degrees below setpoint the home currently sits; zero or less if at or above.</param>
    /// <returns>The thermal and electrical result.</returns>
    private HvacOutput HeatWithPump(float outdoorC, double requiredThermalKw, float droopC)
    {
        float compressorAvailable = CompressorCapacityKw(outdoorC);
        float fromCompressor = Deliver(requiredThermalKw, compressorAvailable);

        float electrical = BlowerKw;
        if (fromCompressor > 0.0f)
        {
            float cop = HeatPumpPerformance.Cop(outdoorC, CopAtHighRating, CopAtLowRating);
            electrical += fromCompressor / cop;
        }

        float fromBackup = 0.0f;
        if (BackupCapacityKw > 0.0f && NeedsBackup(outdoorC, requiredThermalKw, droopC))
        {
            // On droop, the element energises fully - that is what a second stage does, and it is
            // the behaviour that makes a city's backup heat a single synchronised step in load.
            // On a pure capacity shortfall it covers only the gap. Sizing it to the shortfall
            // alone in both cases would understate the winter peak, which is the direction that
            // most matters to get right here and the one 1.13 will check.
            double shortfall = requiredThermalKw - fromCompressor;
            fromBackup = droopC > SecondStageDroopC
                ? BackupCapacityKw
                : (float)Math.Max(0.0, Math.Min(shortfall, BackupCapacityKw));

            electrical += fromBackup;    // COP 1
        }

        return new HvacOutput(
            fromCompressor + fromBackup, electrical, BackupActive: fromBackup > 0.0f);
    }

    /// <summary>
    /// Cooling for one step. Returns a negative thermal value, per decision 0001's sign discipline
    /// applied to heat flow.
    /// </summary>
    /// <param name="outdoorC">Outdoor temperature, °C.</param>
    /// <param name="requiredThermalKw">
    /// Net heat required to hold setpoint; negative when cooling is needed.
    /// </param>
    /// <returns>The thermal and electrical result.</returns>
    private HvacOutput Cool(float outdoorC, double requiredThermalKw)
    {
        if (CoolingCapacityKw <= 0.0f || requiredThermalKw >= 0.0)
        {
            return HvacOutput.Idle;
        }

        // Cooling capacity and COP both fall as it gets hotter outside, for the same reason heating
        // falls as it gets colder: the temperature lift the compressor works against grows. Reusing
        // the heating interpolation with the sign flipped would be clever and wrong - the rating
        // point and slope are different - so cooling gets its own simple derate, anchored at 35 °C.
        float excessC = outdoorC - CoolingRatingC;
        float copDerate = Math.Clamp(1.0f - (0.02f * excessC), 0.4f, 1.5f);
        float capacityDerate = Math.Clamp(1.0f - (0.01f * excessC), 0.5f, 1.1f);

        float cop = Math.Max(1.0f, CoolingCop * copDerate);
        float available = CoolingCapacityKw * capacityDerate;

        float removed = Deliver(-requiredThermalKw, available);
        float electrical = (removed / cop) + BlowerKw;

        return new HvacOutput(-removed, electrical, BackupActive: false);
    }

    /// <summary>
    /// How much of a demand the equipment actually delivers: the whole available capacity for
    /// on/off equipment, or the demand capped at capacity for <see cref="Modulating"/> equipment.
    /// </summary>
    /// <param name="demandKw">Magnitude of heat demanded, kW, positive.</param>
    /// <param name="availableKw">Magnitude of capacity available, kW.</param>
    /// <returns>Magnitude delivered, kW, never negative.</returns>
    private float Deliver(double demandKw, float availableKw)
    {
        if (availableKw <= 0.0f || demandKw <= 0.0)
        {
            return 0.0f;
        }

        return Modulating ? (float)Math.Min(demandKw, availableKw) : availableKw;
    }
}
