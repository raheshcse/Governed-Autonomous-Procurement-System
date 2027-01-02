using System.Text.Json;
using AuditLedger.Format;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Procurement.Api.Agent;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Audit;
using Procurement.Identity;
using Procurement.Incidents;
using Procurement.Infrastructure.GovernanceAudit;
using Procurement.Infrastructure.Persistence;
using SuperSemantics.Vsl;

namespace Procurement.Api.Operations;

/// <summary>
/// Phase 9 health checks. <c>/health/live</c> says only that the process answers. <c>/health/ready</c> runs the checks below.
///
/// They read, they never write or repair, and they never decide anything about a purchase. The answer holds fixed names and codes only: no path, no exception text, no data.
/// "Unhealthy" (HTTP 503) means that no request can be served: the catalogue database or the governance specification is not usable. A problem with the audit trail is "Degraded" (HTTP
/// 200), because governance goes on without it (Q1) and says so in every response; taking the application away would hide that. An operator must still be told: alert on "Degraded" too.
/// </summary>
public static class OperationalHealth
{
    public const string LivePath = "/health/live";
    public const string ReadyPath = "/health/ready";

    private static readonly TimeSpan CheckLimit = TimeSpan.FromSeconds(3);

    public static IServiceCollection AddOperationalHealth(this IServiceCollection services)
    {
        services.AddSingleton<OrderEvidenceHealth>();
        services.AddHealthChecks()
            .AddCheck<ProcurementDatabaseCheck>("procurement-database", HealthStatus.Unhealthy, timeout: CheckLimit)
            .AddCheck<IdentityDatabaseCheck>("identity-database", HealthStatus.Unhealthy, timeout: CheckLimit)
            .AddCheck<GovernanceCheck>("governance-specification", HealthStatus.Unhealthy, timeout: CheckLimit)
            .AddCheck<ModelCheck>("procurement-agent", HealthStatus.Degraded, timeout: CheckLimit)
            .AddCheck<AuditRegisterCheck>("audit-register", HealthStatus.Degraded, timeout: CheckLimit)
            .AddCheck<AuditLedgerCheck>("audit-ledger", HealthStatus.Degraded, timeout: CheckLimit)
            .AddCheck<OrderEvidenceCheck>("order-evidence", HealthStatus.Degraded, timeout: CheckLimit)
            .AddCheck<IncidentLogCheck>("audit-incidents", HealthStatus.Degraded, timeout: CheckLimit);
        return services;
    }

    public static void MapOperationalHealth(this IEndpointRouteBuilder app)
    {
        // Open without a sign-in, because monitoring has no account. The answers hold fixed codes only.
        app.MapHealthChecks(LivePath, new HealthCheckOptions { Predicate = _ => false, ResponseWriter = WriteAsync }).AllowAnonymous();
        app.MapHealthChecks(ReadyPath, new HealthCheckOptions { ResponseWriter = WriteAsync }).AllowAnonymous();
    }

    private static Task WriteAsync(HttpContext context, HealthReport report)
    {
        // An exception or a time-out gives a fixed code. Its text stays out of the answer.
        var checks = report.Entries.Select(e => new { name = e.Key, status = e.Value.Status.ToString(), code = e.Value.Exception is null ? e.Value.Description ?? "OK" : "CHECK_FAILED" });
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(JsonSerializer.Serialize(new { status = report.Status.ToString(), checks }));
    }

    internal static HealthCheckResult Problem(HealthCheckContext context, string code) => new(context.Registration.FailureStatus, code);
}

internal sealed class ProcurementDatabaseCheck(ProcurementDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!await db.Database.CanConnectAsync(cancellationToken))
        {
            return OperationalHealth.Problem(context, "DB_UNAVAILABLE");
        }

        return (await db.Database.GetPendingMigrationsAsync(cancellationToken)).Any() ? OperationalHealth.Problem(context, "DB_SCHEMA_NOT_CURRENT") : HealthCheckResult.Healthy();
    }
}

/// <summary>Without it nobody can be recognised, so no request can be served.</summary>
internal sealed class IdentityDatabaseCheck(HumanIdentityDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!await db.Database.CanConnectAsync(cancellationToken))
        {
            return OperationalHealth.Problem(context, "IDENTITY_DB_UNAVAILABLE");
        }

        return (await db.Database.GetPendingMigrationsAsync(cancellationToken)).Any() ? OperationalHealth.Problem(context, "IDENTITY_DB_SCHEMA_NOT_CURRENT") : HealthCheckResult.Healthy();
    }
}

internal sealed class GovernanceCheck(IServiceProvider services) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(services.GetRequiredService<Specification>().ActivatedAt is null ? OperationalHealth.Problem(context, "GOV_NOT_ACTIVE") : HealthCheckResult.Healthy());
}

