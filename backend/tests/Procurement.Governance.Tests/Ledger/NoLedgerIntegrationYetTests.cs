namespace Procurement.Governance.Tests.Ledger;

/// <summary>
/// VerbaLedger/JSONL integration is out of scope for Phase 6.2. This guards against it being added by accident: the Governance project
/// must not use the VSL ledger types and must not do any file I/O.
/// </summary>
public class NoLedgerIntegrationYetTests
{
    private static IEnumerable<string> GovernanceCodeLines()
    {
        var backend = BoundaryPaths.BackendRoot();
        var folder = Path.Combine(backend, "governance", "Procurement.Governance");
        foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            {
                continue;
            }

            foreach (var line in File.ReadAllLines(file))
            {
                var trimmed = line.TrimStart();
                if (!trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    yield return trimmed;
                }
            }
        }
    }

    [Theory]
    [InlineData("VerbaLedger")]
    [InlineData("LedgerEntry")]
    [InlineData(".jsonl")]
    [InlineData("File.")]
    [InlineData("Directory.")]
    [InlineData("StreamWriter")]
    public void Governance_code_does_not_use_ledger_or_file_io(string token)
    {
        Assert.DoesNotContain(GovernanceCodeLines(), line => line.Contains(token, StringComparison.Ordinal));
    }
}
