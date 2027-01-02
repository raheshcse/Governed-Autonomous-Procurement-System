using Procurement.Api.Agent;
using Procurement.Api.Tests.Agent;
using Procurement.Core.Audit;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Execution;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Providers;
using Procurement.Governance.Specifications;

namespace Procurement.Api.Tests.GovernanceAudit;

/// <summary>Fictional evidence for every governance condition. Defaults give an ALLOWED decision for the fake catalogue's first product.</summary>
public sealed class FakeEvidence : ISupplierEvidenceProvider, IProductRelevanceEvaluator, IBudgetEvidenceProvider, IStockEvidenceProvider, IProposalUseEvidenceProvider
{
    public SupplierComplianceStatus SupplierStatus { get; set; } = SupplierComplianceStatus.Approved;

    public bool BudgetKnown { get; set; } = true;

    public Func<string, bool> CostCentreExists { get; set; } = _ => true;

    public bool ThrowOnStock { get; set; }

    public Action? OnStock { get; set; }

    private static EvidenceMetadata Meta() => new("fake-provider", DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1));

    public Task<SupplierEligibilityEvidence?> GetSupplierEvidenceAsync(int supplierId, int productId, CancellationToken cancellationToken) =>
        Task.FromResult<SupplierEligibilityEvidence?>(new(Meta(), supplierId, productId, supplierId, SupplierStatus));

    public Task<ProductRelevanceEvidence?> EvaluateAsync(ProductRelevanceQuery query, CancellationToken cancellationToken) =>
        Task.FromResult<ProductRelevanceEvidence?>(new(Meta(), query.RunId, query.ProductId, query.ItemDescription, true, "relevant"));

    public Task<BudgetAllocationEvidence?> GetAllocationAsync(string costCentreCode, DateOnly asOf, CancellationToken cancellationToken) =>
        Task.FromResult<BudgetAllocationEvidence?>(BudgetKnown && CostCentreExists(costCentreCode)
            ? new(Meta(), costCentreCode, asOf.AddMonths(-3), asOf.AddMonths(9), 10_000_000, "NZD")
            : null);

    public Task<BudgetCommitmentEvidence?> GetCommitmentsAsync(string costCentreCode, DateOnly asOf, CancellationToken cancellationToken) =>
        Task.FromResult<BudgetCommitmentEvidence?>(BudgetKnown && CostCentreExists(costCentreCode)
            ? new(Meta(), costCentreCode, asOf.AddMonths(-3), asOf.AddMonths(9), 1_000_000, "NZD")
            : null);

    public Task<StockOnHandEvidence?> GetOnHandAsync(int supplierId, int productId, CancellationToken cancellationToken)
    {
        OnStock?.Invoke();
        if (ThrowOnStock)
        {
            throw new InvalidOperationException("secret provider failure text");
        }

        return Task.FromResult<StockOnHandEvidence?>(new(Meta(), supplierId, productId, true, 10_000, "each"));
    }

    public Task<StockReservationEvidence?> GetReservationsAsync(int supplierId, int productId, CancellationToken cancellationToken) =>
        Task.FromResult<StockReservationEvidence?>(new(Meta(), supplierId, productId, 5, "each"));

    public Task<ProposalUseEvidence?> GetUseAsync(string proposalId, CancellationToken cancellationToken) =>
        Task.FromResult<ProposalUseEvidence?>(new(Meta(), proposalId, []));

    public async Task<ProcurementGovernanceService> ServiceAsync(GovernancePolicyOptions? options = null)
    {
        options ??= new GovernancePolicyOptions();
        var spec = await ProcurementGovernanceSpecification.CreateActivatedAsync(options);
        var collector = new GovernanceEvidenceCollector(new SystemGovernanceClock(), this, this, this, this, this);
        return new ProcurementGovernanceService(spec, options, collector);
    }
}

/// <summary>A hand-written register in memory with switches for every failure. It applies the real status rules.</summary>
public sealed class FakeRegister : IGovernanceDecisionRegister
{
    private readonly object _gate = new();
    private readonly Dictionary<string, GovernanceDecisionRecord> _rows = new();

    public Func<GovernanceDecisionRecord, Task<RegisterResult>>? OnRecord { get; set; }

    public Func<LedgerPersistenceStatus, LedgerPersistenceStatus, Task<RegisterResult>?>? OnUpdate { get; set; }

    public bool ThrowOnRecord { get; set; }

    public List<CancellationToken> TokensSeen { get; } = new();

    public int RecordCalls { get; private set; }

