using System.Globalization;
using SuperSemantics.Vsl;
using VslGovernanceDemo.Domain;
using VslGovernanceDemo.Governance;

namespace VslGovernanceDemo;

/// <summary>Plain console output that explains each decision and the ledger evidence behind it.</summary>
public static class ConsoleReport
{
    public static void Title(string text)
    {
        Console.WriteLine();
        Console.WriteLine(new string('=', 78));
        Console.WriteLine(text);
        Console.WriteLine(new string('=', 78));
    }

    public static void Scenario(string title, string expectation, ProcurementRequest request)
    {
        Title(title);
        Console.WriteLine($"Expected     : {expectation}");
        Console.WriteLine($"Decision id  : {request.DecisionId}");
        Console.WriteLine($"Request      : {request.Quantity} x {request.Description} @ {Money(request.UnitPriceCents)} from {request.SupplierName} [{request.SupplierStatus}]");
        Console.WriteLine($"Total/Budget : {Money(request.TotalCents)} / {Money(request.BudgetCents)}");
        var gamma = ProcurementPolicy.EstimateGamma(request);
        Console.WriteLine($"Gamma (supplied by this app's monitor, not by VSL): gamma_hat = {gamma.GammaHat:F4}, delta = {gamma.DeltaEstimationError:F2}, " +
                          $"required > {gamma.RequiredGammaHat(ProcurementPolicy.GammaThreshold):F4}");
    }

    public static void Outcome(GovernanceOutcome outcome)
    {
        Console.WriteLine();
        Console.WriteLine($"Governance decision : {(outcome.Allowed ? "ALLOWED" : "DENIED")}");
        if (!outcome.Allowed)
        {
            Console.WriteLine($"  Denied by         : {outcome.DeniedBy}");
            Console.WriteLine($"  Reason            : {outcome.Reason}");
            if (outcome.TerminalStateName is not null)
            {
                Console.WriteLine($"  Terminal state    : {outcome.TerminalStateName} (hard rule: no retry, no fallback)");
            }
        }

        Console.WriteLine($"Protected action ran: {(outcome.ActionExecuted ? "YES (simulated approval only; no purchase order exists)" : "NO (blocked before any side effect)")}");
        Console.WriteLine("Ledger records for this decision:");
        foreach (var entry in outcome.Evidence)
        {
            Console.WriteLine($"  #{entry.Sequence} {Describe(entry)}   hash={entry.EntryHash[..12]}...");
        }

        Console.WriteLine($"Enforcement (read from record order): {outcome.Enforcement.ToWire()}");
        Console.WriteLine($"Ledger hash chain intact            : {outcome.LedgerIntact}");
    }

    public static string Describe(LedgerEntry entry)
    {
        if (LedgerEvidence.IsAction(entry))
        {
            return $"ACTION        name={LedgerEvidence.ActionName(entry)}";
        }

        if (LedgerEvidence.IsGateDecision(entry))
        {
            var text = $"GATE DECISION gate={LedgerEvidence.GateName(entry)} allowed={LedgerEvidence.GateAllowed(entry)}";
            if (LedgerEvidence.Number(entry, "gamma_hat") is { } gamma)
            {
                text += string.Create(CultureInfo.InvariantCulture, $" gamma_hat={gamma:F4} required={LedgerEvidence.Number(entry, "required_gamma_hat"):F4}");
            }

            return text;
        }

        return entry.EntryType.ToString();
    }

    public static string Money(long cents) => string.Create(CultureInfo.InvariantCulture, $"{cents / 100m:N2} NZD");
}
