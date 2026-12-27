using System.Reflection;
using Procurement.Api.Agent;
using Procurement.Core.Audit;
using Procurement.Infrastructure.GovernanceAudit;
using Microsoft.Extensions.DependencyInjection;

namespace Procurement.Api.Tests.GovernanceAudit;

/// <summary>Phase 2 does not start Phase 3 and does not add VerbaLedger. These tests keep it that way. T2-34 to T2-40.</summary>
public class GovernanceAuditBoundaryTests : IClassFixture<CatalogueApiFactory>
{
    private readonly CatalogueApiFactory _factory;

    public GovernanceAuditBoundaryTests(CatalogueApiFactory factory) => _factory = factory;

    private static IEnumerable<Type> AllTypes() => new[] { typeof(Program).Assembly, typeof(DbGovernanceDecisionRegister).Assembly, typeof(IAuditLedgerWriter).Assembly }
        .SelectMany(a => a.GetTypes());

    [Fact]
    public void No_production_class_implements_the_ledger_writer_seam()
    {
        Assert.DoesNotContain(AllTypes(), t => t is { IsClass: true, IsAbstract: false } && typeof(IAuditLedgerWriter).IsAssignableFrom(t));
    }

    [Fact]
    public void No_ledger_writer_is_registered_in_the_real_application()
    {
        using var scope = _factory.Services.CreateScope();

        Assert.Null(scope.ServiceProvider.GetService<IAuditLedgerWriter>());
        Assert.NotNull(scope.ServiceProvider.GetService<IGovernanceDecisionRegister>());
    }

    [Fact]
    public void No_assembly_references_VerbaLedger_or_the_VSL_ledger_types_for_audit_use()
    {
        foreach (var assembly in new[] { typeof(Program).Assembly, typeof(DbGovernanceDecisionRegister).Assembly, typeof(IAuditLedgerWriter).Assembly })
        {
            var referenced = assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty);
            Assert.DoesNotContain(referenced, n => n.Contains("VerbaLedger", StringComparison.OrdinalIgnoreCase));
        }

        var audit = AllTypes().Where(t => (t.Namespace ?? string.Empty).Contains("Audit"));
        Assert.DoesNotContain(audit, t => t.Name.Contains("VerbaLedger", StringComparison.OrdinalIgnoreCase) || t.Name.Contains("LedgerEntry", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_agent_and_model_types_cannot_reach_the_register_or_the_recorder()
    {
        var agentTypes = typeof(IProcurementModel).Assembly.GetTypes().Where(t => t.Namespace == "Procurement.Api.Agent" || (t.Namespace ?? string.Empty).StartsWith("Procurement.Api.Agent.Workflow"));
        var forbidden = new[] { typeof(IGovernanceDecisionRegister), typeof(IAuditLedgerWriter), typeof(Procurement.Api.GovernanceAudit.IGovernanceAuditRecorder), typeof(GovernanceAuditDbContext) };
        foreach (var type in agentTypes)
        {
            var used = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).SelectMany(c => c.GetParameters()).Select(p => p.ParameterType)
                .Concat(type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static).Select(p => p.PropertyType))
                .Concat(type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static).Select(f => f.FieldType));
            if (type.Name.StartsWith("ProposalGovernanceGate"))
            {
                continue; // the gate is the one approved caller of the recorder
            }

            Assert.DoesNotContain(used, u => forbidden.Contains(u));
        }
    }

    [Fact]
    public void The_register_interface_has_no_delete_or_overwrite_member()
    {
        var names = typeof(IGovernanceDecisionRegister).GetMethods().Select(m => m.Name).ToArray();

        Assert.Equal(new[] { "FindAsync", "RecordAsync", "UpdateStatusAsync" }, names.OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Core_still_has_no_project_dependencies_and_Governance_has_no_audit_or_infrastructure_reference()
    {
        Assert.DoesNotContain(typeof(IGovernanceDecisionRegister).Assembly.GetReferencedAssemblies(), a => a.Name!.StartsWith("Procurement."));
        var governance = typeof(Procurement.Governance.Models.GovernanceDecision).Assembly.GetReferencedAssemblies().Select(a => a.Name!);
        Assert.DoesNotContain(governance, n => n.Contains("Infrastructure") || n.Contains("Procurement.Api") || n.StartsWith("Microsoft.EntityFrameworkCore") || n.Contains("Agents.AI"));
    }

    [Fact]
    public void Public_audit_members_do_not_use_approval_words()
    {
        var names = AllTypes().Where(t => t.IsPublic && (t.Namespace ?? string.Empty).Contains("Audit"))
            .SelectMany(t => t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)).Select(m => m.Name);

        Assert.DoesNotContain(names, n => n.Contains("approve", StringComparison.OrdinalIgnoreCase) || n.Contains("force", StringComparison.OrdinalIgnoreCase));
    }
}
