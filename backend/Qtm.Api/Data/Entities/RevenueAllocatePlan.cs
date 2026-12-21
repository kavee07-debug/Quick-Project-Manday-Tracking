namespace Qtm.Api.Data.Entities;

/// <summary>
/// The saved "Calculate Allocate Manday" set-up of one Revenue Monthly period: the date range and,
/// per job, whether it is included and who works on it at what %. One row per period; the plan
/// itself (mandays, day-by-day) is always recalculated from this, never stored.
/// PayloadJson = [{ "jobNo", "included", "people": [{ "resourceId", "sharePct" }] }].
/// Maps to dbo.RevenueAllocatePlan.
/// </summary>
public class RevenueAllocatePlan
{
    public int RevenueMonthId { get; set; }                // PK + FK -> RevenueMonth (cascade)
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public string PayloadJson { get; set; } = "[]";
    public DateTime UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}
