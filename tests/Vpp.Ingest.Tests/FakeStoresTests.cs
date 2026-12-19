using Shouldly;
using Vpp.Ingest.Storage;
using Xunit;

namespace Vpp.Ingest.Tests;

/// <summary>
/// The fakes' own dedup-by-key behaviour, since <see cref="BatchDrainTests"/> and future store
/// consumers rely on it mirroring the real stores' <c>ON CONFLICT DO NOTHING</c> target exactly
/// (decision 0053).
/// </summary>
[Trait("Category", "Unit")]
public sealed class FakeStoresTests
{
    [Fact]
    public async Task FakeTelemetryStore_keeps_one_row_per_device_and_sim_time()
    {
        FakeTelemetryStore store = new();
        CancellationToken ct = TestContext.Current.CancellationToken;

        await store.WriteAsync(
            [new DeviceReadingRow(1, 1, 100, 1f, 0, 0, false, false)], ct);
        await store.WriteAsync(
            [new DeviceReadingRow(1, 1, 100, 1f, 0, 0, false, false)], ct); // same key: retried delivery
        await store.WriteAsync(
            [new DeviceReadingRow(1, 1, 101, 2f, 0, 0, false, false)], ct); // different sim time

        store.Rows.Count.ShouldBe(2);
        store.WriteCalls.ShouldBe(3);
    }

    [Fact]
    public async Task FakeMeterStore_keeps_one_row_per_home_and_interval_start()
    {
        FakeMeterStore store = new();
        CancellationToken ct = TestContext.Current.CancellationToken;

        await store.WriteAsync(
            [new MeterIntervalRow(1, 1, 0, 300, 1.0, 0.0)], ct);
        await store.WriteAsync(
            [new MeterIntervalRow(1, 1, 0, 300, 1.0, 0.0)], ct); // same key: retried delivery
        await store.WriteAsync(
            [new MeterIntervalRow(1, 1, 300, 300, 1.2, 0.0)], ct); // next interval

        store.Rows.Count.ShouldBe(2);
        store.WriteCalls.ShouldBe(3);
    }
}
