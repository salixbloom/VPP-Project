using Microsoft.Extensions.Hosting;

namespace Integration.Tests;

/// <summary>A host lifetime that never signals and only records whether a stop was asked for.</summary>
internal sealed class RecordingLifetime : IHostApplicationLifetime
{
    public CancellationToken ApplicationStarted => CancellationToken.None;

    public CancellationToken ApplicationStopping => CancellationToken.None;

    public CancellationToken ApplicationStopped => CancellationToken.None;

    public bool Stopped { get; private set; }

    public void StopApplication() => Stopped = true;
}
