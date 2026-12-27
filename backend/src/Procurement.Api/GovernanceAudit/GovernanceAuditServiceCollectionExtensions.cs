using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Audit;
using Procurement.Incidents;
using Procurement.Infrastructure.GovernanceAudit;

namespace Procurement.Api.GovernanceAudit;

/// <summary>
/// Registrations for the governance audit trail. The register is always on. The ledger writer (Phase 3) and the incident record (Phase 7) are OFF unless configuration turns
/// them on, because the decisions they are built on still wait for the Project Owner. With both off the application behaves exactly as in Phase 2.
/// </summary>
public static class GovernanceAuditServiceCollectionExtensions
{
    public static IServiceCollection AddGovernanceAudit(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(_ =>
        {
            var options = new GovernanceAuditOptions();
            configuration.GetSection(GovernanceAuditOptions.SectionName).Bind(options);
            return options;
        });
        services.TryAddSingleton(TimeProvider.System);

        // The register has its OWN database file. The connection string is read lazily, so a bad setting can only make the register unavailable
        // (NotRecorded), never stop the API or change a governance result.
        services.AddDbContextFactory<GovernanceAuditDbContext>((_, options) =>
            options.UseSqlite(ResolveConnectionString(configuration)));
        services.TryAddSingleton<IGovernanceDecisionRegister>(sp => new DbGovernanceDecisionRegister(
            sp.GetRequiredService<IDbContextFactory<GovernanceAuditDbContext>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ILogger<DbGovernanceDecisionRegister>>()));

        // Configuration is read when the service is first asked for, not here. "Off" gives no writer at all (null), which the recorder reports as WRT_NOT_CONFIGURED.
        services.TryAddSingleton<IAuditLedgerWriter>(sp =>
        {
            var options = new AuditLedgerOptions();
            configuration.GetSection(AuditLedgerOptions.SectionName).Bind(options);
            return options.Enabled ? new GovernanceAuditLedgerWriter(options, sp.GetRequiredService<IGovernanceDecisionRegister>(), sp.GetRequiredService<TimeProvider>()) : null!;
        });

        services.AddHostedService<LedgerWarmUp>();
        services.AddHostedService(sp => new RegisterDrain(configuration, sp.GetRequiredService<ILogger<RegisterDrain>>()));

        // This process can only REPORT problems. It has no reviewer key and no code path that takes a decision about an incident.
        services.TryAddSingleton<IAuditProblemSink>(sp =>
        {
            var path = configuration["GovernanceAudit:Incidents:LogPath"];
            if (string.IsNullOrWhiteSpace(path))
            {
                return null!;
            }

            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Procurement.Api.GovernanceAudit.Incidents");
            return new IncidentProblemSink(new IncidentLog(path), configuration["GovernanceAudit:Ledger:LedgerId"], errorType => logger.LogError("An audit incident could not be recorded ({ErrorType}).", errorType));
        });

        // The recorder does no work when it is built. It looks up what it needs inside its own try block.
        services.TryAddScoped<IGovernanceAuditRecorder>(sp => new GovernanceAuditRecorder(sp));
        return services;
    }

    /// <summary>The resolved audit connection string for the current configuration. Throws if the audit file would be the procurement file.</summary>
    public static string ResolveConnectionString(IConfiguration configuration) =>
        GovernanceAuditDatabaseLocation.Resolve(
            configuration.GetConnectionString(GovernanceAuditDatabaseLocation.ConnectionStringName),
            configuration.GetConnectionString("Procurement"));

    /// <summary>
    /// Creates or updates the audit database at start-up (same switch as the procurement database: Startup:ApplyMigrations). If this fails, the API still
    /// starts. Every decision is then reported as NotRecorded, and the error is logged (failure F16).
    /// </summary>
    public static async Task InitialiseGovernanceAuditDatabaseAsync(this WebApplication app)
    {
        if (!app.Configuration.GetValue("Startup:ApplyMigrations", true))
        {
            return;
        }

        try
        {
            using var scope = app.Services.CreateScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<GovernanceAuditDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            await db.Database.MigrateAsync();
        }
        catch (Exception ex)
        {
            app.Logger.LogError("The governance audit database could not be created or migrated ({ErrorType}). The API continues; decisions will be reported as NotRecorded.", ex.GetType().Name);
        }
    }
}

/// <summary>
/// Lets the ledger writer, when it is turned on, read its ledger once after the application has started. It runs in the background, writes nothing, and a failure is ignored
/// here because the first real write meets the same problem and reports it.
/// </summary>
internal sealed class LedgerWarmUp(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(() =>
        {
            try
            {
                (services.GetService<IAuditLedgerWriter>() as GovernanceAuditLedgerWriter)?.WarmUp();
            }
            catch (Exception)
            {
                // See above.
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// On a normal stop, gives register rows that are still waiting for their turn a few seconds to be saved. The web server has stopped by then, so no new ones arrive.
/// </summary>
internal sealed class RegisterDrain(IConfiguration configuration, ILogger<RegisterDrain> logger) : IHostedService
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            var left = await GovernanceAuditWriteCoordinator.WaitUntilIdleAsync(GovernanceAuditServiceCollectionExtensions.ResolveConnectionString(configuration), Limit, cancellationToken);
            if (left > 0)
            {
                logger.LogError("The application stops with {Waiting} audit register write(s) not finished. Run complete-late after the next start.", left);
            }
        }
        catch (Exception)
        {
            // A setting that cannot be read means that nothing was ever saved. Stopping must not fail because of it.
        }
    }
}
