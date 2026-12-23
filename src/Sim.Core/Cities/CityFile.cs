using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Sim.Core.Thermal;

namespace Sim.Core.Cities;

/// <summary>
/// The versioned binary city file (<c>PLAN.md</c> 1.1: "versioned binary city file format that loads
/// directly into arrays").
/// <para>
/// Binary and not JSON because of what 1.1 asks of it. <b>"Loads directly into arrays" is literal
/// here</b>: each column is one bulk read straight into the destination array's memory, with no
/// per-element loop and no intermediate copy. The first version of this reader did loop, reading
/// four bytes at a time - which contradicted this very paragraph and would have been millions of
/// tiny reads at 1,000,000 homes.
/// </para>
/// <para>
/// "Same parameters and seed produce a byte-identical file" is also far easier to honour in a fixed
/// binary layout than in a text format, where number formatting and key order each introduce a way
/// for two equivalent files to differ.
/// </para>
/// <para>
/// <b>Everything is little-endian regardless of host.</b> A city file written on one machine must
/// load on another and hash the same, so the format cannot inherit the host's byte order.
/// </para>
/// <para>
/// That is also what bounds the implementation. On a little-endian host the file layout already
/// matches memory, so a column is a straight <c>ReadExactly</c> over
/// <see cref="MemoryMarshal.AsBytes{T}(Span{T})"/>. On a big-endian host it would not, and this
/// class <b>refuses to run there</b> rather than converting.
/// </para>
/// <para>
/// That refusal is deliberate. A byte-swapping path was written first and then deleted: no
/// big-endian machine is available to test it on, so its cross-platform byte compatibility could
/// only ever have been asserted, not verified - and a conversion that is subtly wrong produces
/// silently wrong data, which is worse than a clear failure. It also cost coverage the gate
/// correctly refused to overlook. .NET supports no mainstream big-endian platform today, so the
/// practical cost is nil; if one ever matters, write the conversion <i>with</i> a machine to test
/// it on.
/// </para>
/// </summary>
public static class CityFile
{
    /// <summary>
    /// Magic bytes, "SPOKVPPC" - Spokane VPP City. Checked before the version so that a file which
    /// is not a city file at all says so, rather than reporting an absurd version number.
    /// </summary>
    private static ReadOnlySpan<byte> Magic => "SPOKVPPC"u8;

    /// <summary>Format version for cities with hourly household thermostat profiles.</summary>
    public const int CurrentVersion = 4;
    private const int OccupancyVersion = 3;

    /// <summary>Writes a city. The bytes are fully determined by the city's contents.</summary>
    /// <param name="stream">Destination, written from the current position.</param>
    /// <param name="city">The city to write.</param>
    public static void Write(Stream stream, City city)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(city);
        ThrowIfBigEndian();

        stream.Write(Magic);
        WriteInt32(stream, city.Thermostats.IsEmpty ? OccupancyVersion : CurrentVersion);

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
        WriteInt32Array(stream, city.HomeArchetypeIndex);
        WriteInt32Array(stream, city.HomeScheduleIndex);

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

