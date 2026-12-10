using System.Buffers.Binary;

namespace Sim.Core.Cities;

/// <summary>
/// The versioned binary city file (<c>PLAN.md</c> 1.1: "versioned binary city file format that loads
/// directly into arrays").
/// <para>
/// Binary and not JSON because of what 1.1 asks of it. "Loads directly into arrays" means the column
/// layout on disk matches the layout in memory, so loading is a sized read per column rather than a
/// parse plus a transpose - at 1,000,000 homes that is the difference between milliseconds and
/// seconds. "Same parameters and seed produce a byte-identical file" is also far easier to honour in
/// a fixed binary layout than in a text format, where number formatting and key order each
/// introduce a way for two equivalent files to differ.
/// </para>
/// <para>
/// <b>Everything is little-endian regardless of host.</b> A city file written on one machine must
/// load on another and hash the same, so the format cannot inherit the host's byte order. Every
/// read and write goes through <see cref="BinaryPrimitives"/> for that reason; <c>BitConverter</c>
/// would silently be host-ordered.
/// </para>
/// </summary>
public static class CityFile
{
    /// <summary>
    /// Magic bytes, "SPOKVPPC" - Spokane VPP City. Checked before the version so that a file which
    /// is not a city file at all says so, rather than reporting an absurd version number.
    /// </summary>
    private static ReadOnlySpan<byte> Magic => "SPOKVPPC"u8;

    /// <summary>
    /// The format version. <b>Increment on any layout change</b>, and expect stored cities and
    /// golden files to need regenerating when you do.
    /// <para>
    /// There is deliberately no backward-compatible reader: <c>PLAN.md</c> 1.1 asks that "loading a
    /// file with the wrong version fails with a clear error", not that old files keep working. A
    /// city is cheap to regenerate from its parameters and seed, so silently reading a stale layout
    /// would trade a loud failure for a quiet wrong answer.
    /// </para>
    /// </summary>
    public const int CurrentVersion = 1;

    /// <summary>Writes a city. The bytes are fully determined by the city's contents.</summary>
    /// <param name="stream">Destination, written from the current position.</param>
    /// <param name="city">The city to write.</param>
    public static void Write(Stream stream, City city)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(city);

        stream.Write(Magic);
        WriteInt32(stream, CurrentVersion);

        // Counts first, so the reader can allocate each column exactly once at its final size
        // rather than growing buffers.
        WriteInt32(stream, city.HomeCount);
        WriteInt32(stream, city.TransformerCount);
        WriteInt32(stream, city.CircuitCount);
        WriteInt32(stream, city.SubstationCount);
        WriteInt32(stream, city.Devices.Count);

        WriteUInt32Array(stream, city.HomeIds);
        WriteInt32Array(stream, city.HomeTransformerIndex);
        WriteInt32Array(stream, city.HomeCircuitIndex);
        WriteInt32Array(stream, city.TransformerCircuitIndex);
        WriteInt32Array(stream, city.CircuitSubstationIndex);
        WriteRangeArray(stream, city.CircuitRanges);
        WriteRangeArray(stream, city.TransformerRanges);

