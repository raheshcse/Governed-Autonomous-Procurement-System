using System.Diagnostics.Metrics;
using Procurement.Core.Domain.Enums;

namespace Procurement.Api.Orders;

/// <summary>The only moves an order can make. Anything not listed is refused, whoever asks.</summary>
public static class OrderTransitions
{
    public static bool IsAllowed(OrderStatus from, OrderStatus to) => (from, to) switch
    {
        (OrderStatus.Draft, OrderStatus.Submitted) => true,
        (OrderStatus.Submitted, OrderStatus.GovernancePending) => true,
        (OrderStatus.GovernancePending, OrderStatus.PendingApproval or OrderStatus.GovernanceDenied) => true,
        (OrderStatus.PendingApproval, OrderStatus.Approved or OrderStatus.Rejected or OrderStatus.GovernanceDenied) => true,
        (OrderStatus.Approved, OrderStatus.ExecutionPending or OrderStatus.GovernanceDenied) => true,
        (OrderStatus.ExecutionPending, OrderStatus.Executing) => true,
        (OrderStatus.Executing, OrderStatus.Executed or OrderStatus.ExecutionFailed) => true,
        (OrderStatus.ExecutionFailed, OrderStatus.ExecutionPending or OrderStatus.GovernanceDenied) => true,
        // An interrupted execution is taken up again, with every check made again.
        (OrderStatus.ExecutionPending or OrderStatus.Executing, OrderStatus.ExecutionPending or OrderStatus.GovernanceDenied) => true,
        (OrderStatus.Submitted or OrderStatus.GovernancePending or OrderStatus.PendingApproval or OrderStatus.Approved or OrderStatus.ExecutionFailed, OrderStatus.Cancelled) => true,
        _ => false,
    };
}

/// <summary>A refusal that is safe to show: a code, a sentence and an HTTP status. Never an exception text, a path or a value from another person's data.</summary>
public sealed class OrderRefusedException(string code, string message, int status = StatusCodes.Status409Conflict) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;

    public static OrderRefusedException NotFound() => new("ORDER_NOT_FOUND", "There is no such order.", StatusCodes.Status404NotFound);
    public static OrderRefusedException NotAllowed(string message = "Your account is not allowed to do this to this order.") => new("NOT_ALLOWED", message, StatusCodes.Status403Forbidden);
    public static OrderRefusedException Invalid(string message) => new("REQUEST_INVALID", message, StatusCodes.Status400BadRequest);
}

/// <summary>Counters an operator can watch with the standard .NET tools. No names, amounts or ids.</summary>
public static class OrderMetrics
{
    public const string MeterName = "Procurement.Orders";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Events = Meter.CreateCounter<long>("procurement.order.events");
    private static readonly Counter<long> Refusals = Meter.CreateCounter<long>("procurement.order.refusals");

    public static void Event(string type) => Events.Add(1, new KeyValuePair<string, object?>("type", type));

    public static void Refusal(string code) => Refusals.Add(1, new KeyValuePair<string, object?>("code", code));
}
