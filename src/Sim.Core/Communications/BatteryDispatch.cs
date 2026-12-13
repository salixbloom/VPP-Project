namespace Sim.Core.Communications;

/// <summary>A battery's current command and the last metered power used for ramping.</summary>
internal struct BatteryDispatch
{
    private long _endSeconds;
    private float _targetKw;
    private float _rampKwPerSecond;
    private float _lastKw;
    private bool _hasControl;

    internal readonly void WriteCheckpoint(BinaryWriter writer)
    {
        writer.Write(_endSeconds);
        writer.Write(_targetKw);
        writer.Write(_rampKwPerSecond);
        writer.Write(_lastKw);
        writer.Write(_hasControl);
    }

    internal static BatteryDispatch ReadCheckpoint(BinaryReader reader) => new()
    {
        _endSeconds = reader.ReadInt64(),
        _targetKw = reader.ReadSingle(),
        _rampKwPerSecond = reader.ReadSingle(),
        _lastKw = reader.ReadSingle(),
        _hasControl = reader.ReadBoolean(),
    };

    internal readonly bool IsDispatched(long now) => _hasControl && now < _endSeconds;

    internal void SetTarget(long endSeconds, float targetKw, float rampKwPerSecond, float actualKw)
    {
        _endSeconds = endSeconds;
        _targetKw = targetKw;
        _rampKwPerSecond = rampKwPerSecond;
        _lastKw = actualKw;
        _hasControl = true;
    }

    internal float ChoosePower(long now, float localKw)
    {
        if (!_hasControl)
        {
            return localKw;
        }

        bool dispatched = IsDispatched(now);
        float nextKw = MoveToward(_lastKw, dispatched ? _targetKw : localKw, _rampKwPerSecond);
        _hasControl = dispatched || nextKw != localKw;
        return nextKw;
    }

    internal void RecordPower(float actualKw) => _lastKw = actualKw;

    internal static double DownRampEnergyKwh(float currentKw, float targetKw, float rampKw, long duration)
    {
        float start = Math.Abs(currentKw);
        double target = Math.Abs(targetKw);
        // MoveToward can round back toward the old power by up to one float increment.
        // Subtract that from the ramp to bound the energy used before reaching the target.
        double effectiveRamp = rampKw - ((double)start - MathF.BitDecrement(start));
        if (effectiveRamp <= 0)
        {
            return (double)start * duration / 3600;
        }

        double excessKw = start - target;
        double secondsAboveTarget = Math.Min(duration, Math.Ceiling(excessKw / effectiveRamp) - 1);
        double excessKwSeconds = secondsAboveTarget * (excessKw - effectiveRamp * (secondsAboveTarget + 1) / 2);
        return (target * duration + excessKwSeconds) / 3600;
    }

    internal static float MoveToward(float currentKw, float targetKw, double maxChangeKw)
    {
        if (maxChangeKw == 0 || Math.Abs((double)targetKw - currentKw) <= maxChangeKw)
        {
            return targetKw;
        }

        double limit = targetKw > currentKw ? currentKw + maxChangeKw : currentKw - maxChangeKw;
        float boundedKw = (float)limit;
        // Round toward the previous sample so conversion to float cannot increase the ramp.
        if (boundedKw > limit && targetKw > currentKw)
        {
            return MathF.BitDecrement(boundedKw);
        }

        if (boundedKw < limit && targetKw < currentKw)
        {
            return MathF.BitIncrement(boundedKw);
        }

        return boundedKw;
    }
}
