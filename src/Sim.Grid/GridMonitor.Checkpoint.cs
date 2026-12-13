using Sim.Core.Engine;

namespace Sim.Grid;

public sealed partial class GridMonitor
{
    /// <summary>Writes grid counters and the latest transitions at a completed step.</summary>
    public void WriteCheckpoint(BinaryWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Write(_lastStepEnd.HasValue);
        if (_lastStepEnd is long end)
        {
            writer.Write(end);
        }

        WriteLoading(writer, _transformers);
        WriteLoading(writer, _circuits);
        WriteLoading(writer, _substations);
        writer.Write(_transitionCount);
        foreach (GridTransition transition in Transitions)
        {
            writer.Write(transition.CircuitId);
            writer.Write(transition.SimTimeSeconds);
            WriteLoading(writer, transition.Loading);
        }
    }

    /// <summary>Restores a validated checkpoint for the same rated grid.</summary>
    public void ReadCheckpoint(BinaryReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        _lastStepEnd = reader.ReadBoolean() ? reader.ReadInt64() : null;
        ReadLoading(reader, _transformers);
        ReadLoading(reader, _circuits);
        ReadLoading(reader, _substations);
        _transitionCount = CheckpointColumns.ReadCount(reader, 25);
        if (_transitionCount > _transitions.Length)
        {
            throw new InvalidDataException("Too many grid transitions in the checkpoint.");
        }

        for (int i = 0; i < _transitionCount; i++)
        {
            _transitions[i] = new(reader.ReadUInt32(), reader.ReadInt64(), ReadLoading(reader));
        }
    }

    private static void WriteLoading(BinaryWriter writer, ReadOnlySpan<GridLoading> cells)
    {
        foreach (GridLoading cell in cells)
        {
            WriteLoading(writer, cell);
        }
    }

    private static void WriteLoading(BinaryWriter writer, GridLoading cell)
    {
        writer.Write(cell.LoadingFraction);
        writer.Write(cell.OverloadSeconds);
        writer.Write(cell.Overloaded);
    }

    private static void ReadLoading(BinaryReader reader, GridLoading[] cells)
    {
        for (int index = 0; index < cells.Length; index++)
        {
            cells[index] = ReadLoading(reader);
        }
    }

    private static GridLoading ReadLoading(BinaryReader reader) =>
        new(reader.ReadSingle(), reader.ReadInt64(), reader.ReadBoolean());
}
