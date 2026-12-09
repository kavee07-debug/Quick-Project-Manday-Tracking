using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Qtm.Api.Auth;
using Qtm.Api.Data;
using Qtm.Api.Data.Entities;
using Qtm.Api.Dtos;

namespace Qtm.Api.Controllers;

[ApiController]
[Route("api/v1/projects")]
[Authorize]
public class ProjectsController(QtmDbContext db) : ControllerBase
{
    private static readonly string[] ValidTypes = ["Implement", "Customize", "Training", "Internal", "MA", "Other"];
    private static readonly string[] ValidStatuses = ["Open", "Hold", "Completed", "Cancel"];

    // Rolls the per-task view rows up to project level.
    // Remaining = (Sum Budget + Sum Adjust) - Sum Actual.
    private static ProjectDto ToDto(Project p, IEnumerable<TaskMandaySummary> sums, decimal billing = 0)
    {
        var budget = sums.Sum(s => s.TotalBudget);
        var adjust = sums.Sum(s => s.TotalAdjust);
        var actual = sums.Sum(s => s.TotalActual);
        return new ProjectDto(p.ProjectId, p.Code, p.Name, p.Description,
            p.CustomerId, p.Customer?.Code, p.Customer?.Name,
            p.Type, p.Status, p.Progress,
            p.Revenue, p.TimesheetMapping, p.TrainingDate, p.StartDate, p.EndDate, budget, adjust, actual, (budget + adjust) - actual,
            billing);
    }

    /// <summary>Sum Billing per project: the Billing estimate on Budget rows (Estimate &amp; Actual).</summary>
    private async Task<Dictionary<int, decimal>> BillingByProjectAsync(int? projectId = null)
    {
        var q = db.MandayEntries.Where(m => m.EntryType == "Budget" && m.BillingManday != null);
        if (projectId is int id) q = q.Where(m => m.Task!.ProjectId == id);
        return await q.GroupBy(m => m.Task!.ProjectId)
            .Select(g => new { ProjectId = g.Key, Billing = g.Sum(m => m.BillingManday!.Value) })
            .ToDictionaryAsync(x => x.ProjectId, x => x.Billing);
    }

    private static ActionResult? ValidateChoices(ProjectUpsert req, ControllerBase c)
    {
        if (!string.IsNullOrWhiteSpace(req.Type) && !ValidTypes.Contains(req.Type))
            return c.BadRequest(new { message = "Type ต้องเป็น Implement/Customize/Training/Internal/MA/Other" });
        if (!string.IsNullOrWhiteSpace(req.Status) && !ValidStatuses.Contains(req.Status))
            return c.BadRequest(new { message = "Status ต้องเป็น Open/Hold/Completed/Cancel" });
        if (req.Progress is decimal pct && (pct < 0 || pct > 100))
            return c.BadRequest(new { message = "Progress ต้องอยู่ระหว่าง 0 ถึง 100" });
        return null;
    }

    // Rejects a CustomerId that doesn't exist. Null CustomerId (no customer) is allowed.
    private async Task<ActionResult?> CustomerNotFound(int? customerId)
    {
        if (customerId is int id && !await db.Customers.AnyAsync(c => c.CustomerId == id))
            return BadRequest(new { message = $"ไม่พบลูกค้า (CustomerId={id})" });
        return null;
    }

