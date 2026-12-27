using Sim.Core.Cities;
using Sim.Core.Engine;

namespace Sim.Core.Communications;

public sealed partial class DeviceCommunications
{
    /// <summary>Writes link state, transmissions, deduplication history and battery dispatch.</summary>
    public void WriteCheckpoint(BinaryWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Write(_seed);
        writer.Write(HasDispatch);
        writer.Write(_readingSequence);
        foreach (DeviceTable table in State.City.Devices)
        {
            foreach (uint id in table.DeviceIds)
            {
                DeviceLink link = _links[id];
                WriteProfile(writer, link);
                DeviceCheckpoint.Write(writer, link.LastReading);
                if (table.Kind == DeviceKind.Battery)
                {
                    _batteries[link.Table][link.Row].WriteCheckpoint(writer);
                }
            }
        }

        writer.Write(_pendingOrDeliveredCommands.Count);
        foreach (ulong id in _pendingOrDeliveredCommands.Order())
        {
            writer.Write(id);
        }

        writer.Write(_commands.Count);
        foreach (var (frame, time) in _commands.UnorderedItems.OrderBy(item => item.Priority))
        {
            writer.Write(time.Due);
            DeviceCheckpoint.Write(writer, frame.Command);
            writer.Write(frame.Arrived);
        }

        writer.Write(_acks.Count);
        foreach (var (frame, time) in _acks.UnorderedItems.OrderBy(item => item.Priority))
        {
            writer.Write(time.Due);
            DeviceCheckpoint.WriteAck(writer, frame.Acknowledgement);
            writer.Write(frame.InFlight);
        }

        writer.Write(_readings.Count);
        foreach (var (frame, time) in _readings.UnorderedItems.OrderBy(item => item.Priority))
        {
            writer.Write(time.Due);
            writer.Write(time.Sequence);
            DeviceCheckpoint.Write(writer, frame.Sample);
        }

        writer.Write(_deliveredAcks.Count);
        foreach (DeviceAcknowledgement ack in _deliveredAcks)
        {
            DeviceCheckpoint.WriteAck(writer, ack);
        }
    }

    /// <summary>Restores a validated checkpoint into a fresh link for the same city and seed.</summary>
    public void ReadCheckpoint(BinaryReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (reader.ReadUInt64() != _seed)
        {
            throw new InvalidDataException("The checkpoint device seed differs from the scenario.");
        }

        HasDispatch = reader.ReadBoolean();
        _readingSequence = reader.ReadUInt64();
        foreach (DeviceTable table in State.City.Devices)
        {
            foreach (uint id in table.DeviceIds)
            {
                ReadProfile(reader, id);
                DeviceLink link = _links[id];
                if (DeviceCheckpoint.ReadObservation(reader) is DeviceObservation last)
                {
                    link.Observe(last);
                }

                if (table.Kind == DeviceKind.Battery)
                {
                    _batteries[link.Table][link.Row] = BatteryDispatch.ReadCheckpoint(reader);
                }
            }
        }

        int commandIds = CheckpointColumns.ReadCount(reader, sizeof(ulong));
        for (int i = 0; i < commandIds; i++)
        {
            _pendingOrDeliveredCommands.Add(reader.ReadUInt64());
        }

        int commands = CheckpointColumns.ReadCount(reader, sizeof(long) + DeviceCheckpoint.CommandBytes + sizeof(bool));
        for (int i = 0; i < commands; i++)
        {
            long due = reader.ReadInt64();
            DeviceCommand command = DeviceCheckpoint.ReadCommand(reader);
            _commands.Enqueue(new(command, FindDevice(command.DeviceId), reader.ReadBoolean()), (due, command.CommandId));
        }

        int acks = CheckpointColumns.ReadCount(reader, sizeof(long) + DeviceCheckpoint.AckBytes + sizeof(bool));
        for (int i = 0; i < acks; i++)
        {
            long due = reader.ReadInt64();
            DeviceAcknowledgement ack = DeviceCheckpoint.ReadAck(reader);
            _acks.Enqueue(new(ack, FindDevice(ack.DeviceId), reader.ReadBoolean()), (due, ack.CommandId));
        }

        int readings = CheckpointColumns.ReadCount(reader, sizeof(long) + sizeof(ulong) + DeviceCheckpoint.ObservationBytes);
        for (int i = 0; i < readings; i++)
        {
            long due = reader.ReadInt64();
            ulong sequence = reader.ReadUInt64();
            DeviceObservation reading = DeviceCheckpoint.ReadObservation(reader)
                ?? throw new InvalidDataException("A pending checkpoint reading is missing.");
            _readings.Enqueue(new(reading, FindDevice(reading.DeviceId)), (due, sequence));
        }

        int delivered = CheckpointColumns.ReadCount(reader, DeviceCheckpoint.AckBytes);
        for (int i = 0; i < delivered; i++)
        {
            _deliveredAcks.Enqueue(DeviceCheckpoint.ReadAck(reader));
        }

        ReserveAcknowledgements();
    }

    private static void WriteProfile(BinaryWriter writer, DeviceLink link)
    {
        DeviceLinkProfile profile = link.Profile;
        bool configured = profile != default || link.Outages.Length != 0;
        writer.Write(configured);
        if (!configured)
        {
            return;
        }

        writer.Write(profile.MinimumLatencySeconds);
        writer.Write(profile.MaximumLatencySeconds);
        writer.Write(profile.DropProbability);
        writer.Write(profile.AcknowledgementDelaySeconds);
        writer.Write(profile.RampKwPerSecond);
        writer.Write(profile.MinimumDischargeFraction);
        writer.Write(link.Outages.Length);
        foreach (DeviceOutage outage in link.Outages)
        {
            writer.Write(outage.StartSeconds);
            writer.Write(outage.EndSeconds);
        }
    }

    private void ReadProfile(BinaryReader reader, uint id)
    {
        if (!reader.ReadBoolean())
        {
            return;
        }

        DeviceLinkProfile profile = new(reader.ReadInt32(), reader.ReadInt32(), reader.ReadDouble(),
            reader.ReadInt32(), reader.ReadSingle(), reader.ReadSingle());
        DeviceOutage[] outages = new DeviceOutage[CheckpointColumns.ReadCount(reader, 2 * sizeof(long))];
        for (int i = 0; i < outages.Length; i++)
        {
            outages[i] = new DeviceOutage(reader.ReadInt64(), reader.ReadInt64());
        }

        ConfigureDevice(id, profile, outages);
    }
}
