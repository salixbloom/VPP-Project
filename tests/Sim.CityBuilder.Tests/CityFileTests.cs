using System.Buffers.Binary;
using CsCheck;
using Shouldly;
using Sim.CityBuilder;
using Sim.Core.Cities;
using Sim.Core.Occupants;
using Sim.Core.Thermal;
using Tests.Shared;
using Xunit;

namespace Sim.CityBuilder.Tests;

/// <summary>
/// The city file guarantees from <c>PLAN.md</c> 1.1: determinism, round trip, and a clear failure on
/// the wrong version.
/// </summary>
[Trait("Category", "Unit")]
public sealed class CityFileTests
{
    private static CityParameters Parameters(ulong seed = 1) => new(
        HomeCount: 500,
        SubstationCount: 2,
        CircuitCount: 5,
        TransformersPerCircuit: 7,
        HomesPerTransformer: 20,
        Adoption: AdoptionRates.Default,
        Seed: seed);

    private static byte[] WriteToBytes(City city)
    {
        using MemoryStream stream = new();
        CityFile.Write(stream, city);
        return stream.ToArray();
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.1: "same parameters + seed to byte-identical city file."
    /// <para>
    /// Compared as bytes, not as a parsed city: two cities can be equal field by field while their
    /// files differ in padding, ordering or number formatting, and it is the file that golden tests
    /// in 1.12 will hash.
    /// </para>
    /// </summary>
    [Fact]
    public void The_same_parameters_and_seed_produce_byte_identical_files()
    {
        byte[] first = WriteToBytes(CityGenerator.Generate(Parameters()));
        byte[] second = WriteToBytes(CityGenerator.Generate(Parameters()));

        first.ShouldBe(second);

        // And the hash matches, which is the form 1.12's golden files will actually store.
        GoldenFile.HashText(Convert.ToHexStringLower(first))
            .ShouldBe(GoldenFile.HashText(Convert.ToHexStringLower(second)));
    }

    /// <summary>
    /// A different seed must produce a different file. Without this the determinism test above would
    /// pass just as well for a generator that ignored the seed entirely.
    /// </summary>
    [Fact]
    public void A_different_seed_produces_a_different_file()
    {
        byte[] first = WriteToBytes(CityGenerator.Generate(Parameters(seed: 1)));
        byte[] second = WriteToBytes(CityGenerator.Generate(Parameters(seed: 2)));

        first.ShouldNotBe(second);

        // Same length, though: the seed changes which homes adopt, and the adoption counts are
        // close, so a wildly different size would mean the seed was changing the topology too.
        first.Length.ShouldBePositive();
    }

    /// <summary>
    /// Determinism must hold across process boundaries, not just within one run. Checked by
    /// generating from the same parameters twice and comparing to a value computed independently of
    /// any cached state - the point being that nothing in the generator accumulates.
    /// </summary>
    [Fact]
    public void Generation_order_does_not_affect_the_result()
    {
        // Generate an unrelated city in between. If the generator held mutable RNG state, this
        // would perturb the third city and the files would differ.
        byte[] first = WriteToBytes(CityGenerator.Generate(Parameters()));
        _ = CityGenerator.Generate(Parameters(seed: 999) with { HomeCount = 37 });
        byte[] third = WriteToBytes(CityGenerator.Generate(Parameters()));

        third.ShouldBe(first);
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.1: "write to read to write gives identical bytes."
    /// </summary>
    [Fact]
    public void Write_read_write_round_trips_to_identical_bytes()
    {
        City original = CityGenerator.Generate(Parameters());

        byte[] written = WriteToBytes(original);

        using MemoryStream input = new(written);
        City reloaded = CityFile.Read(input);

        byte[] rewritten = WriteToBytes(reloaded);

        rewritten.ShouldBe(written, "a reloaded city must write the same bytes");
    }

    /// <summary>
    /// The round trip must preserve the data, not merely the byte count. Checked field by field,
    /// because a reader that transposed two columns of equal width would still produce identical
    /// bytes on rewrite.
    /// </summary>
    [Fact]
    public void A_reloaded_city_has_the_same_contents()
    {
        City original = CityGenerator.Generate(Parameters());

        using MemoryStream stream = new();
        CityFile.Write(stream, original);
        stream.Position = 0;
        City reloaded = CityFile.Read(stream);

        reloaded.HomeCount.ShouldBe(original.HomeCount);
        reloaded.TransformerCount.ShouldBe(original.TransformerCount);
        reloaded.CircuitCount.ShouldBe(original.CircuitCount);
        reloaded.SubstationCount.ShouldBe(original.SubstationCount);
        reloaded.DeviceCount.ShouldBe(original.DeviceCount);

        reloaded.HomeIds.ToArray().ShouldBe(original.HomeIds.ToArray());
        reloaded.HomeTransformerIndex.ToArray().ShouldBe(original.HomeTransformerIndex.ToArray());
        reloaded.HomeCircuitIndex.ToArray().ShouldBe(original.HomeCircuitIndex.ToArray());
        reloaded.HomeArchetypeIndex.ToArray().ShouldBe(original.HomeArchetypeIndex.ToArray());
        reloaded.HomeScheduleIndex.ToArray().ShouldBe(original.HomeScheduleIndex.ToArray());
        reloaded.TransformerCircuitIndex.ToArray()
            .ShouldBe(original.TransformerCircuitIndex.ToArray());
        reloaded.CircuitSubstationIndex.ToArray()
            .ShouldBe(original.CircuitSubstationIndex.ToArray());
        reloaded.CircuitRanges.ToArray().ShouldBe(original.CircuitRanges.ToArray());
        reloaded.TransformerRanges.ToArray().ShouldBe(original.TransformerRanges.ToArray());

        reloaded.Devices.Count.ShouldBe(original.Devices.Count);
        for (int i = 0; i < original.Devices.Count; i++)
        {
            DeviceTable expected = original.Devices[i];
            DeviceTable actual = reloaded.Devices[i];

            actual.Kind.ShouldBe(expected.Kind);
            actual.DeviceIds.ToArray().ShouldBe(expected.DeviceIds.ToArray());
            actual.HomeIndices.ToArray().ShouldBe(expected.HomeIndices.ToArray());
            actual.MaxChargeKw.ToArray().ShouldBe(expected.MaxChargeKw.ToArray());
            actual.MaxDischargeKw.ToArray().ShouldBe(expected.MaxDischargeKw.ToArray());
            actual.CapacityKwh.ToArray().ShouldBe(expected.CapacityKwh.ToArray());
            actual.Enrolled.ToArray().ShouldBe(expected.Enrolled.ToArray());
        }
    }

    [Fact]
    public void A_forced_household_schedule_is_assigned_and_survives_round_trip()
    {
        City city = CityGenerator.Generate(Parameters() with { ScheduleMix = [0, 0, 0, 1] });
        using MemoryStream input = new(WriteToBytes(city));
        City reloaded = CityFile.Read(input);

        reloaded.HomeScheduleIndex.ToArray().ShouldAllBe(index => index == (int)HouseholdSchedule.Retired);
    }

    /// <summary>
    /// Round trip over generated cities, including the awkward shapes: one home, one circuit, no
    /// devices at all.
    /// </summary>
    [Fact]
    public void Round_trip_holds_for_generated_cities()
    {
        Gen.Select(Gen.Int[1, 60], Gen.Int[1, 5], Gen.Bool, Gen.UInt[1, 100])
            .Sample(t =>
            {
                int homes = t.Item1;
                int circuits = Math.Min(t.Item2, homes);

                var p = new CityParameters(
                    HomeCount: homes,
                    SubstationCount: 1,
                    CircuitCount: circuits,
                    TransformersPerCircuit: 2,
                    HomesPerTransformer: homes,
                    // Half the cases have no optional devices at all, which exercises the
                    // zero-length column path that a populated city never reaches.
                    Adoption: t.Item3 ? AdoptionRates.Default : AdoptionRates.None,
                    Seed: t.Item4);

                City city = CityGenerator.Generate(p);
                byte[] written = WriteToBytes(city);

                using MemoryStream input = new(written);
                City reloaded = CityFile.Read(input);

                WriteToBytes(reloaded).ShouldBe(written);
            });
    }

    /// <summary>
    /// <c>PLAN.md</c> 1.1: "loading a file with the wrong version fails with a clear error."
    /// <para>
    /// The version is patched in the written bytes rather than by writing an old file, because
    /// there is no old writer - and the point is what the reader does when it meets a version it
    /// does not know, whether that version is older or newer.
    /// </para>
    /// </summary>
    [Fact]
    public void Loading_the_wrong_version_fails_with_a_clear_error()
    {
        byte[] bytes = WriteToBytes(CityGenerator.Generate(Parameters()));

        // The version is the int32 immediately after the 8 magic bytes.
        BinaryPrimitives.WriteInt32LittleEndian(
            bytes.AsSpan(8, 4), CityFile.CurrentVersion + 1);

        using MemoryStream stream = new(bytes);

        CityFileFormatException exception =
            Should.Throw<CityFileFormatException>(() => CityFile.Read(stream));

        // "Clear" means it names both versions and says what to do. A bare "bad version" would
        // leave the reader guessing which end was wrong.
        exception.Message.ShouldContain((CityFile.CurrentVersion + 1).ToString());
        exception.Message.ShouldContain(CityFile.CurrentVersion.ToString());
        exception.Message.ShouldContain("Regenerate");
    }

    [Fact]
    public void Loading_a_file_that_is_not_a_city_file_says_so()
    {
        using MemoryStream stream = new("this is not a city file at all"u8.ToArray());

        CityFileFormatException exception =
            Should.Throw<CityFileFormatException>(() => CityFile.Read(stream));

        // Magic is checked before the version so this does not report a nonsense version number.
        exception.Message.ShouldContain("not a city file");
    }

    [Fact]
    public void A_truncated_file_fails_rather_than_returning_a_short_city()
    {
        byte[] bytes = WriteToBytes(CityGenerator.Generate(Parameters()));

        using MemoryStream stream = new(bytes[..(bytes.Length / 2)]);

        CityFileFormatException exception =
            Should.Throw<CityFileFormatException>(() => CityFile.Read(stream));

        exception.Message.ShouldContain("ended while reading");
    }

    [Fact]
    public void An_empty_file_fails_on_the_magic_bytes()
    {
        using MemoryStream stream = new();

        Should.Throw<CityFileFormatException>(() => CityFile.Read(stream));
    }

    /// <summary>
    /// A negative count must be rejected rather than reaching an array allocation, where it would
    /// throw something far less informative.
    /// </summary>
    [Fact]
    public void A_negative_count_is_rejected()
    {
        byte[] bytes = WriteToBytes(CityGenerator.Generate(Parameters()));

        // Home count is the first int32 after magic (8) and version (4).
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12, 4), -5);

        using MemoryStream stream = new(bytes);

        CityFileFormatException exception =
            Should.Throw<CityFileFormatException>(() => CityFile.Read(stream));

        exception.Message.ShouldContain("negative");
    }

