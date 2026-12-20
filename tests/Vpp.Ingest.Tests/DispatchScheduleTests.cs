using System.Text.Json;
using Shouldly;
using Vpp.Ingest;
using Xunit;

namespace Vpp.Ingest.Tests;

[Trait("Category", "Unit")]
public sealed class DispatchScheduleTests
{
    [Fact]
    public void Entries_are_ordered_by_trigger_time_regardless_of_construction_order()
    {
        DispatchSchedule schedule = new(
        [
            new DispatchScheduleEntry(1, TriggerSimTimeSeconds: 300, TargetKw: 5f, DurationSeconds: 60),
            new DispatchScheduleEntry(1, TriggerSimTimeSeconds: 100, TargetKw: 5f, DurationSeconds: 60),
            new DispatchScheduleEntry(1, TriggerSimTimeSeconds: 200, TargetKw: 5f, DurationSeconds: 60),
        ]);

        schedule.Entries.Select(e => e.TriggerSimTimeSeconds).ShouldBe<long>([100, 200, 300]);
    }

    [Fact]
    public void Nothing_is_due_before_its_trigger_time()
    {
        DispatchSchedule schedule = new([new DispatchScheduleEntry(1, 100, 5f, 60)]);

        schedule.DueSince(99, alreadyFiredCount: 0).ShouldBeEmpty();
    }

    [Fact]
    public void An_entry_is_due_at_and_after_its_trigger_time()
    {
        DispatchSchedule schedule = new([new DispatchScheduleEntry(1, 100, 5f, 60)]);

        schedule.DueSince(100, alreadyFiredCount: 0).Count.ShouldBe(1);
        schedule.DueSince(500, alreadyFiredCount: 0).Count.ShouldBe(1);
    }

    [Fact]
    public void Already_fired_entries_are_never_returned_again()
    {
        DispatchSchedule schedule = new([new DispatchScheduleEntry(1, 100, 5f, 60)]);

        schedule.DueSince(500, alreadyFiredCount: 1).ShouldBeEmpty();
    }

    [Fact]
    public void Multiple_entries_due_at_once_all_come_back_together_in_order()
    {
        DispatchSchedule schedule = new(
        [
            new DispatchScheduleEntry(1, 100, 5f, 60),
            new DispatchScheduleEntry(2, 200, 6f, 60),
            new DispatchScheduleEntry(3, 900, 7f, 60),
        ]);

        // Simulates a comms-outage catch-up: a single clock broadcast arriving at 500 makes both
        // overdue entries due at once, in trigger order - the third stays undue.
        IReadOnlyList<DispatchScheduleEntry> due = schedule.DueSince(500, alreadyFiredCount: 0);

        due.Select(e => e.CircuitId).ShouldBe<uint>([1, 2]);
    }

    [Fact]
    public void Loading_a_well_formed_file_round_trips_every_field()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                [
                    { "circuitId": 7, "triggerSimTimeSeconds": 60, "targetKw": 12.5, "durationSeconds": 300 }
                ]
                """);

            DispatchSchedule schedule = DispatchSchedule.Load(path);

            DispatchScheduleEntry entry = schedule.Entries.Single();
            entry.CircuitId.ShouldBe(7u);
            entry.TriggerSimTimeSeconds.ShouldBe(60L);
            entry.TargetKw.ShouldBe(12.5f);
            entry.DurationSeconds.ShouldBe(300u);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void An_unknown_field_in_the_file_is_rejected_rather_than_silently_ignored()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                [
                    { "circuitId": 7, "triggerSimTimeSeconds": 60, "targetKw": 12.5, "durationSeconds": 300, "typo": 1 }
                ]
                """);

            Should.Throw<JsonException>(() => DispatchSchedule.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
