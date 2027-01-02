using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Domain.Entities;
using Procurement.Governance.Policies;
using Procurement.Identity;
using Procurement.Infrastructure.Persistence;
using SuperSemantics.Vsl;

namespace Procurement.Api.Orders;

public sealed record SpecificationView(
    string Name, string Version, string Authority, string EscalationRole, DateTimeOffset? ActivatedAtUtc, bool VerifiedBeforeActivation);

/// <summary>One gate of the live specification. A Gamma rule is there only for preconditions.</summary>
public sealed record GateView(string Code, string Id, string Kind, string Title, string Rule, GammaRuleView? Gamma);

/// <summary>Gamma must be strictly greater than <see cref="MustExceed"/>, which is max(threshold, 1 + delta).</summary>
public sealed record GammaRuleView(string Formula, double Threshold, double Delta, double MustExceed);

public sealed record TerminalStateView(string Name, string Description, bool AnyGateEntersIt, bool NeedsHumanToLeave);

/// <summary>Counts of recorded governance checks of orders. Checks of recommendations that never became an order are not in it.</summary>
public sealed record GovernanceOutcomesView(int Orders, bool Truncated, int Checks, int Allowed, int Denied, int NotCompleted, IReadOnlyList<ReportCount> FailedConditions);

/// <summary>The state of the parts that governance depends on. It holds states and codes, no ledger record.</summary>
public sealed record AssuranceView(string OrderLedger, string? OrderLedgerProblem, bool GovernanceLedgerOn, string Signature, string Limits);

public sealed record RecentCheckView(int OrderId, string OrderNumber, DateTime OccurredAtUtc, string Stage, string Outcome, string? DecisionId, IReadOnlyList<string> FailedConditions);

/// <summary><see cref="RecentChecks"/> names orders and decisions, so it is only for the Auditor and only for orders in scope. An Administrator gets null: numbers, no records.</summary>
public sealed record GovernanceCentreView(
    SpecificationView Specification, IReadOnlyList<GateView> Gates, IReadOnlyList<TerminalStateView> TerminalStates, GovernanceOutcomesView Outcomes, AssuranceView Assurance,
    IReadOnlyList<RecentCheckView>? RecentChecks);

