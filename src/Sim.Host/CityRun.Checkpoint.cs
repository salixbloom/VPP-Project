using System.Security.Cryptography;
using Contracts;
using Contracts.V1;
using Google.Protobuf;
using Sim.Core.Communications;
using Sim.Core.Engine;
using Sim.Weather;

namespace Sim.Host;

internal sealed partial class CityRun
{
    /// <summary>The size of one command as <see cref="DeviceCheckpoint"/> writes it.</summary>
    private const int CommandBytes = 28;

    internal void SaveCheckpoint(string path)
    {
        ScenarioDefinition scenario = _scenario ?? throw new InvalidOperationException("Checkpoints require a scenario.");
        ScenarioSnapshot.Write(path, writer =>
        {
            writer.Write(_worldIdentity ??= scenario.WorldIdentity());
            writer.Write(scenario.EventHistory(State.SimTimeSeconds));
            State.WriteCheckpoint(writer);
            _communications.WriteCheckpoint(writer);
            _grid?.WriteCheckpoint(writer);
            _telemetry.WriteCheckpoint(writer);

            // Snapshot the ingress queue at a single point. Commands received after this
            // snapshot can be replayed by the caller, just like later MQTT traffic.
            DeviceCommand[] incoming = _incoming.ToArray();
            writer.Write(incoming.Length);
            foreach (DeviceCommand command in incoming)
            {
                DeviceCheckpoint.Write(writer, command);
            }

            WriteOutbox(writer);
            writer.Write(_interactiveWeather?.StartSeconds ?? -1);
            writer.Write(_interactiveWeather?.EndSeconds ?? -1);
            writer.Write(_interactiveWeather?.DeltaC ?? 0);
            writer.Write(_interactiveWeather?.SolarMultiplier ?? 1);
            IReadOnlyList<SkyChange> skies = _interactiveWeather?.SkyChanges ?? [];
            writer.Write(skies.Count);
            foreach (SkyChange change in skies)
            {
                writer.Write(change.AtSeconds);
                writer.Write((int)change.Kind);
            }

            _cuts?.WriteCheckpoint(writer);
        });
    }

    private void RestoreCheckpoint(string path)
    {
        ScenarioDefinition scenario = _scenario!;
        ScenarioSnapshot.Read(path, (reader, version) =>
        {
            CheckIdentity(reader, _worldIdentity ??= scenario.WorldIdentity(),
                "The checkpoint uses a different city, grid, epoch, seed, baseline weather, initial battery charge, or frequency gain.");
            byte[] history = reader.ReadBytes(SHA256.HashSizeInBytes);
            State.ReadCheckpoint(reader);
            if (State.SimTimeSeconds > scenario.File.DurationSeconds)
            {
                throw new InvalidDataException("The checkpoint is later than the scenario duration.");
            }

            if (!history.AsSpan().SequenceEqual(scenario.EventHistory(State.SimTimeSeconds)))
            {
                throw new InvalidDataException("A branch may only change script events at or after the checkpoint time.");
            }

            _nextScriptedCommand = ScenarioDefinition.CountBefore(scenario.Dispatch,
                command => command.StartTimeSeconds >= State.SimTimeSeconds);

            _communications.ReadCheckpoint(reader);
            foreach (DeviceCommand command in scenario.Dispatch.AsSpan(_nextScriptedCommand))
            {
                if (_communications.TracksCommand(command.CommandId))
                {
                    throw ScriptIdCollision(command.CommandId);
                }
            }

            _grid?.ReadCheckpoint(reader);
            _telemetry.ReadCheckpoint(reader);
            int incoming = CheckpointColumns.ReadCount(reader, CommandBytes);
            for (int index = 0; index < incoming; index++)
            {
                DeviceCommand command = DeviceCheckpoint.ReadCommand(reader);
                if (_scriptedCommandIds.Contains(command.CommandId))
                {
                    throw ScriptIdCollision(command.CommandId);
                }

                _incoming.Enqueue(command);
            }

            ReadOutbox(reader, scenario);
            if (version >= 2)
            {
                long start = reader.ReadInt64();
                long end = reader.ReadInt64();
                float delta = version >= 3 ? reader.ReadSingle() : 8;
                float solar = version >= 3 ? reader.ReadSingle() : 1;
                _interactiveWeather!.Restore(start, end, delta, solar);
            }

            if (version >= 4)
            {
                int skies = CheckpointColumns.ReadCount(reader, sizeof(long) + sizeof(int));
                for (int index = 0; index < skies; index++)
                {
                    SkyChange change = new(reader.ReadInt64(), (SkyKind)reader.ReadInt32());
                    if (change.AtSeconds < 0 || change.AtSeconds > State.SimTimeSeconds
                        || !Enum.IsDefined(change.Kind) || Sky is null)
                    {
                        throw new InvalidDataException("Invalid sky change in checkpoint.");
                    }

                    _interactiveWeather!.ChangeSky(change);
                }
            }

            // The identity check above already refused a checkpoint made without power cuts.
            _cuts?.ReadCheckpoint(reader);
        });
    }

