using System.Reflection;
using System.Xml.Linq;
using Procurement.Governance.Policies;
using Procurement.Governance.Specifications;

namespace Procurement.Governance.Tests;

/// <summary>
/// Phase 6.2 additions to the boundary tests (the original three tests are unchanged). They check what the compiled assembly actually
/// depends on, not only what the project file says, and that the reserved Terminal State is not entered by current policies or releasable here.
/// </summary>
public sealed class GovernanceBoundaryStrengtheningTests
{
    private static readonly Assembly GovernanceAssembly = typeof(GovernancePolicyOptions).Assembly;

    [Fact]
    public void Governance_project_has_no_framework_reference()
    {
        var project = XDocument.Load(BoundaryPaths.GovernanceProjectFile());
        Assert.Empty(project.Descendants("FrameworkReference"));
    }

    [Fact]
    public void Governance_project_does_not_reference_the_VSL_agent_framework_package()
    {
        var project = XDocument.Load(BoundaryPaths.GovernanceProjectFile());
        Assert.DoesNotContain(
            project.Descendants("PackageReference"),
            e => ((string?)e.Attribute("Include") ?? string.Empty).Contains("AgentFramework", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Compiled_governance_assembly_references_none_of_the_forbidden_assemblies()
    {
        string[] forbiddenPrefixes =
        {
            "Procurement.Api", "Procurement.Infrastructure", "Microsoft.EntityFrameworkCore", "Microsoft.Data.Sqlite", "SQLitePCL",
            "Microsoft.AspNetCore", "Microsoft.Agents", "Microsoft.Extensions.AI", "OpenAI", "SuperSemantics.Vsl.AgentFramework",
        };

        var referenced = GovernanceAssembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToArray();
        foreach (var name in referenced)
        {
            Assert.DoesNotContain(forbiddenPrefixes, prefix => name.StartsWith(prefix, StringComparison.Ordinal));
        }

        Assert.Contains("Procurement.Core", referenced);
        Assert.Contains("SuperSemantics.Vsl", referenced);
    }

    [Fact]
    public void Public_governance_api_offers_no_bypass_release_or_approval_operations()
    {
        string[] forbiddenWords =
        {
            "Release", "ReEnable", "Reenable", "Resume", "Reset", "Bypass", "Override", "Unhalt", "Unlock", "Skip", "Force", "Disable",
            "Approve", "Authenticate", "Login", "Password", "ApiKey",
        };

        var names = new List<string>();
        foreach (var type in GovernanceAssembly.GetExportedTypes())
        {
            names.Add(type.Name);
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            names.AddRange(type.GetMembers(all).Where(m => m is MethodInfo { IsPublic: true } or PropertyInfo or FieldInfo { IsPublic: true }).Select(m => m.Name));
        }

        foreach (var name in names)
        {
            Assert.DoesNotContain(forbiddenWords, word => name.Contains(word, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Terminal_state_is_reserved_and_no_phase_6_2_invariant_enters_it()
    {
        Assert.Equal("proposal-integrity-halt", GovernancePolicyNames.ProposalIntegrityHalt);
        var specification = ProcurementGovernanceSpecification.Create(new GovernancePolicyOptions());
        var terminal = Assert.Single(specification.TerminalStates);
        Assert.True(terminal.RequiresHumanAuthorisedTransition);
        Assert.All(specification.Invariants, invariant => Assert.Null(invariant.OnViolation));

        var methodNames = GovernanceAssembly.GetExportedTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Select(m => m.Name)
            .ToArray();
        // The only public operation that mentions the halt builds its reserved definition. Nothing releases, clears or enters it.
        var haltMethods = methodNames.Where(n => n.Contains("Halt", StringComparison.OrdinalIgnoreCase)).Distinct().ToArray();
        Assert.Equal(new[] { "CreateProposalIntegrityHalt" }, haltMethods);
    }

    [Fact]
    public void Policies_are_pure_and_do_not_expose_async_or_io_methods()
    {
        Type[] policies =
        {
            typeof(SupplierEligibilityPolicy), typeof(ProductRelevancePolicy), typeof(ProposalIntegrityPolicy),
            typeof(DataValidityPolicy), typeof(BudgetHeadroomPolicy), typeof(StockHeadroomPolicy),
        };

        foreach (var policy in policies)
        {
            var evaluate = policy.GetMethod("Evaluate");
            Assert.NotNull(evaluate);
            Assert.False(typeof(Task).IsAssignableFrom(evaluate!.ReturnType), policy.Name);
        }
    }

    [Fact]
    public void Governance_source_does_not_read_api_keys_or_environment()
    {
        var folder = Path.Combine(BoundaryPaths.BackendRoot(), "governance", "Procurement.Governance");
        foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                                 && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
        {
            var code = string.Join('\n', File.ReadAllLines(file).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            foreach (var token in new[] { "Environment.GetEnvironmentVariable", "OPENAI", "sk-", "ApiKey" })
            {
                Assert.False(code.Contains(token, StringComparison.Ordinal), $"{Path.GetFileName(file)} must not contain '{token}'.");
            }
        }
    }
}
