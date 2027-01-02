using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Procurement.Api.Agent;
using Procurement.Api.Presentation;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using Procurement.Identity;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Orders;

/// <summary>
/// Reading orders. Who sees what is decided here, on the server, for each order:
/// a requester sees their own, in business words; an approver sees those they may decide and those they decided, with what the decision needs; an auditor sees those in their scope,
/// read only and with everything that was recorded;
/// an administrator sees status and totals for operations, without contents, evidence or any action.
/// </summary>
public sealed partial class OrderQueries(ProcurementDbContext db, HumanIdentityDbContext people, IAuthorizationService authorization, IAccessScopes scopes)
{
    public const int MaxPage = 100;

    public async Task<OrderListView> ListAsync(ClaimsPrincipal user, OrderStatus? status, string? search, int take, int? before, CancellationToken cancellationToken)
    {
        var me = user.UserId();
        var role = user.FindFirstValue(ClaimTypes.Role);
        take = Math.Clamp(take, 1, MaxPage);

        var query = db.Orders.AsNoTracking().Include(o => o.Lines).Where(o => o.RequesterUserId != null);
        if (status is { } wanted)
        {
            query = query.Where(o => o.Status == wanted);
        }

        if (before is { } cursor)
        {
            query = query.Where(o => o.Id < cursor);
        }

        if (role == HumanRoles.Requester)
        {
            query = query.Where(o => o.RequesterUserId == me);
        }

        var decidedByMe = role == HumanRoles.Approver
            ? (await db.ApprovalRecords.AsNoTracking().Where(a => a.ApproverUserId == me).Select(a => a.OrderId).ToListAsync(cancellationToken)).ToHashSet()
            : [];
        var text = OrderService.Text(search, 100);
        var found = new List<Order>();
        var more = false;
        await foreach (var order in query.OrderByDescending(o => o.Id).AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if ((text is null || Matches(order, text, role)) && await MayListAsync(user, role, order, decidedByMe))
            {
                if (found.Count == take)
                {
                    more = true;
                    break;
                }

                found.Add(order);
            }
        }

        var summaries = await SummariesAsync(user, found, cancellationToken);
        return new OrderListView(summaries, more ? found[^1].Id : null);
    }

    public async Task<OrderDetailView> DetailAsync(ClaimsPrincipal user, int orderId, CancellationToken cancellationToken)
    {
        var order = await VisibleAsync(user, orderId, cancellationToken);
        var role = user.FindFirstValue(ClaimTypes.Role);
        var summary = (await SummariesAsync(user, [order], cancellationToken)).Single();
        var events = await db.AuditEvents.AsNoTracking().Where(e => e.OrderId == order.Id).OrderBy(e => e.Id).ToListAsync(cancellationToken);
        var names = await NamesAsync(events.Select(e => e.ActorId), cancellationToken);

        if (role == HumanRoles.Administrator)
        {
            // Operations only: what happened and when, not what was written.
            var steps = events.Select(e => History(e, names, withSummary: false)).ToList();
            return new OrderDetailView(summary, string.Empty, string.Empty, string.Empty, string.Empty, null, string.Empty, null, [], null, null, null, steps,
                "Administrators see the progress of an order. They cannot see its evidence, approve it or change it.");
        }

        var context = Context(order);
        var approvals = await db.ApprovalRecords.AsNoTracking().Where(a => a.OrderId == order.Id && a.ApproverUserId != null).OrderBy(a => a.Id).ToListAsync(cancellationToken);
        var approverNames = await NamesAsync(approvals.Select(a => a.ApproverUserId), cancellationToken);
        var decisions = approvals.Select(a => new DecisionView(
            a.Decision.ToString(), a.ApproverUserId!, Name(approverNames, a.ApproverUserId), a.ApproverRole, a.Comment, Utc(a.DecidedAtUtc), a.AuthorityLimitCents,
            a.AuthorityDepartment, a.AuthorityCostCentre, a.IsSuperseded)).ToList();
        var execution = await db.SimulatedExecutions.AsNoTracking().SingleOrDefaultAsync(x => x.OrderId == order.Id, cancellationToken);
        var budget = role is HumanRoles.Approver or HumanRoles.Auditor ? await BudgetAsync(order.CostCentreCode, cancellationToken) : null;

        var detail = new OrderDetailView(
            summary, order.Purpose, order.ItemDescription, context.Sku, context.UnitOfMeasure, context.Deadline, context.OriginalRequest,
            null, decisions, budget, execution?.SimulationReference,
            approvals.LastOrDefault(a => a.Decision == ApprovalDecision.Rejected)?.Comment,
            [],
            OrderService.SimulationNotice);

        // Only the Auditor gets the recorded result and events themselves. Everybody else gets what was put into words for them.
        switch (role)
        {
            case HumanRoles.Auditor:
                return detail with { Governance = LatestGovernance(events), Denial = OrderPresentation.Denial(order, events, decisions, inWords: false), History = events.Select(e => History(e, names, withSummary: true)).ToList() };
            case HumanRoles.Approver:
                var (governance, checks) = OrderPresentation.ForApprover(order, LatestGovernance(events), events);
                return detail with { Governance = governance, Checks = checks, Denial = OrderPresentation.Denial(order, events, decisions, inWords: true), History = OrderPresentation.History(order, events, names) };
            default:
                return detail with
                {
                    Progress = OrderPresentation.Progress(order, events, decisions),
                    Decisions = decisions.Select(OrderPresentation.ForRequester).ToList(),
                    History = OrderPresentation.History(order, events, names),
                };
        }
    }