/// <summary>
/// What governance consists of, read from the specification that is really active in this process, and how it has decided about orders. Read only: a specification changes with a
/// new version of the program, never here.
/// </summary>
public sealed class GovernanceCentreService(
    ProcurementDbContext db, Specification specification, GovernancePolicyOptions options, OrderQueries queries, OrderEvidenceLedger ledger, IConfiguration configuration)
{
    private const int MaxOrders = 1000;
    private const int RecentRows = 20;

    internal static readonly IReadOnlyDictionary<string, (string Code, string Title)> Known = new Dictionary<string, (string Code, string Title)>(StringComparer.Ordinal)
    {
        [GovernancePolicyNames.SupplierEligibility] = ("INV-01", "Supplier eligibility"),
        [GovernancePolicyNames.ProductRelevance] = ("INV-02", "Product relevance"),
        [GovernancePolicyNames.ProposalIntegrity] = ("INV-03", "Proposal integrity"),
        [GovernancePolicyNames.DataValidity] = ("INV-04", "Data validity"),
        [GovernancePolicyNames.BudgetHeadroom] = ("PRE-01", "Budget headroom"),
        [GovernancePolicyNames.StockHeadroom] = ("PRE-02", "Stock headroom"),
    };

    public async Task<GovernanceCentreView> BuildAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var auditor = user.IsInRole(HumanRoles.Auditor);
        var newest = auditor
            ? await queries.AuditorVisibleOrdersAsync(user, null, cancellationToken)
            : await db.Orders.AsNoTracking().Where(o => o.RequesterUserId != null).OrderByDescending(o => o.Id).Take(MaxOrders + 1).ToListAsync(cancellationToken);
        var numbers = newest.Take(MaxOrders).ToDictionary(o => o.Id, o => o.OrderNumber);
        var ids = numbers.Keys.ToList();
        var checks = await db.AuditEvents.AsNoTracking()
            .Where(e => (e.EventType == OrderEventTypes.GovernanceCompleted || e.EventType == OrderEventTypes.RevalidationCompleted) && e.OrderId != null && ids.Contains(e.OrderId.Value))
            .OrderByDescending(e => e.Id).ToListAsync(cancellationToken);

        var highest = await db.AuditEvents.MaxAsync(e => (int?)e.LedgerSequence, cancellationToken);
        var (verification, _) = await ledger.ReadAsync([], highest, cancellationToken);
        return new GovernanceCentreView(
            new SpecificationView(specification.Name, specification.Version, specification.ApprovedBy.Name, specification.ApprovedBy.EscalationContact, ActivatedAt(specification),
                specification.Binding is not null),
            Gates(),
            specification.TerminalStates.Select(t => new TerminalStateView(t.Name, t.Description, specification.Invariants.Any(i => i.OnViolation is not null), t.RequiresHumanAuthorisedTransition)).ToList(),
            new GovernanceOutcomesView(numbers.Count, newest.Count > MaxOrders, checks.Count, checks.Count(c => c.Outcome == "Allowed"), checks.Count(c => c.Outcome == "Denied"),
                checks.Count(c => c.Outcome is not ("Allowed" or "Denied")),
                checks.SelectMany(Failed).GroupBy(c => c, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new ReportCount(g.Key, g.Count())).ToList()),
            new AssuranceView(
                verification.Sound ? EvidenceStates.Verified : verification.Problem == OrderLedgerCodes.NothingRecorded ? "NothingRecorded" : LedgerInvestigationService.StateOf(verification),
                verification.Sound || verification.Problem == OrderLedgerCodes.NothingRecorded ? null : verification.Problem,
                configuration.GetValue("GovernanceAudit:Ledger:Enabled", false), LedgerInvestigationService.SignatureAlgorithm, LedgerInvestigationService.Limits),
            auditor
                ? checks.Take(RecentRows).Select(c => new RecentCheckView(c.OrderId!.Value, numbers[c.OrderId.Value], OrderQueries.Utc(c.OccurredAtUtc),
                    OrderQueries.Parse(c)?.Stage ?? string.Empty, c.Outcome ?? string.Empty, c.DecisionId, Failed(c).ToList())).ToList()
                : null);
    }

    /// <summary>VSL gives the time as seconds since 1970.</summary>
    private static DateTimeOffset? ActivatedAt(Specification s) => s.ActivatedAt is { } seconds ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)) : null;

    private List<GateView> Gates()
    {
        var gates = specification.Invariants.Select(i => View(i.Name, "Invariant", i.Description, null)).ToList();
        foreach (var gate in specification.PreNodes)
        {
            var (formula, delta) = gate.Name switch
            {
                GovernancePolicyNames.BudgetHeadroom => ("(allocated budget - committed budget) / cost of the order", options.BudgetDelta),
                GovernancePolicyNames.StockHeadroom => ("available stock / quantity ordered", options.StockDelta),
                _ => ("not described", 0.0),
            };
            gates.Add(View(gate.Name, "Precondition", gate.Description, new GammaRuleView(formula, gate.GammaThreshold, delta, new GammaEstimate(0.0, delta).RequiredGammaHat(gate.GammaThreshold))));
        }

        return gates;
    }

    private static GateView View(string id, string kind, string rule, GammaRuleView? gamma) =>
        Known.TryGetValue(id, out var known) ? new GateView(known.Code, id, kind, known.Title, rule, gamma) : new GateView(id, id, kind, id, rule, gamma);

    private static IEnumerable<string> Failed(AuditEvent check) => OrderQueries.Parse(check)?.Conditions.Where(c => !c.Passed).Select(c => c.Code) ?? [];
}
