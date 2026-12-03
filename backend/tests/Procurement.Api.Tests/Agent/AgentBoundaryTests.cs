namespace Procurement.Api.Tests.Agent;

/// <summary>Source-level guard: the agent folder must not be able to reach the database, files, the network, or place orders.</summary>
public class AgentBoundaryTests
{
    private static readonly string[] Forbidden =
    {
        "DbContext", "Microsoft.EntityFrameworkCore", "Procurement.Infrastructure.Persistence", "Procurement.Core.Domain.Entities",
        "SqliteConnection", "FromSql", "ExecuteSql", "HttpClient", "System.IO.File", "File.", "Directory.", "Process.Start",
        "SubmitOrder", "CreatePurchaseOrder", "ReserveStock", "UpdateStock",
    };

    [Fact]
    public void Agent_code_does_not_reference_the_database_filesystem_network_or_ordering()
    {
        var folder = Path.Combine(AgentSource.ApiProjectDirectory(), "Agent");
        var files = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            var code = File.ReadAllLines(file).Where(l => !l.TrimStart().StartsWith("//"));
            var text = string.Join('\n', code);
            foreach (var token in Forbidden)
            {
                Assert.False(text.Contains(token, StringComparison.Ordinal), $"{Path.GetFileName(file)} must not contain '{token}'.");
            }
        }
    }

    [Fact]
    public void Agent_reads_the_catalogue_only_through_the_query_interface()
    {
        var toolbox = File.ReadAllText(Path.Combine(AgentSource.ApiProjectDirectory(), "Agent", "Tools", "CatalogueToolbox.cs"));
        Assert.Contains("ICatalogueQueries", toolbox);
    }
}