    /// <summary>The order, if this person may see it. Otherwise "not found", so that ids cannot be probed.</summary>
    public async Task<Order> VisibleAsync(ClaimsPrincipal user, int orderId, CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking().Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == orderId && o.RequesterUserId != null, cancellationToken);
        var me = user.UserId();
        var role = user.FindFirstValue(ClaimTypes.Role);
        var decided = order is not null && role == HumanRoles.Approver
            && await db.ApprovalRecords.AsNoTracking().AnyAsync(a => a.OrderId == order.Id && a.ApproverUserId == me, cancellationToken);
        return order is not null && await MayListAsync(user, role, order, decided ? [order.Id] : []) ? order : throw OrderRefusedException.NotFound();
    }

    /// <summary>Orders whose ledger events this Auditor may investigate, using the same scope rule as the order views.</summary>
    public async Task<IReadOnlyList<Order>> AuditorVisibleOrdersAsync(ClaimsPrincipal user, string? orderNumber, CancellationToken cancellationToken)
    {
        if (user.FindFirstValue(ClaimTypes.Role) != HumanRoles.Auditor)
        {
            return [];
        }

        var query = db.Orders.AsNoTracking().Where(o => o.RequesterUserId != null);
        if (!string.IsNullOrWhiteSpace(orderNumber))
        {
            var wanted = orderNumber.Trim();
            query = query.Where(o => o.OrderNumber == wanted);
        }

        var visible = new List<Order>();
        await foreach (var order in query.OrderByDescending(o => o.Id).AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (await MayListAsync(user, HumanRoles.Auditor, order, []))
            {
                visible.Add(order);
            }
        }

        return visible;
    }

    /// <summary>
    /// What this Auditor may investigate: the orders above, and by the same rule the requests of a department and cost centre. A request whose cost centre is not known belongs to
    /// nobody's part of the organisation, so only an Auditor of the whole organisation sees it.
    /// </summary>
    public async Task<LedgerScope> AuditorScopeAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var auditor = user.FindFirstValue(ClaimTypes.Role) == HumanRoles.Auditor && user.IsFullySignedInHuman();
        var everything = auditor && (await scopes.ForAsync(user.UserId()!, HumanRoles.Auditor)).Any(g => g.Department == AccessGrant.Any && g.CostCentreCode == AccessGrant.Any);
        var known = new Dictionary<(string?, string?), bool>();
        return new LedgerScope(await AuditorVisibleOrdersAsync(user, null, cancellationToken), async (department, costCentre) =>
        {
            if (!known.TryGetValue((department, costCentre), out var allowed))
            {
                allowed = everything || (auditor
                    && (await authorization.AuthorizeAsync(user, new ProcurementResource(null, department, costCentre, null), new ProcurementRequirement(ProcurementOperation.View))).Succeeded);
                known[(department, costCentre)] = allowed;
            }

            return allowed;
        });
    }

    public async Task<IReadOnlyList<RecommendationView>> RecommendationsAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var me = user.UserId();
        var saved = await db.Recommendations.AsNoTracking().Where(r => r.RequesterUserId == me).OrderByDescending(r => r.CreatedAtUtc).Take(50).ToListAsync(cancellationToken);
        var ids = saved.Select(r => r.Id).ToList();
        var orders = await db.Orders.AsNoTracking().Where(o => o.RecommendationId != null && ids.Contains(o.RecommendationId))
            .Select(o => new { o.RecommendationId, o.Id, o.OrderNumber }).ToDictionaryAsync(o => o.RecommendationId!, cancellationToken);
        var proposals = saved.ToDictionary(r => r.Id, r => JsonSerializer.Deserialize<GovernanceProposal>(r.ProposalJson)!);
        var productIds = proposals.Values.Select(p => p.ProductId).Distinct().ToList();
        var products = await db.Products.AsNoTracking().Include(p => p.Supplier).Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        return saved.Select(r =>
        {
            var p = proposals[r.Id];
            var preview = r.GovernanceJson is null ? null : JsonSerializer.Deserialize<ProposalGovernanceSummary>(r.GovernanceJson);
            var outcome = BusinessWords.Of(
                preview?.Evaluated ?? false, preview?.Cleared ?? false, preview?.Conditions.Select(c => new RecordedCondition(c.Code, c.Passed, c.Outcome, c.Findings)).ToList() ?? [],
                new PurchaseFacts(p.ProductName ?? string.Empty, p.SupplierName ?? string.Empty, p.Quantity, p.TotalCents, p.Currency ?? string.Empty, p.CostCentreCode),
                RequesterRunView.StillOffered(products.GetValueOrDefault(p.ProductId), p.UnitPriceCents, p.SupplierId));
            var order = orders.GetValueOrDefault(r.Id);
            return new RecommendationView(r.Id, Utc(r.CreatedAtUtc), p.ProductName ?? string.Empty, p.SupplierName ?? string.Empty, p.Quantity ?? 0, p.UnitPriceCents, p.TotalCents ?? 0, p.Currency ?? string.Empty, p.CostCentreCode,
                p.OriginalRequest ?? string.Empty, outcome, order?.Id, order?.OrderNumber);
        }).ToList();
    }

    public async Task<IReadOnlyDictionary<string, string>> NamesAsync(IEnumerable<string?> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.OfType<string>().Distinct().ToList();
        return await people.Users.AsNoTracking().Where(u => wanted.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Email ?? u.Id, cancellationToken);
    }

    public static string Name(IReadOnlyDictionary<string, string> names, string? id) =>
        id is null ? "system" : names.TryGetValue(id, out var name) ? name : id;

    public static OrderContext Context(Order order) =>
        (order.ContextJson is null ? null : JsonSerializer.Deserialize<OrderContext>(order.ContextJson)) ?? new OrderContext(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, null);

    public static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>The result of a check of the order itself. The check of a repeated submission is not one: it never changes what the order was cleared with.</summary>
    public static GovernanceResultView? Parse(AuditEvent e) => OrderEventTypes.IsGovernanceResult(e.EventType) ? ResultOf(e) : null;

    /// <summary>The governance result that an event row holds, if it is one of the events that hold one.</summary>
    public static GovernanceResultView? ResultOf(AuditEvent e) =>
        (OrderEventTypes.IsGovernanceResult(e.EventType) || e.EventType == OrderEventTypes.DuplicateBlocked) && e.DetailsJson is { } json ? JsonSerializer.Deserialize<GovernanceResultView>(json) : null;

    private static GovernanceResultView? LatestGovernance(IEnumerable<AuditEvent> events) => events.Select(Parse).LastOrDefault(g => g is not null);

    private async Task<bool> MayListAsync(ClaimsPrincipal user, string? role, Order order, HashSet<int> decidedByMe)
    {
        var resource = new ProcurementResource(order.RequesterUserId, order.Department, order.CostCentreCode, order.TotalCents);
        return role switch
        {
            HumanRoles.Administrator => true, // summary only; see DetailAsync
            HumanRoles.Requester or HumanRoles.Auditor => (await authorization.AuthorizeAsync(user, resource, new ProcurementRequirement(ProcurementOperation.View))).Succeeded,
            HumanRoles.Approver => decidedByMe.Contains(order.Id) || (await authorization.AuthorizeAsync(user, resource, new ProcurementRequirement(ProcurementOperation.Decide))).Succeeded,
            _ => false,
        };
    }

    private async Task<IReadOnlyList<OrderSummaryView>> SummariesAsync(ClaimsPrincipal user, IReadOnlyList<Order> orders, CancellationToken cancellationToken)
    {
        var ids = orders.Select(o => o.Id).ToList();
        var checks = await db.AuditEvents.AsNoTracking()
            .Where(e => e.OrderId != null && ids.Contains(e.OrderId.Value)
                // A denial counts too: the catalogue can stop an order that the six conditions would still let through.
                && (e.EventType == OrderEventTypes.GovernanceCompleted || e.EventType == OrderEventTypes.RevalidationCompleted || e.EventType == OrderEventTypes.GovernanceDenied))
            .Select(e => new { e.Id, e.OrderId, e.Outcome }).ToListAsync(cancellationToken);
        var latest = checks.GroupBy(c => c.OrderId!.Value).ToDictionary(g => g.Key, g => g.OrderByDescending(c => c.Id).First().Outcome);
        var names = await NamesAsync(orders.Select(o => o.RequesterUserId), cancellationToken);

        var list = new List<OrderSummaryView>(orders.Count);
        foreach (var o in orders)
        {
            var line = o.Lines.Single();
            // An Administrator gets progress and totals, not what is being bought or from whom.
            var role = user.FindFirstValue(ClaimTypes.Role);
            var contents = role != HumanRoles.Administrator;
            var actions = await ActionsAsync(user, o);
            // The hash comes back with an action, to show which content the person was looking at. A requester who can do nothing with the order does not need it.
            var hash = role == HumanRoles.Requester ? actions.Count > 0 : contents;
            list.Add(new OrderSummaryView(
                o.Id, o.OrderNumber, o.Status.ToString(), o.Version, hash ? o.ContentHash : string.Empty, o.RequesterUserId!, Name(names, o.RequesterUserId),
                contents ? o.SupplierName : string.Empty, contents ? o.CategoryName : string.Empty, contents ? Context(o).ProductName : string.Empty,
                contents ? line.Quantity : 0, contents ? line.UnitPriceCentsSnapshot : 0, o.TotalCents, o.Currency, o.Department, o.CostCentreCode,
                o.SubmittedAtUtc is { } at ? Utc(at) : null, Utc(o.UpdatedAtUtc), role == HumanRoles.Requester ? null : latest.GetValueOrDefault(o.Id), actions));
        }

        return list;
    }

    private async Task<IReadOnlyList<string>> ActionsAsync(ClaimsPrincipal user, Order o)
    {
        var actions = new List<string>();
        var role = user.FindFirstValue(ClaimTypes.Role);
        if (role == HumanRoles.Requester && o.RequesterUserId == user.UserId())
        {
            if (o.Status == OrderStatus.GovernancePending)
            {
                actions.Add("evaluate");
            }

            if (o.Status is OrderStatus.Approved or OrderStatus.ExecutionFailed or OrderStatus.ExecutionPending or OrderStatus.Executing)
            {
                actions.Add("execute");
            }

            if (OrderTransitions.IsAllowed(o.Status, OrderStatus.Cancelled))
            {
                actions.Add("cancel");
            }
        }

        if (role == HumanRoles.Approver && o.Status == OrderStatus.PendingApproval
            && (await authorization.AuthorizeAsync(user, new ProcurementResource(o.RequesterUserId, o.Department, o.CostCentreCode, o.TotalCents), new ProcurementRequirement(ProcurementOperation.Decide))).Succeeded)
        {
            actions.Add("approve");
            actions.Add("reject");
        }

        return actions;
    }

    private async Task<BudgetView?> BudgetAsync(string costCentreCode, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var matches = await db.BudgetAllocations.AsNoTracking().Include(a => a.Commitments)
            .Where(a => a.CostCentreCode == costCentreCode && a.IsActive && a.PeriodStart <= today && a.PeriodEnd >= today).Take(2).ToListAsync(cancellationToken);
        if (matches is not [var a] || a.CommitmentsVerifiedAtUtc is null)
        {
            return null; // no reliable figure is better than a wrong one
        }

        var committed = a.Commitments.Where(c => c.Status == BudgetCommitmentStatus.Committed).Sum(c => c.AmountCents);
        return new BudgetView(a.AllocatedCents, committed, a.AllocatedCents - committed, a.Currency, a.PeriodEnd);
    }

    private static bool Matches(Order o, string text, string? role) =>
        (role == HumanRoles.Administrator // searching must not reveal what an Administrator is not shown
            ? new[] { o.OrderNumber, o.CostCentreCode, o.Department }
            : [o.OrderNumber, o.SupplierName, o.CategoryName, o.ItemDescription, o.CostCentreCode, o.Department, Context(o).ProductName])
            .Any(v => v.Contains(text, StringComparison.OrdinalIgnoreCase));

    private static OrderHistoryEntry History(AuditEvent e, IReadOnlyDictionary<string, string> names, bool withSummary) => new(
        Utc(e.OccurredAtUtc), e.EventType, e.Category ?? string.Empty, e.ActorType == ActorType.Human ? Name(names, e.ActorId) : "system", e.ActorRole,
        e.Outcome ?? string.Empty, e.ReasonCode, withSummary ? e.Summary : string.Empty);
}
