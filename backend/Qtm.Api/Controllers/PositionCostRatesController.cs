using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Qtm.Api.Auth;
using Qtm.Api.Data;
using Qtm.Api.Data.Entities;
using Qtm.Api.Dtos;

namespace Qtm.Api.Controllers;

/// <summary>
/// Resource Position Cost Rate — unit cost (baht per manday) per position (Dev / SA / PM), not split
/// by year or level. Everyone signed in can read (Revenue Monthly's Allocate Manday uses it);
/// only Admin sets or removes a rate.
/// </summary>
[ApiController]
[Route("api/v1/position-cost-rates")]
[Authorize]
public class PositionCostRatesController(QtmDbContext db) : ControllerBase
{
    public static readonly string[] Positions = ["Dev", "SA", "PM"];

    private string CurrentUser() =>
        User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue(ClaimTypes.Email) ?? "unknown";

    /// <summary>One row per position (Dev, SA, PM — in that order); UnitCostRate is null when not set.</summary>
    [HttpGet]
    public async Task<ActionResult<IEnumerable<PositionCostRateDto>>> List()
    {
        var rates = await db.PositionCostRates.ToDictionaryAsync(r => r.Position);
        return Ok(Positions.Select(p => rates.TryGetValue(p, out var r)
            ? new PositionCostRateDto(p, r.UnitCostRate, r.UpdatedAt, r.UpdatedBy)
            : new PositionCostRateDto(p, null, null, null)));
    }

    [HttpPut("{position}")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<ActionResult<PositionCostRateDto>> Save(string position, PositionCostRateUpsert req)
    {
        var pos = Positions.FirstOrDefault(p => string.Equals(p, position, StringComparison.OrdinalIgnoreCase));
        if (pos is null) return BadRequest(new { message = "Position ต้องเป็น Dev/SA/PM" });
        if (req is null || req.UnitCostRate <= 0 || req.UnitCostRate > 9_999_999)
            return BadRequest(new { message = "Unit Cost Rate ต้องมากกว่า 0" });

        var row = await db.PositionCostRates.FindAsync(pos);
        if (row is null) { row = new PositionCostRate { Position = pos }; db.PositionCostRates.Add(row); }
        row.UnitCostRate = Math.Round(req.UnitCostRate, 2, MidpointRounding.AwayFromZero);
        row.UpdatedAt = DateTime.UtcNow;
        row.UpdatedBy = CurrentUser();
        await db.SaveChangesAsync();
        return Ok(new PositionCostRateDto(pos, row.UnitCostRate, row.UpdatedAt, row.UpdatedBy));
    }

    [HttpDelete("{position}")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<IActionResult> Delete(string position)
    {
        var row = await db.PositionCostRates.FirstOrDefaultAsync(r => r.Position == position);
        if (row is null) return NotFound();
        db.PositionCostRates.Remove(row);
        await db.SaveChangesAsync();
        return NoContent();
    }
}
