using SuperSemantics.Vsl;
using VslGovernanceDemo.Actions;
using VslGovernanceDemo.Governance;

namespace VslGovernanceDemo.Tests;

/// <summary>A runner over a real JSONL ledger in a throwaway temp folder. Never touches the sample-data folder.</summary>
public sealed class DemoRig : IDisposable
{
    public DemoRig()
    {
        Folder = Path.Combine(Path.GetTempPath(), "vsl-demo-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        LedgerPath = Path.Combine(Folder, "ledger.jsonl");
        Ledger = new VerbaLedger(new JsonlLedgerStore(LedgerPath));
        Specification = ProcurementPolicy.CreateActivatedSpecification(Ledger, ProcurementPolicy.CreateAuthority());
        Runner = new GovernedProcurementRunner(Ledger, Specification, Action);
    }

    public string Folder { get; }

    public string LedgerPath { get; }

    public VerbaLedger Ledger { get; }

    public Specification Specification { get; }

    public ProposalApprovalAction Action { get; } = new();

    public GovernedProcurementRunner Runner { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a temp folder left behind is harmless.
        }
    }
}
