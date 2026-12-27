namespace Dashboard.Services;

/// <summary>One wire into the home's electric panel. Positive kW flows from the node into the panel.</summary>
internal sealed record PowerWire(string Kind, float? IntoPanelKw, int Devices, bool UnderDispatch)
{
    /// <summary>Below this, a wire is drawn idle rather than flowing.</summary>
    internal const float IdleKw = 0.05f;

    public bool Flowing => IntoPanelKw is { } kw && Math.Abs(kw) >= IdleKw;
}

/// <summary>
/// The live balance at one home's electric panel (decision 0079): what comes from the grid and the
/// VPP equals what the home's devices take. Built from device readings, never the meter, whose
/// five-minute average cannot be reconciled with what each device is doing now.
/// </summary>
internal sealed record HomePowerFlow(PowerWire Grid, PowerWire Vpp, bool Enrolled, IReadOnlyList<PowerWire> Devices)
{
    /// <summary>
    /// The VPP owns no wires: its power travels over the grid connection. The part of the grid
    /// exchange that a dispatched device accounts for, in the same direction, is attributed to it,
    /// and the rest to the grid. Dispatched power the home itself consumes never reaches either.
    /// </summary>
    internal static HomePowerFlow From(HomeDetailDto detail)
    {
        List<PowerWire> devices = [];
        float net = 0;
        float dispatchedDraw = 0;
        float dispatchedSupply = 0;
        bool reporting = false;
        foreach (IGrouping<string, HomeDeviceDetailDto> kind in detail.Devices.GroupBy(device => device.Kind)
            .OrderBy(group => PowerKinds.Rank(group.Key)))
        {
            float? kw = null;
            bool dispatched = false;
            foreach (DeviceSnapshotDto reading in LiveReadings(kind))
            {
                kw = (kw ?? 0) + reading.LastPowerKw;
                if (reading.UnderDispatch)
                {
                    dispatched = true;
                    dispatchedDraw += Math.Max(0, reading.LastPowerKw);
                    dispatchedSupply += Math.Max(0, -reading.LastPowerKw);
                }
            }

            reporting |= kw.HasValue;
            net += kw ?? 0;
            devices.Add(new PowerWire(kind.Key, -kw, kind.Count(), dispatched));
        }

        float vpp = net >= 0 ? Math.Min(net, dispatchedDraw) : -Math.Min(-net, dispatchedSupply);
        return new HomePowerFlow(
            new PowerWire("Grid", reporting ? net - vpp : null, 1, false),
            new PowerWire("Vpp", reporting ? vpp : null, 1, devices.Any(device => device.UnderDispatch)),
            detail.Devices.Any(device => device.Enrolled), devices);
    }

    /// <summary>The home's own breakdown, in the same shape as the circuit's and the city's.</summary>
    internal static PowerMixDto Mix(HomeDetailDto detail) => new(detail.SimTimeSeconds,
        [.. detail.Devices.GroupBy(device => device.Kind).Select(kind =>
        {
            DeviceSnapshotDto[] live = [.. LiveReadings(kind)];
            float[] kw = [.. live.Select(reading => reading.LastPowerKw)];
            return new PowerMixRowDto(kind.Key, kw.Sum(value => Math.Max(0, value)), kw.Sum(value => Math.Max(0, -value)),
                kind.Count(), kw.Length, live.Where(reading => reading.UnderDispatch).Sum(reading => Math.Max(0, -reading.LastPowerKw)),
                live.Count(reading => reading.UnderDispatch), kind.Count(device => device.Enrolled));
        })]);

    private static IEnumerable<DeviceSnapshotDto> LiveReadings(IEnumerable<HomeDeviceDetailDto> devices) =>
        devices.Select(device => device.Reading).OfType<DeviceSnapshotDto>().Where(reading => reading.Confidence > 0);
}

/// <summary>Display names, a fixed order, and shares for device kinds.</summary>
internal static class PowerKinds
{
    private static readonly string[] Order = ["Lighting", "BaseLoad", "HeatPump", "WaterHeater", "EvCharger", "Battery", "SolarPv"];

    internal static int Rank(string kind) => Array.IndexOf(Order, kind) is >= 0 and int rank ? rank : Order.Length;

    internal static string Css(string kind) =>
        kind is "Grid" or "Vpp" || Order.Contains(kind) ? $"kind-{kind}" : "kind-Other";

    internal static string Name(string kind) => kind switch
    {
        "Lighting" => "Lights",
        "BaseLoad" => "Home base",
        // The device carries all of the home's electric heating and cooling, whatever the equipment.
        "HeatPump" => "Heating/AC",
        "WaterHeater" => "Water heater",
        "EvCharger" => "EV charger",
        "SolarPv" => "Solar",
        "Vpp" => "VPP",
        _ => kind,
    };

    /// <summary>Whole percentages that add up to exactly 100 (largest remainder), or all zero when nothing is drawn.</summary>
    internal static int[] Percentages(IReadOnlyList<double> values)
    {
        double total = values.Sum();
        if (total <= 0)
        {
            return new int[values.Count];
        }

        double[] exact = [.. values.Select(value => value / total * 100)];
        int[] whole = [.. exact.Select(value => (int)Math.Floor(value))];
        foreach (int index in Enumerable.Range(0, whole.Length)
            .OrderByDescending(index => exact[index] - whole[index]).Take(100 - whole.Sum()).ToArray())
        {
            whole[index]++;
        }

        return whole;
    }
}
