using Contracts;
using Contracts.V1;
using Google.Protobuf;
using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Engine;

namespace Sim.Host;

internal readonly record struct Publication(string Topic, IMessage Message);

/// <summary>Collects one simulated second of output from the completed city state.</summary>
internal sealed class CityTelemetry(SimState state, DeviceCommunications communications)
{
    internal const uint MeterIntervalSeconds = 300;
    private const double KwhPerKwSecond = 1d / 3600d;

    private readonly DeviceReport[] _devices = CreateReports(state.City);
    private readonly Dictionary<uint, uint> _deviceCircuits = CreateDeviceCircuits(state.City);
    private readonly double[] _importKwh = new double[state.City.HomeCount];
    private readonly double[] _exportKwh = new double[state.City.HomeCount];
    private readonly TelemetryBatch[] _telemetry = new TelemetryBatch[state.City.CircuitCount];
    private readonly string[] _telemetryTopics = CreateTopics(state.City.CircuitCount, Topics.Telemetry);
    private readonly string[] _meterTopics = CreateTopics(state.City.CircuitCount, Topics.Meters);
    private readonly string[] _ackTopics = CreateTopics(state.City.CircuitCount, Topics.Acks);

    internal bool IsDeviceOnCircuit(uint deviceId, uint circuitId) =>
        _deviceCircuits.TryGetValue(deviceId, out uint registered) && registered == circuitId;

    internal void Collect(List<Publication> output)
    {
        long now = state.SimTimeSeconds;
        for (int circuit = 0; circuit < _telemetry.Length; circuit++)
        {
            _telemetry[circuit] = new TelemetryBatch
            {
                CircuitId = (uint)circuit + 1,
                Sequence = (ulong)now,
                SimTimeSeconds = now,
            };
        }

        foreach (ref DeviceReport report in _devices.AsSpan())
        {
            DeviceObservation sample = communications.SampleReading(report.Id);
            if (report.Policy.ShouldReport(sample, report.LastSent, out bool heartbeat)
                && communications.TrySendReading(sample with { IsHeartbeat = heartbeat }))
            {
                report.LastSent = sample;
            }

            if (communications.GetReading(report.Id, long.MaxValue, out DeviceObservation delivered) != DeviceReadingStatus.Missing
                && delivered.SimTimeSeconds > report.LastPublished)
            {
                _telemetry[report.CircuitIndex].Readings.Add(new DeviceReading
                {
                    DeviceId = delivered.DeviceId,
                    SimTimeSeconds = delivered.SimTimeSeconds,
                    PowerKw = delivered.PowerKw,
                    StateOfChargeFraction = delivered.StateOfChargeFraction,
                    TemperatureC = delivered.TemperatureC,
                    IsHeartbeat = delivered.IsHeartbeat,
                    UnderDispatch = delivered.UnderDispatch,
                });
                report.LastPublished = delivered.SimTimeSeconds;
            }
        }

        while (communications.TryReadAcknowledgement(out DeviceAcknowledgement acknowledgement))
        {
            output.Add(new Publication(_ackTopics[_deviceCircuits[acknowledgement.DeviceId] - 1], new DispatchAck
            {
                CommandId = acknowledgement.CommandId,
                DeviceId = acknowledgement.DeviceId,
                SimTimeSeconds = acknowledgement.SimTimeSeconds,
                Result = acknowledgement.Result switch
                {
                    DeviceCommandResult.Accepted => DispatchResult.Accepted,
                    DeviceCommandResult.Partial => DispatchResult.Partial,
                    DeviceCommandResult.RejectedNotEnrolled => DispatchResult.RejectedNotEnrolled,
                    DeviceCommandResult.RejectedStateOfCharge => DispatchResult.RejectedStateOfCharge,
                    DeviceCommandResult.RejectedEventLimit => DispatchResult.RejectedEventLimit,
                    _ => throw new InvalidOperationException("Unexpected dispatch decision."),
                },
                AcceptedKw = acknowledgement.AcceptedKw,
            }));
        }

        AccumulateMeters(state.HomeNetKw);
        for (int circuit = 0; circuit < _telemetry.Length; circuit++)
        {
            output.Add(new Publication(_telemetryTopics[circuit], _telemetry[circuit]));
        }

        if (now % MeterIntervalSeconds == 0)
        {
            for (int circuit = 0; circuit < _telemetry.Length; circuit++)
            {
                output.Add(new Publication(_meterTopics[circuit], CloseMeterBatch(circuit, now)));
            }
        }
    }

