using Microsoft.EntityFrameworkCore;
using Procurement.Identity;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Identity;

/// <summary>Which department a cost centre belongs to, from the budget records. The caller's word is never used for this.</summary>
public sealed class CostCentreDirectory(ProcurementDbContext db, IAccessScopes scopes)
{
    /// <summary>Normally one. Empty when no budget record knows the cost centre.</summary>
    public async Task<IReadOnlyList<string>> DepartmentsOfAsync(string costCentreCode, CancellationToken cancellationToken)
    {
        var code = costCentreCode.Trim().ToUpperInvariant();
        return await db.BudgetAllocations.AsNoTracking().Where(a => a.CostCentreCode.ToUpper() == code).Select(a => a.Department).Distinct().ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The one cost centre a requester can charge to, from the server's own records: what the person was granted, and for a grant that covers more than one ("*"), the cost centres
    /// that have a budget. Null when there are several or none: it is then the person's choice, never a guess.
    /// </summary>
    public async Task<string?> OnlyCostCentreOfAsync(string userId, CancellationToken cancellationToken)
    {
        var grants = await scopes.ForAsync(userId, HumanRoles.Requester);
        var found = grants.Where(g => g.CostCentreCode != AccessGrant.Any).Select(g => g.CostCentreCode.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        if (grants.Where(g => g.CostCentreCode == AccessGrant.Any).ToList() is { Count: > 0 } wide)
        {
            var known = await db.BudgetAllocations.AsNoTracking().Where(a => a.IsActive).Select(a => new { a.Department, a.CostCentreCode }).Distinct().ToListAsync(cancellationToken);
            found.UnionWith(known
                .Where(k => wide.Any(g => g.Department == AccessGrant.Any || string.Equals(g.Department, k.Department, StringComparison.OrdinalIgnoreCase)))
                .Select(k => k.CostCentreCode.Trim().ToUpperInvariant()));
        }

        return found.Count == 1 ? found.Single() : null;
    }
}
