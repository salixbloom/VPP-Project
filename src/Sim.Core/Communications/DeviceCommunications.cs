using Sim.Core.Cities;
using Sim.Core.Devices;
using Sim.Core.Engine;
using Sim.Core.Random;

namespace Sim.Core.Communications;

/// <summary>
/// A device link for one reference-engine run. Configure links, receive commands, capture
/// readings and drain acknowledgements between calls to the engine's step method.
/// </summary>
public sealed partial class DeviceCommunications
{
    private readonly ulong _seed;
    private readonly Dictionary<uint, DeviceLink> _links;
    private readonly DeviceLink[][] _linksByRow;
    private readonly BatteryDispatch[][] _batteries;
    private readonly HashSet<ulong> _pendingOrDeliveredCommands = [];
    private readonly PriorityQueue<CommandFrame, (long Due, ulong Id)> _commands = new();
    private readonly PriorityQueue<AckFrame, (long Due, ulong Id)> _acks = new();
    private readonly PriorityQueue<ReadingFrame, (long Due, ulong Sequence)> _readings = new();
    private ulong _readingSequence;
    private readonly Queue<DeviceAcknowledgement> _deliveredAcks = new();

    /// <summary>Creates ideal links for all devices in the state. Configure individual links before running a scenario.</summary>
    public DeviceCommunications(SimState state, ulong seed = 1)
    {
        ArgumentNullException.ThrowIfNull(state);
        State = state;
        _seed = seed;
        _links = new Dictionary<uint, DeviceLink>(state.City.DeviceCount);
        _batteries = new BatteryDispatch[state.City.Devices.Count][];
        _linksByRow = new DeviceLink[_batteries.Length][];

        for (int tableIndex = 0; tableIndex < _batteries.Length; tableIndex++)
        {
            DeviceTable table = state.City.Devices[tableIndex];
            _batteries[tableIndex] = table.Kind == DeviceKind.Battery ? new BatteryDispatch[table.Count] : [];
            _linksByRow[tableIndex] = new DeviceLink[table.Count];
            for (int row = 0; row < table.Count; row++)
            {
                DeviceLink link = new(tableIndex, row);
                _linksByRow[tableIndex][row] = link;
                _links.Add(table.DeviceIds[row], link);
            }
        }
    }

    internal SimState State { get; }

    /// <summary>Whether a device has ever received an accepted dispatch in this run.</summary>
    internal bool HasDispatch { get; private set; }

    /// <summary>Sets a device's link parameters and sorted, non-overlapping outage intervals.</summary>
    public void ConfigureDevice(
        uint deviceId, DeviceLinkProfile profile, ReadOnlySpan<DeviceOutage> outages = default)
    {
        profile.Validate();
        DeviceLink link = FindDevice(deviceId);
        for (int i = 0; i < outages.Length; i++)
        {
            DeviceOutage outage = outages[i];
            if (outage.StartSeconds < 0 || outage.EndSeconds <= outage.StartSeconds
                || (i > 0 && outage.StartSeconds < outages[i - 1].EndSeconds))
            {
                throw new ArgumentException("Outages must be sorted, non-overlapping, positive-length intervals.", nameof(outages));
            }
        }

        link.Profile = profile;
        link.Outages = outages.ToArray();
    }

    /// <summary>
    /// Attempts to send a command at the current simulation time. An ID is suppressed while its
    /// transmission is pending or after the device receives it. A lost command may be retried.
    /// A true result reports an attempted send.
    /// </summary>
    public bool Receive(DeviceCommand command)
    {
        if (command.CommandId == 0 || command.DurationSeconds == 0
            || command.StartTimeSeconds > long.MaxValue - command.DurationSeconds
            || !float.IsFinite(command.SetpointKw))
        {
            throw new ArgumentException("A command requires an ID, a valid time window, and a finite setpoint.", nameof(command));
        }

        DeviceLink link = FindDevice(command.DeviceId);
        if (!_pendingOrDeliveredCommands.Add(command.CommandId))
        {
            return false;
        }

        long now = State.SimTimeSeconds;
        ulong salt = command.CommandId;
        if (link.OnlineAt(now) != now || Dropped(link, command.DeviceId, salt, now, drawIndex: 0))
        {
            _pendingOrDeliveredCommands.Remove(command.CommandId);
            return true;
        }

        long due = Deadline(now, Latency(link, command.DeviceId, salt, now, drawIndex: 1));
        _commands.Enqueue(new CommandFrame(command, link, Arrived: false), (due, command.CommandId));

        ReserveAcknowledgements();
        return true;
    }

