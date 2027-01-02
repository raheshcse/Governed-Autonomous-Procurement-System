using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Procurement.Api.Identity;
using Procurement.Api.Orders;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Domain.Enums;
using Procurement.Identity;

namespace Procurement.Api.Controllers;

/// <summary>
/// Turns a refusal into a small problem response with a code and no internal detail, and puts the request's correlation id on every response.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class OrderErrorsAttribute : Attribute, IAsyncActionFilter
{
    public const string CorrelationHeader = "X-Correlation-Id";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers[CorrelationHeader] = http.RequestServices.GetRequiredService<RequestCorrelation>().Id;
        var done = await next();
        if (done.Exception is not { } error || done.ExceptionHandled)
        {
            return;
        }

        (int Status, string Code, string Message)? refusal = error switch
        {
            OrderRefusedException r => (r.Status, r.Code, r.Message),
            OrderLedgerException => (StatusCodes.Status503ServiceUnavailable, "EVIDENCE_UNAVAILABLE", "The evidence could not be recorded, so nothing was changed."),
            DbUpdateException => (StatusCodes.Status409Conflict, "CONFLICT", "Somebody else changed this a moment ago. Nothing was changed; look again."),
            CryptographicException => (StatusCodes.Status503ServiceUnavailable, "SIGNING_UNAVAILABLE", "The signing key cannot be used, so nothing was changed."),
            _ => null,
        };
        if (refusal is not { } known)
        {
            return; // an unexpected error: the application's handler answers, without details
        }

        if (error is not OrderRefusedException)
        {
            http.RequestServices.GetRequiredService<ILogger<OrderErrorsAttribute>>().LogError("An order request failed with {ErrorType}.", error.GetType().Name);
        }

        if (known.Status == StatusCodes.Status403Forbidden)
        {
            await http.RecordDeniedAsync($"{http.Request.Method} {http.Request.Path}: {known.Code}");
        }

        var (code, message) = OrderPresentation.Refusal(known.Code, known.Message, http.User.IsInRole(HumanRoles.Requester));
        if (code != known.Code)
        {
            http.RequestServices.GetRequiredService<ILogger<OrderErrorsAttribute>>().LogWarning("An order request was refused with {Code}; the requester was told {ShownCode}.", known.Code, code);
        }

        var problem = new ProblemDetails { Title = "Not done", Detail = message, Status = known.Status };
        problem.Extensions["code"] = code;
        done.Result = new ObjectResult(problem) { StatusCode = known.Status };
        done.ExceptionHandled = true;
    }
}

/// <summary>Orders and their approval lifecycle. The policies say who may call at all; the service and the queries decide about each order.</summary>
[ApiController]
[Route("api/orders")]
[Authorize(Policies.ViewOrders)]
[OrderErrors]
[RequestSizeLimit(16 * 1024)]
public sealed class OrdersController(OrderService orders, OrderQueries queries, OrderEvidenceService evidence) : ControllerBase
{
    [HttpGet]
    public Task<OrderListView> List(
        [FromQuery] OrderStatus? status, [FromQuery, MaxLength(100)] string? search, CancellationToken cancellationToken,
        [FromQuery, Range(1, OrderQueries.MaxPage)] int take = 50, [FromQuery, Range(1, int.MaxValue)] int? before = null) =>
        queries.ListAsync(User, status, search, take, before, cancellationToken);

    /// <summary>The numbers and rows of the start page.</summary>
    [HttpGet("overview")]
    public Task<OrderOverviewView> Overview(CancellationToken cancellationToken) => queries.OverviewAsync(User, cancellationToken);

    [HttpGet("{id:int}")]
    public Task<OrderDetailView> Get(int id, CancellationToken cancellationToken) => queries.DetailAsync(User, id, cancellationToken);

    [HttpPost]
    [Authorize(Policies.RequestProcurement)]
    public async Task<OrderDetailView> Submit([FromBody] SubmitOrderRequest request, CancellationToken cancellationToken)
    {
        var submission = await orders.SubmitAsync(User, request, cancellationToken);
        return await queries.DetailAsync(User, submission.OrderId, cancellationToken) with { AlreadySubmitted = submission.AlreadySubmitted };
    }

