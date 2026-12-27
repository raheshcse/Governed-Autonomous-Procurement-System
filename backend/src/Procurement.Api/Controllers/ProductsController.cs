using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Procurement.Api.Catalogue;
using Procurement.Identity;

namespace Procurement.Api.Controllers;

[ApiController]
[Authorize(Policies.ReadCatalogue)]
[Route("api/products")]
public sealed class ProductsController : ControllerBase
{
    private readonly ICatalogueQueries _queries;

    public ProductsController(ICatalogueQueries queries) => _queries = queries;

    /// <summary>
    /// All products, optionally filtered: ?categoryId=1&amp;supplierId=2&amp;isActive=true.
    /// IDs must be 1 or more and isActive must be true/false; anything else returns 400 with an explanation.
    /// </summary>
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ProductDto>>> GetAll(
        [FromQuery, Range(1, int.MaxValue)] int? categoryId,
        [FromQuery, Range(1, int.MaxValue)] int? supplierId,
        [FromQuery] bool? isActive,
        CancellationToken cancellationToken) =>
        Ok(await _queries.GetProductsAsync(new ProductFilter(categoryId, supplierId, isActive), cancellationToken));

    [HttpGet("{id:int}")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProductDto>> GetById(int id, CancellationToken cancellationToken)
    {
        var product = await _queries.GetProductAsync(id, cancellationToken);
        return product is null ? NotFound() : Ok(product);
    }
}
