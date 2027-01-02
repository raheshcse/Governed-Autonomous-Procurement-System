using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AuditLedger.Format;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Procurement.Api.Agent;
using Procurement.Api.Identity;
using Procurement.Api.Presentation;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Audit;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using Procurement.Governance.Providers;
using Procurement.Identity;
using Procurement.Infrastructure.Budget;
using Procurement.Infrastructure.Orders;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Orders;

/// <summary>
/// The order workflow. Every rule is checked here, on the server, at the time of the action:
/// recommendation -> submission by its requester -> governance -> approval queue -> decision by an authorised approver -> simulated execution by the requester.
///
/// Three things stay separate: an agent recommends, governance clears or refuses, a person approves. None stands in for another. The agent has no reference to this class.
/// </summary>
public sealed class OrderService(
    ProcurementDbContext db,
    OrderJournal journal,
    OrderEvidenceLedger ledger,
    IOrderSigner signer,
    IProposalGovernanceGate gate,
    IGovernanceClock governanceClock,
    BudgetEvaluationScope budgetScope,
    ProposalUseScope useScope,
    IAuthorizationService authorization,
    IAccessScopes scopes,
    CostCentreDirectory costCentres,
    ISimulatedExecutor executor,
    OrderDecisionTurn turn,
    RecommendationEvidence requests,
    TimeProvider time,
    RequestCorrelation correlation,
    ILogger<OrderService> logger)
{
    internal const string SimulationNotice = "Execution is a simulation. No supplier is contacted, nothing is ordered and no money moves.";
    internal const int MaxTextLength = 500;

    // ------------------------------------------------------------------ submission

    /// <summary>
    /// Turns one of the caller's own recommendations into an order and runs governance on it. The identity of a submission is the recommendation: asking again, whether by mistake,
    /// after a timeout or at the same time, gives the order that exists, changes nothing about it and is recorded as a duplicate. The unique index on the recommendation id
    /// is the last word. A new recommendation for the same product is a new request and is not a duplicate.
    /// </summary>
    public async Task<OrderSubmission> SubmitAsync(ClaimsPrincipal user, SubmitOrderRequest request, CancellationToken cancellationToken)
    {
        var me = Actor(user, HumanRoles.Requester);
        var purpose = Text(request.Purpose) ?? throw OrderRefusedException.Invalid("Say what the order is for.");
        using var held = await turn.TakeAsync(cancellationToken);

        var recommendation = await db.Recommendations.AsNoTracking().SingleOrDefaultAsync(r => r.Id == request.RecommendationId, cancellationToken);
        if (recommendation is null || recommendation.RequesterUserId != me.Id)
        {
            throw new OrderRefusedException("RECOMMENDATION_NOT_FOUND", "There is no such recommendation of yours.", StatusCodes.Status404NotFound);
        }

        if (await OrderOfAsync(recommendation.Id, cancellationToken) is { } existing)
        {
            await RecordDuplicateAsync(existing, recommendation, me);
            return new OrderSubmission(existing, AlreadySubmitted: true);
        }

        if (Hashing.Sha256Hex(Encoding.UTF8.GetBytes(recommendation.ProposalJson)) != recommendation.ProposalHash
            || JsonSerializer.Deserialize<GovernanceProposal>(recommendation.ProposalJson) is not { } proposal)
        {
            await journal.RecordSecurityAsync(SecurityEventTypes.OrderSecurityFailure, me.Id, $"recommendation {recommendation.Id} does not match its hash");
            throw await RefuseSubmissionAsync(me, recommendation, null, null,
                new OrderRefusedException("RECOMMENDATION_INTEGRITY_FAILED", "This recommendation cannot be used. Ask the assistant again."), securityIncident: true);
        }

        (string Code, string Department) costCentre;
        try
        {
            costCentre = await CostCentreForAsync(user, me, proposal.CostCentreCode, request.CostCentreCode, cancellationToken);
        }
        catch (OrderRefusedException refusal) when (refusal.Status == StatusCodes.Status403Forbidden) // an answer to a wrongly filled in form (400) is not a refusal
        {
            var chosen = proposal.CostCentreCode ?? request.CostCentreCode!.Trim().ToUpperInvariant();
            throw await RefuseSubmissionAsync(me, recommendation, proposal with { CostCentreCode = chosen }, (await costCentres.DepartmentsOfAsync(chosen, cancellationToken)).SingleOrDefault(), refusal);
        }

        var product = await db.Products.AsNoTracking().Include(p => p.Category).Include(p => p.Supplier).SingleOrDefaultAsync(p => p.Id == proposal.ProductId, cancellationToken);
        if (product is null || !RequesterRunView.SameInCatalogue(product, proposal.UnitPriceCents, proposal.SupplierId)
            || proposal.Quantity is not { } quantity || quantity <= 0 || proposal.TotalCents is not { } total || total != quantity * proposal.UnitPriceCents
            || proposal.Currency != Procurement.Core.Domain.Currency.Code)
        {
            throw await RefuseSubmissionAsync(me, recommendation, proposal with { CostCentreCode = costCentre.Code }, costCentre.Department,
                new OrderRefusedException("RECOMMENDATION_STALE", "The catalogue has changed since this recommendation. Ask the assistant again."));
        }

        var now = time.GetUtcNow().UtcDateTime;
        int orderId;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            // This transaction holds the database's write lock. If another process was faster since the first look, its order is visible now.
            if (await OrderOfAsync(recommendation.Id, cancellationToken) is { } theirs)
            {
                await transaction.DisposeAsync();
                await RecordDuplicateAsync(theirs, recommendation, me);
                return new OrderSubmission(theirs, AlreadySubmitted: true);
            }

            var next = (await db.Orders.MaxAsync(o => (int?)o.Id, cancellationToken) ?? 0) + 1;
            var order = new Order
            {
                OrderNumber = $"PO-{next:D6}",
                Status = OrderStatus.Draft,
                CreatedByType = ActorType.Human,
                RequesterUserId = me.Id,
                RecommendationId = recommendation.Id,
                Department = costCentre.Department,
                CostCentreCode = costCentre.Code,
                CategoryName = product.Category.Name,
                IndustryCode = proposal.IndustryCode ?? string.Empty,
                ItemDescription = Text(proposal.ItemDescription) ?? string.Empty,
                SupplierId = product.SupplierId,
                SupplierName = product.Supplier.Name,
                TotalCents = total,
                Purpose = purpose,
                ContextJson = JsonSerializer.Serialize(new OrderContext(
                    proposal.ConversationId ?? string.Empty, Text(proposal.OriginalRequest, 2000) ?? string.Empty, product.Sku, product.Name, product.UnitOfMeasure, recommendation.Deadline)),
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                Lines = [new OrderLine { ProductId = product.Id, Quantity = quantity, UnitPriceCentsSnapshot = proposal.UnitPriceCents, LineTotalCents = total }],
            };
            order.ContentHash = OrderSnapshot.Hash(order);
            db.Orders.Add(order);
            await db.SaveChangesAsync(cancellationToken); // gives the order its database id

            var created = journal.NewEvent(order, OrderEventTypes.Created, OrderEventCategories.HumanAction, me, "Recorded", "Order created from recommendation " + recommendation.Id + ".");
            Move(order, OrderStatus.Submitted);
            order.SubmittedAtUtc = now;
            var submitted = journal.NewEvent(order, OrderEventTypes.Submitted, OrderEventCategories.HumanAction, me, "Recorded", "Submitted for governance review.");
            Move(order, OrderStatus.GovernancePending);
            await journal.CommitAsync(transaction, order, [created, submitted], cancellationToken);
            orderId = order.Id;
        }

        await EvaluateSubmissionAsync(orderId, me, cancellationToken);
        return new OrderSubmission(orderId, AlreadySubmitted: false);
    }

    /// <summary>There is no order that could hold this refusal, so it is recorded with the request. Returns what is to be thrown.</summary>
    private async Task<OrderRefusedException> RefuseSubmissionAsync(
        OrderActor me, Recommendation recommendation, GovernanceProposal? proposal, string? department, OrderRefusedException refusal, bool securityIncident = false)
    {
        await requests.SubmissionRefusedAsync(me, recommendation, proposal, department, refusal, securityIncident);
        OrderMetrics.Refusal(refusal.Code);
        return refusal;
    }

    private Task<int?> OrderOfAsync(string recommendationId, CancellationToken cancellationToken) =>
        db.Orders.AsNoTracking().Where(o => o.RecommendationId == recommendationId).Select(o => (int?)o.Id).SingleOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Asks governance about the repeated proposal (INV-03 names the order it already has) and adds one event to that order. The order itself, its status, its version and the
    /// governance decision it was cleared with stay as they are. Best effort: no order is made either way, so the answer does not depend on this record.
    /// </summary>
    private async Task RecordDuplicateAsync(int orderId, Recommendation recommendation, OrderActor me)
    {
        try
        {
            var order = await LoadAsync(orderId, CancellationToken.None) ?? throw OrderRefusedException.NotFound();
            var check = JsonSerializer.Deserialize<GovernanceProposal>(recommendation.ProposalJson) is { } proposal
                ? await gate.EvaluateProposalAsync(proposal with { CostCentreCode = order.CostCentreCode }, CancellationToken.None)
                : ProposalGovernanceGate.NotEvaluated("Error");
            var refused = check.Conditions.Where(c => !c.Passed).Select(c => c.Code).ToList();
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
            await journal.CommitAsync(transaction, order,
                [journal.NewEvent(order, OrderEventTypes.DuplicateBlocked, OrderEventCategories.GovernanceDecision, me, "Refused",
                    $"The same recommendation was submitted again. No second order was made; this order stays as it is. Governance on the repeat: {check.Decision}{(refused.Count > 0 ? " (" + string.Join(", ", refused) + ")" : string.Empty)}.",
                    "DUPLICATE_RECOMMENDATION",
                    JsonSerializer.Serialize(new GovernanceResultView(check.Audit?.GovernanceDecisionId, check.Decision, check.Cleared, Views(check), time.GetUtcNow().UtcDateTime, "repeated submission")),
                    check.Audit?.GovernanceDecisionId)],
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is OrderLedgerException or OrderRefusedException or DbUpdateException or JsonException)
        {
            logger.LogWarning("A repeated submission could not be recorded ({ErrorType}). No second order was made. Correlation {CorrelationId}.", ex.GetType().Name, correlation.Id);
        }

        OrderMetrics.Refusal("DUPLICATE_RECOMMENDATION");
    }

    /// <summary>Runs governance again for an order whose check could not be completed.</summary>
    public async Task EvaluateAsync(ClaimsPrincipal user, int orderId, CancellationToken cancellationToken)
    {
        var me = Actor(user, HumanRoles.Requester);
        using var held = await turn.TakeAsync(cancellationToken);
        var order = await OwnAsync(me, orderId, cancellationToken);
        if (order.Status != OrderStatus.GovernancePending)
        {
            await RefuseAsync(order, me, "NOT_AWAITING_GOVERNANCE", "This order is not waiting for a governance check.", StatusCodes.Status409Conflict, securityType: null);
        }

        await EvaluateSubmissionAsync(orderId, me, cancellationToken);
    }

    private async Task EvaluateSubmissionAsync(int orderId, OrderActor me, CancellationToken cancellationToken)
    {
        var order = await LoadAsync(orderId, cancellationToken) ?? throw OrderRefusedException.NotFound();
        await RequireIntactAsync(order, me);
        var started = journal.NewEvent(order, OrderEventTypes.GovernanceStarted, OrderEventCategories.SystemOperation, OrderActor.System, "Recorded", "Governance check of the submitted order started.");
        var check = await GovernAsync(order, excludeOwnCommitment: false, cancellationToken);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        order.LatestDecisionId = check.DecisionId;
        var events = new List<AuditEvent> { started, Completed(order, check, Submission) };
        if (check.Cleared)
        {
            Move(order, OrderStatus.PendingApproval);
            events.Add(journal.NewEvent(order, OrderEventTypes.EnteredApprovalQueue, OrderEventCategories.SystemOperation, OrderActor.System, "Recorded", "Waiting for a human approver.", decisionId: check.DecisionId));
        }
        else if (check.Denied)
        {
            Move(order, OrderStatus.GovernanceDenied);
            events.Add(Denial(order, check, "GOVERNANCE_DENIED", "Governance did not clear the order: " + check.FailedText));
        }
        else
        {
            Touch(order); // stays GovernancePending: no result, no queue
        }

        await journal.CommitAsync(transaction, order, events, cancellationToken);
    }

    // ------------------------------------------------------------------ approval

    /// <summary>Records once per approver and version that the order was opened for review. Opening it decides nothing.</summary>
    public async Task ReviewAsync(ClaimsPrincipal user, int orderId, CancellationToken cancellationToken)
    {
        var me = Actor(user, HumanRoles.Approver);
        using var held = await turn.TakeAsync(cancellationToken);
        var order = await DecidableAsync(user, me, orderId, cancellationToken);
        if (order.Status != OrderStatus.PendingApproval
            || await db.AuditEvents.AnyAsync(e => e.OrderId == order.Id && e.OrderVersion == order.Version && e.ActorId == me.Id && e.EventType == OrderEventTypes.ReviewStarted, cancellationToken))
        {
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await journal.CommitAsync(transaction, order, [journal.NewEvent(order, OrderEventTypes.ReviewStarted, OrderEventCategories.HumanAction, me, "Recorded", "Opened for approval review.")], cancellationToken);
    }

    public async Task ApproveAsync(ClaimsPrincipal user, int orderId, OrderActionRequest request, CancellationToken cancellationToken)
    {
        var me = Actor(user, HumanRoles.Approver);
        var reason = Text(request.Reason);
        using var held = await turn.TakeAsync(cancellationToken);
        var order = await DecidableAsync(user, me, orderId, cancellationToken);
        await RequirePendingAsync(order, me);
        await RequireSeenAsync(order, me, request);
        await RequireIntactAsync(order, me);
        await RequireQueuedEvidenceAsync(order, me);

        await RecordStartAsync(order, OrderEventTypes.GovernanceStarted, "Governance check before the approval started.");
        bool changed;
        long committedBefore;
        GovernanceCheck check;
        try
        {
            changed = await CatalogueChangedAsync(order, cancellationToken);
            committedBefore = await CommittedCentsAsync(order.CostCentreCode, cancellationToken);
            check = await GovernAsync(order, excludeOwnCommitment: false, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await RecordInterruptionAsync(order, Approval);
            throw;
        }

        if (changed)
        {
            await InvalidateAsync(order, me, "CATALOGUE_CHANGED", "The price, supplier or product changed after the governance check.", cancellationToken, Completed(order, check, Approval), check);
        }

        if (check.Denied)
        {
            await InvalidateAsync(order, me, "GOVERNANCE_DENIED", "Governance no longer clears the order: " + check.FailedText, cancellationToken, Completed(order, check, Approval), check);
        }

        if (!check.Cleared)
        {
            await RefuseAsync(order, me, "GOVERNANCE_UNAVAILABLE", "Governance could not be checked and recorded, so the order cannot be approved now.", StatusCodes.Status503ServiceUnavailable, securityType: null,
                Completed(order, check, Approval));
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await CommittedCentsAsync(order.CostCentreCode, cancellationToken) != committedBefore)
        {
            await transaction.DisposeAsync(); // the refusal is recorded in a transaction of its own
            await RefuseAsync(order, me, "BUDGET_CHANGED", "The committed budget changed while the order was being checked. Try again.", StatusCodes.Status409Conflict, securityType: null);
        }

        var allocation = await AllocationAsync(order.CostCentreCode, cancellationToken);
        if (allocation is null)
        {
            await transaction.DisposeAsync();
            await RefuseAsync(order, me, "BUDGET_UNAVAILABLE", "There is no single active budget for this cost centre.", StatusCodes.Status409Conflict, securityType: null);
        }

        var approval = await DecisionRecordAsync(order, me, ApprovalDecision.Approved, reason, check.DecisionId, cancellationToken);
        db.ApprovalRecords.Add(approval);
        var now = time.GetUtcNow().UtcDateTime;
        db.BudgetCommitments.Add(new BudgetCommitment
        {
            AllocationId = allocation!.Id, Reference = order.OrderNumber, AmountCents = order.TotalCents, Currency = order.Currency,
            Status = BudgetCommitmentStatus.Committed, OrderId = order.Id, CreatedAtUtc = now, UpdatedAtUtc = now,
        });
        order.LatestDecisionId = check.DecisionId;
        Move(order, OrderStatus.Approved);
        var approved = journal.NewEvent(order, OrderEventTypes.Approved, OrderEventCategories.HumanApproval, me, "Approved",
            "Approved" + (reason is null ? "." : ": " + reason), details: Details(approval), decisionId: check.DecisionId);
        await journal.CommitAsync(transaction, order, [Completed(order, check, Approval), approved], cancellationToken);
    }

    public async Task RejectAsync(ClaimsPrincipal user, int orderId, OrderActionRequest request, CancellationToken cancellationToken)
    {
        var me = Actor(user, HumanRoles.Approver);
        var reason = Text(request.Reason) ?? throw OrderRefusedException.Invalid("Give a reason for rejecting the order.");
        using var held = await turn.TakeAsync(cancellationToken);
        var order = await DecidableAsync(user, me, orderId, cancellationToken);
        await RequirePendingAsync(order, me);
        await RequireSeenAsync(order, me, request);
        await RequireIntactAsync(order, me);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var rejection = await DecisionRecordAsync(order, me, ApprovalDecision.Rejected, reason, order.LatestDecisionId, cancellationToken);
        db.ApprovalRecords.Add(rejection);
        Move(order, OrderStatus.Rejected);
        await journal.CommitAsync(transaction, order,
            [journal.NewEvent(order, OrderEventTypes.Rejected, OrderEventCategories.HumanApproval, me, "Rejected", "Rejected: " + reason, details: Details(rejection), decisionId: order.LatestDecisionId)],
            cancellationToken);
    }

    // ------------------------------------------------------------------ simulated execution and cancellation

    public async Task ExecuteAsync(ClaimsPrincipal user, int orderId, OrderActionRequest request, CancellationToken cancellationToken)
    {
        var me = Actor(user, HumanRoles.Requester);
        using var held = await turn.TakeAsync(cancellationToken);
        var order = await OwnAsync(me, orderId, cancellationToken);
        if (order.Status == OrderStatus.Executed)
        {
            await RefuseAsync(order, me, "ALREADY_EXECUTED", "This order was already executed.", StatusCodes.Status409Conflict, securityType: null);
        }

        if (order.Status is not (OrderStatus.Approved or OrderStatus.ExecutionFailed or OrderStatus.ExecutionPending or OrderStatus.Executing))
        {
            await RefuseAsync(order, me, "NOT_APPROVED", "Only an approved order can be executed.", StatusCodes.Status409Conflict, securityType: null);
        }

        await RequireSeenAsync(order, me, request);
        await RequireIntactAsync(order, me);
        await RequireQueuedEvidenceAsync(order, me);
        var approval = await RequireValidApprovalAsync(order, me, cancellationToken);
        if (!await db.BudgetCommitments.AnyAsync(c => c.OrderId == order.Id && c.Status == BudgetCommitmentStatus.Committed && c.AmountCents == order.TotalCents, cancellationToken))
        {
            await RefuseAsync(order, me, "COMMITMENT_MISSING", "The budget commitment of this order is missing or has changed.", StatusCodes.Status409Conflict, SecurityEventTypes.OrderSecurityFailure);
        }

        // The approval allows the purchase, not a way past governance: everything is checked again now. That it begins is recorded first, so that a check without a result is visible.
        await RecordStartAsync(order, OrderEventTypes.RevalidationStarted, "The order is approved. Governance check before the execution started.");
        bool changed;
        GovernanceCheck check;
        try
        {
            // The checks and the authorisation are one transaction, which holds the database's write lock from its beginning: no supplier, price, stock or budget can change
            // after it was checked and before the authorisation is saved.
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            changed = await CatalogueChangedAsync(order, cancellationToken);
            check = await GovernAsync(order, excludeOwnCommitment: true, cancellationToken);
            if (!changed && check.Cleared)
            {
                // Authorisation, attempt and result are three separate records, each committed before the next step.
                order.LatestDecisionId = check.DecisionId;
                Move(order, OrderStatus.ExecutionPending);
                var verified = journal.NewEvent(order, OrderEventTypes.ApprovalVerified, OrderEventCategories.CryptographicVerification, OrderActor.System, "Verified",
                    $"The approval signature (key {approval.SigningKeyId?[..12]}) matches this order.", decisionId: approval.GovernanceDecisionId);
                await journal.CommitAsync(transaction, order,
                    [Completed(order, check, Execution), verified,
                     journal.NewEvent(order, OrderEventTypes.ExecutionAuthorised, OrderEventCategories.SystemOperation, me, "Authorised", "Execution authorised after all checks.", decisionId: check.DecisionId)],
                    cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            await RecordInterruptionAsync(order, Execution);
            throw;
        }

        if (changed)
        {
            await InvalidateAsync(order, me, "CATALOGUE_CHANGED", "Execution is blocked: the price, supplier or product changed after the approval.", cancellationToken, Completed(order, check, Execution), check);
        }

        if (check.Denied)
        {
            await InvalidateAsync(order, me, "GOVERNANCE_DENIED", "Execution is blocked: governance no longer clears the approved order. " + check.FailedText, cancellationToken, Completed(order, check, Execution), check);
        }

        if (!check.Cleared)
        {
            await RefuseAsync(order, me, "GOVERNANCE_UNAVAILABLE", "Governance could not be checked and recorded, so the order cannot be executed now.", StatusCodes.Status503ServiceUnavailable, securityType: null,
                Completed(order, check, Execution));
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None))
        {
            Move(order, OrderStatus.Executing);
            await journal.CommitAsync(transaction, order, [journal.NewEvent(order, OrderEventTypes.ExecutionStarted, OrderEventCategories.SystemOperation, OrderActor.System, "Recorded", "Simulated execution started.")], CancellationToken.None);
        }

        SimulationResult result;
        try
        {
            result = await executor.ExecuteAsync(order, CancellationToken.None);
        }
        catch (Exception ex)
        {
            result = new SimulationResult(false, null, "EXECUTOR_ERROR_" + ex.GetType().Name.ToUpperInvariant());
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None))
        {
            AuditEvent done;
            if (result.Succeeded && result.Reference is { Length: > 0 } reference)
            {
                db.SimulatedExecutions.Add(new SimulatedExecution { OrderId = order.Id, OrderVersion = order.Version, SimulationReference = reference, ExecutedAtUtc = time.GetUtcNow().UtcDateTime });
                Move(order, OrderStatus.Executed);
                done = journal.NewEvent(order, OrderEventTypes.ExecutionCompleted, OrderEventCategories.SystemOperation, OrderActor.System, "Completed", $"Simulated execution {reference}. {SimulationNotice}");
            }
            else
            {
                Move(order, OrderStatus.ExecutionFailed);
                done = journal.NewEvent(order, OrderEventTypes.ExecutionFailed, OrderEventCategories.SystemOperation, OrderActor.System, "Failed", "Simulated execution failed. It can be tried again.", result.FailureCode ?? "EXECUTION_FAILED");
            }

            await journal.CommitAsync(transaction, order, [done], CancellationToken.None);
        }
    }

    public async Task CancelAsync(ClaimsPrincipal user, int orderId, OrderActionRequest request, CancellationToken cancellationToken)
    {
        var me = Actor(user, HumanRoles.Requester);
        var reason = Text(request.Reason);
        using var held = await turn.TakeAsync(cancellationToken);
        var order = await OwnAsync(me, orderId, cancellationToken);
        if (!OrderTransitions.IsAllowed(order.Status, OrderStatus.Cancelled))
        {
            await RefuseAsync(order, me, "CANNOT_CANCEL", "This order can no longer be cancelled.", StatusCodes.Status409Conflict, securityType: null);
        }

        await RequireSeenAsync(order, me, request);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await ReleaseAsync(order, cancellationToken);
        Move(order, OrderStatus.Cancelled);
        await journal.CommitAsync(transaction, order,
            [journal.NewEvent(order, OrderEventTypes.Cancelled, OrderEventCategories.HumanAction, me, "Recorded", "Cancelled by the requester" + (reason is null ? "." : ": " + reason))],
            cancellationToken);
    }

    // ------------------------------------------------------------------ checks

    private static OrderActor Actor(ClaimsPrincipal user, string role)
    {
        // The controller's policy says this already. The service says it again, so that no other caller can leave it out.
        if (!user.IsFullySignedInHuman() || user.UserId() is not { Length: > 0 } id || !user.IsInRole(role))
        {
            throw OrderRefusedException.NotAllowed();
        }

        return new OrderActor(id, ActorType.Human, role);
    }

    private Task<Order?> LoadAsync(int id, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear(); // always the stored order, never a copy from earlier in the request
        return db.Orders.Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id && o.RequesterUserId != null, cancellationToken);
    }

    private async Task<Order> OwnAsync(OrderActor me, int orderId, CancellationToken cancellationToken)
    {
        var order = await LoadAsync(orderId, cancellationToken);
        // Somebody else's order is "not found", so that ids cannot be probed.
        return order is null || order.RequesterUserId != me.Id ? throw OrderRefusedException.NotFound() : order;
    }

    private static ProcurementResource Resource(Order o) => new(o.RequesterUserId, o.Department, o.CostCentreCode, o.TotalCents);

    private async Task<Order> DecidableAsync(ClaimsPrincipal user, OrderActor me, int orderId, CancellationToken cancellationToken)
    {
        var order = await LoadAsync(orderId, cancellationToken) ?? throw OrderRefusedException.NotFound();
        if ((await authorization.AuthorizeAsync(user, Resource(order), new ProcurementRequirement(ProcurementOperation.Decide))).Succeeded)
        {
            return order;
        }

        if (!(await authorization.AuthorizeAsync(user, Resource(order), new ProcurementRequirement(ProcurementOperation.View))).Succeeded)
        {
            throw OrderRefusedException.NotFound();
        }

        await RefuseAsync(order, me, "OUTSIDE_AUTHORITY", order.RequesterUserId == me.Id
            ? "Nobody may decide about their own order."
            : "This order is above your approval limit or outside your authority.", StatusCodes.Status403Forbidden, securityType: null);
        return order; // not reached
    }

    private async Task RequirePendingAsync(Order order, OrderActor me)
    {
        if (order.Status == OrderStatus.PendingApproval)
        {
            return;
        }

        var decided = order.Status is OrderStatus.Approved or OrderStatus.Rejected or OrderStatus.ExecutionPending or OrderStatus.Executing or OrderStatus.Executed or OrderStatus.ExecutionFailed;
        await RefuseAsync(order, me, decided ? "ALREADY_DECIDED" : "NOT_PENDING_APPROVAL", decided ? "This order was already decided." : "This order is not waiting for approval.", StatusCodes.Status409Conflict, securityType: null);
    }

    private async Task RequireSeenAsync(Order order, OrderActor me, OrderActionRequest request)
    {
        if (request.Version != order.Version || !string.Equals(request.SnapshotHash, order.ContentHash, StringComparison.Ordinal))
        {
            await RefuseAsync(order, me, "STALE_ORDER", "The order is not the one you were looking at. Open it again.", StatusCodes.Status409Conflict, securityType: null);
        }
    }

    /// <summary>A stored order that no longer matches its hash is never acted on. It is reported; it is not treated as proof that anyone meant harm.</summary>
    private async Task RequireIntactAsync(Order order, OrderActor me)
    {
        if (!OrderSnapshot.IsIntact(order))
        {
            await RefuseAsync(order, me, "ORDER_INTEGRITY_FAILED", "The stored order does not match its recorded hash. Nothing was done.", StatusCodes.Status409Conflict, SecurityEventTypes.OrderSecurityFailure);
        }
    }

    /// <summary>
    /// The ledger must be sound, and it must hold this very content as the one that entered the approval queue. So rewriting the order and its hash in the database
    /// is not enough to get something else approved or executed.
    /// </summary>
    private async Task<IReadOnlyList<OrderLedgerEntry>> RequireQueuedEvidenceAsync(Order order, OrderActor me)
    {
        var highest = await db.AuditEvents.MaxAsync(e => (int?)e.LedgerSequence);
        var (verification, entries) = await ledger.ReadAsync([order.OrderNumber], highest);
        if (!verification.Sound)
        {
            await journal.RecordSecurityAsync(SecurityEventTypes.EvidenceLedgerFailure, me.Id, $"{order.OrderNumber} {verification.Problem} correlation={correlation.Id}");
            OrderMetrics.Refusal(verification.Problem ?? "LEDGER_INVALID");
            throw new OrderRefusedException("EVIDENCE_UNAVAILABLE", "The evidence ledger cannot be verified, so this action is stopped. An operator has to look at it.", StatusCodes.Status503ServiceUnavailable);
        }

        var queued = entries[order.OrderNumber].Where(x => Equals(x.Payload.GetValueOrDefault("eventType"), OrderEventTypes.EnteredApprovalQueue)).ToList();
        if (queued.Count == 0 || queued.Any(x => !Equals(x.Payload.GetValueOrDefault("snapshotHash"), order.ContentHash)))
        {
            await RefuseAsync(order, me, "EVIDENCE_MISMATCH", "The order does not match the evidence of what governance cleared. Nothing was done.", StatusCodes.Status409Conflict, SecurityEventTypes.OrderSecurityFailure);
        }

        return entries[order.OrderNumber];
    }

    private async Task<ApprovalRecord> RequireValidApprovalAsync(Order order, OrderActor me, CancellationToken cancellationToken)
    {
        var approvals = await db.ApprovalRecords.AsNoTracking()
            .Where(a => a.OrderId == order.Id && a.OrderVersion == order.Version && !a.IsSuperseded && a.Decision == ApprovalDecision.Approved && a.ApproverUserId != null)
            .ToListAsync(cancellationToken);
        if (approvals.Count != 1 || !ApprovalSignature.Matches(approvals[0], order, signer))
        {
            await RefuseAsync(order, me, "APPROVAL_INVALID", "There is no valid approval of exactly this order.", StatusCodes.Status409Conflict, SecurityEventTypes.OrderSecurityFailure);
        }

        var (_, entries) = await ledger.ReadAsync([order.OrderNumber], null, cancellationToken);
        var approval = approvals[0];
        var recorded = entries.TryGetValue(order.OrderNumber, out var list) && list.Any(x => Equals(x.Payload.GetValueOrDefault("eventType"), OrderEventTypes.Approved)
            && Equals(x.Payload.GetValueOrDefault("snapshotHash"), order.ContentHash) && Equals(x.Payload.GetValueOrDefault("actorId"), approval.ApproverUserId));
        if (!recorded)
        {
            await RefuseAsync(order, me, "EVIDENCE_MISMATCH", "The approval is not in the evidence ledger. Nothing was done.", StatusCodes.Status409Conflict, SecurityEventTypes.OrderSecurityFailure);
        }

        return approval;
    }

    /// <summary>Records the refused attempt (best effort: the refusal does not depend on it) and throws.</summary>
    /// <param name="because">The event that led to it, if there is one.</param>
    private async Task RefuseAsync(Order order, OrderActor me, string code, string message, int status, string? securityType, AuditEvent? because = null)
    {
        if (securityType is not null)
        {
            await journal.RecordSecurityAsync(securityType, me.Id, $"{order.OrderNumber} {code} correlation={correlation.Id}");
        }

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
            await journal.CommitAsync(transaction, order,
                [.. because is null ? Array.Empty<AuditEvent>() : [because], journal.NewEvent(order, OrderEventTypes.ActionRefused, securityType is null ? OrderEventCategories.SystemOperation : OrderEventCategories.SecurityIncident, me, "Refused", message, code)],
                CancellationToken.None);
        }
        catch (OrderLedgerException)
        {
            // Already logged and reported by the journal. The action stays refused.
        }

        OrderMetrics.Refusal(code);
        throw new OrderRefusedException(code, message, status);
    }

    /// <summary>
    /// Something material changed: the order goes back to "not cleared", any approval stops counting and its budget is freed. Then the caller is told.
    /// The approval record, its signature and its event stay as they are. They say what a person decided, and that stays true.
    /// </summary>
    private async Task InvalidateAsync(Order order, OrderActor me, string code, string message, CancellationToken cancellationToken, AuditEvent completed, GovernanceCheck check)
    {
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            foreach (var approval in await db.ApprovalRecords.Where(a => a.OrderId == order.Id && !a.IsSuperseded).ToListAsync(cancellationToken))
            {
                approval.IsSuperseded = true;
            }

            await ReleaseAsync(order, cancellationToken);
            order.LatestDecisionId = check.DecisionId ?? order.LatestDecisionId;
            Move(order, OrderStatus.GovernanceDenied);
            await journal.CommitAsync(transaction, order, [completed, Denial(order, check, code, message)], cancellationToken);
        }

        OrderMetrics.Refusal(code);
        throw new OrderRefusedException(code, message + " The order was not approved or executed. Ask the assistant for a new recommendation.");
    }

    private async Task<(string Code, string Department)> CostCentreForAsync(ClaimsPrincipal user, OrderActor me, string? recommended, string? chosen, CancellationToken cancellationToken)
    {
        var wanted = string.IsNullOrWhiteSpace(chosen) ? null : chosen.Trim().ToUpperInvariant();
        var fixedCode = string.IsNullOrWhiteSpace(recommended) ? null : recommended.Trim().ToUpperInvariant();
        if (fixedCode is not null && wanted is not null && wanted != fixedCode)
        {
            throw OrderRefusedException.Invalid("This recommendation was made for another cost centre.");
        }

        var code = fixedCode ?? wanted ?? throw OrderRefusedException.Invalid("Choose the cost centre that pays.");
        var departments = code.Length <= 40 ? await costCentres.DepartmentsOfAsync(code, cancellationToken) : [];
        if (departments.Count != 1)
        {
            throw OrderRefusedException.Invalid("No single budget knows this cost centre.");
        }

        var resource = new ProcurementResource(me.Id, departments[0], code, null);
        if (!(await authorization.AuthorizeAsync(user, resource, new ProcurementRequirement(ProcurementOperation.Request))).Succeeded)
        {
            throw OrderRefusedException.NotAllowed("This cost centre is not in your scope.");
        }

        return (code, departments[0]);
    }

    private async Task<bool> CatalogueChangedAsync(Order order, CancellationToken cancellationToken)
    {
        var line = order.Lines.Single();
        var product = await db.Products.AsNoTracking().Include(p => p.Supplier).SingleOrDefaultAsync(p => p.Id == line.ProductId, cancellationToken);
        return !RequesterRunView.SameInCatalogue(product, line.UnitPriceCentsSnapshot, order.SupplierId);
    }

    // ------------------------------------------------------------------ governance, budget, records

    private sealed record GovernanceCheck(string? DecisionId, string Outcome, bool Cleared, bool Denied, IReadOnlyList<GovernanceConditionView> Conditions)
    {
        /// <summary>The conditions that did not pass, for example "INV-01, PRE-02".</summary>
        public string FailedCodes => string.Join(", ", Conditions.Where(c => !c.Passed).Select(c => c.Code).Order(StringComparer.Ordinal));

        public string FailedText => string.Join(" ", Conditions.Where(c => !c.Passed).SelectMany(c => c.Findings.Count > 0 ? c.Findings : [c.Code + " did not pass."]));
    }

    // At which step a check was made. It is part of the recorded result.
    private const string Submission = "submission";
    private const string Approval = "approval";
    internal const string Execution = "execution";

    /// <summary>Records that a check begins, before it does. If that cannot be recorded, nothing is checked and nothing happens.</summary>
    private async Task RecordStartAsync(Order order, string type, string text)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
        await journal.CommitAsync(transaction, order, [journal.NewEvent(order, type, OrderEventCategories.SystemOperation, OrderActor.System, "Recorded", text)], CancellationToken.None);
    }

    /// <summary>The caller went away while the check was made. There is no result, the order stays as it is, and the next attempt checks everything again.</summary>
    private async Task RecordInterruptionAsync(Order order, string stage)
    {
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
            await journal.CommitAsync(transaction, order, [Completed(order, new GovernanceCheck(null, "Interrupted", false, false, []), stage, RecommendationEvidence.Interrupted)], CancellationToken.None);
        }
        catch (OrderLedgerException)
        {
            // Already logged and reported by the journal. The start of the check is in the ledger, and nothing was authorised.
        }
    }

    /// <summary>A new governance evaluation of exactly this order. "Cleared" also needs the decision to be in the audit register (and ledger, if one is set up).</summary>
    private async Task<GovernanceCheck> GovernAsync(Order order, bool excludeOwnCommitment, CancellationToken cancellationToken)
    {
        var line = order.Lines.Single();
        var context = JsonSerializer.Deserialize<OrderContext>(order.ContextJson!)!;
        var proposal = new GovernanceProposal(
            RunId: order.RecommendationId!, ConversationId: context.ConversationId, OriginalRequest: context.OriginalRequest,
            ItemDescription: order.ItemDescription.Length == 0 ? null : order.ItemDescription, IndustryCode: order.IndustryCode, CategoryName: order.CategoryName,
            CostCentreCode: order.CostCentreCode, ProductId: line.ProductId, Sku: context.Sku, ProductName: context.ProductName, SupplierId: order.SupplierId,
            SupplierName: order.SupplierName, UnitOfMeasure: context.UnitOfMeasure, Quantity: line.Quantity, UnitPriceCents: line.UnitPriceCentsSnapshot,
            Currency: order.Currency, TotalCents: order.TotalCents);

        budgetScope.ExcludedOrderId = excludeOwnCommitment ? order.Id : null;
        useScope.EvaluatedOrderId = order.Id;
        try
        {
            var summary = await gate.EvaluateProposalAsync(proposal, cancellationToken);
            var recorded = summary.Audit is { RegisterStatus: RegisterStatus.Recorded } audit
                && (audit.PersistenceStatus == LedgerPersistenceStatus.Persisted
                    || (audit.PersistenceStatus == LedgerPersistenceStatus.NotAttempted && audit.ReasonCode == AuditReasonCodes.WriterNotConfigured));
            var denied = summary.Evaluated && !summary.Cleared;
            var cleared = summary.Evaluated && summary.Cleared && recorded;
            return new GovernanceCheck(
                summary.Audit?.GovernanceDecisionId,
                denied || cleared ? summary.Decision : summary.Cleared ? "ClearedButNotRecorded" : summary.Decision,
                cleared, denied,
                Views(summary));
        }
        finally
        {
            budgetScope.ExcludedOrderId = null;
            useScope.EvaluatedOrderId = null;
        }
    }

    private static List<GovernanceConditionView> Views(ProposalGovernanceSummary summary) =>
        summary.Conditions.Select(c => new GovernanceConditionView(c.Code, c.Passed, c.Outcome, c.Findings, c.Gamma, c.RequiredGamma)).ToList();

    private AuditEvent Completed(Order order, GovernanceCheck check, string stage, string unavailable = RecommendationEvidence.GovernanceUnavailable) => journal.NewEvent(order,
        stage == Execution ? OrderEventTypes.RevalidationCompleted : OrderEventTypes.GovernanceCompleted,
        OrderEventCategories.GovernanceDecision, OrderActor.System,
        check.Cleared ? "Allowed" : check.Denied ? "Denied" : "Unavailable",
        check.Cleared ? $"Governance clears the order ({stage}). This is not an approval."
            : check.Denied ? $"Governance does not clear the order ({stage}): {check.FailedText}"
            : $"Governance could not be checked and recorded ({stage}).",
        check.Cleared ? null : check.Denied ? check.FailedCodes : unavailable,
        JsonSerializer.Serialize(new GovernanceResultView(check.DecisionId, check.Outcome, check.Cleared, check.Conditions, time.GetUtcNow().UtcDateTime, stage)),
        check.DecisionId);

    /// <summary>The order is stopped by governance. The reason names the conditions that failed; when the catalogue stopped it, that is the reason.</summary>
    private AuditEvent Denial(Order order, GovernanceCheck check, string code, string message) => journal.NewEvent(order, OrderEventTypes.GovernanceDenied, OrderEventCategories.GovernanceDecision,
        OrderActor.System, "Denied", message, code != OrderPresentation.CatalogueChanged && check.FailedCodes.Length > 0 ? check.FailedCodes : code, decisionId: check.DecisionId);

    private async Task<BudgetAllocation?> AllocationAsync(string costCentreCode, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(governanceClock.UtcNow.UtcDateTime);
        var matches = await db.BudgetAllocations.AsNoTracking()
            .Where(a => a.CostCentreCode == costCentreCode && a.IsActive && a.PeriodStart <= today && a.PeriodEnd >= today)
            .Take(2).ToListAsync(cancellationToken);
        return matches.Count == 1 ? matches[0] : null;
    }

    private async Task<long> CommittedCentsAsync(string costCentreCode, CancellationToken cancellationToken) =>
        (await db.BudgetCommitments.AsNoTracking()
            .Where(c => c.Allocation.CostCentreCode == costCentreCode && c.Status == BudgetCommitmentStatus.Committed)
            .Select(c => c.AmountCents).ToListAsync(cancellationToken)).Sum();

    private async Task ReleaseAsync(Order order, CancellationToken cancellationToken)
    {
        foreach (var commitment in await db.BudgetCommitments.Where(c => c.OrderId == order.Id && c.Status == BudgetCommitmentStatus.Committed).ToListAsync(cancellationToken))
        {
            commitment.Status = BudgetCommitmentStatus.Released;
            commitment.UpdatedAtUtc = time.GetUtcNow().UtcDateTime;
        }
    }

    /// <summary>The signed record of one decision: who, with which authority, about exactly which content, after which governance check.</summary>
    private async Task<ApprovalRecord> DecisionRecordAsync(Order order, OrderActor me, ApprovalDecision decision, string? reason, string? governanceDecisionId, CancellationToken cancellationToken)
    {
        // The narrowest scope entry that gives the authority. The authorization handler already said that there is one.
        var grant = (await scopes.ForAsync(me.Id, HumanRoles.Approver))
            .Where(g => (g.Department == AccessGrant.Any || string.Equals(g.Department, order.Department, StringComparison.OrdinalIgnoreCase))
                && (g.CostCentreCode == AccessGrant.Any || string.Equals(g.CostCentreCode, order.CostCentreCode, StringComparison.OrdinalIgnoreCase))
                && order.TotalCents <= g.MaxTransactionCents)
            .OrderBy(g => g.MaxTransactionCents)
            .FirstOrDefault() ?? throw OrderRefusedException.NotAllowed("Your approval authority does not cover this order.");

        cancellationToken.ThrowIfCancellationRequested();
        var record = new ApprovalRecord
        {
            OrderId = order.Id,
            OrderVersion = order.Version,
            ContentHash = order.ContentHash,
            Level = 1,
            ApproverUserId = me.Id,
            ApproverRole = HumanRoles.Approver,
            AuthorityDepartment = grant.Department,
            AuthorityCostCentre = grant.CostCentreCode,
            AuthorityLimitCents = grant.MaxTransactionCents,
            GovernanceDecisionId = governanceDecisionId,
            Decision = decision,
            Comment = reason,
            DecidedAtUtc = time.GetUtcNow().UtcDateTime,
        };
        ApprovalSignature.Sign(record, order, signer, correlation.Id);
        return record;
    }

    private static string Details(ApprovalRecord record) => JsonSerializer.Serialize(new { record.SignedPayload, record.Signature, record.SigningKeyId });

    // ------------------------------------------------------------------ small helpers

    private void Move(Order order, OrderStatus to)
    {
        if (!OrderTransitions.IsAllowed(order.Status, to))
        {
            throw new OrderRefusedException("INVALID_TRANSITION", $"An order cannot go from {order.Status} to {to}.");
        }

        order.Status = to;
        Touch(order);
    }

    private void Touch(Order order)
    {
        order.Revision++;
        order.UpdatedAtUtc = time.GetUtcNow().UtcDateTime;
    }

    /// <summary>A person's words, without control characters or broken Unicode, at most <paramref name="max"/> long.</summary>
    internal static string? Text(string? value, int max = MaxTextLength)
    {
        var clean = TextSanitizer.Clean(value, max);
        return clean is null ? null : Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(clean));
    }
}