        if (!city.Thermostats.IsEmpty)
        {
            WriteInt32(stream, city.Thermostats.Length);
            foreach (HourlyThermostat profile in city.Thermostats)
            {
                WriteSingleArray(stream, profile.Weekday);
                WriteSingleArray(stream, profile.Weekend);
            }

            WriteInt32Array(stream, city.HomeThermostatIndex);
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
        ThrowIfBigEndian();

        Span<byte> magic = stackalloc byte[Magic.Length];
        ReadExactly(stream, magic, "magic bytes");

        if (!magic.SequenceEqual(Magic))
        {
            throw new CityFileFormatException(
                "This is not a city file: the magic bytes are wrong. Expected " +
                $"'{System.Text.Encoding.ASCII.GetString(Magic)}'.");
        }

        int version = ReadInt32(stream, "version");
        if (version is not (OccupancyVersion or CurrentVersion))
        {
            throw new CityFileFormatException(
                $"City file version {version} cannot be read. This build supports versions {OccupancyVersion} and " +
                $"{CurrentVersion}. Regenerate the city from its parameters and seed.");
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
        int[] homeArchetypeIndex =
            ReadInt32Array(stream, homeCount, "home archetype index");
        int[] homeScheduleIndex =
            ReadInt32Array(stream, homeCount, "home schedule index");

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

        HourlyThermostat[]? profiles = null;
        int[]? homeThermostatIndex = null;
        if (version == CurrentVersion)
        {
            int count = ReadCount(stream, "thermostat profile count");
            if (count == 0 || count > homeCount)
            {
                throw new CityFileFormatException("The thermostat profile count must be between one and the home count.");
            }

            const int ValuesPerProfile = 2 * HourlyThermostat.ValuesPerDay;
            float[] setpoints = ReadSingleArray(stream, checked(count * ValuesPerProfile), "thermostat profiles");
            profiles = new HourlyThermostat[count];
            for (int profile = 0; profile < count; profile++)
            {
                ReadOnlySpan<float> days = setpoints.AsSpan(profile * ValuesPerProfile, ValuesPerProfile);
                try
                {
                    profiles[profile] = new HourlyThermostat(
                        days[..HourlyThermostat.ValuesPerDay], days[HourlyThermostat.ValuesPerDay..]);
                }
                catch (ArgumentException error)
                {
                    throw new CityFileFormatException($"Invalid thermostat profile {profile}.", error);
                }
            }

            homeThermostatIndex = ReadInt32Array(stream, homeCount, "home thermostat index");
            if (homeThermostatIndex.Any(index => (uint)index >= (uint)count))
            {
                throw new CityFileFormatException("A home thermostat index is outside the profile table.");
            }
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
            substationCount,
            homeArchetypeIndex,
            homeScheduleIndex,
            profiles,
            homeThermostatIndex);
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

    /// <summary>
    /// Writes one column. On a little-endian host this is a single write of the array's own
    /// memory - the "loads directly into arrays" property, in the write direction.
    /// </summary>
    private static void WriteColumn<T>(Stream stream, ReadOnlySpan<T> values)
        where T : unmanaged
    {
        stream.Write(MemoryMarshal.AsBytes(values));
    }

    /// <summary>
    /// Reads one column straight into a new array. On a little-endian host the file layout already
    /// matches memory, so this is one <c>ReadExactly</c> with no per-element loop.
    /// </summary>
    private static T[] ReadColumn<T>(Stream stream, int count, string what)
        where T : unmanaged
    {
        T[] values = new T[count];

        if (count == 0)
        {
            return values;
        }

        ReadExactly(stream, MemoryMarshal.AsBytes(values.AsSpan()), what);
        return values;
    }

    /// <summary>
    /// Refuses to run on a big-endian host. See the class remarks: converting was tried and
    /// deleted, because it could not be tested and a wrong conversion is silently wrong data.
    /// </summary>
    private static void ThrowIfBigEndian()
    {
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException(
                "The city file format is little-endian and is read and written by reinterpreting " +
                "array memory directly, which is only valid on a little-endian host. Byte-order " +
                "conversion is deliberately not implemented: it could not be tested on any " +
                "available machine, and a conversion that is subtly wrong would produce silently " +
                "wrong cities rather than this error.");
        }
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteUInt32Array(Stream stream, ReadOnlySpan<uint> values) =>
        WriteColumn(stream, values);

    private static void WriteInt32Array(Stream stream, ReadOnlySpan<int> values) =>
        WriteColumn(stream, values);

    /// <summary>
    /// Writes ranges as two separate int columns rather than as a block of structs.
    /// <para>
    /// Deliberate: C# does not guarantee field order for a record struct without an explicit
    /// layout attribute, so reinterpreting <see cref="RegionRange"/>'s memory would make the file
    /// format depend on a compiler detail. Two columns are also more consistent with the rest of
    /// the layout, and they bulk-read just as well.
    /// </para>
    /// </summary>
    private static void WriteRangeArray(Stream stream, ReadOnlySpan<RegionRange> values)
    {
        int[] starts = new int[values.Length];
        int[] counts = new int[values.Length];

        for (int i = 0; i < values.Length; i++)
        {
            starts[i] = values[i].Start;
            counts[i] = values[i].Count;
        }

        WriteColumn<int>(stream, starts);
        WriteColumn<int>(stream, counts);
    }

    private static void WriteSingleArray(Stream stream, ReadOnlySpan<float> values) =>
        WriteColumn(stream, values);

    private static void WriteDoubleArray(Stream stream, ReadOnlySpan<double> values) =>
        WriteColumn(stream, values);

    private static void WriteBoolArray(Stream stream, ReadOnlySpan<bool> values)
    {
        // One byte per flag. Bit-packing would be smaller but makes the layout depend on the
        // count's remainder, and a byte-identical guarantee is easier to keep when every column is
        // exactly count x element size. bool is one byte in .NET, so this needs no byte order and
        // is a single bulk write on every host.
        stream.Write(MemoryMarshal.AsBytes(values));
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

    private static uint[] ReadUInt32Array(Stream stream, int count, string what) =>
        ReadColumn<uint>(stream, count, what);

    private static int[] ReadInt32Array(Stream stream, int count, string what) =>
        ReadColumn<int>(stream, count, what);

    private static RegionRange[] ReadRangeArray(Stream stream, int count, string what)
    {
        int[] starts = ReadColumn<int>(stream, count, $"{what} starts");
        int[] counts = ReadColumn<int>(stream, count, $"{what} counts");

        RegionRange[] values = new RegionRange[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = new RegionRange(starts[i], counts[i]);
        }

        return values;
    }

    private static float[] ReadSingleArray(Stream stream, int count, string what) =>
        ReadColumn<float>(stream, count, what);

    private static double[] ReadDoubleArray(Stream stream, int count, string what) =>
        ReadColumn<double>(stream, count, what);

    private static bool[] ReadBoolArray(Stream stream, int count, string what)
    {
        bool[] values = new bool[count];

        if (count == 0)
        {
            return values;
        }

        // One bulk read, then validate. Reading straight into bool[] means a byte other than 0 or 1
        // would land in a bool, which is undefined behaviour territory in .NET, so the bytes are
        // read into a span view and checked before being accepted.
        Span<byte> bytes = MemoryMarshal.AsBytes(values.AsSpan());
        ReadExactly(stream, bytes, what);

        for (int i = 0; i < bytes.Length; i++)
        {
            // Anything other than 0 or 1 means the file is not what this reader expects, so it is
            // rejected rather than coerced. Treating 37 as true would hide a layout mismatch that
            // has already shifted every later column.
            if (bytes[i] > 1)
            {
                throw new CityFileFormatException(
                    $"City file has an invalid boolean byte {bytes[i]} while reading {what}.");
            }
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
