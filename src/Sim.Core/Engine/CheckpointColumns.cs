using System.Runtime.InteropServices;

namespace Sim.Core.Engine;

/// <summary>Binary checkpoint columns shared by the simulation and the host.</summary>
public static class CheckpointColumns
{
    /// <summary>Writes a fixed-size primitive column in little-endian order.</summary>
    public static void Write<T>(BinaryWriter writer, ReadOnlySpan<T> column) where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(writer);
        EnsureLittleEndian();
        writer.Write(MemoryMarshal.AsBytes(column));
    }

    /// <summary>Fills a preallocated column from a previously validated checkpoint.</summary>
    public static void Read<T>(BinaryReader reader, Span<T> column) where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(reader);
        EnsureLittleEndian();
        reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(column));
    }

    /// <summary>Reads a count bounded by the remaining bytes in a seekable snapshot.</summary>
    public static int ReadCount(BinaryReader reader, int minimumBytesPerItem)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumBytesPerItem);

        int count = reader.ReadInt32();
        Stream stream = reader.BaseStream;
        if (count < 0 || (long)count * minimumBytesPerItem > stream.Length - stream.Position)
        {
            throw new InvalidDataException("Invalid checkpoint item count.");
        }

        return count;
    }

    private static void EnsureLittleEndian()
    {
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("Checkpoints require a little-endian host.");
        }
    }
}
