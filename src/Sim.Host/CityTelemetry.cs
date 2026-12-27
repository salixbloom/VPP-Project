using Contracts;
using Contracts.V1;
using Google.Protobuf;
using Sim.Core.Cities;
using Sim.Core.Communications;
using Sim.Core.Engine;

namespace Sim.Host;

internal readonly record struct Publication(string Topic, IMessage Message);

/// <summary>Collects one simulated second of output from the completed city state.</summary>
internal sealed class CityTelemetry
{
    internal const uint MeterIntervalSeconds = 300;
    private const double KwhPerKwSecond = 1d / 3600d;
    private const int DevicesPerChunk = 4096;

    private readonly SimState _state;
    private readonly DeviceCommunications _communications;
    private readonly DeviceReport[] _devices;
    private readonly Dictionary<uint, uint> _deviceCircuits;
    private readonly double[] _importKwh;
    private readonly double[] _exportKwh;
    private readonly TelemetryBatch[] _telemetry;
    private readonly string[] _telemetryTopics;
    private readonly string[] _meterTopics;
    private readonly string[] _ackTopics;

    // Each chunk lists its devices with something to send in its own part of _due.
    private readonly int[] _due;
    private readonly int[] _dueCounts;
    private readonly ParallelOptions _parallel;
    private readonly Action<int> _findDue;

    internal CityTelemetry(SimState state, DeviceCommunications communications, int maxDegreeOfParallelism = -1)
    {
        _state = state;
        _communications = communications;
        _devices = CreateReports(state.City);
        _deviceCircuits = CreateDeviceCircuits(state.City);
        _importKwh = new double[state.City.HomeCount];
        _exportKwh = new double[state.City.HomeCount];
        _telemetry = new TelemetryBatch[state.City.CircuitCount];
        _telemetryTopics = CreateTopics(state.City.CircuitCount, Topics.Telemetry);
        _meterTopics = CreateTopics(state.City.CircuitCount, Topics.Meters);
        _ackTopics = CreateTopics(state.City.CircuitCount, Topics.Acks);
        _due = new int[_devices.Length];
        _dueCounts = new int[(_devices.Length + DevicesPerChunk - 1) / DevicesPerChunk];
        _parallel = new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism };
        _findDue = FindDue;
    }

    private bool _final;

    internal bool IsDeviceOnCircuit(uint deviceId, uint circuitId) =>
        _deviceCircuits.TryGetValue(deviceId, out uint registered) && registered == circuitId;

    /// <param name="output">Takes the messages of this tick.</param>
    /// <param name="final">Whether the run ends here. Every device then reports, so nothing is left waiting for it.</param>
    internal void Collect(List<Publication> output, bool final = false)
    {
        _final = final;
        long now = _state.SimTimeSeconds;
        for (int circuit = 0; circuit < _telemetry.Length; circuit++)
        {
            _telemetry[circuit] = new TelemetryBatch
            {
                CircuitId = (uint)circuit + 1,
                Sequence = (ulong)now,
                SimTimeSeconds = now,
            };
        }

        // Finding the few devices with something to send only reads, so it runs on several cores.
        // Sending changes the shared link, so it stays on one, in device order (decision 0089).
        if (_dueCounts.Length <= 1 || _parallel.MaxDegreeOfParallelism == 1)
        {
            for (int chunk = 0; chunk < _dueCounts.Length; chunk++)
            {
                FindDue(chunk);
            }
        }
        else
        {
            Parallel.For(0, _dueCounts.Length, _parallel, _findDue);
        }

        for (int chunk = 0; chunk < _dueCounts.Length; chunk++)
        {
            foreach (int device in _due.AsSpan(chunk * DevicesPerChunk, _dueCounts[chunk]))
            {
                Report(ref _devices[device]);
            }
        }

        while (_communications.TryReadAcknowledgement(out DeviceAcknowledgement acknowledgement))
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

        AccumulateMeters(_state.HomeNetKw);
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

    private void FindDue(int chunk)
    {
        int start = chunk * DevicesPerChunk;
        int end = Math.Min(start + DevicesPerChunk, _devices.Length);
        int count = 0;
        for (int device = start; device < end; device++)
        {
            ref readonly DeviceReport report = ref _devices[device];
            if (_final || report.Policy.ShouldReport(_communications.SampleReading(report.Table, report.Row), report.LastSent, out _)
                || _communications.LastDeliveredSeconds(report.Table, report.Row) > report.LastPublished)
            {
                _due[start + count++] = device;
            }
        }

        _dueCounts[chunk] = count;
    }

    private void Report(ref DeviceReport report)
    {
        DeviceObservation sample = _communications.SampleReading(report.Table, report.Row);
        bool changed = report.Policy.ShouldReport(sample, report.LastSent, out bool heartbeat);
        heartbeat |= !changed;
        if ((changed || _final)
            && _communications.TrySendReading(sample with { IsHeartbeat = heartbeat }))
        {
            report.LastSent = sample;
        }

        if (_communications.GetReading(sample.DeviceId, long.MaxValue, out DeviceObservation delivered) != DeviceReadingStatus.Missing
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
        RegionRange homes = _state.City.CircuitRanges[circuit];
        for (int home = homes.Start; home < homes.End; home++)
        {
            batch.Intervals.Add(new MeterInterval
            {
                HomeId = _state.City.HomeIds[home],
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
        for (int tableIndex = 0; tableIndex < city.Devices.Count; tableIndex++)
        {
            DeviceTable table = city.Devices[tableIndex];
            TelemetryPolicy policy = TelemetryPolicy.For(table.Kind);
            for (int row = 0; row < table.Count; row++)
            {
                reports[index++] = new DeviceReport
                {
                    Table = tableIndex,
                    Row = row,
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
        internal int Table { get; init; }
        internal int Row { get; init; }
        internal int CircuitIndex { get; init; }
        internal TelemetryPolicy Policy { get; init; }
        internal DeviceObservation? LastSent { get; set; }
        internal long LastPublished { get; set; }
    }
}
