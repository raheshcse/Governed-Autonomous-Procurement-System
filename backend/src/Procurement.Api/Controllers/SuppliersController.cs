using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Procurement.Api.Catalogue;
using Procurement.Identity;

namespace Procurement.Api.Controllers;

[ApiController]
[Authorize(Policies.ReadCatalogue)]
[Route("api/suppliers")]
public sealed class SuppliersController : ControllerBase
{
    private readonly ICatalogueQueries _queries;

    public SuppliersController(ICatalogueQueries queries) => _queries = queries;

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<SupplierDto>>> GetAll(CancellationToken cancellationToken) =>
        Ok(await _queries.GetSuppliersAsync(cancellationToken));

    [HttpGet("{id:int}")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierDto>> GetById(int id, CancellationToken cancellationToken)
    {
        var supplier = await _queries.GetSupplierAsync(id, cancellationToken);
        return supplier is null ? NotFound() : Ok(supplier);
    }
}
