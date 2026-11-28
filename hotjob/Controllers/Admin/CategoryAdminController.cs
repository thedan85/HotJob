using hotjob.DTOs.Admin;
using hotjob.Services.Admin;
using Microsoft.AspNetCore.Mvc;

namespace hotjob.Controllers.Admin;

/// <summary>Job category catalogue (admin only).</summary>
[ApiController]
[Route("api/admin/categories")]
public sealed class CategoryAdminController(ICategoryAdminService categoryService) : AdminControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<AdminCategoryDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] string? search, CancellationToken cancellationToken) =>
        OkOrFailure(await categoryService.ListAsync(search, cancellationToken));

    [HttpPost]
    [ProducesResponseType(typeof(AdminCategoryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create([FromBody] SaveCategoryRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await categoryService.CreateAsync(request, cancellationToken));

    [HttpPut("{id:int}")]
    [ProducesResponseType(typeof(AdminCategoryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Update(int id, [FromBody] SaveCategoryRequest request, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : OkOrFailure(await categoryService.UpdateAsync(id, request, cancellationToken));

    [HttpDelete("{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(int id, CancellationToken cancellationToken) =>
        CurrentAdminUserId is null
            ? MissingAdminIdentity()
            : NoContentOrFailure(await categoryService.DeleteAsync(id, cancellationToken));
}