    [HttpGet]
    public async Task<ActionResult<IEnumerable<ProjectDto>>> List()
    {
        var items = await db.Projects.Include(p => p.Customer).OrderBy(p => p.Code).ToListAsync();
        var sums = (await db.TaskMandaySummaries.ToListAsync())
            .GroupBy(s => s.ProjectId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var billing = await BillingByProjectAsync();
        return Ok(items.Select(p => ToDto(p, sums.GetValueOrDefault(p.ProjectId, []), billing.GetValueOrDefault(p.ProjectId))));
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ProjectDto>> Get(int id)
    {
        var p = await db.Projects.Include(x => x.Customer).FirstOrDefaultAsync(x => x.ProjectId == id);
        if (p is null) return NotFound();
        var sums = await db.TaskMandaySummaries.Where(s => s.ProjectId == id).ToListAsync();
        return Ok(ToDto(p, sums, (await BillingByProjectAsync(id)).GetValueOrDefault(id)));
    }

    [HttpGet("{id:int}/summary")]
    public async Task<ActionResult<IEnumerable<TaskSummaryDto>>> Summary(int id)
    {
        if (!await db.Projects.AnyAsync(p => p.ProjectId == id))
            return NotFound();

        var rows = await db.TaskMandaySummaries
            .Where(s => s.ProjectId == id)
            .ToListAsync();

        return Ok(rows.Select(s => new TaskSummaryDto(
            s.TaskId, s.TaskName, s.TotalBudget, s.TotalActual, s.TotalAdjust, s.Remaining)));
    }

    /// <summary>
    /// Auto Billing estimate: the project's Revenue ÷ the Billing Manday Rate of the year in its
    /// code (SOJ26xx-… → 2026) gives the project's Billing Manday, which is split over every Budget
    /// row of every task in proportion to the row's Manday (3 decimals; the rounding remainder goes
    /// to the largest row). Replaces the Billing estimate on all of the project's Budget rows.
    /// Apply = false only previews. Managers, like editing the Budget rows themselves.
    /// </summary>
    [HttpPost("{id:int}/billing-estimate")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<ProjectBillingEstimateResult>> AutoBillingEstimate(int id, ProjectBillingEstimateRequest req)
    {
        var p = await db.Projects.FindAsync(id);
        if (p is null) return NotFound();
        if (p.Revenue is not decimal revenue || revenue <= 0)
            return BadRequest(new { message = "โปรเจกต์นี้ยังไม่มี Revenue — กำหนด Revenue ก่อน" });

        var m = System.Text.RegularExpressions.Regex.Match(p.Code, @"^[A-Za-z]+(\d{2})");
        if (!m.Success)
            return BadRequest(new { message = $"อ่านปีจากรหัส Job '{p.Code}' ไม่ได้ (ต้องเป็นรูปแบบ SOJ26…)" });
        var year = 2000 + int.Parse(m.Groups[1].Value);
        var rate = await db.BillingMandayRates.Where(r => r.Year == year).Select(r => (decimal?)r.Rate).FirstOrDefaultAsync();
        if (rate is not decimal r0 || r0 <= 0)
            return BadRequest(new { message = $"ยังไม่ได้กำหนด Billing Manday Rate ปี {year} — แจ้ง Admin ที่หน้า Billing Manday Rate" });

        var rows = await db.MandayEntries.Include(e => e.Task).Include(e => e.Resource)
            .Where(e => e.Task!.ProjectId == id && e.EntryType == "Budget")
            .OrderBy(e => e.Task!.SortOrder).ThenBy(e => e.Task!.Name).ThenBy(e => e.MandayEntryId)
            .ToListAsync();
        var totalManday = rows.Sum(e => e.Manday);
        if (totalManday <= 0)
            return BadRequest(new { message = "ยังไม่มีรายการ Budget ที่มี Manday — ใส่ Budget ก่อน" });

        var totalBilling = Math.Round(revenue / r0, 3, MidpointRounding.AwayFromZero);
        var next = rows.ToDictionary(e => e.MandayEntryId,
            e => Math.Round(totalBilling * e.Manday / totalManday, 3, MidpointRounding.AwayFromZero));
        var remainder = totalBilling - next.Values.Sum();   // rounding leftover -> the largest row
        if (remainder != 0)
        {
            var largest = rows.OrderByDescending(e => e.Manday).First().MandayEntryId;
            next[largest] += remainder;
        }

        var result = rows.Select(e => new ProjectBillingEstimateRow(e.MandayEntryId, e.Task!.Name, e.Resource?.Name,
            e.Manday, e.BillingManday, next[e.MandayEntryId] == 0 ? null : next[e.MandayEntryId])).ToArray();

        if (req?.Apply == true)
        {
            var now = DateTime.UtcNow;
            foreach (var e in rows)
            {
                e.BillingManday = next[e.MandayEntryId] == 0 ? null : next[e.MandayEntryId];
                e.UpdatedAt = now;
            }
            await db.SaveChangesAsync();
        }
        return Ok(new ProjectBillingEstimateResult(year, r0, revenue, totalBilling, totalManday, req?.Apply == true, result));
    }

    public const string BcSource = "BC";
    private const string ExcludedResourceNo = "Q99-006";

    /// <summary>
    /// Get Job Estimate — pulls the job's BC Job Planning Cost Estimate (QERP_JobPlanningCostEstimate),
    /// keeps Type = Resource lines whose No. is not Q99-006, and turns each into a Budget row on the
    /// task whose name is the line's Job Task No. Rows are tagged Source = 'BC' + SourceRef (the BC
    /// line key), so getting again updates the same rows (the Billing estimate is kept), adds new
    /// lines, and removes BC rows whose line is gone from BC. Rows keyed in by hand are never touched.
    /// The resource is the BC No. (Resource.Code; a new code is created on apply, named from the
    /// line's Description); a resource-group-only line (blank No.) takes ResourcePicks[SourceRef],
    /// else keeps the row's current resource. Keyed-in Budget rows of the tasks that get BC lines are
    /// listed (Manual) and deleted only when ReplaceManual is set. Apply = false only previews.
    /// </summary>
    [HttpPost("{id:int}/job-estimate")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<JobEstimateResult>> GetJobEstimate(int id, JobEstimateRequest req,
        [FromServices] Qtm.Api.Services.D365BcClient bc, CancellationToken ct)
    {
        var p = await db.Projects.FindAsync([id], ct);
        if (p is null) return NotFound();
        if (p.Type == "MA")
            return BadRequest(new { message = "โปรเจกต์ประเภท MA ไม่สามารถกำหนด Budget ได้" });
        var s = await db.D365BcSettings.FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (s is null) return BadRequest(new { message = "ยังไม่ได้ตั้งค่าการเชื่อมต่อ D365BC (หน้า ตั้งค่า API (BC))" });

        List<Qtm.Api.Services.D365JobCostEstimateLine> fetched;
        try
        {
            var token = await bc.GetTokenAsync(s, ct);
            fetched = await bc.GetJobCostEstimateAsync(s, token, p.Code, ct);
        }
        catch (Qtm.Api.Services.D365BcException ex) { return BadRequest(new { message = ex.Message }); }

        var lines = fetched
            .Where(l => string.Equals(l.Type?.Trim(), "Resource", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(l.No?.Trim(), ExcludedResourceNo, StringComparison.OrdinalIgnoreCase))
            .OrderBy(l => l.JobTaskNo).ThenBy(l => l.JobPlanningLineNo).ThenBy(l => l.LineNo)
            .ToList();

        var tasks = (await db.Tasks.Where(t => t.ProjectId == id).ToListAsync(ct))
            .GroupBy(t => t.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var resources = (await db.Resources.ToListAsync(ct))
            .GroupBy(r => r.Code.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var resourceById = resources.Values.ToDictionary(r => r.ResourceId);
        var existing = (await db.MandayEntries.Include(e => e.Task).Include(e => e.Resource)
                .Where(e => e.Task!.ProjectId == id && e.Source == BcSource && e.SourceRef != null)
                .ToListAsync(ct))
            .GroupBy(e => e.SourceRef!).ToDictionary(g => g.Key, g => g.First());
        var picks = req?.ResourcePicks ?? [];

        var plan = new List<(Qtm.Api.Services.D365JobCostEstimateLine Line, TaskItem? Task, int? ResourceId,
            string? NewResourceCode, MandayEntry? Entry, JobEstimateRow Row)>();
        foreach (var l in lines)
        {
            var key = l.Key;
            var no = string.IsNullOrWhiteSpace(l.No) ? null : l.No.Trim();
            var entry = existing.GetValueOrDefault(key);
            tasks.TryGetValue(l.JobTaskNo.Trim(), out var task);

            int? resourceId = null; string? resourceName = null; string? newCode = null;
            if (no is not null)
            {
                if (resources.TryGetValue(no, out var r)) { resourceId = r.ResourceId; resourceName = r.Name; }
                else { newCode = no; resourceName = string.IsNullOrWhiteSpace(l.Description) ? no : l.Description.Trim(); }
            }
            else if (picks.TryGetValue(key, out var picked))
            {
                resourceId = picked is int pid && resourceById.ContainsKey(pid) ? pid : null;
            }
            else resourceId = entry?.ResourceId;
            if (resourceId is int rid && resourceName is null) resourceName = resourceById.GetValueOrDefault(rid)?.Name;

            string action; string? reason = null;
            if (task is null) { action = "skip"; reason = $"ไม่พบ Task {l.JobTaskNo} ในโปรเจกต์"; }
            else if (task.Status == "Done" && entry is null) { action = "skip"; reason = "Task เสร็จแล้ว"; }
            else if (l.Quantity < 0) { action = "skip"; reason = "Quantity ติดลบ"; }
            else if (entry is null) action = "new";
            else if (entry.TaskId == task.TaskId && entry.Manday == l.Quantity && entry.StartDate == l.StartDate
                     && entry.EndDate == l.EndDate && entry.ResourceId == resourceId && newCode is null) action = "same";
            else action = "update";
            if (newCode is not null && action is "new" or "update") reason = $"สร้าง Resource ใหม่ {newCode}";

            plan.Add((l, task, resourceId, newCode, entry, new JobEstimateRow(key, l.JobTaskNo, no,
                string.IsNullOrWhiteSpace(l.ResourceGroupNo) ? null : l.ResourceGroupNo.Trim(),
                string.IsNullOrWhiteSpace(l.Description) ? null : l.Description.Trim(), l.Quantity,
                l.StartDate, l.EndDate, task?.TaskId, resourceId, resourceName, entry?.MandayEntryId,
                entry?.Manday, action, reason)));
        }

        // BC rows whose line is no longer in BC (or no longer passes the filter) — removed on apply.
        var keys = lines.Select(l => l.Key).ToHashSet();
        var gone = existing.Values.Where(e => !keys.Contains(e.SourceRef!)).OrderBy(e => e.Task!.Name).ToList();
        var removed = gone.Select(e => new JobEstimateRemoved(e.MandayEntryId, e.Task!.Name, e.Resource?.Name, e.Manday)).ToArray();

        // Keyed-in Budget rows in the tasks that receive BC lines — BC's lines would double-count them.
        var bcTaskIds = plan.Where(x => x.Row.Action is "new" or "update" or "same").Select(x => x.Task!.TaskId).ToHashSet();
        var manualRows = await db.MandayEntries.Include(e => e.Task).Include(e => e.Resource)
            .Where(e => bcTaskIds.Contains(e.TaskId) && e.EntryType == "Budget" && e.Source == null)
            .OrderBy(e => e.Task!.Name).ThenBy(e => e.MandayEntryId)
            .ToListAsync(ct);
        var manual = manualRows.Select(e => new JobEstimateRemoved(e.MandayEntryId, e.Task!.Name, e.Resource?.Name, e.Manday)).ToArray();

        int added = plan.Count(x => x.Row.Action == "new"), updated = plan.Count(x => x.Row.Action == "update");
        var apply = req?.Apply == true;
        var replaceManual = req?.ReplaceManual == true;
        if (apply)
        {
            var now = DateTime.UtcNow;
            var created = new Dictionary<string, ResourceItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var x in plan.Where(x => x.Row.Action is "new" or "update"))
            {
                ResourceItem? newRes = null;
                if (x.NewResourceCode is string code && !created.TryGetValue(code, out newRes))
                {
                    newRes = new ResourceItem { Code = Truncate(code, 50), Name = Truncate(x.Row.ResourceName ?? code, 100), IsActive = true };
                    db.Resources.Add(newRes);
                    created[code] = newRes;
                }
                var e = x.Entry;
                if (e is null)
                {
                    e = new MandayEntry { EntryType = "Budget", Source = BcSource, SourceRef = x.Line.Key, CreatedAt = now };
                    db.MandayEntries.Add(e);
                }
                else e.UpdatedAt = now;
                e.TaskId = x.Task!.TaskId;
                e.EntryType = "Budget";
                e.Manday = x.Line.Quantity;
                e.StartDate = x.Line.StartDate;
                e.EndDate = x.Line.EndDate;
                if (newRes is not null) e.Resource = newRes; else e.ResourceId = x.ResourceId;
            }
            db.MandayEntries.RemoveRange(gone);
            if (replaceManual) db.MandayEntries.RemoveRange(manualRows);
            await db.SaveChangesAsync(ct);
        }

        var deleted = apply ? gone.Count + (replaceManual ? manualRows.Count : 0) : 0;
        return Ok(new JobEstimateResult(p.Code, fetched.Count, apply, added, updated, deleted,
            plan.Select(x => x.Row).ToArray(), removed, manual));
    }

    private static string Truncate(string v, int max) => v.Length > max ? v[..max] : v;

    [HttpPost]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<ProjectDto>> Create(ProjectUpsert req)
    {
        if (ValidateChoices(req, this) is { } bad) return bad;
        if (await CustomerNotFound(req.CustomerId) is { } cbad) return cbad;
        if (await db.Projects.AnyAsync(p => p.Code == req.Code))
            return Conflict(new { message = $"Project code '{req.Code}' already exists." });

        var p = new Project
        {
            Code = req.Code,
            Name = req.Name,
            Description = req.Description,
            CustomerId = req.CustomerId,
            Type = string.IsNullOrWhiteSpace(req.Type) ? null : req.Type,
            Status = string.IsNullOrWhiteSpace(req.Status) ? "Open" : req.Status,
            Progress = req.Progress,
            Revenue = req.Revenue,
            // Default the timesheet mapping to the project code; user can refine it in edit (e.g. "SOJ2510-0033,T10").
            TimesheetMapping = string.IsNullOrWhiteSpace(req.TimesheetMapping) ? req.Code : req.TimesheetMapping.Trim(),
            TrainingDate = string.IsNullOrWhiteSpace(req.TrainingDate) ? null : req.TrainingDate.Trim(),
            StartDate = req.StartDate,
            EndDate = req.EndDate,
            CreatedAt = DateTime.UtcNow,
        };
        db.Projects.Add(p);
        await db.SaveChangesAsync();
        await db.Entry(p).Reference(x => x.Customer).LoadAsync();
        return CreatedAtAction(nameof(Get), new { id = p.ProjectId }, ToDto(p, []));
    }

    [HttpPut("{id:int}")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<ProjectDto>> Update(int id, ProjectUpsert req)
    {
        if (ValidateChoices(req, this) is { } bad) return bad;
        if (await CustomerNotFound(req.CustomerId) is { } cbad) return cbad;
        var p = await db.Projects.FindAsync(id);
        if (p is null) return NotFound();

        if (req.Code != p.Code && await db.Projects.AnyAsync(x => x.Code == req.Code))
            return Conflict(new { message = $"Project code '{req.Code}' already exists." });

        p.Code = req.Code;
        p.Name = req.Name;
        p.Description = req.Description;
        p.CustomerId = req.CustomerId;
        p.Type = string.IsNullOrWhiteSpace(req.Type) ? null : req.Type;
        p.Status = string.IsNullOrWhiteSpace(req.Status) ? "Open" : req.Status;
        p.Progress = req.Progress;
        p.Revenue = req.Revenue;
        p.TimesheetMapping = string.IsNullOrWhiteSpace(req.TimesheetMapping) ? req.Code : req.TimesheetMapping.Trim();
        p.TrainingDate = string.IsNullOrWhiteSpace(req.TrainingDate) ? null : req.TrainingDate.Trim();
        p.StartDate = req.StartDate;
        p.EndDate = req.EndDate;
        p.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await db.Entry(p).Reference(x => x.Customer).LoadAsync();
        var sums = await db.TaskMandaySummaries.Where(s => s.ProjectId == p.ProjectId).ToListAsync();
        return Ok(ToDto(p, sums, (await BillingByProjectAsync(p.ProjectId)).GetValueOrDefault(p.ProjectId)));
    }

    [HttpDelete("{id:int}")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<IActionResult> Delete(int id)
    {
        var p = await db.Projects.FindAsync(id);
        if (p is null) return NotFound();
        db.Projects.Remove(p);   // cascades to Task -> MandayEntry per schema FKs
        await db.SaveChangesAsync();
        return NoContent();
    }
}
