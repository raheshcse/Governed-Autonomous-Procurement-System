namespace Procurement.Governance.Policies;

/// <summary>
/// Deterministic Gamma ratios from whole-number inputs. Gamma is a backend calculation, never a model confidence.
/// Money and quantities stay as integers until the final division; only the unit-less ratio is a double.
/// </summary>
public static class GammaCalculator
{
    /// <summary>
    /// The largest integer a double represents exactly (2^53). Larger amounts are refused as out of range rather than
    /// allowed to lose precision silently (9 quadrillion cents is far beyond any real budget or stock level).
    /// </summary>
    public const long MaxSafeInteger = 9_007_199_254_740_992L;

    /// <summary>
    /// numerator / denominator, or null if either input is out of range or the division is not meaningful.
    /// Null is never turned into zero or infinity here: the caller fails closed on it.
    /// </summary>
    public static double? Ratio(long numerator, long denominator)
    {
        if (denominator <= 0 || denominator > MaxSafeInteger)
        {
            return null;
        }

        if (numerator < 0 || numerator > MaxSafeInteger)
        {
            return null;
        }

        var ratio = (double)numerator / (double)denominator;
        return double.IsFinite(ratio) ? ratio : null;
    }
}
