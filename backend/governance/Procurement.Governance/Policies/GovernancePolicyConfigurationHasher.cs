using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Procurement.Governance.Policies;

/// <summary>
/// D4 (Phase 2): a fingerprint of the ten effective policy option values, so that an audit row can show that the configuration was the same or different between runs.
/// It is SHA-256 over a fixed text form: a version tag, then each option as name=value in a fixed order, with culture-independent formatting.
/// The hash shows that the configuration changed. It does NOT say which configuration is approved. It changes no decision and is not used by any policy.
/// </summary>
public static class GovernancePolicyConfigurationHasher
{
    /// <summary>The version tag of the text form. Change it if the text form ever changes.</summary>
    public const string FormatVersion = "pcfg-v1";

    /// <summary>The fixed text form that is hashed. Exposed so tests can show exactly what is hashed.</summary>
    public static string Describe(GovernancePolicyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var inv = CultureInfo.InvariantCulture;
        var text = new StringBuilder();
        text.Append(FormatVersion).Append('\n');
        text.Append("BudgetGammaThreshold=").Append(options.BudgetGammaThreshold.ToString("R", inv)).Append('\n');
        text.Append("BudgetDelta=").Append(options.BudgetDelta.ToString("R", inv)).Append('\n');
        text.Append("StockGammaThreshold=").Append(options.StockGammaThreshold.ToString("R", inv)).Append('\n');
        text.Append("StockDelta=").Append(options.StockDelta.ToString("R", inv)).Append('\n');
        text.Append("SupplierEvidenceMaxAge=").Append(options.SupplierEvidenceMaxAge.Ticks.ToString(inv)).Append('\n');
        text.Append("RelevanceEvidenceMaxAge=").Append(options.RelevanceEvidenceMaxAge.Ticks.ToString(inv)).Append('\n');
        text.Append("BudgetAllocationMaxAge=").Append(options.BudgetAllocationMaxAge.Ticks.ToString(inv)).Append('\n');
        text.Append("BudgetCommitmentMaxAge=").Append(options.BudgetCommitmentMaxAge.Ticks.ToString(inv)).Append('\n');
        text.Append("StockEvidenceMaxAge=").Append(options.StockEvidenceMaxAge.Ticks.ToString(inv)).Append('\n');
        text.Append("ClockSkewTolerance=").Append(options.ClockSkewTolerance.Ticks.ToString(inv)).Append('\n');
        return text.ToString();
    }

    /// <summary>Lower-case hexadecimal SHA-256 (64 characters) of <see cref="Describe"/>.</summary>
    public static string Compute(GovernancePolicyOptions options) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Describe(options)))).ToLowerInvariant();
}
