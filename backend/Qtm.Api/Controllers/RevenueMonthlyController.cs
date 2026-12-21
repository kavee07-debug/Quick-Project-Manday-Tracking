using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Qtm.Api.Auth;
using Qtm.Api.Data;
using Qtm.Api.Data.Entities;
using Qtm.Api.Dtos;
using Qtm.Api.Services;

namespace Qtm.Api.Controllers;

/// <summary>
/// Monthly revenue recognition from the QERP "Standard Progress vs Actual Progress Summary" report.
/// A period holds two imported snapshots — Prev (end of the previous month) and Curr (end of this
/// month) — and revenue for the month is the progress delta applied to the project value:
/// (%curr − %prev) / 100 × Revenue. Jobs are matched by Job No. only; this module deliberately does
/// not touch the local Project master, because the report carries jobs that do not exist there.
/// </summary>
[ApiController]
[Route("api/v1/revenue-monthly")]
[Authorize]
public class RevenueMonthlyController(
    QtmDbContext db, ExcelService excel, ILogger<RevenueMonthlyController> logger) : ControllerBase
{
    private const string SidePrev = "Prev";
    private const string SideCurr = "Curr";
    private const string ConfirmedLockMessage =
        "งวดนี้ Confirm Revenue แล้ว — แก้ไขไม่ได้ (กด Reopen ก่อนถ้าต้องการแก้)";

    [HttpGet]
    public async Task<ActionResult<IEnumerable<RevenueMonthDto>>> List()
    {
        var months = await db.RevenueMonths
            .OrderByDescending(m => m.PeriodYear).ThenByDescending(m => m.PeriodMonth)
            .ToListAsync();
        if (months.Count == 0) return Ok(Array.Empty<RevenueMonthDto>());

        var ids = months.Select(m => m.RevenueMonthId).ToList();
        var snapsByMonth = (await db.RevenueMonthSnapshots.Where(s => ids.Contains(s.RevenueMonthId)).ToListAsync())
            .GroupBy(s => s.RevenueMonthId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var manualByMonth = (await db.RevenueMonthManualLines.Where(x => ids.Contains(x.RevenueMonthId)).ToListAsync())
            .GroupBy(x => x.RevenueMonthId)
            .ToDictionary(g => g.Key, g => g.ToList());

        return Ok(months.Select(m => ToDto(m, Compute(
            snapsByMonth.GetValueOrDefault(m.RevenueMonthId) ?? [],
            manualByMonth.GetValueOrDefault(m.RevenueMonthId) ?? []))));
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<RevenueMonthDetailDto>> Get(int id)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });

        return await BuildDetail(month);
    }

    private async Task<ActionResult<RevenueMonthDetailDto>> BuildDetail(RevenueMonth month)
    {
        var lines = Compute(
            await db.RevenueMonthSnapshots.Where(s => s.RevenueMonthId == month.RevenueMonthId).ToListAsync(),
            await db.RevenueMonthManualLines.Where(x => x.RevenueMonthId == month.RevenueMonthId).ToListAsync());
        return Ok(new RevenueMonthDetailDto(ToDto(month, lines), [.. lines]));
    }

    private string CurrentUser() =>
        User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue(ClaimTypes.Email) ?? "unknown";

    /// <summary>Defaults seeded into a new period. Single row, created on first save.</summary>
    [HttpGet("settings")]
    public async Task<ActionResult<RevenueMonthSettingDto>> GetSettings()
    {
        var s = await db.RevenueMonthSettings.FirstOrDefaultAsync(x => x.Id == 1);
        return Ok(new RevenueMonthSettingDto(s?.DefaultTargetAmount));
    }

    [HttpPut("settings")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<RevenueMonthSettingDto>> SaveSettings(RevenueMonthSettingDto req)
    {
        if (req.DefaultTargetAmount is decimal a && a < 0)
            return BadRequest(new { message = "Target เริ่มต้นต้องไม่ติดลบ" });

        var s = await db.RevenueMonthSettings.FirstOrDefaultAsync(x => x.Id == 1);
        if (s is null)
        {
            s = new RevenueMonthSetting { Id = 1 };
            db.RevenueMonthSettings.Add(s);
        }
        s.DefaultTargetAmount = req.DefaultTargetAmount;
        s.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return Ok(new RevenueMonthSettingDto(s.DefaultTargetAmount));
    }

    [HttpPost]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<RevenueMonthDto>> Create(RevenueMonthCreate req)
    {
        if (req.PeriodYear < 2000 || req.PeriodYear > 2999)
            return BadRequest(new { message = "ปีไม่ถูกต้อง" });
        if (req.PeriodMonth is < 1 or > 12)
            return BadRequest(new { message = "เดือนต้องอยู่ระหว่าง 1 ถึง 12" });
        if (await db.RevenueMonths.AnyAsync(m => m.PeriodYear == req.PeriodYear && m.PeriodMonth == req.PeriodMonth))
            return BadRequest(new { message = $"มีงวด {req.PeriodYear}-{req.PeriodMonth:00} อยู่แล้ว" });
        if (req.TargetAmount is decimal t && t < 0)
            return BadRequest(new { message = "Target ต้องไม่ติดลบ" });

        // The client prefills Target from the settings, but fall back to it here as well so a period
        // created straight through the API still picks up the default.
        var target = req.TargetAmount
            ?? (await db.RevenueMonthSettings.FirstOrDefaultAsync(x => x.Id == 1))?.DefaultTargetAmount;

        var month = new RevenueMonth
        {
            PeriodYear = req.PeriodYear,
            PeriodMonth = req.PeriodMonth,
            Note = req.Note,
            TargetAmount = target,
            CreatedAt = DateTime.UtcNow,
        };
        db.RevenueMonths.Add(month);
        await db.SaveChangesAsync();
        return Ok(ToDto(month, []));
    }

    /// <summary>Closes the month: the figures become final and the period turns read-only.</summary>
    [HttpPost("{id:int}/confirm")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<RevenueMonthDetailDto>> Confirm(int id)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });
        // No import required: a back-dated period may be nothing but hand-keyed lines.

        month.IsConfirmed = true;
        month.ConfirmedAt = DateTime.UtcNow;
        month.ConfirmedBy = CurrentUser();
        month.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        // Closing the month is the moment worth keeping: this version is the set of figures the
        // period was closed on, whatever happens to it after a later Reopen.
        // Best-effort, though: the confirm above is already saved, so a failed archive must not
        // turn a successful close into a 500 (e.g. a server missing the archive migration).
        try
        {
            await ArchiveNow(month, "Confirm Revenue", isAuto: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Auto-archive on Confirm failed for RevenueMonth {Id}; the confirm itself was saved.",
                month.RevenueMonthId);
        }
        return await BuildDetail(month);
    }

    /// <summary>Reopens a confirmed month so it can be corrected again.</summary>
    [HttpPost("{id:int}/reopen")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<RevenueMonthDetailDto>> Reopen(int id)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });

        month.IsConfirmed = false;
        month.ConfirmedAt = null;
        month.ConfirmedBy = null;
        month.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return await BuildDetail(month);
    }

    [HttpDelete("{id:int}")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<IActionResult> Delete(int id)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });
        if (month.IsConfirmed) return BadRequest(new { message = ConfirmedLockMessage });
        db.RevenueMonths.Remove(month);
        await db.SaveChangesAsync();
        return NoContent();
    }

    // ---- Archive versions ----------------------------------------------------------------
    // A version is a frozen copy of the computed period, not a pointer into the live tables:
    // it has to keep reading the same after a re-import, a hand edit, or a change to the
    // calculation itself. Nothing updates an archive row once written.

    private static readonly JsonSerializerOptions ArchiveJson = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Every kept version of a period, newest first.</summary>
    [HttpGet("{id:int}/archives")]
    public async Task<ActionResult<IEnumerable<RevenueMonthArchiveDto>>> ListArchives(int id)
    {
        if (!await db.RevenueMonths.AnyAsync(m => m.RevenueMonthId == id))
            return NotFound(new { message = "ไม่พบงวดที่ระบุ" });

        var rows = await db.RevenueMonthArchives
            .Where(a => a.RevenueMonthId == id)
            .OrderByDescending(a => a.VersionNo)
            .ToListAsync();
        return Ok(rows.Select(ToArchiveDto));
    }

    /// <summary>One kept version, replayed exactly as it was stored.</summary>
    [HttpGet("{id:int}/archives/{versionNo:int}")]
    public async Task<ActionResult<RevenueMonthArchiveDetailDto>> GetArchive(int id, int versionNo)
    {
        var row = await db.RevenueMonthArchives
            .FirstOrDefaultAsync(a => a.RevenueMonthId == id && a.VersionNo == versionNo);
        if (row is null) return NotFound(new { message = $"ไม่พบ Version {versionNo} ของงวดนี้" });

        var data = JsonSerializer.Deserialize<RevenueMonthDetailDto>(row.PayloadJson, ArchiveJson);
        if (data is null) return StatusCode(500, new { message = "ข้อมูล Version ที่เก็บไว้เสียหาย อ่านไม่ได้" });

        return Ok(new RevenueMonthArchiveDetailDto(ToArchiveDto(row), data));
    }

    /// <summary>Keeps the period as it reads right now as the next version.</summary>
    [HttpPost("{id:int}/archives")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<RevenueMonthArchiveDto>> CreateArchive(int id, RevenueMonthArchiveCreate? req)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });
        // Archiving reads the period, it never writes to it — so a confirmed (locked) month is fine.

        var row = await ArchiveNow(month, Trim(req?.Reason), isAuto: false);
        return Ok(ToArchiveDto(row));
    }

    /// <summary>Removes a kept version. Admin only — a version is meant to stay put.</summary>
    [HttpDelete("{id:int}/archives/{versionNo:int}")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<IActionResult> DeleteArchive(int id, int versionNo)
    {
        var row = await db.RevenueMonthArchives
            .FirstOrDefaultAsync(a => a.RevenueMonthId == id && a.VersionNo == versionNo);
        if (row is null) return NotFound(new { message = $"ไม่พบ Version {versionNo} ของงวดนี้" });

        db.RevenueMonthArchives.Remove(row);
        await db.SaveChangesAsync();
        return NoContent();
    }

    /// <summary>
    /// Writes the current computed period as the next version. VersionNo is max+1 per period;
    /// two people archiving at once collide on the unique index, so take the number again once.
    /// </summary>
    private async Task<RevenueMonthArchive> ArchiveNow(RevenueMonth month, string? reason, bool isAuto)
    {
        var lines = Compute(
            await db.RevenueMonthSnapshots.Where(s => s.RevenueMonthId == month.RevenueMonthId).ToListAsync(),
            await db.RevenueMonthManualLines.Where(x => x.RevenueMonthId == month.RevenueMonthId).ToListAsync());
        var detail = new RevenueMonthDetailDto(ToDto(month, lines), [.. lines]);
        var payload = JsonSerializer.Serialize(detail, ArchiveJson);

        for (var attempt = 0; ; attempt++)
        {
            var next = 1 + await db.RevenueMonthArchives
                .Where(a => a.RevenueMonthId == month.RevenueMonthId)
                .Select(a => (int?)a.VersionNo).MaxAsync() ?? 1;

            var row = new RevenueMonthArchive
            {
                RevenueMonthId = month.RevenueMonthId,
                VersionNo = next,
                ArchivedAt = DateTime.UtcNow,
                ArchivedBy = CurrentUser(),
                Reason = reason,
                IsAuto = isAuto,
                JobCount = lines.Count,
                TotalStd = lines.Sum(l => l.AmountStd),
                TotalAct = lines.Sum(l => l.AmountAct),
                TargetAmount = month.TargetAmount,
                WasConfirmed = month.IsConfirmed,
                PayloadJson = payload,
            };
            db.RevenueMonthArchives.Add(row);
            try
            {
                await db.SaveChangesAsync();
                return row;
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                db.Entry(row).State = EntityState.Detached;
            }
        }
    }

    private static RevenueMonthArchiveDto ToArchiveDto(RevenueMonthArchive a) =>
        new(a.VersionNo, a.ArchivedAt, a.ArchivedBy, a.Reason, a.IsAuto,
            a.JobCount, a.TotalStd, a.TotalAct, a.TargetAmount, a.WasConfirmed);

    /// <summary>Imports one snapshot side. Re-importing replaces that side entirely (the other side is untouched).</summary>
    [HttpPost("{id:int}/import/{side}")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<ImportResult>> Import(int id, string side, IFormFile file)
    {
        var target = NormalizeSide(side);
        if (target is null) return BadRequest(new { message = "side ต้องเป็น prev หรือ curr" });
        if (file is null || file.Length == 0) return BadRequest(new { message = "No file uploaded." });

        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });
        if (month.IsConfirmed) return BadRequest(new { message = ConfirmedLockMessage });

        StdProgressReport report;
        try
        {
            using var s = file.OpenReadStream();
            report = excel.ReadStdProgressReport(s);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (Exception)
        {
            return BadRequest(new { message = "อ่านไฟล์ Excel ไม่สำเร็จ — ไฟล์อาจไม่ใช่ .xlsx หรือเสียหาย" });
        }

        if (report.Rows.Count == 0)
            return BadRequest(new { message = "ไม่พบข้อมูล Job ในไฟล์" });

        var errors = new List<string>();
        var now = DateTime.UtcNow;
        var snapshots = new List<RevenueMonthSnapshot>();

        // Collapse duplicate Job No. rows — keep the row with the highest progress (Act first, then Std).
        foreach (var g in report.Rows.GroupBy(r => r.JobNo, StringComparer.OrdinalIgnoreCase))
        {
            var count = g.Count();
            var best = g.OrderByDescending(r => r.ProgressAct ?? -1m)
                        .ThenByDescending(r => r.ProgressStd ?? -1m)
                        .First();
            if (count > 1)
                errors.Add($"Job '{best.JobNo}': พบ {count} แถวในไฟล์ ยุบเหลือแถวเดียว (ใช้ % สูงสุด)");
            if (best.Revenue is null)
                errors.Add($"แถว {best.ExcelRow}: Job '{best.JobNo}' ไม่มีค่า Revenue — รายได้จะคิดเป็น 0");

            snapshots.Add(new RevenueMonthSnapshot
            {
                RevenueMonthId = id,
                Side = target,
                JobNo = best.JobNo,
                JobName = best.JobName,
                Customer = best.Customer,
                Pm = best.Pm,
                StdGroup = best.StdGroup,
                Stage = best.Stage,
                Revenue = best.Revenue,
                ProgressStd = best.ProgressStd,
                ProgressAct = best.ProgressAct,
                RevenueProgress = best.RevenueProgress,
                MergedRowCount = count,
                CreatedAt = now,
            });
        }

        // Replace the side: delete first (own round-trip) so the unique key never collides with the inserts.
        await db.RevenueMonthSnapshots.Where(s => s.RevenueMonthId == id && s.Side == target).ExecuteDeleteAsync();
        db.RevenueMonthSnapshots.AddRange(snapshots);

        var fileName = Path.GetFileName(file.FileName);
        if (target == SidePrev)
        {
            month.PrevFileName = fileName;
            month.PrevReportInfo = report.ReportInfo;
            month.PrevImportedAt = now;
            month.PrevJobCount = snapshots.Count;
        }
        else
        {
            month.CurrFileName = fileName;
            month.CurrReportInfo = report.ReportInfo;
            month.CurrImportedAt = now;
            month.CurrJobCount = snapshots.Count;
        }
        month.UpdatedAt = now;
        await db.SaveChangesAsync();

        return Ok(new ImportResult(snapshots.Count, 0, report.Rows.Count - snapshots.Count, errors));
    }

    /// <summary>Sets (or with a null Amount clears) the revenue this month is aiming at.</summary>
    [HttpPut("{id:int}/target")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<RevenueMonthDetailDto>> SetTarget(int id, RevenueMonthTargetRequest req)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });
        if (month.IsConfirmed) return BadRequest(new { message = ConfirmedLockMessage });
        if (req.Amount is decimal a && a < 0) return BadRequest(new { message = "Target ต้องไม่ติดลบ" });

        month.TargetAmount = req.Amount;
        month.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return await BuildDetail(month);
    }

    /// <summary>Adds a job typed in by hand — these survive a re-import of either snapshot.</summary>
    [HttpPost("{id:int}/manual-lines")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<RevenueMonthDetailDto>> AddManualLine(int id, RevenueMonthManualUpsert req)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });
        if (month.IsConfirmed) return BadRequest(new { message = ConfirmedLockMessage });

        var error = ValidateManual(req);
        if (error is not null) return BadRequest(new { message = error });

        var jobNo = req.JobNo.Trim();
        if (await db.RevenueMonthManualLines.AnyAsync(x => x.RevenueMonthId == id && x.JobNo == jobNo))
            return BadRequest(new { message = $"มีบรรทัดที่เพิ่มเองของ Job '{jobNo}' อยู่แล้วในงวดนี้" });

        db.RevenueMonthManualLines.Add(new RevenueMonthManualLine
        {
            RevenueMonthId = id,
            JobNo = jobNo,
            JobName = Trim(req.JobName),
            Customer = Trim(req.Customer),
            Revenue = req.Revenue,
            PrevProgress = req.PrevProgress,
            CurrProgress = req.CurrProgress,
            Amount = req.Amount,
            Note = Trim(req.Note),
            CreatedAt = DateTime.UtcNow,
            CreatedBy = CurrentUser(),
        });
        await db.SaveChangesAsync();
        return await BuildDetail(month);
    }

    [HttpPut("{id:int}/manual-lines/{lineId:int}")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<RevenueMonthDetailDto>> UpdateManualLine(int id, int lineId, RevenueMonthManualUpsert req)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });
        if (month.IsConfirmed) return BadRequest(new { message = ConfirmedLockMessage });

        var row = await db.RevenueMonthManualLines
            .FirstOrDefaultAsync(x => x.RevenueMonthId == id && x.RevenueMonthManualLineId == lineId);
        if (row is null) return NotFound(new { message = "ไม่พบบรรทัดที่ระบุ" });

        var error = ValidateManual(req);
        if (error is not null) return BadRequest(new { message = error });

        var jobNo = req.JobNo.Trim();
        if (await db.RevenueMonthManualLines
                .AnyAsync(x => x.RevenueMonthId == id && x.JobNo == jobNo && x.RevenueMonthManualLineId != lineId))
            return BadRequest(new { message = $"มีบรรทัดที่เพิ่มเองของ Job '{jobNo}' อยู่แล้วในงวดนี้" });

        row.JobNo = jobNo;
        row.JobName = Trim(req.JobName);
        row.Customer = Trim(req.Customer);
        row.Revenue = req.Revenue;
        row.PrevProgress = req.PrevProgress;
        row.CurrProgress = req.CurrProgress;
        row.Amount = req.Amount;
        row.Note = Trim(req.Note);
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return await BuildDetail(month);
    }

    [HttpDelete("{id:int}/manual-lines/{lineId:int}")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<RevenueMonthDetailDto>> DeleteManualLine(int id, int lineId)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });
        if (month.IsConfirmed) return BadRequest(new { message = ConfirmedLockMessage });

        var row = await db.RevenueMonthManualLines
            .FirstOrDefaultAsync(x => x.RevenueMonthId == id && x.RevenueMonthManualLineId == lineId);
        if (row is null) return NotFound(new { message = "ไม่พบบรรทัดที่ระบุ" });

        db.RevenueMonthManualLines.Remove(row);
        await db.SaveChangesAsync();
        return await BuildDetail(month);
    }

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? ValidateManual(RevenueMonthManualUpsert req)
    {
        if (string.IsNullOrWhiteSpace(req.JobNo)) return "ต้องระบุ Job No";
        if (req.JobNo.Trim().Length > 50) return "Job No ยาวเกิน 50 ตัวอักษร";
        foreach (var pct in new[] { req.PrevProgress, req.CurrProgress })
            if (pct is decimal p && (p < 0m || p > 100m)) return "% ต้องอยู่ระหว่าง 0 ถึง 100";
        if (req.Revenue is decimal rev && rev < 0m) return "มูลค่าโครงการต้องไม่ติดลบ";
        return null;
    }

    /// <summary>
    /// Sets (or with a null Value clears) the hand-corrected % for one job in this month. The
    /// imported figure is left alone, so the screen can still show what the file said.
    /// </summary>
    [HttpPut("{id:int}/override")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<RevenueMonthDetailDto>> SetOverride(int id, RevenueMonthOverrideRequest req)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });
        if (month.IsConfirmed) return BadRequest(new { message = ConfirmedLockMessage });
        if (string.IsNullOrWhiteSpace(req.JobNo)) return BadRequest(new { message = "ต้องระบุ Job No" });

        var basis = req.Basis?.Trim().ToLowerInvariant();
        if (basis is not ("std" or "act")) return BadRequest(new { message = "basis ต้องเป็น std หรือ act" });
        if (req.Value is decimal v && (v < 0m || v > 100m))
            return BadRequest(new { message = "% ต้องอยู่ระหว่าง 0 ถึง 100" });

        var jobNo = req.JobNo.Trim();
        var row = await db.RevenueMonthSnapshots
            .FirstOrDefaultAsync(s => s.RevenueMonthId == id && s.Side == SideCurr && s.JobNo == jobNo);

        if (row is null)
        {
            // Nothing imported for this job this month. Clearing is a no-op; setting a % needs a row,
            // so carry the job's details over from the previous month's snapshot.
            if (req.Value is null) return await BuildDetail(month);

            var prev = await db.RevenueMonthSnapshots
                .FirstOrDefaultAsync(s => s.RevenueMonthId == id && s.Side == SidePrev && s.JobNo == jobNo);
            if (prev is null) return NotFound(new { message = $"ไม่พบ Job '{jobNo}' ในงวดนี้" });

            row = new RevenueMonthSnapshot
            {
                RevenueMonthId = id,
                Side = SideCurr,
                JobNo = prev.JobNo,
                JobName = prev.JobName,
                Customer = prev.Customer,
                Pm = prev.Pm,
                StdGroup = prev.StdGroup,
                Stage = prev.Stage,
                Revenue = prev.Revenue,
                CreatedAt = DateTime.UtcNow,
            };
            db.RevenueMonthSnapshots.Add(row);
        }

        if (basis == "std") row.OverrideProgressStd = req.Value;
        else row.OverrideProgressAct = req.Value;

        var stillEdited = row.OverrideProgressStd is not null || row.OverrideProgressAct is not null;
        row.OverrideAt = stillEdited ? DateTime.UtcNow : null;
        row.OverrideBy = stillEdited ? CurrentUser() : null;

        await db.SaveChangesAsync();
        return await BuildDetail(month);
    }

    /// <summary>
    /// Forecast for a period whose current-month snapshot is not in yet. It is a weighted average of
    /// the months already closed (both snapshots imported) within the previous 12 months — the most
    /// recent month carries the most weight — capped by the revenue still left to recognise according
    /// to this period's previous-month snapshot.
    /// </summary>
    [HttpGet("{id:int}/estimate")]
    public async Task<ActionResult<RevenueMonthEstimateDto>> Estimate(int id)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });

        static int MonthIndex(int year, int month) => year * 12 + month;
        var target = MonthIndex(month.PeriodYear, month.PeriodMonth);

        // Closed periods only — a half-imported month would drag the average down with a partial figure.
        var closed = await db.RevenueMonths
            .Where(m => m.RevenueMonthId != id && m.PrevImportedAt != null && m.CurrImportedAt != null)
            .ToListAsync();
        var prior = closed
            .Where(m =>
            {
                var i = MonthIndex(m.PeriodYear, m.PeriodMonth);
                return i < target && target - i <= 12;
            })
            .OrderBy(m => m.PeriodYear).ThenBy(m => m.PeriodMonth)
            .ToList();

        var sources = new List<RevenueMonthEstimateSource>();
        if (prior.Count > 0)
        {
            var priorIds = prior.Select(m => m.RevenueMonthId).ToList();
            var byMonth = (await db.RevenueMonthSnapshots.Where(s => priorIds.Contains(s.RevenueMonthId)).ToListAsync())
                .GroupBy(s => s.RevenueMonthId)
                .ToDictionary(g => g.Key, g => Compute(g));

            // Weights 1..n from oldest to newest, so the latest month counts n times the oldest one.
            for (var i = 0; i < prior.Count; i++)
            {
                var lines = byMonth.GetValueOrDefault(prior[i].RevenueMonthId) ?? [];
                sources.Add(new RevenueMonthEstimateSource(
                    prior[i].PeriodYear, prior[i].PeriodMonth,
                    lines.Sum(l => l.AmountStd), lines.Sum(l => l.AmountAct), i + 1));
            }
        }

        var totalWeight = sources.Sum(s => s.Weight);
        var rawStd = totalWeight == 0 ? 0m : Math.Round(sources.Sum(s => s.AmountStd * s.Weight) / totalWeight, 2, MidpointRounding.AwayFromZero);
        var rawAct = totalWeight == 0 ? 0m : Math.Round(sources.Sum(s => s.AmountAct * s.Weight) / totalWeight, 2, MidpointRounding.AwayFromZero);

        // Ceiling: what is still unrecognised across the jobs as of the previous month's snapshot.
        var prevSide = await db.RevenueMonthSnapshots.Where(s => s.RevenueMonthId == id && s.Side == SidePrev).ToListAsync();
        decimal? Remaining(Func<RevenueMonthSnapshot, decimal?> progress) => prevSide.Count == 0
            ? null
            : Math.Round(prevSide.Sum(s => Math.Max(0m, 100m - (progress(s) ?? 0m)) / 100m * (s.Revenue ?? 0m)), 2, MidpointRounding.AwayFromZero);
        var remStd = Remaining(s => s.ProgressStd);
        var remAct = Remaining(s => s.ProgressAct);

        var estStd = remStd is decimal cs && rawStd > cs ? cs : rawStd;
        var estAct = remAct is decimal ca && rawAct > ca ? ca : rawAct;

        return Ok(new RevenueMonthEstimateDto(
            rawStd, rawAct, remStd, remAct, estStd, estAct,
            estStd != rawStd, estAct != rawAct, [.. sources]));
    }

    [HttpGet("{id:int}/export")]
    public async Task<IActionResult> Export(int id)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });

        var lines = Compute(await db.RevenueMonthSnapshots.Where(s => s.RevenueMonthId == id).ToListAsync());
        var period = $"{month.PeriodYear}-{month.PeriodMonth:00}";
        var bytes = excel.WriteRevenueMonthly($"Revenue {period}", lines.Select(l => new RevenueMonthlyExportRow(
            l.JobNo, l.JobName, l.Customer, l.Revenue,
            l.PrevStd, l.CurrStd, l.DeltaStd, l.AmountStd,
            l.PrevAct, l.CurrAct, l.DeltaAct, l.AmountAct, l.Status)));
        return File(bytes, ExcelService.ContentTypeXlsx, $"revenue-monthly-{period}.xlsx");
    }

    // ---------- Calculate Allocate Manday to Est. Revenue ----------

    /// <summary>
    /// Source data for "Calculate Allocate Manday": every job of the period whose % Act. was
    /// corrected by hand (Curr snapshot) ABOVE the imported % — the corrected % is the Est. Revenue —
    /// plus every hand-keyed line whose % this month is above last month's (IsManual).
    /// For each job: the revenue still to recognise, the BC Job Planning Cost Estimate total
    /// (Resource lines' Total Cost — the base the % Act. Timesheet progress is measured against),
    /// and the default people = the resources on the local project's Budget rows, shared by their
    /// Budget manday. Also returns every resource and the position cost rates, so the screen can
    /// work out mandays and the day-by-day plan itself as the user edits people / % / dates.
    /// </summary>
    [HttpGet("{id:int}/allocate-manday")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<RevenueAllocateSourceDto>> AllocateMandaySource(int id,
        [FromServices] D365BcClient bc, CancellationToken ct)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id, ct);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });

        // Imported jobs whose % Act. was corrected by hand above the imported %.
        var edited = (await db.RevenueMonthSnapshots
                .Where(s => s.RevenueMonthId == id && s.Side == SideCurr && s.OverrideProgressAct != null)
                .ToListAsync(ct))
            .Where(s => s.OverrideProgressAct > (s.ProgressAct ?? 0m))
            .Select(s =>
            {
                var current = s.ProgressAct ?? 0m;
                var target = s.OverrideProgressAct!.Value;
                var gap = s.Revenue is decimal v ? Math.Round((target - current) / 100m * v, 2, MidpointRounding.AwayFromZero) : 0m;
                return new AllocCandidate(s.JobNo, s.JobName, s.Customer, s.Revenue, current, target, gap, false);
            })
            .ToList();

        // Hand-keyed lines ("+ เพิ่มบรรทัด"): from % last month to % this month. An explicit Amount wins
        // over the % (as on the Revenue Monthly screen), so the target % is the one that Amount means.
        var taken = edited.Select(e => e.JobNo).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var m in (await db.RevenueMonthManualLines.Where(x => x.RevenueMonthId == id).ToListAsync(ct))
                     .OrderBy(x => x.JobNo, StringComparer.OrdinalIgnoreCase))
        {
            if (!taken.Add(m.JobNo)) continue;   // the job is already listed (imported, or a duplicate line)
            var current = m.PrevProgress ?? 0m;
            var gap = m.Amount ?? (m.Revenue is decimal v ? Math.Round(((m.CurrProgress ?? 0m) - current) / 100m * v, 2, MidpointRounding.AwayFromZero) : 0m);
            var target = m.Amount is decimal a && m.Revenue is decimal rv && rv > 0
                ? Math.Round(current + a / rv * 100m, 4, MidpointRounding.AwayFromZero)
                : m.CurrProgress ?? 0m;
            if (target <= current || gap <= 0) continue;
            edited.Add(new AllocCandidate(m.JobNo, m.JobName, m.Customer, m.Revenue, current, target, gap, true));
        }
        edited = [.. edited.OrderBy(e => e.JobNo, StringComparer.OrdinalIgnoreCase)];

        // Estimate cost per job from BC — one token, one call per job; a failure is reported per job.
        var costs = new Dictionary<string, (decimal? Cost, string? Error)>(StringComparer.OrdinalIgnoreCase);
        if (edited.Count > 0)
        {
            var s = await db.D365BcSettings.FirstOrDefaultAsync(x => x.Id == 1, ct);
            string? token = null; string? tokenError = null;
            if (s is null) tokenError = "ยังไม่ได้ตั้งค่าการเชื่อมต่อ D365BC";
            else
            {
                try { token = await bc.GetTokenAsync(s, ct); }
                catch (D365BcException ex) { tokenError = ex.Message; }
            }
            foreach (var snap in edited)
            {
                if (token is null) { costs[snap.JobNo] = (null, tokenError); continue; }
                // BC Job No. is at most 20 characters — a longer hand-keyed name cannot be a BC job.
                if (snap.JobNo.Trim().Length > 20) { costs[snap.JobNo] = (null, "ไม่ใช่รหัส Job ใน BC"); continue; }
                try
                {
                    var lines = await bc.GetJobCostEstimateAsync(s!, token, snap.JobNo, ct);
                    var cost = lines.Where(l => string.Equals(l.Type?.Trim(), "Resource", StringComparison.OrdinalIgnoreCase))
                                    .Sum(l => l.TotalCost);
                    costs[snap.JobNo] = cost > 0 ? (cost, null) : (null, "ไม่มี Job Planning Cost Estimate (Resource) ใน BC");
                }
                catch (D365BcException ex) { costs[snap.JobNo] = (null, ex.Message); }
            }
        }

        // Default people: Budget rows of the local project with the same code, shared by Budget manday.
        var jobNos = edited.Select(e => e.JobNo).ToList();
        var projects = (await db.Projects.Where(p => jobNos.Contains(p.Code)).Select(p => new { p.ProjectId, p.Code }).ToListAsync(ct))
            .GroupBy(p => p.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().ProjectId, StringComparer.OrdinalIgnoreCase);
        var projectIds = projects.Values.ToList();
        var budget = (await db.MandayEntries
                .Where(m => m.EntryType == "Budget" && m.ResourceId != null && projectIds.Contains(m.Task!.ProjectId))
                .GroupBy(m => new { m.Task!.ProjectId, ResourceId = m.ResourceId!.Value })
                .Select(g => new { g.Key.ProjectId, g.Key.ResourceId, Manday = g.Sum(m => m.Manday) })
                .ToListAsync(ct))
            .Where(x => x.Manday > 0)
            .GroupBy(x => x.ProjectId).ToDictionary(g => g.Key, g => g.ToList());

        var jobs = edited.Select(c =>
        {
            var (cost, error) = costs.GetValueOrDefault(c.JobNo);
            int? projectId = projects.TryGetValue(c.JobNo, out var pid) ? pid : null;
            var people = projectId is int p && budget.TryGetValue(p, out var rows) ? SharesOf(rows.Select(r => (r.ResourceId, r.Manday))) : [];
            return new RevenueAllocateJob(c.JobNo, c.JobName, c.Customer, c.Revenue, c.Current, c.Target,
                c.RevenueGap, cost, error, projectId, people, c.IsManual);
        }).ToArray();

        var resources = await db.Resources.OrderBy(r => r.Name)
            .Select(r => new RevenueAllocateResource(r.ResourceId, r.Code, r.Name, r.Position, r.IsActive)).ToArrayAsync(ct);
        var rates = await db.PositionCostRates.ToDictionaryAsync(r => r.Position, ct);
        var rateDtos = PositionCostRatesController.Positions.Select(pos => rates.TryGetValue(pos, out var r)
            ? new PositionCostRateDto(pos, r.UnitCostRate, r.UpdatedAt, r.UpdatedBy)
            : new PositionCostRateDto(pos, null, null, null)).ToArray();

        var plan = await db.RevenueAllocatePlans.FirstOrDefaultAsync(x => x.RevenueMonthId == id, ct);
        return Ok(new RevenueAllocateSourceDto(month.RevenueMonthId, month.PeriodYear, month.PeriodMonth, jobs, resources, rateDtos,
            plan is null ? null : ToPlanDto(plan)));
    }

    private static RevenueAllocatePlanDto ToPlanDto(RevenueAllocatePlan p)
    {
        RevenueAllocatePlanJob[] jobs;
        try { jobs = JsonSerializer.Deserialize<RevenueAllocatePlanJob[]>(p.PayloadJson, ArchiveJson) ?? []; }
        catch (JsonException) { jobs = []; }
        return new RevenueAllocatePlanDto(p.StartDate, p.EndDate, jobs, p.UpdatedAt, p.UpdatedBy);
    }

    /// <summary>
    /// Saves the Allocate Manday set-up of the period — date range and, per job, included + people
    /// and their % — exactly as on screen (a % total other than 100 is allowed: work in progress).
    /// </summary>
    [HttpPut("{id:int}/allocate-manday/plan")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<ActionResult<RevenueAllocatePlanDto>> SaveAllocatePlan(int id, RevenueAllocatePlanUpsert req)
    {
        if (!await db.RevenueMonths.AnyAsync(m => m.RevenueMonthId == id)) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });
        if (req?.Jobs is null) return BadRequest(new { message = "ไม่มีข้อมูลแผน" });
        if (req.StartDate is DateOnly s && req.EndDate is DateOnly e && e < s)
            return BadRequest(new { message = "End Date ต้องไม่ก่อน Start Date" });
        if (req.Jobs.Length > 1000 || req.Jobs.Any(j => string.IsNullOrWhiteSpace(j.JobNo) || (j.People?.Length ?? 0) > 200))
            return BadRequest(new { message = "ข้อมูลแผนไม่ถูกต้อง" });
        if (req.Jobs.Any(j => j.EstimateCost is decimal c && (c < 0 || c > 999_999_999_999m)))
            return BadRequest(new { message = "ต้นทุนประมาณการต้องไม่ติดลบ" });
        if (req.Jobs.SelectMany(j => j.People ?? []).Any(p => p.SharePct < 0 || p.SharePct > 100))
            return BadRequest(new { message = "สัดส่วนต้องอยู่ระหว่าง 0–100%" });
        if (req.Jobs.SelectMany(j => j.People ?? []).Any(p => p.Manday is decimal md && (md < 0 || md > 9999)))
            return BadRequest(new { message = "Manday ต้องอยู่ระหว่าง 0–9,999" });
        var ids = req.Jobs.SelectMany(j => j.People ?? []).Select(p => p.ResourceId).Distinct().ToList();
        if (ids.Count > 0 && await db.Resources.CountAsync(r => ids.Contains(r.ResourceId)) != ids.Count)
            return BadRequest(new { message = "มี Resource ที่ไม่พบในระบบ" });

        var jobs = req.Jobs.Select(j => new RevenueAllocatePlanJob(j.JobNo.Trim(), j.Included,
            (j.People ?? []).Select(p => p with { SharePct = Math.Round(p.SharePct, 2, MidpointRounding.AwayFromZero),
                Manday = p.Manday is decimal md ? Math.Round(md, 3, MidpointRounding.AwayFromZero) : null }).ToArray(),
            j.EstimateCost is decimal c && c > 0 ? Math.Round(c, 2, MidpointRounding.AwayFromZero) : null)).ToArray();
        var row = await db.RevenueAllocatePlans.FindAsync(id);
        if (row is null) { row = new RevenueAllocatePlan { RevenueMonthId = id }; db.RevenueAllocatePlans.Add(row); }
        row.StartDate = req.StartDate;
        row.EndDate = req.EndDate;
        row.PayloadJson = JsonSerializer.Serialize(jobs, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        row.UpdatedAt = DateTime.UtcNow;
        row.UpdatedBy = CurrentUser();
        await db.SaveChangesAsync();
        return Ok(ToPlanDto(row));
    }

    /// <summary>Drops the saved set-up — the screen goes back to the defaults (people from Budget).</summary>
    [HttpDelete("{id:int}/allocate-manday/plan")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<IActionResult> DeleteAllocatePlan(int id)
    {
        var row = await db.RevenueAllocatePlans.FindAsync(id);
        if (row is null) return NotFound();
        db.RevenueAllocatePlans.Remove(row);
        await db.SaveChangesAsync();
        return NoContent();
    }

    // A job Allocate Manday works on — imported (corrected % Act.) or hand-keyed.
    private sealed record AllocCandidate(string JobNo, string? JobName, string? Customer, decimal? Revenue,
        decimal Current, decimal Target, decimal RevenueGap, bool IsManual);

    // Budget manday -> % shares (2 dp) that add up to exactly 100; the rounding remainder goes to the largest.
    private static RevenueAllocatePerson[] SharesOf(IEnumerable<(int ResourceId, decimal Manday)> rows)
    {
        var list = rows.OrderByDescending(r => r.Manday).ToList();
        var total = list.Sum(r => r.Manday);
        if (total <= 0) return [];
        var shares = list.Select(r => new RevenueAllocatePerson(r.ResourceId,
            Math.Round(r.Manday / total * 100m, 2, MidpointRounding.AwayFromZero))).ToList();
        var remainder = 100m - shares.Sum(x => x.SharePct);
        if (remainder != 0) shares[0] = shares[0] with { SharePct = shares[0].SharePct + remainder };
        return [.. shares];
    }

    /// <summary>Writes the allocation table computed on screen to Excel (one sheet, as shown).</summary>
    [HttpPost("{id:int}/allocate-manday/export")]
    [Authorize(Roles = Roles.Managers)]
    public async Task<IActionResult> AllocateMandayExport(int id, TableExportRequest req)
    {
        var month = await db.RevenueMonths.FirstOrDefaultAsync(m => m.RevenueMonthId == id);
        if (month is null) return NotFound(new { message = "ไม่พบงวดที่ระบุ" });
        if (req?.Columns is not { Length: > 0 } || req.Rows is null)
            return BadRequest(new { message = "ไม่มีข้อมูลสำหรับ Export" });
        if (req.Columns.Length > 400 || req.Rows.Length > 20000)
            return BadRequest(new { message = "ข้อมูลมากเกินไป" });

        var columns = req.Columns.Select(c => new ExcelColumn(c.Header ?? "",
            Enum.TryParse<ExcelColumnKind>(c.Kind, true, out var k) ? k : ExcelColumnKind.Text, c.Sum)).ToList();
        var rows = req.Rows.Select(r => r.Select((v, i) => (object?)(v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDecimal(),
            JsonValueKind.String when i < columns.Count && columns[i].Kind == ExcelColumnKind.Date
                && DateOnly.TryParse(v.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var d) => d,
            JsonValueKind.String => v.GetString(),
            JsonValueKind.True => "Y",
            JsonValueKind.False => "",
            _ => null,
        })).ToArray());

        var period = $"{month.PeriodYear}-{month.PeriodMonth:00}";
        var note = (string.IsNullOrWhiteSpace(req.Note) ? $"Allocate Manday to Est. Revenue — งวด {period}" : req.Note.Trim())
                 + $" · Export โดย {CurrentUser()} เมื่อ {DateTime.UtcNow.AddHours(7):dd/MM/yyyy HH:mm}";
        var bytes = excel.WriteTable("Allocate Manday", columns, rows, note);
        return File(bytes, ExcelService.ContentTypeXlsx, $"allocate-manday-{period}.xlsx");
    }

    // ---------- helpers ----------

    private static string? NormalizeSide(string side) => side?.ToLowerInvariant() switch
    {
        "prev" => SidePrev,
        "curr" => SideCurr,
        _ => null,
    };

    private static RevenueMonthDto ToDto(RevenueMonth m, IReadOnlyCollection<RevenueMonthLineDto> lines) =>
        new(m.RevenueMonthId, m.PeriodYear, m.PeriodMonth, m.Note,
            m.PrevFileName, m.PrevReportInfo, m.PrevImportedAt, m.PrevJobCount,
            m.CurrFileName, m.CurrReportInfo, m.CurrImportedAt, m.CurrJobCount,
            m.IsConfirmed, m.ConfirmedAt, m.ConfirmedBy, m.TargetAmount,
            lines.Count, lines.Sum(l => l.AmountStd), lines.Sum(l => l.AmountAct));

    /// <summary>Full-outer-joins the two snapshot sides by Job No. and derives the month's revenue per job.</summary>
    private static List<RevenueMonthLineDto> Compute(
        IEnumerable<RevenueMonthSnapshot> snapshots, IEnumerable<RevenueMonthManualLine>? manual = null)
    {
        var all = snapshots as IList<RevenueMonthSnapshot> ?? [.. snapshots];
        var prev = all.Where(s => s.Side == SidePrev).ToDictionary(s => s.JobNo, StringComparer.OrdinalIgnoreCase);
        var curr = all.Where(s => s.Side == SideCurr).ToDictionary(s => s.JobNo, StringComparer.OrdinalIgnoreCase);

        var lines = new List<RevenueMonthLineDto>();
        foreach (var jobNo in prev.Keys.Union(curr.Keys, StringComparer.OrdinalIgnoreCase)
                                       .OrderBy(j => j, StringComparer.OrdinalIgnoreCase))
        {
            prev.TryGetValue(jobNo, out var p);
            curr.TryGetValue(jobNo, out var c);

            // Project value: this month's figure wins; a job that dropped out of the report keeps last month's.
            var revenue = c?.Revenue ?? p?.Revenue;
            // A side with no row for this job counts as 0% (a brand-new job recognises its full progress).
            var prevStd = p?.ProgressStd ?? 0m;
            var prevAct = p?.ProgressAct ?? 0m;
            // A hand-corrected % replaces the imported one; the imported value is still reported so
            // the screen can show what was changed.
            var currStd = c?.OverrideProgressStd ?? c?.ProgressStd ?? 0m;
            var currAct = c?.OverrideProgressAct ?? c?.ProgressAct ?? 0m;

            // Signed on purpose: progress (or the project value) can move backwards, and that has to
            // show up as negative revenue for the month rather than silently disappear.
            decimal Amount(decimal delta) =>
                revenue is decimal v ? Math.Round(delta / 100m * v, 2, MidpointRounding.AwayFromZero) : 0m;

            lines.Add(new RevenueMonthLineDto(
                JobNo: jobNo,
                JobName: c?.JobName ?? p?.JobName,
                Customer: c?.Customer ?? p?.Customer,
                Pm: c?.Pm ?? p?.Pm,
                StdGroup: c?.StdGroup ?? p?.StdGroup,
                Stage: c?.Stage ?? p?.Stage,
                Revenue: revenue,
                PrevRevenue: p?.Revenue,
                RevenueChanged: p?.Revenue is decimal pr && c?.Revenue is decimal cr && pr != cr,
                PrevStd: prevStd, CurrStd: currStd, DeltaStd: currStd - prevStd, AmountStd: Amount(currStd - prevStd),
                PrevAct: prevAct, CurrAct: currAct, DeltaAct: currAct - prevAct, AmountAct: Amount(currAct - prevAct),
                Status: p is null ? "New" : c is null ? "Gone" : "Normal",
                MergedRowCount: Math.Max(p?.MergedRowCount ?? 1, c?.MergedRowCount ?? 1),
                EditedStd: c?.OverrideProgressStd is not null,
                EditedAct: c?.OverrideProgressAct is not null,
                ImportedStd: c?.ProgressStd,
                ImportedAct: c?.ProgressAct,
                OverrideAt: c?.OverrideAt,
                OverrideBy: c?.OverrideBy,
                IsManual: false, ManualLineId: null, Note: null));
        }

        // Hand-keyed jobs sit alongside the imported ones. They carry a single set of figures that
        // counts the same on either basis — someone estimating revenue is not distinguishing
        // Std from Act — and an explicit Amount wins over the % calculation.
        foreach (var m in (manual ?? []).OrderBy(x => x.JobNo, StringComparer.OrdinalIgnoreCase))
        {
            var mPrev = m.PrevProgress ?? 0m;
            var mCurr = m.CurrProgress ?? 0m;
            var mDelta = mCurr - mPrev;
            var mAmount = m.Amount
                ?? (m.Revenue is decimal mv ? Math.Round(mDelta / 100m * mv, 2, MidpointRounding.AwayFromZero) : 0m);

            lines.Add(new RevenueMonthLineDto(
                JobNo: m.JobNo,
                JobName: m.JobName,
                Customer: m.Customer,
                Pm: null, StdGroup: null, Stage: null,
                Revenue: m.Revenue,
                PrevRevenue: null,
                RevenueChanged: false,
                PrevStd: mPrev, CurrStd: mCurr, DeltaStd: mDelta, AmountStd: mAmount,
                PrevAct: mPrev, CurrAct: mCurr, DeltaAct: mDelta, AmountAct: mAmount,
                Status: "Manual",
                MergedRowCount: 1,
                EditedStd: false, EditedAct: false, ImportedStd: null, ImportedAct: null,
                OverrideAt: null, OverrideBy: null,
                IsManual: true, ManualLineId: m.RevenueMonthManualLineId, Note: m.Note));
        }
        return lines;
    }
}
