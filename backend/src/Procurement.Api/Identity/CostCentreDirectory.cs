using Microsoft.EntityFrameworkCore;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Identity;

/// <summary>Which department a cost centre belongs to, from the budget records. The caller's word is never used for this.</summary>
public sealed class CostCentreDirectory(ProcurementDbContext db)
{
    /// <summary>Normally one. Empty when no budget record knows the cost centre.</summary>
    public async Task<IReadOnlyList<string>> DepartmentsOfAsync(string costCentreCode, CancellationToken cancellationToken)
    {
        var code = costCentreCode.Trim().ToUpperInvariant();
        return await db.BudgetAllocations.AsNoTracking().Where(a => a.CostCentreCode.ToUpper() == code).Select(a => a.Department).Distinct().ToListAsync(cancellationToken);
    }
}
