using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace EndToEnd.Tests;

/// <summary>Needs no Docker: only the log itself is under test.</summary>
[Trait("Category", "Unit")]
public sealed class HostLogTests
{
    [Fact]
    public void Holds_messages_with_their_exceptions_until_taken_once()
    {
        using HostLog log = new();
        ILogger logger = log.CreateLogger("Health");
#pragma warning disable CA1848, CA2254 // One call in a test.
        logger.LogError(new InvalidOperationException("no database"), "check failed");
#pragma warning restore CA1848, CA2254

        string held = log.Take();
        held.ShouldContain("Error Health: check failed");
        held.ShouldContain("no database");
        log.Take().ShouldBeEmpty();
    }

    [Fact]
    public void Keeps_the_newest_entries_and_says_how_many_it_dropped()
    {
        using HostLog log = new();
        ILogger logger = log.CreateLogger("Health");
        for (int i = 1; i <= HostLog.Capacity + 3; i++)
        {
            logger.Log(LogLevel.Error, default, i, null, (number, _) => $"entry {number}.");
        }

        string held = log.Take();
        held.ShouldStartWith("(3 older entries dropped)");
        held.ShouldNotContain("entry 3.");
        held.ShouldContain("entry 4.");
        held.ShouldContain($"entry {HostLog.Capacity + 3}.");
    }
}
