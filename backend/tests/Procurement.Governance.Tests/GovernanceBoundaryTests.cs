using System.Xml.Linq;

namespace Procurement.Governance.Tests;

/// <summary>
/// Keeps the Governance project independent: it may use Procurement.Core and SuperSemantics.Vsl only, and it must not
/// know about the API, Infrastructure, Entity Framework Core or SQLite. Infrastructure implements Governance's interfaces, not the other way round.
/// </summary>
public sealed class GovernanceBoundaryTests
{
    private static readonly string[] ForbiddenInSource =
    {
        "Procurement.Api", "Procurement.Infrastructure", "Microsoft.EntityFrameworkCore", "Microsoft.Data.Sqlite", "SQLitePCL",
        "Microsoft.AspNetCore", "Microsoft.Agents", "Procurement.Core.Domain.Entities",
    };

    private static string GovernanceDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Procurement.slnx")))
        {
            directory = directory.Parent;
        }

        var backend = directory?.FullName ?? throw new InvalidOperationException("Could not find Procurement.slnx above the test output folder.");
        return Path.Combine(backend, "governance", "Procurement.Governance");
    }

    private static XDocument LoadProject() => XDocument.Load(Path.Combine(GovernanceDirectory(), "Procurement.Governance.csproj"));

    [Fact]
    public void Governance_project_references_only_Core()
    {
        var references = LoadProject().Descendants("ProjectReference")
            .Select(e => ((string?)e.Attribute("Include") ?? string.Empty).Replace('\\', '/'))
            .Select(path => Path.GetFileName(path))
            .ToArray();

        Assert.Equal(new[] { "Procurement.Core.csproj" }, references);
    }

    [Fact]
    public void Governance_project_owns_the_VSL_core_package_and_no_other_package()
    {
        var packages = LoadProject().Descendants("PackageReference")
            .Select(e => (string?)e.Attribute("Include") ?? string.Empty)
            .ToArray();

        Assert.Equal(new[] { "SuperSemantics.Vsl" }, packages);
    }

    [Fact]
    public void Governance_source_does_not_use_api_infrastructure_database_or_entity_types()
    {
        var folder = GovernanceDirectory();
        var files = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

        foreach (var file in files)
        {
            var code = string.Join('\n', File.ReadAllLines(file).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            foreach (var token in ForbiddenInSource)
            {
                Assert.False(code.Contains(token, StringComparison.Ordinal), $"{Path.GetFileName(file)} must not contain '{token}'.");
            }
        }
    }
}
