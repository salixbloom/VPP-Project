namespace Vpp.Bidding;

/// <summary>Argument checks shared by the bidders. NaN and infinities are always rejected.</summary>
internal static class BidGuard
{
    internal static void Nonnegative(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0f)
        {
            throw new ArgumentOutOfRangeException(name, value, "Must be finite and nonnegative.");
        }
    }

    internal static void Fraction(float value, string name)
    {
        if (!float.IsFinite(value) || value is < 0f or >= 1f)
        {
            throw new ArgumentOutOfRangeException(name, value, "Must be a fraction in [0, 1).");
        }
    }
}