    /// <summary>Samples the device at its current simulation boundary without starting a transmission.</summary>
    public DeviceObservation SampleReading(uint deviceId)
    {
        DeviceLink link = FindDevice(deviceId);
        return SampleReading(link.Table, link.Row);
    }

    /// <summary>
    /// Samples the device at a row of a city device table, without looking up its ID. Only reads, so
    /// several threads may sample between steps.
    /// </summary>
    public DeviceObservation SampleReading(int table, int row)
    {
        long now = State.SimTimeSeconds;
        DeviceState device = State.Devices[table];
        DeviceTable devices = State.City.Devices[table];
        // The sample's power describes the interval ending at this boundary.
        bool dispatched = now > 0 && device.Kind == DeviceKind.Battery
            && _batteries[table][row].IsDispatched(now - 1);
        float temperatureC = device.Kind == DeviceKind.HeatPump
            ? State.HomeIndoorC[devices.HomeIndices[row]]
            : device.TemperatureC[row];
        return new DeviceObservation(devices.DeviceIds[row], now, device.PowerKw[row],
            device.StateOfChargeFraction[row], temperatureC, dispatched);
    }

    /// <summary>When the last delivered reading at a row of a device table was sampled, or -1 if none has arrived.</summary>
    public long LastDeliveredSeconds(int table, int row) => _linksByRow[table][row].LastReading?.SimTimeSeconds ?? -1;

    /// <summary>Captures one device reading and attempts to send it over the simulated link.</summary>
    public void CaptureReading(uint deviceId) => TrySendReading(SampleReading(deviceId));

    /// <summary>Attempts transmission at the sample's boundary. Returns false for immediate loss.</summary>
    public bool TrySendReading(DeviceObservation sample)
    {
        DeviceLink link = FindDevice(sample.DeviceId);
        long now = State.SimTimeSeconds;
        if (sample.SimTimeSeconds != now)
        {
            throw new ArgumentException("A reading must be sent at its capture boundary.", nameof(sample));
        }

        if (link.OnlineAt(now) != now || Dropped(link, sample.DeviceId, salt: 0, now, drawIndex: 4))
        {
            return false;
        }

        long due = Deadline(now, Latency(link, sample.DeviceId, salt: 0, now, drawIndex: 5));
        if (due == now)
        {
            link.Observe(sample);
        }
        else
        {
            _readings.Enqueue(new ReadingFrame(sample, link), (due, _readingSequence++));
        }

        return true;
    }

    /// <summary>Reads the last delivered value and classifies its age using the original sample time.</summary>
    public DeviceReadingStatus GetReading(uint deviceId, long staleAfterSeconds, out DeviceObservation observation)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(staleAfterSeconds);
        DeviceLink link = FindDevice(deviceId);
        if (link.LastReading is not DeviceObservation delivered)
        {
            observation = default;
            return DeviceReadingStatus.Missing;
        }

