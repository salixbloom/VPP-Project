namespace Sim.Core.Communications;

/// <summary>The shared binary encoding of device messages held by a checkpoint.</summary>
public static class DeviceCheckpoint
{
    /// <summary>Encoded size of a command.</summary>
    internal const int CommandBytes = 28;

    /// <summary>Encoded size of an acknowledgement.</summary>
    internal const int AckBytes = 25;

    /// <summary>Encoded size of a reading that is present, including its presence flag.</summary>
    internal const int ObservationBytes = 27;

    /// <summary>Writes a command queued at an engine or host boundary.</summary>
    public static void Write(BinaryWriter writer, DeviceCommand command)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Write(command.CommandId);
        writer.Write(command.DeviceId);
        writer.Write(command.StartTimeSeconds);
        writer.Write(command.DurationSeconds);
        writer.Write(command.SetpointKw);
    }

    /// <summary>Reads a pending command.</summary>
    public static DeviceCommand ReadCommand(BinaryReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return new(reader.ReadUInt64(), reader.ReadUInt32(), reader.ReadInt64(), reader.ReadUInt32(), reader.ReadSingle());
    }

    /// <summary>Writes a nullable reading, preserving its capture time and flags.</summary>
    public static void Write(BinaryWriter writer, DeviceObservation? observation)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Write(observation.HasValue);
        if (observation is DeviceObservation sample)
        {
            writer.Write(sample.DeviceId);
            writer.Write(sample.SimTimeSeconds);
            writer.Write(sample.PowerKw);
            writer.Write(sample.StateOfChargeFraction);
            writer.Write(sample.TemperatureC);
            writer.Write(sample.UnderDispatch);
            writer.Write(sample.IsHeartbeat);
        }
    }

    /// <summary>Reads a nullable device reading.</summary>
    public static DeviceObservation? ReadObservation(BinaryReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return reader.ReadBoolean()
            ? new DeviceObservation(reader.ReadUInt32(), reader.ReadInt64(), reader.ReadSingle(),
                reader.ReadSingle(), reader.ReadSingle(), reader.ReadBoolean(), reader.ReadBoolean())
            : null;
    }

    internal static void WriteAck(BinaryWriter writer, DeviceAcknowledgement ack)
    {
        writer.Write(ack.CommandId);
        writer.Write(ack.DeviceId);
        writer.Write(ack.SimTimeSeconds);
        writer.Write((byte)ack.Result);
        writer.Write(ack.AcceptedKw);
    }

    internal static DeviceAcknowledgement ReadAck(BinaryReader reader) =>
        new(reader.ReadUInt64(), reader.ReadUInt32(), reader.ReadInt64(),
            (DeviceCommandResult)reader.ReadByte(), reader.ReadSingle());
}