/// <summary>Only whether the settings are complete. The provider itself is not called: that would cost money on every check and would make its outage look like ours.</summary>
internal sealed class ModelCheck(IProcurementModel model) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(model.ConfigurationProblem is null ? HealthCheckResult.Healthy() : OperationalHealth.Problem(context, "AGENT_NOT_CONFIGURED"));
}

internal sealed class AuditRegisterCheck(IDbContextFactory<GovernanceAuditDbContext> factory) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (!await db.Database.CanConnectAsync(cancellationToken))
        {
            return OperationalHealth.Problem(context, AuditReasonCodes.RegisterUnavailable);
        }

        return (await db.Database.GetPendingMigrationsAsync(cancellationToken)).Any() ? OperationalHealth.Problem(context, "REG_SCHEMA_NOT_CURRENT") : HealthCheckResult.Healthy();
    }
}

/// <summary>
/// What can be seen without reading the whole ledger: set up, not stopped, there, and not nearly full. "OK" does not mean that the ledger is sound; only the separate verifier says that.
/// </summary>
internal sealed class AuditLedgerCheck(IConfiguration configuration) : IHealthCheck
{
    /// <summary>Two thirds of what the writer can read. The same point at which the operator tool starts to warn.</summary>
    internal static readonly long NearlyFull = new LedgerScanLimits().MaxFileBytes / 3 * 2;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var options = new AuditLedgerOptions();
        configuration.GetSection(AuditLedgerOptions.SectionName).Bind(options);
        return Task.FromResult(!options.Enabled ? HealthCheckResult.Healthy("LEDGER_WRITER_OFF") : Code(options) is { } code ? OperationalHealth.Problem(context, code) : HealthCheckResult.Healthy());
    }

    private static string? Code(AuditLedgerOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.CustodyFolder) || string.IsNullOrWhiteSpace(options.LedgerPath))
        {
            return AuditReasonCodes.WriterSettingsInvalid;
        }

        try
        {
            var custody = new LedgerCustody(options.CustodyFolder);
            if (custody.Quarantine() is not null)
            {
                return AuditReasonCodes.LedgerQuarantined;
            }

            if (custody.Identity() is not { } identity || !DurableFile.SamePath(identity.LedgerPath, options.LedgerPath))
            {
                return AuditReasonCodes.LedgerLocationMismatch;
            }

            if (custody.IsStoppedByReport(identity.LedgerId))
            {
                return AuditReasonCodes.VerifierReportBlocks;
            }

            var file = new FileInfo(identity.LedgerPath);
            return !file.Exists ? AuditReasonCodes.LedgerAbsent : file.Length >= NearlyFull ? "LEDGER_NEARLY_FULL" : null;
        }
        catch (CustodyException)
        {
            return AuditReasonCodes.LedgerQuarantined; // the writer treats a custody file that cannot be read in the same way
        }
    }
}

/// <summary>
/// The order evidence ledger is checked completely (chain, signed checkpoint, highest known sequence), because without it every submission, approval and execution stops.
/// The address is open to monitoring without a sign-in, so one result is kept for a short time: asking often does not make the server read the file often.
/// </summary>
public sealed class OrderEvidenceHealth(TimeProvider time)
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private (DateTimeOffset At, string? Problem)? _last;

    public async Task<string?> ProblemAsync(Func<Task<string?>> check, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken);
        try
        {
            if (_last is not { } last || time.GetUtcNow() - last.At >= KeepFor || time.GetUtcNow() < last.At)
            {
                last = (time.GetUtcNow(), await check());
                _last = last;
            }

            return last.Problem;
        }
        finally
        {
            _turn.Release();
        }
    }
}

internal sealed class OrderEvidenceCheck(ProcurementDbContext db, OrderEvidenceLedger ledger, OrderEvidenceHealth health) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var problem = await health.ProblemAsync(async () =>
        {
            if (!await db.Database.CanConnectAsync(cancellationToken))
            {
                return "DATABASE_UNAVAILABLE"; // a query would create a missing database file
            }

            var highest = await db.AuditEvents.MaxAsync(e => (int?)e.LedgerSequence, cancellationToken);
            return (await ledger.ReadAsync([], highest, cancellationToken)).Verification.Problem;
        }, cancellationToken);
        return problem switch
        {
            null or OrderLedgerCodes.NothingRecorded => HealthCheckResult.Healthy(), // before the first order there is nothing that could be wrong
            _ => OperationalHealth.Problem(context, "ORDER_" + problem),
        };
    }
}

internal sealed class IncidentLogCheck(IServiceProvider services) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) => Task.FromResult(services.GetService<IAuditProblemSink>() switch
    {
        null => HealthCheckResult.Healthy("INCIDENT_LOG_OFF"),
        IncidentProblemSink { IsFailing: true } => OperationalHealth.Problem(context, "INCIDENT_LOG_UNAVAILABLE"),
        IncidentProblemSink { Lost: > 0 } => OperationalHealth.Problem(context, "INCIDENTS_LOST"),
        _ => HealthCheckResult.Healthy(),
    });
}
