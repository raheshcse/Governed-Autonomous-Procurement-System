using System.Globalization;
using System.Reflection;
using Procurement.Governance.Execution;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Specifications;

namespace Procurement.Governance.Tests.Audit;

/// <summary>Phase 2 (D1, D4): the audit facts that governance now carries. They are plain copies and a fingerprint. They change no decision.</summary>
public class GovernanceAuditFactsTests
{
    // Calculated independently (Python, from the documented text form), not copied from the C# output.
    private const string DefaultConfigurationHash = "c72a890ac8381d67b7ab42c41c2405f5fda12156273f077bbee4e0433c3b65de";

    [Fact]
    public void The_configuration_hash_of_the_default_options_is_a_fixed_value()
    {
        Assert.Equal(DefaultConfigurationHash, GovernancePolicyConfigurationHasher.Compute(new GovernancePolicyOptions()));
    }

    [Fact]
    public void The_configuration_hash_does_not_depend_on_the_current_culture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal(DefaultConfigurationHash, GovernancePolicyConfigurationHasher.Compute(new GovernancePolicyOptions()));
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            Assert.Equal(DefaultConfigurationHash, GovernancePolicyConfigurationHasher.Compute(new GovernancePolicyOptions()));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void The_hash_is_lower_case_hexadecimal_of_64_characters_and_equal_options_give_equal_hashes()
    {
        var a = GovernancePolicyConfigurationHasher.Compute(new GovernancePolicyOptions());
        var b = GovernancePolicyConfigurationHasher.Compute(new GovernancePolicyOptions());

        Assert.Equal(a, b);
        Assert.True(ProposalHasher.IsWellFormed(a));
    }

    public static IEnumerable<object[]> OptionProperties() =>
        typeof(GovernancePolicyOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite)
            .Select(p => new object[] { p.Name });

    [Theory]
    [MemberData(nameof(OptionProperties))]
    public void Changing_any_single_option_changes_the_configuration_hash(string propertyName)
    {
        var baseline = GovernancePolicyConfigurationHasher.Compute(new GovernancePolicyOptions());
        var changed = new GovernancePolicyOptions();
        var property = typeof(GovernancePolicyOptions).GetProperty(propertyName)!;
        property.SetValue(changed, property.GetValue(changed) switch
        {
            double d => d + 0.25,
            TimeSpan t => t + TimeSpan.FromSeconds(7),
            var other => throw new InvalidOperationException($"Option {propertyName} has an unexpected type {other?.GetType().Name}. Add it to the configuration hash and to this test."),
        });

        Assert.NotEqual(baseline, GovernancePolicyConfigurationHasher.Compute(changed));
    }

    [Fact]
    public void Every_option_appears_in_the_text_that_is_hashed_so_a_new_option_cannot_be_forgotten()
    {
        var text = GovernancePolicyConfigurationHasher.Describe(new GovernancePolicyOptions());
        var names = typeof(GovernancePolicyOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite).Select(p => p.Name).ToArray();

        Assert.Equal(10, names.Length);
        Assert.All(names, n => Assert.Contains(n + "=", text));
        Assert.StartsWith(GovernancePolicyConfigurationHasher.FormatVersion + "\n", text);
    }

    [Fact]
    public async Task A_decision_carries_a_plain_copy_of_the_sealed_proposal_hash()
    {
        var options = new GovernancePolicyOptions();
        var spec = await ProcurementGovernanceSpecification.CreateActivatedAsync(options);
        var service = new ProcurementGovernanceService(spec, options, new GovernanceEvidenceCollector(new GovernanceTestData.FixedClock(GovernanceTestData.Now)));
        var proposal = GovernanceTestData.Proposal();

        var decision = await service.EvaluateAsync(proposal);

        Assert.Equal(ProposalHasher.Compute(proposal), decision.SealedProposalHash);
        Assert.Equal(GovernanceDecisionKind.Denied, decision.Kind); // no evidence providers: nothing about the decision changed
    }

    [Fact]
    public async Task Adding_the_audit_fact_does_not_change_the_decision_for_the_same_input()
    {
        var options = new GovernancePolicyOptions();
        var spec = await ProcurementGovernanceSpecification.CreateActivatedAsync(options);
        var service = new ProcurementGovernanceService(spec, options, new GovernanceEvidenceCollector(new GovernanceTestData.FixedClock(GovernanceTestData.Now)));
        var candidate = GovernanceTestData.Candidate();

        var a = await service.EvaluateAsync(candidate);
        var b = await service.EvaluateAsync(candidate);

        Assert.Equal(a.Kind, b.Kind);
        Assert.Equal(a.SealedProposalHash, b.SealedProposalHash);
        Assert.Equal(GovernanceDecisionKind.Allowed, a.Kind);
        Assert.Equal(candidate.Sealed.Hash, a.SealedProposalHash);
    }
}
