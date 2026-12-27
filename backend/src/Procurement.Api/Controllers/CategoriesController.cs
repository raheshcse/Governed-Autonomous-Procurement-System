using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Procurement.Api.Catalogue;
using Procurement.Identity;

namespace Procurement.Api.Controllers;

[ApiController]
[Authorize(Policies.ReadCatalogue)]
[Route("api/categories")]
public sealed class CategoriesController : ControllerBase
{
    private readonly ICatalogueQueries _queries;

    public CategoriesController(ICatalogueQueries queries) => _queries = queries;

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<CategoryDto>>> GetAll(CancellationToken cancellationToken) =>
        Ok(await _queries.GetCategoriesAsync(cancellationToken));

    [HttpGet("{id:int}")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CategoryDto>> GetById(int id, CancellationToken cancellationToken)
    {
        var category = await _queries.GetCategoryAsync(id, cancellationToken);
        return category is null ? NotFound() : Ok(category);
    }
}
