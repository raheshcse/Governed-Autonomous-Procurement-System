using System.Reflection;
using System.Xml.Linq;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Budget;
using Procurement.Infrastructure.Stock;

namespace Procurement.Infrastructure.Tests.Stock;

/// <summary>Phase 6.4 architecture rules: Governance owns the contract and stays database-free; Infrastructure implements it read-only.</summary>
public class StockArchitectureTests
{
    private static readonly Assembly GovernanceAssembly = typeof(IStockEvidenceProvider).Assembly;

    private static string BackendRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Procurement.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not find Procurement.slnx above the test output folder.");
    }

    private static string ProviderCode()
    {
        var source = File.ReadAllText(Path.Combine(BackendRoot(), "src", "Procurement.Infrastructure", "Stock", "DbStockEvidenceProvider.cs"));
        return string.Join('\n', source.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_provider_interface_is_owned_by_Governance()
    {
        Assert.Equal("Procurement.Governance", typeof(IStockEvidenceProvider).Assembly.GetName().Name);
        Assert.True(typeof(IStockEvidenceProvider).IsInterface);
    }

    [Fact]
    public void Infrastructure_implements_the_Governance_interface()
    {
        Assert.True(typeof(IStockEvidenceProvider).IsAssignableFrom(typeof(DbStockEvidenceProvider)));
        Assert.Equal("Procurement.Infrastructure", typeof(DbStockEvidenceProvider).Assembly.GetName().Name);
    }

    [Fact]
    public void Governance_assembly_does_not_reference_Infrastructure_EF_Core_SQLite_ASP_NET_Core_or_the_Agent_Framework()
    {
        string[] forbidden =
        {
            "Procurement.Infrastructure", "Procurement.Api", "Microsoft.EntityFrameworkCore", "Microsoft.Data.Sqlite", "SQLitePCL",
            "Microsoft.AspNetCore", "Microsoft.Agents", "Microsoft.Extensions.AI", "OpenAI",
        };

        foreach (var name in GovernanceAssembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty))
        {
            Assert.DoesNotContain(forbidden, prefix => name.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Governance_project_file_does_not_reference_Infrastructure_EF_Core_SQLite_ASP_NET_Core_or_the_Agent_Framework()
    {
        var path = Path.Combine(BackendRoot(), "governance", "Procurement.Governance", "Procurement.Governance.csproj");
        var project = XDocument.Load(path);

        var projectReferences = project.Descendants("ProjectReference").Select(e => (string?)e.Attribute("Include") ?? string.Empty).ToArray();
        var packages = project.Descendants("PackageReference").Select(e => (string?)e.Attribute("Include") ?? string.Empty).ToArray();
        var frameworks = project.Descendants("FrameworkReference").Select(e => (string?)e.Attribute("Include") ?? string.Empty).ToArray();

        Assert.DoesNotContain(projectReferences, r => r.Contains("Infrastructure", StringComparison.OrdinalIgnoreCase) || r.Contains("Procurement.Api", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(packages, p =>
            p.Contains("EntityFramework", StringComparison.OrdinalIgnoreCase)
            || p.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
            || p.Contains("AspNetCore", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("Microsoft.Agents", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(frameworks, f => f.Contains("AspNetCore", StringComparison.OrdinalIgnoreCase));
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
    public void The_stock_provider_exposes_only_the_two_read_methods()
    {
        var methods = typeof(DbStockEvidenceProvider).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { "GetOnHandAsync", "GetReservationsAsync" }, methods);
    }

    [Fact]
    public void The_provider_does_not_calculate_available_stock_or_Gamma()
    {
        var code = ProviderCode();

        Assert.DoesNotContain("GammaCalculator", code);
        Assert.DoesNotContain("GammaEstimate", code);
        Assert.DoesNotContain("StockQuantity -", code);
        Assert.DoesNotContain("OnHand -", code);
    }

    [Fact]
    public void The_provider_never_writes_to_the_database()
    {
        var code = ProviderCode();

        foreach (var forbidden in new[]
        {
            "SaveChanges", ".Add(", ".AddRange(", ".Remove(", ".RemoveRange(", ".Update(", "ExecuteUpdate", "ExecuteDelete",
            "ExecuteSql", "INSERT ", "UPDATE ", "DELETE ", "CommitAsync", "Commit()",
        })
        {
            Assert.DoesNotContain(forbidden, code);
        }
    }

    [Fact]
    public void The_budget_provider_is_still_in_place_and_implements_its_own_interface()
    {
        Assert.True(typeof(IBudgetEvidenceProvider).IsAssignableFrom(typeof(DbBudgetEvidenceProvider)));
    }
}