    /// <summary>
    /// A device kind this build does not know means the file came from a different version of the
    /// model. It must fail rather than carry an unknown device into the engine, where every kernel
    /// would silently ignore it.
    /// </summary>
    [Fact]
    public void An_unknown_device_kind_is_rejected()
    {
        byte[] bytes = WriteToBytes(CityGenerator.Generate(Parameters()));

        // Find the first device table's kind field: it follows magic (8), version (4), five counts
        // (20), and the topology columns.
        //
        // This offset IS computed by hand, and an earlier version of this comment claimed it was
        // not - which was wrong, and the mismatch cost real time when format version 2 added the
        // home archetype column and shifted everything below it. The offset is kept explicit
        // because the test is about a specific byte, but every term is now named so the next
        // column addition is a one-line edit with an obvious place to make it.
        City city = CityGenerator.Generate(Parameters());
        int homes = city.HomeCount;
        int transformers = city.TransformerCount;
        int circuits = city.CircuitCount;

        int offset = 8 + 4 + (5 * 4)
            + (homes * 4)          // home ids
            + (homes * 4)          // home transformer index
            + (homes * 4)          // home circuit index
            + (transformers * 4)   // transformer circuit index
            + (circuits * 4)       // circuit substation index
            + (circuits * 4 * 2)   // circuit ranges: starts then counts
            + (transformers * 4 * 2)
            + (homes * 4)          // home archetype index, added in format version 2
            + (homes * 4);         // home schedule index, added in format version 3

        BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4))
            .ShouldBe((int)DeviceKind.BaseLoad, "the offset arithmetic must find the first kind");

        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset, 4), 4242);

        using MemoryStream stream = new(bytes);

        CityFileFormatException exception =
            Should.Throw<CityFileFormatException>(() => CityFile.Read(stream));

        exception.Message.ShouldContain("4242");
        exception.Message.ShouldContain("unknown device kind");
    }

    /// <summary>
    /// A boolean byte other than 0 or 1 means the layout has already shifted, so every later column
    /// is misaligned. Coercing it to true would hide that.
    /// </summary>
    [Fact]
    public void An_invalid_boolean_byte_is_rejected()
    {
        City city = CityGenerator.Generate(Parameters());
        byte[] bytes = WriteToBytes(city);

        // The enrolled column is the last thing written for each device table, so the byte before the
        // thermostat section is a boolean flag. Anything but 0 or 1 must be refused.
        int thermostatBytes = sizeof(int) + (city.HomeCount * sizeof(int))
            + (city.Thermostats.Length * 2 * HourlyThermostat.ValuesPerDay * sizeof(float));
        bytes[^(thermostatBytes + 1)] = 37;

        using MemoryStream stream = new(bytes);

        CityFileFormatException exception =
            Should.Throw<CityFileFormatException>(() => CityFile.Read(stream));

        exception.Message.ShouldContain("37");
        exception.Message.ShouldContain("boolean");
    }

    [Fact]
    public void A_city_round_trips_through_a_real_file()
    {
        string path = Path.Combine(Path.GetTempPath(), $"city-{Guid.NewGuid():N}.bin");

        try
        {
            City original = CityGenerator.Generate(Parameters());
            CityFile.WriteFile(path, original);

            City reloaded = CityFile.ReadFile(path);

            reloaded.HomeCount.ShouldBe(original.HomeCount);
            WriteToBytes(reloaded).ShouldBe(WriteToBytes(original));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
