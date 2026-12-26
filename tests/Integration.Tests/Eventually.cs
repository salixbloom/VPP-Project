namespace Integration.Tests;

/// <summary>Waits for something that happens on another thread, or on the far side of a container.</summary>
internal static class Eventually
{
    /// <summary>
    /// The default limit, and the one to use unless a test needs longer. It only decides how long a
    /// broken test takes to fail, so it is wide enough for a slow CI machine.
    /// </summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>Polls until <paramref name="condition"/> holds.</summary>
    public static Task UntilAsync(Func<bool> condition) => UntilAsync(() => Task.FromResult(condition()));

    /// <inheritdoc cref="UntilAsync(Func{bool})" />
    public static Task UntilAsync(Func<Task<bool>> condition) => PublishUntilAsync(() => Task.CompletedTask, condition);

    /// <summary>
    /// Republishes until <paramref name="condition"/> holds. A subscriber's <c>StartAsync</c> returns
    /// before its subscription exists, and a message published before then is lost unless it is
    /// retained, so publishing once and waiting would be a race.
    /// </summary>
    public static Task PublishUntilAsync(Func<Task> publish, Func<bool> condition) =>
        PublishUntilAsync(publish, () => Task.FromResult(condition()));

    private static async Task PublishUntilAsync(Func<Task> publish, Func<Task<bool>> condition)
    {
        using CancellationTokenSource deadline = new(Limit);
        while (!await condition())
        {
            if (deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"Condition not met within {Limit}.");
            }

            await publish();
            await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        }
    }
}
