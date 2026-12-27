using System.Reflection;
using System.Xml.Linq;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Budget;

namespace Procurement.Infrastructure.Tests.Budget;

/// <summary>Phase 6.3 architecture rules: Governance owns the contract and stays database-free; Infrastructure implements it.</summary>
public class BudgetArchitectureTests
{
    private static readonly Assembly GovernanceAssembly = typeof(IBudgetEvidenceProvider).Assembly;

    private static string BackendRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Procurement.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not find Procurement.slnx above the test output folder.");
    }

    [Fact]
    public void The_provider_interface_is_owned_by_Governance()
    {
        Assert.Equal("Procurement.Governance", typeof(IBudgetEvidenceProvider).Assembly.GetName().Name);
        Assert.True(typeof(IBudgetEvidenceProvider).IsInterface);
    }

    [Fact]
    public void Infrastructure_implements_the_Governance_interface()
    {
        Assert.True(typeof(IBudgetEvidenceProvider).IsAssignableFrom(typeof(DbBudgetEvidenceProvider)));
        Assert.Equal("Procurement.Infrastructure", typeof(DbBudgetEvidenceProvider).Assembly.GetName().Name);
    }

    [Fact]
    public void Governance_does_not_reference_Infrastructure_EF_Core_or_SQLite()
    {
        string[] forbidden = { "Procurement.Infrastructure", "Procurement.Api", "Microsoft.EntityFrameworkCore", "Microsoft.Data.Sqlite", "SQLitePCL" };
        var referenced = GovernanceAssembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToArray();

        foreach (var name in referenced)
        {
            Assert.DoesNotContain(forbidden, prefix => name.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Governance_project_file_does_not_reference_Infrastructure_EF_Core_or_SQLite()
    {
        var path = Path.Combine(BackendRoot(), "governance", "Procurement.Governance", "Procurement.Governance.csproj");
        var project = XDocument.Load(path);

        var projectReferences = project.Descendants("ProjectReference").Select(e => (string?)e.Attribute("Include") ?? string.Empty).ToArray();
        var packages = project.Descendants("PackageReference").Select(e => (string?)e.Attribute("Include") ?? string.Empty).ToArray();

        Assert.DoesNotContain(projectReferences, r => r.Contains("Infrastructure", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(packages, p => p.Contains("EntityFramework", StringComparison.OrdinalIgnoreCase) || p.Contains("Sqlite", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Infrastructure_project_references_Governance_and_Core_only()
    {
        var path = Path.Combine(BackendRoot(), "src", "Procurement.Infrastructure", "Procurement.Infrastructure.csproj");
        var references = XDocument.Load(path).Descendants("ProjectReference")
            .Select(e => Path.GetFileName(((string?)e.Attribute("Include") ?? string.Empty).Replace('\\', '/')))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { "Procurement.Core.csproj", "Procurement.Governance.csproj" }, references);
    }

    [Fact]
    public void The_provider_exposes_only_the_two_read_methods()
    {
        var methods = typeof(DbBudgetEvidenceProvider).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { "GetAllocationAsync", "GetCommitmentsAsync" }, methods);
    }

    [Fact]
    public void Governance_policies_still_do_the_budget_calculation_and_the_provider_does_not()
    {
        // The provider has no Gamma/remaining logic: only Governance does.
        var providerSource = File.ReadAllText(Path.Combine(BackendRoot(), "src", "Procurement.Infrastructure", "Budget", "DbBudgetEvidenceProvider.cs"));
        var code = string.Join('\n', providerSource.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

        Assert.DoesNotContain("GammaCalculator", code);
        Assert.DoesNotContain("GammaEstimate", code);
        Assert.DoesNotContain("AllocatedCents - ", code);
    }
}