    public IReadOnlyList<GovernanceDecisionRecord> Rows
    {
        get
        {
            lock (_gate)
            {
                return _rows.Values.ToList();
            }
        }
    }

    public async Task<RegisterResult> RecordAsync(GovernanceDecisionRecord record, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            RecordCalls++;
            TokensSeen.Add(cancellationToken);
        }

        if (ThrowOnRecord)
        {
            throw new InvalidOperationException("secret register failure text");
        }

        if (OnRecord is not null)
        {
            var custom = await OnRecord(record);
            if (!custom.IsSuccess)
            {
                return custom;
            }
        }

        lock (_gate)
        {
            _rows[record.GovernanceDecisionId] = record;
            return new RegisterResult(RegisterOutcome.Saved, record, null);
        }
    }

    public async Task<RegisterResult> UpdateStatusAsync(string governanceDecisionId, LedgerPersistenceStatus expected, LedgerPersistenceStatus next, string? reasonCode, CancellationToken cancellationToken)
    {
        if (OnUpdate?.Invoke(expected, next) is { } injected)
        {
            return await injected;
        }

        lock (_gate)
        {
            if (!_rows.TryGetValue(governanceDecisionId, out var row))
            {
                return new RegisterResult(RegisterOutcome.NotFound, null, AuditReasonCodes.DecisionNotFound);
            }

            if (row.LatestPersistenceStatus != expected || !LedgerStatusTransitions.IsAllowed(expected, next))
            {
                return new RegisterResult(RegisterOutcome.StatusRefused, row, AuditReasonCodes.StatusMoveRefused);
            }

            var updated = new GovernanceDecisionRecord
            {
                Id = row.Id,
                GovernanceDecisionId = row.GovernanceDecisionId,
                RunId = row.RunId,
                RecordKind = row.RecordKind,
                GovernanceOutcome = row.GovernanceOutcome,
                SealedProposalHash = row.SealedProposalHash,
                EvaluatedAt = row.EvaluatedAt,
                RecordedAt = row.RecordedAt,
                SpecificationName = row.SpecificationName,
                SpecificationVersion = row.SpecificationVersion,
                PolicyConfigurationHash = row.PolicyConfigurationHash,
                InitialPersistenceStatus = row.InitialPersistenceStatus ?? (LedgerStatusTransitions.IsFinalResult(next) ? next : null),
                LatestPersistenceStatus = next,
                LastReasonCode = reasonCode,
                LastUpdatedAt = DateTimeOffset.UtcNow,
                AttemptCount = row.AttemptCount + (next == LedgerPersistenceStatus.AttemptPending ? 1 : 0),
                PreparedRecords = row.PreparedRecords,
                PreparedRecordsHash = row.PreparedRecordsHash,
            };
            _rows[governanceDecisionId] = updated;
            return new RegisterResult(RegisterOutcome.Saved, updated, null);
        }
    }

    public Task<GovernanceDecisionRecord?> FindAsync(string governanceDecisionId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_rows.GetValueOrDefault(governanceDecisionId));
        }
    }
}

/// <summary>A hand-written ledger writer seam. It writes nothing anywhere. It only returns what the test tells it to.</summary>
public sealed class FakeWriter : IAuditLedgerWriter
{
    public Func<Task<LedgerWriteResult>> Behaviour { get; set; } = () => Task.FromResult(new LedgerWriteResult(LedgerPersistenceStatus.Persisted, null, 7));

    public int Calls { get; private set; }

    public Task<LedgerWriteResult> WriteAsync(RegisteredDecision decision)
    {
        Calls++;
        return Behaviour();
    }
}

public static class Decisions
{
    public static async Task<GovernanceDecision> EvaluateAsync(FakeEvidence? evidence = null, GovernanceProposal? proposal = null)
    {
        evidence ??= new FakeEvidence();
        var service = await evidence.ServiceAsync();
        return await service.EvaluateAsync(proposal ?? Proposal());
    }

    public static GovernanceProposal Proposal() => new(
        RunId: Guid.NewGuid().ToString("N"),
        ConversationId: "conv-1",
        OriginalRequest: "I need 40 safety helmets",
        ItemDescription: "safety helmets",
        IndustryCode: "general",
        CategoryName: "Safety & PPE",
        CostCentreCode: "MFG-001",
        ProductId: 1,
        Sku: "SKU-1",
        ProductName: "Safety Helmet Yellow",
        SupplierId: 1,
        SupplierName: "Northwind Safety Supplies",
        UnitOfMeasure: "each",
        Quantity: 40,
        UnitPriceCents: 2500,
        Currency: "NZD",
        TotalCents: 100_000);
}