    private static InvalidDataException ScriptIdCollision(ulong id) =>
        new($"The checkpoint already uses scripted command ID {id} for live dispatch.");

    private void WriteOutbox(BinaryWriter writer)
    {
        bool pending = _next < _outbox.Count;
        writer.Write(pending);
        if (!pending)
        {
            return;
        }

        writer.Write(_next);
        CheckpointColumns.Write<bool>(writer, _confirmedTelemetry);
        writer.Write(_outbox.Count);
        foreach (Publication publication in _outbox)
        {
            writer.Write(publication.Topic);
            byte[] payload = publication.Message.ToByteArray();
            writer.Write(payload.Length);
            writer.Write(payload);
        }
    }

    private void ReadOutbox(BinaryReader reader, ScenarioDefinition scenario)
    {
        if (!reader.ReadBoolean())
        {
            return;
        }

        _next = reader.ReadInt32();
        CheckpointColumns.Read(reader, _confirmedTelemetry.AsSpan());
        int count = CheckpointColumns.ReadCount(reader, 5);
        if (_next < 0 || _next >= count)
        {
            throw new InvalidDataException("The checkpoint has an invalid publication cursor.");
        }

        int pending = 0;
        for (int index = 0; index < count; index++)
        {
            string topic = reader.ReadString();
            int length = CheckpointColumns.ReadCount(reader, 1);
            byte[] payload = reader.ReadBytes(length);
            if (!Topics.TryParse(topic, out TopicKind kind, out uint circuit) || circuit > _confirmedTelemetry.Length)
            {
                throw new InvalidDataException("The checkpoint has an invalid publication topic.");
            }

            IMessage message = kind switch
            {
                TopicKind.Acks => DispatchAck.Parser.ParseFrom(payload),
                TopicKind.Clock => scenario.ClockAt(State.SimTimeSeconds),
                TopicKind.Constraints => GridConstraint.Parser.ParseFrom(payload),
                TopicKind.Meters => MeterBatch.Parser.ParseFrom(payload),
                TopicKind.Telemetry => ReadTelemetry(payload, circuit),
                _ => throw new InvalidDataException("The checkpoint contains an unsupported publication."),
            };
            _outbox.Add(new Publication(topic, message));
            if (index >= _next && (kind != TopicKind.Telemetry || !_confirmedTelemetry[circuit - 1]))
            {
                pending++;
            }
        }

        _lag.Seal(pending);
    }

    private static TelemetryBatch ReadTelemetry(byte[] payload, uint circuit)
    {
        TelemetryBatch batch = TelemetryBatch.Parser.ParseFrom(payload);
        if (circuit == 0 || batch.CircuitId != circuit)
        {
            throw new InvalidDataException("The checkpoint contains a mismatched telemetry batch.");
        }

        return batch;
    }

    private static void CheckIdentity(BinaryReader reader, byte[] expected, string message)
    {
        if (!reader.ReadBytes(expected.Length).AsSpan().SequenceEqual(expected))
        {
            throw new InvalidDataException(message);
        }
    }
}
