using System.Globalization;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Identity;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Orders;

public sealed record ReportFilter(DateOnly? From, DateOnly? To, string? Department, string? CostCentre, OrderStatus? Status);

public sealed record ReportOrderRow(
    int OrderId, string OrderNumber, string Status, string Requester, string Department, string CostCentreCode, string SupplierName, long TotalCents, string Currency,
    DateTime? SubmittedAtUtc, string? Approver, string? Decision, DateTime? DecidedAtUtc, long? AuthorityLimitCents, string? Signature, string Evidence, IReadOnlyList<string> Problems);

public sealed record ReportCount(string Name, int Count);

public sealed record ReportIncident(DateTime OccurredAtUtc, string OrderNumber, string? ReasonCode, string Actor, string Summary);

public sealed record ComplianceReportView(
    DateTime GeneratedAtUtc, string GeneratedBy, ReportFilter Filter, LedgerStatusView Ledger, bool Truncated, int OrderCount,
    IReadOnlyList<ReportCount> ByStatus, IReadOnlyList<ReportCount> Decisions, IReadOnlyList<ReportCount> FailedConditions, IReadOnlyList<ReportCount> CryptographicResults,
    IReadOnlyList<ReportCount> EvidenceResults, int ExecutionFailures, IReadOnlyList<ReportIncident> SecurityIncidents, IReadOnlyList<string> PolicyExceptions,
    IReadOnlyList<ReportOrderRow> Orders, string Notice);

