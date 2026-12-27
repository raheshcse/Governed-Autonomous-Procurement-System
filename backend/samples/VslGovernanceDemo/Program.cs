using SuperSemantics.Vsl;
using VslGovernanceDemo;
using VslGovernanceDemo.Actions;
using VslGovernanceDemo.Domain;
using VslGovernanceDemo.Governance;

// VSL governance demo: procurement proposal approval gated by a PreNode (Gamma) and an Invariant (hard policy).
// Local only: no LLM, no network, no purchase orders. Optional: --data-dir <folder> for the ledger files.

var dataDirectory = SampleDataLocator.Resolve(args);
Directory.CreateDirectory(dataDirectory);
var ledgerPath = Path.Combine(dataDirectory, $"procurement-governance-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.jsonl");

// fsync: true flushes every append to disk. It is what you would use in production.
var ledger = new VerbaLedger(new JsonlLedgerStore(ledgerPath, fsync: true));
var authority = ProcurementPolicy.CreateAuthority();
var specification = ProcurementPolicy.CreateActivatedSpecification(ledger, authority);
var action = new ProposalApprovalAction();
var runner = new GovernedProcurementRunner(ledger, specification, action);

ConsoleReport.Title("VSL governance demo: procurement proposal approval");
Console.WriteLine($"Authority     : {authority.Name}");
Console.WriteLine($"Specification : {specification.Name} v{specification.Version} (active, bound to proofing: {specification.Binding!.Proofing.VerifiedAgainst})");
Console.WriteLine($"Hard rule     : Invariant '{ProcurementPolicy.InvariantName}' -> on violation enter terminal state '{ProcurementPolicy.TerminalStateName}'");
Console.WriteLine($"Soft gate     : PreNode '{ProcurementPolicy.PreNodeName}' -> Gamma must be strictly above max({ProcurementPolicy.GammaThreshold}, 1 + delta)");
Console.WriteLine($"Ledger file   : {ledgerPath}");

var allExpectedResultsSeen = true;

var scenarios = new (string Title, string Expectation, ProcurementRequest Request, bool ShouldBeAllowed)[]
{
    ("Scenario 1: ALLOWED", "approved supplier and enough budget headroom", DemoScenarios.Allowed(), true),
    ("Scenario 2: DENIED by the PreNode", "approved supplier, but Gamma is below the bar", DemoScenarios.DeniedByPreNode(), false),
    ("Scenario 3: DENIED by the Invariant", "enough headroom, but the supplier is suspended (hard rule)", DemoScenarios.DeniedByInvariant(), false),
};

foreach (var (title, expectation, request, shouldBeAllowed) in scenarios)
{
    ConsoleReport.Scenario(title, expectation, request);
    var outcome = await runner.RunAsync(request);
    ConsoleReport.Outcome(outcome);

    var correct = outcome.Allowed == shouldBeAllowed
                  && outcome.ActionExecuted == shouldBeAllowed
                  && outcome.Enforcement == Enforcement.BeforeAction
                  && outcome.LedgerIntact;
    allExpectedResultsSeen &= correct;
}

ConsoleReport.Title("Ledger evidence");
Console.WriteLine($"Entries written          : {ledger.Store.AllEntries().Count()}");
Console.WriteLine($"Action ran for decisions : {string.Join(", ", action.ExecutedDecisionIds)}");
Console.WriteLine($"Integrity (in session)   : {ledger.VerifyIntegrity()}");

// Durability: open the same file with a brand-new store and ledger, as a later process would.
var reopened = new VerbaLedger(new JsonlLedgerStore(ledgerPath));
Console.WriteLine($"Integrity (re-read file) : {reopened.VerifyIntegrity()}");
foreach (var (decisionId, enforcement) in reopened.EnforcementByDecision())
{
    Console.WriteLine($"  {decisionId,-32} {enforcement.ToWire()}");
}

// Tamper evidence on a COPY. The real ledger file is untouched.
var tamperedPath = Path.Combine(Path.GetTempPath(), $"vsl-demo-tampered-{Guid.NewGuid():N}.jsonl");
try
{
    LedgerTamper.CopyWithEdit(ledgerPath, tamperedPath, DemoScenarios.Allowed().DecisionId, "decision-EDITED-999");
    var tampered = new VerbaLedger(new JsonlLedgerStore(tamperedPath));
    Console.WriteLine($"Integrity (edited copy)  : {tampered.VerifyIntegrity()}   <- an edit to any recorded value breaks the hash chain");
    allExpectedResultsSeen &= !tampered.VerifyIntegrity();
}
finally
{
    File.Delete(tamperedPath);
    File.Delete(tamperedPath + ".lock");
}

Console.WriteLine();
Console.WriteLine("Reminder: a passing integrity check shows the RECORD was not altered. It does not prove the approval itself was correct.");
Console.WriteLine(allExpectedResultsSeen ? "All demo expectations were met." : "A demo expectation was NOT met. See the output above.");
return allExpectedResultsSeen ? 0 : 1;
