namespace Sim.Core.Communications;

/// <summary>Independent uniform one-way latency and per-frame loss for a device.</summary>
/// <param name="MinimumLatencySeconds">Inclusive minimum latency.</param>
/// <param name="MaximumLatencySeconds">Inclusive maximum latency.</param>
/// <param name="DropProbability">Probability of losing a frame in either direction.</param>
/// <param name="AcknowledgementDelaySeconds">Vendor processing delay before sending an acknowledgement.</param>
/// <param name="RampKwPerSecond">Maximum dispatch ramp. Zero means instantaneous.</param>
/// <param name="MinimumDischargeFraction">Vendor charge threshold below which export requests are rejected.</param>
public readonly record struct DeviceLinkProfile(
    int MinimumLatencySeconds = 0,
    int MaximumLatencySeconds = 0,
    double DropProbability = 0,
    int AcknowledgementDelaySeconds = 0,
    float RampKwPerSecond = 0,
    float MinimumDischargeFraction = 0)
{
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(MinimumLatencySeconds);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumLatencySeconds, MinimumLatencySeconds);
        ArgumentOutOfRangeException.ThrowIfNegative(AcknowledgementDelaySeconds);
        if (!(DropProbability is >= 0 and <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(DropProbability));
        }

        if (!float.IsFinite(RampKwPerSecond) || RampKwPerSecond < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(RampKwPerSecond));
        }

        if (!(MinimumDischargeFraction is >= 0 and <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(MinimumDischargeFraction));
        }
    }
}

/// <summary>A half-open interval during which a device cannot send or receive frames.</summary>
public readonly record struct DeviceOutage(long StartSeconds, long EndSeconds);
