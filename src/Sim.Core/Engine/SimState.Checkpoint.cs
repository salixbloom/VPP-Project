namespace Sim.Core.Engine;

public sealed partial class SimState
{
    internal ulong CheckpointRevision { get; private set; }

    /// <summary>Writes the mutable state for a completed step. City data are supplied separately.</summary>
    public void WriteCheckpoint(BinaryWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Write(SimTimeSeconds);
        writer.Write(OutdoorC);
        writer.Write(IrradianceWPerM2);
        CheckpointColumns.Write<float>(writer, _homeNetKw);
        CheckpointColumns.Write<float>(writer, _homeIndoorC);
        CheckpointColumns.Write<Thermal.HvacMode>(writer, _homeHvacMode);
        CheckpointColumns.Write<double>(writer, _transformerNetKw);
        CheckpointColumns.Write<double>(writer, _circuitNetKw);
        CheckpointColumns.Write<double>(writer, _substationNetKw);
        foreach (DeviceState device in _devices)
        {
            CheckpointColumns.Write(writer, device.PowerKw);
            CheckpointColumns.Write(writer, device.StateOfChargeFraction);
            CheckpointColumns.Write(writer, device.TemperatureC);
            CheckpointColumns.Write(writer, device.Heating);
            CheckpointColumns.Write(writer, device.RemainingNeedKwh);
        }
    }

    /// <summary>Restores a validated checkpoint into state for the identical city.</summary>
    public void ReadCheckpoint(BinaryReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        SimTimeSeconds = reader.ReadInt64();
        if (SimTimeSeconds < 0)
        {
            throw new InvalidDataException("Invalid checkpoint simulation time.");
        }

        OutdoorC = reader.ReadSingle();
        IrradianceWPerM2 = reader.ReadSingle();
        CheckpointColumns.Read(reader, _homeNetKw.AsSpan());
        CheckpointColumns.Read(reader, _homeIndoorC.AsSpan());
        CheckpointColumns.Read(reader, _homeHvacMode.AsSpan());
        CheckpointColumns.Read(reader, _transformerNetKw.AsSpan());
        CheckpointColumns.Read(reader, _circuitNetKw.AsSpan());
        CheckpointColumns.Read(reader, _substationNetKw.AsSpan());
        foreach (DeviceState device in _devices)
        {
            CheckpointColumns.Read(reader, device.PowerKwWritable.AsSpan());
            CheckpointColumns.Read(reader, device.StateOfChargeFractionWritable.AsSpan());
            CheckpointColumns.Read(reader, device.TemperatureCWritable.AsSpan());
            CheckpointColumns.Read(reader, device.HeatingWritable.AsSpan());
            CheckpointColumns.Read(reader, device.RemainingNeedKwhWritable.AsSpan());
        }

        CheckpointRevision++;
    }
}