    internal void WriteCheckpoint(BinaryWriter writer)
    {
        CheckpointColumns.Write<double>(writer, _importKwh);
        CheckpointColumns.Write<double>(writer, _exportKwh);
        foreach (DeviceReport report in _devices)
        {
            DeviceCheckpoint.Write(writer, report.LastSent);
            writer.Write(report.LastPublished);
        }
    }

    internal void ReadCheckpoint(BinaryReader reader)
    {
        CheckpointColumns.Read(reader, _importKwh.AsSpan());
        CheckpointColumns.Read(reader, _exportKwh.AsSpan());
        foreach (ref DeviceReport report in _devices.AsSpan())
        {
            report.LastSent = DeviceCheckpoint.ReadObservation(reader);
            report.LastPublished = reader.ReadInt64();
        }
    }

    private void AccumulateMeters(ReadOnlySpan<float> load)
    {
        for (int home = 0; home < load.Length; home++)
        {
            float powerKw = load[home];
            if (powerKw > 0)
            {
                _importKwh[home] += powerKw * KwhPerKwSecond;
            }
            else
            {
                _exportKwh[home] += -powerKw * KwhPerKwSecond;
            }
        }
    }

    private MeterBatch CloseMeterBatch(int circuit, long now)
    {
        MeterBatch batch = new()
        {
            CircuitId = (uint)circuit + 1,
            Sequence = (ulong)(now / MeterIntervalSeconds),
            SimTimeSeconds = now,
        };
        RegionRange homes = state.City.CircuitRanges[circuit];
        for (int home = homes.Start; home < homes.End; home++)
        {
            batch.Intervals.Add(new MeterInterval
            {
                HomeId = state.City.HomeIds[home],
                IntervalStartSeconds = now - MeterIntervalSeconds,
                IntervalDurationSeconds = MeterIntervalSeconds,
                ImportKwh = _importKwh[home],
                ExportKwh = _exportKwh[home],
            });
            _importKwh[home] = 0;
            _exportKwh[home] = 0;
        }

        return batch;
    }

    private static string[] CreateTopics(int count, Func<uint, string> topic)
    {
        string[] topics = new string[count];
        for (int circuit = 0; circuit < count; circuit++)
        {
            topics[circuit] = topic((uint)circuit + 1);
        }

        return topics;
    }

    private static Dictionary<uint, uint> CreateDeviceCircuits(City city)
    {
        Dictionary<uint, uint> circuits = new(city.DeviceCount);
        foreach (DeviceTable table in city.Devices)
        {
            for (int row = 0; row < table.Count; row++)
            {
                circuits.Add(table.DeviceIds[row], (uint)city.HomeCircuitIndex[table.HomeIndices[row]] + 1);
            }
        }

        return circuits;
    }

    private static DeviceReport[] CreateReports(City city)
    {
        DeviceReport[] reports = new DeviceReport[city.DeviceCount];
        int index = 0;
        foreach (DeviceTable table in city.Devices)
        {
            TelemetryPolicy policy = TelemetryPolicy.For(table.Kind);
            for (int row = 0; row < table.Count; row++)
            {
                reports[index++] = new DeviceReport
                {
                    Id = table.DeviceIds[row],
                    CircuitIndex = city.HomeCircuitIndex[table.HomeIndices[row]],
                    Policy = policy,
                    LastPublished = -1,
                };
            }
        }

        return reports;
    }

    private struct DeviceReport
    {
        internal uint Id { get; init; }
        internal int CircuitIndex { get; init; }
        internal TelemetryPolicy Policy { get; init; }
        internal DeviceObservation? LastSent { get; set; }
        internal long LastPublished { get; set; }
    }
}
