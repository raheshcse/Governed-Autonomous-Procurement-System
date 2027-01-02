using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Procurement.Identity;

/// <summary>Names of the policies that endpoints use. Without one, the fallback applies: a completely signed-in human.</summary>
public static class Policies
{
    public const string AnySession = "AnySession";
    public const string ChangePassword = "ChangePassword";
    public const string ManageAccounts = "ManageAccounts";
    public const string ReadCatalogue = "ReadCatalogue";
    public const string RequestProcurement = "RequestProcurement";
    public const string ReadSecurityEvents = "ReadSecurityEvents";
    public const string ReadLedgerEvents = "ReadLedgerEvents";
    public const string ViewOrders = "ViewOrders";
    public const string DecideOrders = "DecideOrders";
    public const string ReadOrderEvidence = "ReadOrderEvidence";
    public const string ViewGovernance = "ViewGovernance";
}

public enum ProcurementOperation
{
    View,

    /// <summary>Ask for a purchase in this scope.</summary>
    Request,

    /// <summary>
    /// The rule "who could decide about this record". Phase 10 only defines and tests it. No endpoint uses it: there is no approval workflow yet.
    /// </summary>
    Decide,
}

/// <summary>What a permission check needs to know about a procurement record, whatever that record is.</summary>
/// <param name="RequestedByUserId">The human who asked for it. Null when that is not known.</param>
public sealed record ProcurementResource(string? RequestedByUserId, string? Department, string? CostCentreCode, long? AmountCents);

public sealed record ProcurementRequirement(ProcurementOperation Operation) : IAuthorizationRequirement;

/// <summary>Reads where a person's role applies.</summary>
public interface IAccessScopes
{
    Task<IReadOnlyList<AccessGrant>> ForAsync(string userId, string role);
}

public sealed class DbAccessScopes(HumanIdentityDbContext db) : IAccessScopes
{
    public async Task<IReadOnlyList<AccessGrant>> ForAsync(string userId, string role) => await db.AccessGrants.AsNoTracking().Where(g => g.UserId == userId && g.Role == role).ToListAsync();
}

/// <summary>
/// The one place that decides about a single procurement record. A role is never enough: the record must lie in a scope of that person. Unknown facts count as "no".
/// The Administrator has no procurement rights here, and an identity that is not human has none at all.
/// This says only what a PERSON may do. It clears nothing in governance: the VSL conditions are checked separately and in every case.
/// </summary>
public sealed class ProcurementAuthorizationHandler(IAccessScopes scopes) : AuthorizationHandler<ProcurementRequirement, ProcurementResource>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ProcurementRequirement requirement, ProcurementResource resource)
    {
        var user = context.User;
        if (!user.IsFullySignedInHuman() || user.UserId() is not { Length: > 0 } id || user.FindFirstValue(ClaimTypes.Role) is not { } role)
        {
            return;
        }

        var allowed = (requirement.Operation, role) switch
        {
            (ProcurementOperation.View, HumanRoles.Requester) => resource.RequestedByUserId == id,
            (ProcurementOperation.View, HumanRoles.Approver or HumanRoles.Auditor) => await InScopeAsync(id, role, resource, needsLimit: false),
            (ProcurementOperation.Request, HumanRoles.Requester) => await InScopeAsync(id, role, resource, needsLimit: false),
            (ProcurementOperation.Decide, HumanRoles.Approver) => !string.IsNullOrEmpty(resource.RequestedByUserId) && resource.RequestedByUserId != id // never the own request, and never one of an unknown person
                && await InScopeAsync(id, role, resource, needsLimit: true),
            _ => false,
        };
        if (allowed)
        {
            context.Succeed(requirement);
        }
    }

    private async Task<bool> InScopeAsync(string userId, string role, ProcurementResource resource, bool needsLimit)
    {
        if (string.IsNullOrWhiteSpace(resource.Department) || string.IsNullOrWhiteSpace(resource.CostCentreCode) || (needsLimit && resource.AmountCents is not >= 0))
        {
            return false;
        }

        return (await scopes.ForAsync(userId, role)).Any(g =>
            (g.Department == AccessGrant.Any || AccountService.Same(g.Department, resource.Department.Trim()))
            && (g.CostCentreCode == AccessGrant.Any || AccountService.Same(g.CostCentreCode, resource.CostCentreCode.Trim()))
            && (!needsLimit || resource.AmountCents <= g.MaxTransactionCents)); // no limit set = no authority
    }
}

public static class HumanPrincipalExtensions
{
    public static string? UserId(this ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier);

    public static bool IsHuman(this ClaimsPrincipal user) => user.Identity?.IsAuthenticated == true && user.HasClaim(HumanClaims.Actor, HumanClaims.Human);

    public static bool IsFullySignedInHuman(this ClaimsPrincipal user) => user.IsHuman() && user.HasClaim(HumanClaims.Stage, nameof(SessionStage.Full));

    public static void AddProcurementPolicies(this AuthorizationOptions options)
    {
        AuthorizationPolicyBuilder Human(params SessionStage[] stages) => new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireClaim(HumanClaims.Actor, HumanClaims.Human)
            .RequireClaim(HumanClaims.Stage, stages.Select(s => s.ToString()));

        // An endpoint that nobody thought about is closed, not open.
        options.DefaultPolicy = Human(SessionStage.Full).Build();
        options.FallbackPolicy = options.DefaultPolicy;
        options.AddPolicy(Policies.AnySession, Human(SessionStage.Full, SessionStage.PasswordChangeRequired).Build());
        options.AddPolicy(Policies.ChangePassword, Human(SessionStage.Full, SessionStage.PasswordChangeRequired).Build());
        options.AddPolicy(Policies.ManageAccounts, Human(SessionStage.Full).RequireRole(HumanRoles.Administrator).Build());
        options.AddPolicy(Policies.ReadCatalogue, Human(SessionStage.Full).RequireRole(HumanRoles.Requester, HumanRoles.Approver, HumanRoles.Auditor).Build());
        options.AddPolicy(Policies.RequestProcurement, Human(SessionStage.Full).RequireRole(HumanRoles.Requester).Build());
        options.AddPolicy(Policies.ReadSecurityEvents, Human(SessionStage.Full).RequireRole(HumanRoles.Auditor).Build());
        options.AddPolicy(Policies.ReadLedgerEvents, Human(SessionStage.Full).RequireRole(HumanRoles.Auditor).Build());
        // Orders (Phases 11 and 12). Which orders a person sees is decided per order by the handler; these only say who may ask at all.
        options.AddPolicy(Policies.ViewOrders, Human(SessionStage.Full).RequireRole(HumanRoles.Requester, HumanRoles.Approver, HumanRoles.Auditor, HumanRoles.Administrator).Build());
        options.AddPolicy(Policies.DecideOrders, Human(SessionStage.Full).RequireRole(HumanRoles.Approver).Build());
        // The rules and their results. What each role gets of it is decided by the service.
        options.AddPolicy(Policies.ViewGovernance, Human(SessionStage.Full).RequireRole(HumanRoles.Administrator, HumanRoles.Auditor).Build());
        // The signed evidence with the ledger, signatures and Gamma. An approver gets what the decision needs with the order itself.
        options.AddPolicy(Policies.ReadOrderEvidence, Human(SessionStage.Full).RequireRole(HumanRoles.Auditor).Build());
    }
}
