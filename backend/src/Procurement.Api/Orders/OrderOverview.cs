using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Identity;

namespace Procurement.Api.Orders;

public sealed record StatusCount(string Status, int Count);

/// <summary>
/// The start page's numbers about orders, over everything the signed-in person may see and nothing else. <see cref="Truncated"/> says that only the newest orders were counted.
/// </summary>
public sealed record OrderOverviewView(
    int Total, bool Truncated, IReadOnlyList<StatusCount> ByStatus, int NeedsYou, long NeedsYouCents, DateTime? OldestWaitingSinceUtc,
    IReadOnlyList<OrderSummaryView> NeedsYouOrders, IReadOnlyList<OrderSummaryView> Recent);

public sealed partial class OrderQueries
{
    /// <summary>The most orders that one overview looks at. Each one is checked against the person's scope, so the work must have an end.</summary>
    internal const int MaxOverview = 1000;
    private const int OverviewRows = 5;

    /// <summary>Counts the person's orders by status, and which of them wait for something this person can do now.</summary>
    public async Task<OrderOverviewView> OverviewAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var me = user.UserId();
        var role = user.FindFirstValue(ClaimTypes.Role);
        var query = db.Orders.AsNoTracking().Include(o => o.Lines).Where(o => o.RequesterUserId != null);
        if (role == HumanRoles.Requester)
        {
            query = query.Where(o => o.RequesterUserId == me);
        }

        var decidedByMe = role == HumanRoles.Approver
            ? (await db.ApprovalRecords.AsNoTracking().Where(a => a.ApproverUserId == me).Select(a => a.OrderId).ToListAsync(cancellationToken)).ToHashSet()
            : [];
        var newest = await query.OrderByDescending(o => o.Id).Take(MaxOverview + 1).ToListAsync(cancellationToken);
        var visible = new List<Order>();
        var waiting = new List<Order>();
        foreach (var order in newest.Take(MaxOverview))
        {
            if (!await MayListAsync(user, role, order, decidedByMe))
            {
                continue;
            }

            visible.Add(order);
            // "cancel" alone is a possibility, not something that waits for the person.
            if ((await ActionsAsync(user, order)).Any(a => a != "cancel"))
            {
                waiting.Add(order);
            }
        }

        var oldestFirst = waiting.OrderBy(o => o.SubmittedAtUtc ?? o.CreatedAtUtc).ToList();
        return new OrderOverviewView(
            visible.Count, newest.Count > MaxOverview,
            visible.GroupBy(o => o.Status).OrderBy(g => g.Key).Select(g => new StatusCount(g.Key.ToString(), g.Count())).ToList(),
            waiting.Count, waiting.Sum(o => o.TotalCents),
            oldestFirst.FirstOrDefault(o => o.Status == OrderStatus.PendingApproval)?.SubmittedAtUtc is { } at ? Utc(at) : null,
            await SummariesAsync(user, oldestFirst.Take(OverviewRows).ToList(), cancellationToken),
            await SummariesAsync(user, visible.Take(OverviewRows).ToList(), cancellationToken));
    }
}
