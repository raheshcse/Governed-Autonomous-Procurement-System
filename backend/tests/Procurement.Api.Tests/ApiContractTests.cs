using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Procurement.Core.Domain.Entities;

namespace Procurement.Api.Tests;

/// <summary>Checks that the API speaks in DTOs and never hands out EF Core entities.</summary>
public class ApiContractTests : IClassFixture<CatalogueApiFactory>
{
    private readonly HttpClient _client;

    public ApiContractTests(CatalogueApiFactory factory) => _client = factory.CreateClient();

    [Fact]
    public void No_controller_action_returns_or_accepts_an_entity_type()
    {
        var entityNamespace = typeof(Supplier).Namespace;
        var controllers = typeof(Program).Assembly.GetTypes().Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract).ToList();
        Assert.NotEmpty(controllers);

        foreach (var controller in controllers)
        {
            foreach (var action in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var types = new List<Type>(Flatten(action.ReturnType));
                types.AddRange(action.GetParameters().SelectMany(p => Flatten(p.ParameterType)));

                foreach (var type in types)
                {
                    Assert.False(
                        type.Namespace == entityNamespace,
                        $"{controller.Name}.{action.Name} exposes the entity type {type.Name}.");
                }
            }
        }
    }

    [Fact]
    public async Task Json_responses_contain_no_entity_navigation_properties()
    {
        using var supplier = JsonDocument.Parse(await _client.GetStringAsync("/api/suppliers"));
        var firstSupplier = supplier.RootElement[0];
        Assert.False(firstSupplier.TryGetProperty("products", out _));

        using var product = JsonDocument.Parse(await _client.GetStringAsync("/api/products"));
        var firstProduct = product.RootElement[0];
        Assert.False(firstProduct.TryGetProperty("attributesJson", out _), "The raw JSON column must not leak.");
        Assert.False(firstProduct.TryGetProperty("supplierId", out _));
        Assert.False(firstProduct.GetProperty("supplier").TryGetProperty("products", out _));
        Assert.False(firstProduct.GetProperty("category").TryGetProperty("products", out _));

        using var category = JsonDocument.Parse(await _client.GetStringAsync("/api/categories"));
        var firstCategory = category.RootElement[0];
        Assert.False(firstCategory.TryGetProperty("products", out _));
        Assert.False(firstCategory.TryGetProperty("children", out _));
    }

    [Fact]
    public async Task Enums_are_sent_as_text()
    {
        using var suppliers = JsonDocument.Parse(await _client.GetStringAsync("/api/suppliers"));
        var status = suppliers.RootElement[0].GetProperty("complianceStatus");
        Assert.Equal(JsonValueKind.String, status.ValueKind);
    }

    private static IEnumerable<Type> Flatten(Type type)
    {
        yield return type;
        if (type.IsGenericType)
        {
            foreach (var argument in type.GetGenericArguments())
            {
                foreach (var inner in Flatten(argument))
                {
                    yield return inner;
                }
            }
        }
    }
}
