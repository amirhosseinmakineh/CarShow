using CarShow.BackgroundServices;
using CarShow.Infrastracture.Context;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CarShow.Controllers;

[ApiController]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/telegram/live-price")]
public sealed class LiveTelegramPriceController(LiveTelegramPriceJobs jobs, CarShowContext db) : ControllerBase
{
    public sealed record SearchRequest(string? Name);

    private async Task<Guid?> RegisteredUserAsync(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirst("Id")?.Value, out var id)) return null;
        return await db.Users.AsNoTracking().AnyAsync(u => u.Id == id && !u.IsDelete, ct) ? id : null;
    }

    [HttpPost]
    public async Task<IActionResult> Start(SearchRequest request, CancellationToken ct)
    {
        var owner = await RegisteredUserAsync(ct);
        if (owner is null) return Unauthorized();
        var name = request.Name?.Trim() ?? "";
        if (name.Length < 2 || name.Length > 100 || ParserService.CatalogNormalize(name).Length < 2)
            return BadRequest(new { message = "نام خودرو را وارد کنید." });
        var id = jobs.Start(owner.Value, name);
        if (id is null) return StatusCode(429, new { message = "استعلام دیگری در حال انجام است؛ کمی بعد دوباره تلاش کنید." });
        return Accepted(new { id });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Status(Guid id, CancellationToken ct)
    {
        var owner = await RegisteredUserAsync(ct);
        if (owner is null) return Unauthorized();
        var state = jobs.Read(owner.Value, id);
        return state is null ? NotFound() : Ok(new { status = state.Value.Status, result = state.Value.Result });
    }
}