    [HttpPost("{id:int}/evaluate")]
    [Authorize(Policies.RequestProcurement)]
    public async Task<OrderDetailView> Evaluate(int id, CancellationToken cancellationToken)
    {
        await orders.EvaluateAsync(User, id, cancellationToken);
        return await queries.DetailAsync(User, id, cancellationToken);
    }

    [HttpPost("{id:int}/review")]
    [Authorize(Policies.DecideOrders)]
    public async Task<IActionResult> Review(int id, CancellationToken cancellationToken)
    {
        await orders.ReviewAsync(User, id, cancellationToken);
        return NoContent();
    }

    [HttpPost("{id:int}/approve")]
    [Authorize(Policies.DecideOrders)]
    public async Task<OrderDetailView> Approve(int id, [FromBody] OrderActionRequest request, CancellationToken cancellationToken)
    {
        await orders.ApproveAsync(User, id, request, cancellationToken);
        return await queries.DetailAsync(User, id, cancellationToken);
    }

    [HttpPost("{id:int}/reject")]
    [Authorize(Policies.DecideOrders)]
    public async Task<OrderDetailView> Reject(int id, [FromBody] OrderActionRequest request, CancellationToken cancellationToken)
    {
        await orders.RejectAsync(User, id, request, cancellationToken);
        return await queries.DetailAsync(User, id, cancellationToken);
    }

    [HttpPost("{id:int}/execute")]
    [Authorize(Policies.RequestProcurement)]
    public async Task<OrderDetailView> Execute(int id, [FromBody] OrderActionRequest request, CancellationToken cancellationToken)
    {
        await orders.ExecuteAsync(User, id, request, cancellationToken);
        return await queries.DetailAsync(User, id, cancellationToken);
    }

    [HttpPost("{id:int}/cancel")]
    [Authorize(Policies.RequestProcurement)]
    public async Task<OrderDetailView> Cancel(int id, [FromBody] OrderActionRequest request, CancellationToken cancellationToken)
    {
        await orders.CancelAsync(User, id, request, cancellationToken);
        return await queries.DetailAsync(User, id, cancellationToken);
    }

    /// <summary>The signed evidence of one order and what checking it showed, for the Auditor.</summary>
    [HttpGet("{id:int}/evidence")]
    [Authorize(Policies.ReadOrderEvidence)]
    public async Task<OrderEvidenceView> Evidence(int id, CancellationToken cancellationToken) =>
        await evidence.ForAsync(await queries.VisibleAsync(User, id, cancellationToken), cancellationToken);
}

/// <summary>The recommendations saved for the signed-in requester.</summary>
[ApiController]
[Route("api/recommendations")]
[Authorize(Policies.RequestProcurement)]
[OrderErrors]
public sealed class RecommendationsController(OrderQueries queries) : ControllerBase
{
    [HttpGet]
    public Task<IReadOnlyList<RecommendationView>> List(CancellationToken cancellationToken) => queries.RecommendationsAsync(User, cancellationToken);
}

/// <summary>Compliance reports for the Auditor, read only.</summary>
[ApiController]
[Route("api/audit/compliance-report")]
[Authorize(Policies.ReadSecurityEvents)]
[OrderErrors]
public sealed class ComplianceReportController(ComplianceReportService reports) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(
        [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery, MaxLength(100)] string? department, [FromQuery, MaxLength(40)] string? costCentre,
        [FromQuery] OrderStatus? status, [FromQuery, RegularExpression("^(json|csv)$")] string format = "json", CancellationToken cancellationToken = default)
    {
        var report = await reports.BuildAsync(User, new ReportFilter(from, to, department, costCentre, status), cancellationToken);
        return format == "csv"
            ? File(Encoding.UTF8.GetBytes(ComplianceReportService.Csv(report)), "text/csv", $"compliance-report-{report.GeneratedAtUtc:yyyyMMdd-HHmm}.csv")
            : Ok(report);
    }
}