/// <summary>
/// A report for an auditor, built only from what is recorded and checked at the time of asking. It covers at most <see cref="MaxOrders"/> orders (newest first) and says
/// so when there are more. It describes this system's records; it is not a certification of compliance with any law or standard.
/// </summary>
public sealed class ComplianceReportService(
    ProcurementDbContext db,
    OrderEvidenceService evidence,
    IAuthorizationService authorization,
    TimeProvider time)
{
    public const int MaxOrders = 500;

    public async Task<ComplianceReportView> BuildAsync(ClaimsPrincipal user, ReportFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.From > filter.To)
        {
            throw OrderRefusedException.Invalid("The first date is after the last date.");
        }

        var query = db.Orders.AsNoTracking().Include(o => o.Lines).Where(o => o.RequesterUserId != null);
        if (filter.From is { } from)
        {
            var start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            query = query.Where(o => o.SubmittedAtUtc >= start);
        }

        if (filter.To is { } to && to < DateOnly.MaxValue)
        {
            var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            query = query.Where(o => o.SubmittedAtUtc < end);
        }

        if (OrderService.Text(filter.Department, 100) is { } department)
        {
            query = query.Where(o => o.Department == department);
        }

        if (OrderService.Text(filter.CostCentre, 40)?.ToUpperInvariant() is { } costCentre)
        {
            query = query.Where(o => o.CostCentreCode == costCentre);
        }

        if (filter.Status is { } status)
        {
            query = query.Where(o => o.Status == status);
        }

        var orders = new List<Order>();
        var truncated = false;
        await foreach (var order in query.OrderByDescending(o => o.Id).AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            var resource = new ProcurementResource(order.RequesterUserId, order.Department, order.CostCentreCode, order.TotalCents);
            if (!(await authorization.AuthorizeAsync(user, resource, new ProcurementRequirement(ProcurementOperation.View))).Succeeded)
            {
                continue;
            }

            if (orders.Count == MaxOrders)
            {
                truncated = true;
                break;
            }

            orders.Add(order);
        }

        var (ledger, views) = await evidence.ForManyAsync(orders, cancellationToken);
        var byId = views.ToDictionary(v => v.OrderId);

        var rows = orders.Select(o =>
        {
            var v = byId[o.Id];
            var decision = v.Approvals.LastOrDefault();
            return new ReportOrderRow(o.Id, o.OrderNumber, o.Status.ToString(), v.Requester, o.Department, o.CostCentreCode, o.SupplierName, o.TotalCents, o.Currency,
                o.SubmittedAtUtc is { } at ? OrderQueries.Utc(at) : null, decision?.Approver, decision?.Decision, decision?.DecidedAtUtc, decision?.AuthorityLimitCents,
                decision?.Signature, v.Overall, v.Problems);
        }).ToList();

        var allEvents = views.SelectMany(v => v.Events.Select(e => (v.OrderNumber, Event: e))).ToList();
        var conditions = views.SelectMany(v => v.GovernanceDecisions).Where(d => !d.Cleared)
            .SelectMany(d => d.Conditions.Where(c => !c.Passed).Select(c => c.Code));
        var terminal = views.SelectMany(v => v.GovernanceDecisions).Count(d => d.Outcome == "TerminalState");

        // An order whose records do not all check out is an exception whatever its status: nothing about it may be read as confirmed.
        var exceptions = views.Where(v => v.Overall != EvidenceStates.Verified)
            .Select(v => $"{v.OrderNumber}: the evidence does not verify ({v.Problems.FirstOrDefault() ?? v.Overall}).").ToList();
        foreach (var v in views.Where(v => v.Status == nameof(OrderStatus.Executed)))
        {
            var approved = v.Approvals.Any(a => a.Decision == nameof(ApprovalDecision.Approved) && !a.Superseded && a.Signature == EvidenceStates.Verified);
            var cleared = v.GovernanceDecisions.Any(d => d.Stage == "execution" && d.Cleared);
            if (!approved || !cleared)
            {
                exceptions.Add($"{v.OrderNumber} was executed without {(approved ? "a recorded governance clearance at execution" : "a verifiable approval")}.");
            }
        }

        return new ComplianceReportView(
            time.GetUtcNow().UtcDateTime, user.Identity?.Name ?? user.UserId() ?? string.Empty, filter, ledger, truncated, orders.Count,
            Count(rows.Select(r => r.Status)),
            [
                new("Approved", allEvents.Count(e => e.Event.EventType == OrderEventTypes.Approved)),
                new("Rejected", allEvents.Count(e => e.Event.EventType == OrderEventTypes.Rejected)),
                new("Governance denied", allEvents.Count(e => e.Event.EventType == OrderEventTypes.GovernanceDenied)),
                new("Terminal state", terminal),
            ],
            Count(conditions),
            Count(views.SelectMany(v => v.Approvals.Select(a => "Approval signature " + a.Signature))),
            Count(views.Select(v => v.Overall)),
            allEvents.Count(e => e.Event.EventType == OrderEventTypes.ExecutionFailed),
            allEvents.Where(e => e.Event.Category == OrderEventCategories.SecurityIncident)
                .Select(e => new ReportIncident(e.Event.OccurredAtUtc, e.OrderNumber, e.Event.ReasonCode, e.Event.Actor, e.Event.Summary)).ToList(),
            exceptions, rows,
            "Built from the records of this system at the time shown. \"Verified\" means the checks named in the evidence view passed; it is not a certification.");
    }

    public static string Csv(ComplianceReportView report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var text = new StringBuilder();
        text.AppendLine("OrderNumber,Status,Requester,Department,CostCentre,Supplier,Total,Currency,SubmittedUtc,Approver,Decision,DecidedUtc,ApprovalSignature,Evidence,Problems");
        foreach (var r in report.Orders)
        {
            text.AppendLine(string.Join(",", new[]
            {
                r.OrderNumber, r.Status, r.Requester, r.Department, r.CostCentreCode, r.SupplierName,
                (r.TotalCents / 100m).ToString("0.00", CultureInfo.InvariantCulture), r.Currency,
                r.SubmittedAtUtc?.ToString("O", CultureInfo.InvariantCulture), r.Approver, r.Decision, r.DecidedAtUtc?.ToString("O", CultureInfo.InvariantCulture),
                r.Signature, r.Evidence, string.Join(" ", r.Problems),
            }.Select(Cell)));
        }

        return text.ToString();
    }

    /// <summary>Quoted, and never read as a formula by a spreadsheet.</summary>
    internal static string Cell(string? value)
    {
        var text = (value ?? string.Empty).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
        if (text.Length > 0 && "=+-@\t".Contains(text[0], StringComparison.Ordinal))
        {
            text = "'" + text;
        }

        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static List<ReportCount> Count(IEnumerable<string> names) =>
        names.GroupBy(n => n).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new ReportCount(g.Key, g.Count())).ToList();
}
