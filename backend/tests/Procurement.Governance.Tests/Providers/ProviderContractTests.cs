using System.Reflection;
using Procurement.Governance.Providers;

namespace Procurement.Governance.Tests.Providers;

public class ProviderContractTests
{
    private static readonly Type[] ProviderTypes =
    {
        typeof(ISupplierEvidenceProvider),
        typeof(IProductRelevanceEvaluator),
        typeof(IBudgetEvidenceProvider),
        typeof(IStockEvidenceProvider),
    };

    [Fact]
    public void Provider_interfaces_are_owned_by_the_governance_assembly()
    {
        foreach (var type in ProviderTypes.Append(typeof(IGovernanceClock)))
        {
            Assert.True(type.IsInterface);
            Assert.True(type.IsPublic);
            Assert.Equal("Procurement.Governance", type.Assembly.GetName().Name);
            Assert.Equal("Procurement.Governance.Providers", type.Namespace);
        }
    }

    [Fact]
    public void Every_provider_method_is_async_and_accepts_a_cancellation_token()
    {
        foreach (var method in ProviderTypes.SelectMany(t => t.GetMethods()))
        {
            Assert.True(typeof(Task).IsAssignableFrom(method.ReturnType), method.Name);
            Assert.Contains(method.GetParameters(), p => p.ParameterType == typeof(CancellationToken));
        }
    }

    [Fact]
    public void Providers_return_nullable_evidence_so_that_missing_is_representable()
    {
        var nullability = new NullabilityInfoContext();
        foreach (var method in ProviderTypes.SelectMany(t => t.GetMethods()))
        {
            var info = nullability.Create(method.ReturnParameter);
            var inner = info.GenericTypeArguments.Single();
            Assert.Equal(NullabilityState.Nullable, inner.ReadState);
        }
    }

    [Fact]
    public void Providers_expose_no_write_operations()
    {
        string[] writeVerbs = { "Set", "Update", "Insert", "Delete", "Add", "Save", "Reserve", "Commit", "Write" };
        foreach (var method in ProviderTypes.SelectMany(t => t.GetMethods()))
        {
            Assert.DoesNotContain(writeVerbs, v => method.Name.StartsWith(v, StringComparison.Ordinal));
        }
    }
}
