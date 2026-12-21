namespace Qtm.Api.Data.Entities;

/// <summary>
/// Unit cost (baht per manday) of a resource position (Dev / SA / PM). Not split by year or level.
/// Used by Revenue Monthly "Calculate Allocate Manday" to turn the cost still to be booked on a job
/// into mandays per person. Maps to dbo.PositionCostRate.
/// </summary>
public class PositionCostRate
{
    public string Position { get; set; } = string.Empty;   // Dev | SA | PM (PK)
    public decimal UnitCostRate { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}
