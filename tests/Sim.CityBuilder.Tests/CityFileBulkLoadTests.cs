using Shouldly;
using Sim.CityBuilder;
using Sim.Core.Cities;
using Xunit;

namespace Sim.CityBuilder.Tests;

/// <summary>
/// Asserts that the city file really does "load directly into arrays"
/// (<c>PLAN.md</c> 1.1), by counting stream operations rather than by timing.
/// <para>
/// A timing assertion would be flaky on a shared CI runner and would not say <i>why</i> a load was
/// slow. Counting reads tests the structural property instead: the number of reads must scale with
/// the number of <b>columns</b>, not with the number of homes. That is what "directly" means, and it
/// is deterministic.
/// </para>
/// <para>
/// This test exists because the first version of the reader failed it. It looped element by element,
/// doing a four-byte read per value - roughly 1.4 million individual reads for a 200,000-home city -
/// while the class comment claimed the opposite. Nothing else in the suite would have noticed:
/// round trip, determinism and version checks all passed on the slow reader.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public sealed class CityFileBulkLoadTests
{
    /// <summary>
    /// A stream that records how many times it was read, so a test can distinguish a bulk read per
    /// column from a read per element.
    /// </summary>
    private sealed class CountingStream : Stream
    {
        private readonly MemoryStream _inner;

        public CountingStream(byte[] bytes) => _inner = new MemoryStream(bytes);

        public int ReadCount { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => _inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadCount++;
            return _inner.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            ReadCount++;
            return _inner.Read(buffer);
        }

        public override void Flush() => _inner.Flush();

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private static byte[] WriteCity(int homeCount)
    {
        var parameters = new CityParameters(
            HomeCount: homeCount,
            SubstationCount: 2,
            CircuitCount: 4,
            TransformersPerCircuit: 10,
            HomesPerTransformer: (homeCount / 40) + 1,
            Adoption: AdoptionRates.Default,
            Seed: 3);

        City city = CityGenerator.Generate(parameters);

        using MemoryStream stream = new();
        CityFile.Write(stream, city);
        return stream.ToArray();
    }

    /// <summary>
    /// The read count must not grow with the home count. Ten times the homes, essentially the same
    /// number of reads - that is the property, and an element-wise reader fails it immediately.
    /// </summary>
    [Fact]
    public void Read_count_does_not_scale_with_the_number_of_homes()
    {
        byte[] small = WriteCity(400);
        byte[] large = WriteCity(4_000);

        using CountingStream smallStream = new(small);
        City smallCity = CityFile.Read(smallStream);

        using CountingStream largeStream = new(large);
        City largeCity = CityFile.Read(largeStream);

        smallCity.HomeCount.ShouldBe(400);
        largeCity.HomeCount.ShouldBe(4_000);

        // Ten times the data. An element-wise reader would do roughly ten times the reads; a
        // column-wise one does the same handful either way. Allowing a small margin because the
        // larger city has more device tables populated, each of which is its own set of columns.
        largeStream.ReadCount.ShouldBeLessThan(
            smallStream.ReadCount * 2,
            $"reads must scale with columns, not homes: {smallStream.ReadCount} reads for 400 " +
            $"homes but {largeStream.ReadCount} for 4,000");
    }

    /// <summary>
    /// An absolute bound as well as a relative one: the relative test above would still pass if both
    /// cities were read element-wise but the column count happened to scale too.
    /// </summary>
    [Fact]
    public void A_large_city_loads_in_a_bounded_number_of_reads()
    {
        byte[] bytes = WriteCity(4_000);

        using CountingStream stream = new(bytes);
        City city = CityFile.Read(stream);

        city.HomeCount.ShouldBe(4_000);

        // There are on the order of 7 home/topology columns plus 6 columns per device table, with
        // 6 tables, plus a handful of scalar header reads - well under 100. An element-wise reader
        // of this city would be past 20,000.
        stream.ReadCount.ShouldBeLessThan(
            100,
            $"a 4,000-home city took {stream.ReadCount} reads; it should be a bulk read per column");
    }
}