        for (int i = 0; i < city.Devices.Count; i++)
        {
            DeviceTable table = city.Devices[i];

            WriteInt32(stream, (int)table.Kind);
            WriteInt32(stream, table.Count);
            WriteUInt32Array(stream, table.DeviceIds);
            WriteInt32Array(stream, table.HomeIndices);
            WriteSingleArray(stream, table.MaxChargeKw);
            WriteSingleArray(stream, table.MaxDischargeKw);
            WriteDoubleArray(stream, table.CapacityKwh);
            WriteBoolArray(stream, table.Enrolled);
        }
    }

    /// <summary>Reads a city written by <see cref="Write"/>.</summary>
    /// <param name="stream">Source, read from the current position.</param>
    /// <exception cref="CityFileFormatException">
    /// The magic bytes, version, or structure is wrong, or the stream ends early.
    /// </exception>
    public static City Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Span<byte> magic = stackalloc byte[Magic.Length];
        ReadExactly(stream, magic, "magic bytes");

        if (!magic.SequenceEqual(Magic))
        {
            throw new CityFileFormatException(
                "This is not a city file: the magic bytes are wrong. Expected " +
                $"'{System.Text.Encoding.ASCII.GetString(Magic)}'.");
        }

        int version = ReadInt32(stream, "version");
        if (version != CurrentVersion)
        {
            throw new CityFileFormatException(
                $"City file version {version} cannot be read; this build writes and reads version " +
                $"{CurrentVersion}. Regenerate the city from its parameters and seed - there is no " +
                "backward-compatible reader by design, because loading a stale layout would be a " +
                "quiet wrong answer rather than a loud failure.");
        }

        int homeCount = ReadCount(stream, "home count");
        int transformerCount = ReadCount(stream, "transformer count");
        int circuitCount = ReadCount(stream, "circuit count");
        int substationCount = ReadCount(stream, "substation count");
        int tableCount = ReadCount(stream, "device table count");

        uint[] homeIds = ReadUInt32Array(stream, homeCount, "home ids");
        int[] homeTransformerIndex = ReadInt32Array(stream, homeCount, "home transformer index");
        int[] homeCircuitIndex = ReadInt32Array(stream, homeCount, "home circuit index");
        int[] transformerCircuitIndex =
            ReadInt32Array(stream, transformerCount, "transformer circuit index");
        int[] circuitSubstationIndex =
            ReadInt32Array(stream, circuitCount, "circuit substation index");
        RegionRange[] circuitRanges = ReadRangeArray(stream, circuitCount, "circuit ranges");
        RegionRange[] transformerRanges =
            ReadRangeArray(stream, transformerCount, "transformer ranges");

        DeviceTable[] devices = new DeviceTable[tableCount];
        for (int i = 0; i < tableCount; i++)
        {
            int kindValue = ReadInt32(stream, "device kind");
            if (!Enum.IsDefined(typeof(DeviceKind), kindValue))
            {
                // A kind this build does not know means the file was written by a different
                // version of the model. Failing here beats carrying an unknown device through the
                // engine, where it would be silently ignored by every kernel.
                throw new CityFileFormatException(
                    $"Device table {i} has unknown device kind {kindValue}.");
            }

            int count = ReadCount(stream, $"device table {i} count");

            devices[i] = new DeviceTable(
                (DeviceKind)kindValue,
                ReadUInt32Array(stream, count, $"device table {i} ids"),
                ReadInt32Array(stream, count, $"device table {i} home indices"),
                ReadSingleArray(stream, count, $"device table {i} max charge"),
                ReadSingleArray(stream, count, $"device table {i} max discharge"),
                ReadDoubleArray(stream, count, $"device table {i} capacity"),
                ReadBoolArray(stream, count, $"device table {i} enrolled"));
        }

        return new City(
            homeIds,
            homeTransformerIndex,
            homeCircuitIndex,
            transformerCircuitIndex,
            circuitSubstationIndex,
            circuitRanges,
            transformerRanges,
            devices,
            substationCount);
    }

    /// <summary>Writes a city to a file, replacing any existing one.</summary>
    /// <param name="path">Destination path.</param>
    /// <param name="city">The city to write.</param>
    public static void WriteFile(string path, City city)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using FileStream stream = File.Create(path);
        Write(stream, city);
    }

    /// <summary>Reads a city from a file.</summary>
    /// <param name="path">Source path.</param>
    public static City ReadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using FileStream stream = File.OpenRead(path);
        return Read(stream);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteUInt32Array(Stream stream, ReadOnlySpan<uint> values)
    {
        Span<byte> buffer = stackalloc byte[sizeof(uint)];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, values[i]);
            stream.Write(buffer);
        }
    }

    private static void WriteInt32Array(Stream stream, ReadOnlySpan<int> values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            WriteInt32(stream, values[i]);
        }
    }

    private static void WriteRangeArray(Stream stream, ReadOnlySpan<RegionRange> values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            WriteInt32(stream, values[i].Start);
            WriteInt32(stream, values[i].Count);
        }
    }

    private static void WriteSingleArray(Stream stream, ReadOnlySpan<float> values)
    {
        Span<byte> buffer = stackalloc byte[sizeof(float)];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(buffer, values[i]);
            stream.Write(buffer);
        }
    }

    private static void WriteDoubleArray(Stream stream, ReadOnlySpan<double> values)
    {
        Span<byte> buffer = stackalloc byte[sizeof(double)];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(buffer, values[i]);
            stream.Write(buffer);
        }
    }

    private static void WriteBoolArray(Stream stream, ReadOnlySpan<bool> values)
    {
        // One byte per flag, 0 or 1. Bit-packing would be smaller but makes the layout depend on
        // the count's remainder, and a byte-identical guarantee is easier to keep when every
        // column's size is exactly count x element size.
        for (int i = 0; i < values.Length; i++)
        {
            stream.WriteByte(values[i] ? (byte)1 : (byte)0);
        }
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer, string what)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = stream.Read(buffer[read..]);
            if (n == 0)
            {
                // Streams may return fewer bytes than asked without being at the end, so a short
                // read is only an error once it returns zero. Treating any short read as the end
                // would corrupt files read from a network or pipe.
                throw new CityFileFormatException(
                    $"City file ended while reading {what}: wanted {buffer.Length} bytes, got {read}.");
            }

            read += n;
        }
    }

    private static int ReadInt32(Stream stream, string what)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        ReadExactly(stream, buffer, what);
        return BinaryPrimitives.ReadInt32LittleEndian(buffer);
    }

    private static int ReadCount(Stream stream, string what)
    {
        int value = ReadInt32(stream, what);
        if (value < 0)
        {
            // A negative count from a corrupt or hostile file would otherwise reach `new T[value]`
            // and throw something far less informative, or be used as a loop bound.
            throw new CityFileFormatException($"City file has a negative {what}: {value}.");
        }

        return value;
    }

    private static uint[] ReadUInt32Array(Stream stream, int count, string what)
    {
        uint[] values = new uint[count];
        Span<byte> buffer = stackalloc byte[sizeof(uint)];
        for (int i = 0; i < count; i++)
        {
            ReadExactly(stream, buffer, what);
            values[i] = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        }

        return values;
    }

    private static int[] ReadInt32Array(Stream stream, int count, string what)
    {
        int[] values = new int[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = ReadInt32(stream, what);
        }

        return values;
    }

    private static RegionRange[] ReadRangeArray(Stream stream, int count, string what)
    {
        RegionRange[] values = new RegionRange[count];
        for (int i = 0; i < count; i++)
        {
            int start = ReadInt32(stream, what);
            int rangeCount = ReadInt32(stream, what);
            values[i] = new RegionRange(start, rangeCount);
        }

        return values;
    }

    private static float[] ReadSingleArray(Stream stream, int count, string what)
    {
        float[] values = new float[count];
        Span<byte> buffer = stackalloc byte[sizeof(float)];
        for (int i = 0; i < count; i++)
        {
            ReadExactly(stream, buffer, what);
            values[i] = BinaryPrimitives.ReadSingleLittleEndian(buffer);
        }

        return values;
    }

    private static double[] ReadDoubleArray(Stream stream, int count, string what)
    {
        double[] values = new double[count];
        Span<byte> buffer = stackalloc byte[sizeof(double)];
        for (int i = 0; i < count; i++)
        {
            ReadExactly(stream, buffer, what);
            values[i] = BinaryPrimitives.ReadDoubleLittleEndian(buffer);
        }

        return values;
    }

    private static bool[] ReadBoolArray(Stream stream, int count, string what)
    {
        bool[] values = new bool[count];
        Span<byte> buffer = stackalloc byte[1];
        for (int i = 0; i < count; i++)
        {
            ReadExactly(stream, buffer, what);

            // Anything other than 0 or 1 means the file is not what this reader expects, so it is
            // rejected rather than coerced. Treating 37 as true would hide a layout mismatch that
            // has already shifted every later column.
            values[i] = buffer[0] switch
            {
                0 => false,
                1 => true,
                _ => throw new CityFileFormatException(
                    $"City file has an invalid boolean byte {buffer[0]} while reading {what}."),
            };
        }

        return values;
    }
}

/// <summary>Thrown when a city file cannot be read.</summary>
public sealed class CityFileFormatException : Exception
{
    /// <summary>Creates the exception with a message describing the problem.</summary>
    public CityFileFormatException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    public CityFileFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception with no message.</summary>
    public CityFileFormatException()
    {
    }
}
