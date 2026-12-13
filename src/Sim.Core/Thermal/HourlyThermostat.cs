namespace Sim.Core.Thermal;

/// <summary>One household's hourly heating and cooling setpoints for weekdays and weekends.</summary>
public sealed class HourlyThermostat
{
    /// <summary>Heating and cooling pairs for a complete local day, starting at midnight.</summary>
    public const int ValuesPerDay = 48;

    private readonly float[] _weekday;
    private readonly float[] _weekend;

    /// <summary>Creates an immutable thermostat profile from Celsius setpoint pairs.</summary>
    public HourlyThermostat(ReadOnlySpan<float> weekday, ReadOnlySpan<float> weekend)
    {
        Validate(weekday, nameof(weekday));
        Validate(weekend, nameof(weekend));
        _weekday = weekday.ToArray();
        _weekend = weekend.ToArray();
    }

    /// <summary>Weekday heating and cooling pairs in Celsius.</summary>
    public ReadOnlySpan<float> Weekday => _weekday;

    /// <summary>Weekend heating and cooling pairs in Celsius.</summary>
    public ReadOnlySpan<float> Weekend => _weekend;

    /// <summary>Looks up the setpoints for an hour of a week beginning on Monday.</summary>
    internal SetpointWindow At(int hourOfWeek)
    {
        int hour = hourOfWeek % 24;
        float[] values = hourOfWeek < 5 * 24 ? _weekday : _weekend;
        return new SetpointWindow(hour * 3600, values[2 * hour], values[(2 * hour) + 1]);
    }

    private static void Validate(ReadOnlySpan<float> values, string parameter)
    {
        if (values.Length != ValuesPerDay)
        {
            throw new ArgumentException("A thermostat day requires 24 heating and cooling pairs.", parameter);
        }

        for (int index = 0; index < values.Length; index += 2)
        {
            float heat = values[index];
            float cool = values[index + 1];
            if (!float.IsFinite(heat) || !float.IsFinite(cool) || cool - heat <= Thermostat.DefaultDeadbandC)
            {
                throw new ArgumentException("Thermostat setpoints must be finite and have disjoint hysteresis bands.", parameter);
            }
        }
    }
}