        observation = delivered;
        return State.SimTimeSeconds - delivered.SimTimeSeconds > staleAfterSeconds
            ? DeviceReadingStatus.Stale : DeviceReadingStatus.Fresh;
    }

    /// <summary>Whether the ID belongs to a pending transmission or a command received by its device.</summary>
    public bool TracksCommand(ulong commandId) => _pendingOrDeliveredCommands.Contains(commandId);

    /// <summary>Removes the next acknowledgement delivered to the caller, if any.</summary>
    public bool TryReadAcknowledgement(out DeviceAcknowledgement acknowledgement) =>
        _deliveredAcks.TryDequeue(out acknowledgement);

    internal void BeforeStep(long now, object?[][] deviceSpecs)
    {
        while (_commands.TryPeek(out CommandFrame frame, out (long Due, ulong Id) time) && time.Due <= now)
        {
            _commands.Dequeue();
            if (!frame.Arrived)
            {
                if (frame.Link.OnlineAt(time.Due) != time.Due)
                {
                    _pendingOrDeliveredCommands.Remove(frame.Command.CommandId);
                    continue;
                }

                if (frame.Command.StartTimeSeconds > now)
                {
                    _commands.Enqueue(frame with { Arrived = true }, (frame.Command.StartTimeSeconds, time.Id));
                    continue;
                }
            }

            Decide(frame, now, deviceSpecs);
        }

        DeliverAcks(now);
    }

    internal void AfterStep(long now)
    {
        DeliverAcks(now);
        while (_readings.TryPeek(out ReadingFrame frame, out (long Due, ulong Sequence) time) && time.Due <= now)
        {
            _readings.Dequeue();
            if (frame.Link.OnlineAt(time.Due) == time.Due)
            {
                frame.Link.Observe(frame.Sample);
            }
        }
    }

    internal float OverridePower(int table, int row, long now, float localKw) =>
        _batteries[table][row].ChoosePower(now, localKw);

    internal void RecordBatteryPower(int table, int row, float actualKw) =>
        _batteries[table][row].RecordPower(actualKw);

    private void Decide(CommandFrame frame, long now, object?[][] deviceSpecs)
    {
        DeviceCommand command = frame.Command;
        DeviceLink link = frame.Link;
        DeviceTable table = State.City.Devices[link.Table];
        long end = command.StartTimeSeconds + command.DurationSeconds;
        float acceptedKw = 0;
        DeviceCommandResult result;
        if (!table.Enrolled[link.Row])
        {
            result = DeviceCommandResult.RejectedNotEnrolled;
        }
        else if (now >= end || table.Kind != DeviceKind.Battery || table.CapacityKwh[link.Row] <= 0)
        {
            result = DeviceCommandResult.RejectedEventLimit;
        }
        else
        {
            result = AcceptBatteryCommand(command, link, (BatterySpec)deviceSpecs[link.Table][link.Row]!, end, now,
                out acceptedKw);
        }

        long ready = Deadline(now, link.Profile.AcknowledgementDelaySeconds);
        DeviceAcknowledgement decision = new(command.CommandId, command.DeviceId, now, result, acceptedKw);
        _acks.Enqueue(new AckFrame(decision, link, InFlight: false), (ready, command.CommandId));
    }

    private DeviceCommandResult AcceptBatteryCommand(
        DeviceCommand command, DeviceLink link, BatterySpec spec, long end, long now, out float acceptedKw)
    {
        DeviceState state = State.Devices[link.Table];
        float charge = state.StateOfChargeFraction[link.Row];
        float actualKw = state.PowerKw[link.Row];
        float ramp = link.Profile.RampKwPerSecond;
        float requestedKw = command.SetpointKw;
        acceptedKw = 0;
        if (requestedKw < 0 && charge < link.Profile.MinimumDischargeFraction)
        {
            return DeviceCommandResult.RejectedStateOfCharge;
        }

        float limitedKw = Math.Clamp(requestedKw, -spec.MaxDischargeKw, spec.MaxChargeKw);
        if (requestedKw != 0 && limitedKw == 0)
        {
            return DeviceCommandResult.RejectedEventLimit;
        }

        long duration = end - now;
        double storedKwh = charge * spec.CapacityKwh;
        float energyLimitedKw = Battery.Apply(spec, storedKwh, limitedKw, duration).PowerKw;
        if (requestedKw != 0 && energyLimitedKw == 0)
        {
            return DeviceCommandResult.RejectedStateOfCharge;
        }

        if (ramp > 0)
        {
            double travelKw = (double)ramp * duration;
            bool rampsDown = Math.Abs(actualKw) > Math.Abs(energyLimitedKw)
                && (energyLimitedKw == 0 || Math.Sign(actualKw) == Math.Sign(energyLimitedKw));
            if (rampsDown)
            {
                if (Math.Abs((double)actualKw - energyLimitedKw) > travelKw)
                {
                    return DeviceCommandResult.RejectedEventLimit;
                }

                double availableKwh = actualKw > 0
                    ? (spec.CapacityKwh - storedKwh) / spec.ChargeEfficiency
                    : spec.AvailableAboveReserveKwh(storedKwh) * spec.DischargeEfficiency;
                if (BatteryDispatch.DownRampEnergyKwh(actualKw, energyLimitedKw, ramp, duration) > availableKwh)
                {
                    return DeviceCommandResult.RejectedStateOfCharge;
                }
            }
            else if (energyLimitedKw != 0)
            {
                energyLimitedKw = BatteryDispatch.MoveToward(actualKw, energyLimitedKw, travelKw);
                if ((requestedKw > 0 && energyLimitedKw <= 0) || (requestedKw < 0 && energyLimitedKw >= 0))
                {
                    return DeviceCommandResult.RejectedEventLimit;
                }
            }
        }

        acceptedKw = energyLimitedKw;
        _batteries[link.Table][link.Row].SetTarget(end, acceptedKw, ramp, actualKw);
        HasDispatch = true;
        return acceptedKw == requestedKw ? DeviceCommandResult.Accepted : DeviceCommandResult.Partial;
    }

    private void ReserveAcknowledgements()
    {
        // Keep command decisions and deliveries allocation-free inside a step, including
        // the first step after restoring outstanding commands.
        int outstanding = checked(_commands.Count + _acks.Count);
        _acks.EnsureCapacity(outstanding);
        _deliveredAcks.EnsureCapacity(checked(outstanding + _deliveredAcks.Count));
    }

    private void DeliverAcks(long now)
    {
        while (_acks.TryPeek(out AckFrame frame, out (long Due, ulong Id) time) && time.Due <= now)
        {
            _acks.Dequeue();
            long online = frame.Link.OnlineAt(time.Due);
            DeviceAcknowledgement ack = frame.Acknowledgement;
            if (frame.InFlight)
            {
                if (online == time.Due)
                {
                    _deliveredAcks.Enqueue(ack with { SimTimeSeconds = time.Due });
                }
            }
            else if (online != time.Due)
            {
                _acks.Enqueue(frame, (online, time.Id));
            }
            else if (!Dropped(frame.Link, ack.DeviceId, ack.CommandId, time.Due, drawIndex: 2))
            {
                long due = Deadline(time.Due, Latency(frame.Link, ack.DeviceId, ack.CommandId, time.Due, drawIndex: 3));
                _acks.Enqueue(frame with { InFlight = true }, (due, time.Id));
            }
        }
    }

    private DeviceLink FindDevice(uint deviceId) => _links.TryGetValue(deviceId, out DeviceLink? link)
        ? link : throw new ArgumentException($"Unknown device {deviceId}.", nameof(deviceId));

    private bool Dropped(DeviceLink link, uint deviceId, ulong salt, long time, int drawIndex)
    {
        double probability = link.Profile.DropProbability;
        return probability > 0 &&
            SimRandom.Uniform(_seed ^ salt, deviceId, DrawPurpose.CommsFault, time, drawIndex) < probability;
    }

    private int Latency(DeviceLink link, uint deviceId, ulong salt, long time, int drawIndex)
    {
        int min = link.Profile.MinimumLatencySeconds;
        int max = link.Profile.MaximumLatencySeconds;
        if (min == max)
        {
            return min;
        }

        double uniform = SimRandom.Uniform(_seed ^ salt, deviceId, DrawPurpose.CommsFault, time, drawIndex);
        return min + (int)(uniform * ((double)max - min + 1));
    }

    private static long Deadline(long now, long delay) => now > long.MaxValue - delay ? long.MaxValue : now + delay;

    private readonly record struct CommandFrame(DeviceCommand Command, DeviceLink Link, bool Arrived);
    private readonly record struct AckFrame(DeviceAcknowledgement Acknowledgement, DeviceLink Link, bool InFlight);
    private readonly record struct ReadingFrame(DeviceObservation Sample, DeviceLink Link);

    private sealed class DeviceLink(int table, int row)
    {
        internal int Table { get; } = table;
        internal int Row { get; } = row;
        internal DeviceLinkProfile Profile { get; set; }
        internal DeviceOutage[] Outages { get; set; } = [];
        internal DeviceObservation? LastReading { get; private set; }

        internal void Observe(DeviceObservation observation)
        {
            if (LastReading is not DeviceObservation existing || existing.SimTimeSeconds <= observation.SimTimeSeconds)
            {
                LastReading = observation;
            }
        }

        internal long OnlineAt(long time)
        {
            foreach (DeviceOutage outage in Outages)
            {
                if (time < outage.StartSeconds)
                {
                    break;
                }

                time = Math.Max(time, outage.EndSeconds);
            }

            return time;
        }
    }
}
