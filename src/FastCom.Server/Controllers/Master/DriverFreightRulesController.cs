using System.Security.Claims;
using FastCom.Domain.Entities;
using FastCom.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FastCom.Server.Controllers.Master;

/// <summary>
/// جدول نوالين السائقين (نولون النقله = أجرة السائق — تكلفة على الشركة).
/// قاعدة = ميناء + وجهة + نوع رحلة (أي بُعد فاضي = «أي قيمة») + مبلغ + فترة سريان.
/// الاقتراح التلقائي: <c>api/trips/freight-suggest</c> — الأخص يكسب ثم الأولوية ثم الأحدث،
/// نفس منطق قواعد تسعير العميل.
/// </summary>
[ApiController]
[Route("api/driver-freight-rules")]
[Authorize]
public class DriverFreightRulesController : ControllerBase
{
    private readonly FastComDbContext _db;
    public DriverFreightRulesController(FastComDbContext db) { _db = db; }

    private int CurrentUserId() =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : -1;

    // ═══════════════ DTOs ═══════════════

    /* #82 — التعتيق + نوع الحاوية بقوا أبعاد في قاعدة النولون */
    public record ListItem(int DriverFreightRuleId, int? PortId, string? PortName,
        int? DestinationId, string? DestinationName, int? TripTypeId, string? TripTypeName,
        int? TahteeqPortId, string? TahteeqPortName,
        int? ContainerTypeId, string? ContainerTypeName,
        decimal Amount, DateOnly ValidFrom, DateOnly? ValidTo, int Priority,
        bool IsActive, string? Notes);

    public record Upsert(int? PortId, int? DestinationId, int? TripTypeId,
        int? TahteeqPortId, int? ContainerTypeId,
        decimal Amount, string ValidFrom, string? ValidTo, int Priority,
        bool IsActive, string? Notes);

    // ═══════════════ LIST ═══════════════

    [HttpGet]
    [Authorize(Policy = "PERM:MASTERDATA.VIEW")]
    public async Task<IActionResult> List([FromQuery] bool? activeOnly,
        [FromQuery] int? portId, [FromQuery] int? destinationId, CancellationToken ct)
    {
        var q = _db.DriverFreightRules.AsNoTracking().Where(r => !r.IsDeleted);
        if (activeOnly == true) q = q.Where(r => r.IsActive);
        if (portId is > 0)        q = q.Where(r => r.PortId == portId);
        if (destinationId is > 0) q = q.Where(r => r.DestinationId == destinationId);

        var rows = await q
            .OrderBy(r => r.Priority).ThenByDescending(r => r.ValidFrom)
            .Select(r => new ListItem(r.DriverFreightRuleId, r.PortId,
                r.PortId != null
                    ? _db.Ports.Where(p => p.PortId == r.PortId).Select(p => p.NameAr).FirstOrDefault()
                    : null,
                r.DestinationId,
                r.DestinationId != null
                    ? _db.Destinations.Where(d => d.DestinationId == r.DestinationId).Select(d => d.NameAr).FirstOrDefault()
                    : null,
                r.TripTypeId,
                r.TripTypeId != null
                    ? _db.TripTypes.Where(t => t.TripTypeId == r.TripTypeId).Select(t => t.NameAr).FirstOrDefault()
                    : null,
                r.TahteeqPortId,
                r.TahteeqPortId != null
                    ? _db.Ports.Where(p => p.PortId == r.TahteeqPortId).Select(p => p.NameAr).FirstOrDefault()
                    : null,
                r.ContainerTypeId,
                r.ContainerTypeId != null
                    ? _db.ContainerTypes.Where(c => c.ContainerTypeId == r.ContainerTypeId).Select(c => c.NameAr).FirstOrDefault()
                    : null,
                r.Amount, r.ValidFrom, r.ValidTo, r.Priority, r.IsActive, r.Notes))
            .ToListAsync(ct);

        return Ok(rows);
    }

    // ═══════════════ GET ═══════════════

    [HttpGet("{id:int}")]
    [Authorize(Policy = "PERM:MASTERDATA.VIEW")]
    public async Task<IActionResult> Get(int id, CancellationToken ct)
    {
        var r = await _db.DriverFreightRules.AsNoTracking()
            .FirstOrDefaultAsync(x => x.DriverFreightRuleId == id && !x.IsDeleted, ct);
        if (r is null) return NotFound(new { message = "القاعدة مش موجودة" });

        var portName = r.PortId is null ? null : await _db.Ports.AsNoTracking()
            .Where(p => p.PortId == r.PortId).Select(p => p.NameAr).FirstOrDefaultAsync(ct);
        var destName = r.DestinationId is null ? null : await _db.Destinations.AsNoTracking()
            .Where(d => d.DestinationId == r.DestinationId).Select(d => d.NameAr).FirstOrDefaultAsync(ct);
        var typeName = r.TripTypeId is null ? null : await _db.TripTypes.AsNoTracking()
            .Where(t => t.TripTypeId == r.TripTypeId).Select(t => t.NameAr).FirstOrDefaultAsync(ct);
        var tahteeqName = r.TahteeqPortId is null ? null : await _db.Ports.AsNoTracking()
            .Where(p => p.PortId == r.TahteeqPortId).Select(p => p.NameAr).FirstOrDefaultAsync(ct);
        var ctName = r.ContainerTypeId is null ? null : await _db.ContainerTypes.AsNoTracking()
            .Where(c => c.ContainerTypeId == r.ContainerTypeId).Select(c => c.NameAr).FirstOrDefaultAsync(ct);

        return Ok(new ListItem(r.DriverFreightRuleId, r.PortId, portName,
            r.DestinationId, destName, r.TripTypeId, typeName,
            r.TahteeqPortId, tahteeqName, r.ContainerTypeId, ctName,
            r.Amount, r.ValidFrom, r.ValidTo, r.Priority, r.IsActive, r.Notes));
    }

    // ═══════════════ CREATE ═══════════════

    [HttpPost]
    [Authorize(Policy = "PERM:MASTERDATA.MANAGE")]
    public async Task<IActionResult> Create([FromBody] Upsert req, CancellationToken ct)
    {
        var err = await ValidateAsync(req, ct);
        if (err is not null) return BadRequest(new { message = err });

        var from = DateOnly.Parse(req.ValidFrom);
        var to   = DateOnly.TryParse(req.ValidTo, out var d) ? d : (DateOnly?)null;

        var r = new DriverFreightRule
        {
            PortId        = req.PortId,
            DestinationId = req.DestinationId,
            TripTypeId    = req.TripTypeId,
            TahteeqPortId = req.TahteeqPortId,
            ContainerTypeId = req.ContainerTypeId,
            Amount        = req.Amount,
            ValidFrom     = from,
            ValidTo       = to,
            Priority      = req.Priority,
            IsActive      = req.IsActive,
            Notes         = req.Notes?.Trim(),
            CreatedBy     = CurrentUserId()
        };

        _db.DriverFreightRules.Add(r);
        await _db.SaveChangesAsync(ct);

        return Ok(new { id = r.DriverFreightRuleId, message = "اتضافت قاعدة النولون" });
    }

    // ═══════════════ UPDATE ═══════════════

    [HttpPut("{id:int}")]
    [Authorize(Policy = "PERM:MASTERDATA.MANAGE")]
    public async Task<IActionResult> Update(int id, [FromBody] Upsert req, CancellationToken ct)
    {
        var r = await _db.DriverFreightRules.FirstOrDefaultAsync(x => x.DriverFreightRuleId == id && !x.IsDeleted, ct);
        if (r is null) return NotFound(new { message = "القاعدة مش موجودة" });

        var err = await ValidateAsync(req, ct, id);
        if (err is not null) return BadRequest(new { message = err });

        r.PortId        = req.PortId;
        r.DestinationId = req.DestinationId;
        r.TripTypeId    = req.TripTypeId;
        r.TahteeqPortId   = req.TahteeqPortId;
        r.ContainerTypeId = req.ContainerTypeId;
        r.Amount        = req.Amount;
        r.ValidFrom     = DateOnly.Parse(req.ValidFrom);
        r.ValidTo       = DateOnly.TryParse(req.ValidTo, out var d) ? d : null;
        r.Priority      = req.Priority;
        r.IsActive      = req.IsActive;
        r.Notes         = req.Notes?.Trim();
        r.UpdatedAt     = DateTime.UtcNow;
        r.UpdatedBy     = CurrentUserId();

        await _db.SaveChangesAsync(ct);
        return Ok(new { message = "اتعدّلت قاعدة النولون" });
    }

    // ═══════════════ DELETE (ناعم) ═══════════════

    [HttpDelete("{id:int}")]
    [Authorize(Policy = "PERM:MASTERDATA.MANAGE")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        var r = await _db.DriverFreightRules.FirstOrDefaultAsync(x => x.DriverFreightRuleId == id && !x.IsDeleted, ct);
        if (r is null) return NotFound(new { message = "القاعدة مش موجودة" });

        /* مافيش جدول تاني بيشير للقواعد — الحذف الناعم آمن في أي وقت،
           والرحلات اللي اتسعرت قبل كده محتفظة بنولونها (Trip.FreightAmount). */
        r.IsDeleted = true;
        r.UpdatedAt = DateTime.UtcNow;
        r.UpdatedBy = CurrentUserId();
        await _db.SaveChangesAsync(ct);

        return Ok(new { message = "اتحذفت قاعدة النولون" });
    }

    // ═══════════════ زيادة بنسبة ═══════════════

    /* نموذج المالك: عند اعتماد الزيادة تُقفل كل قاعدة سارية في تاريخ الزيادة
       (ValidTo = تاريخ الزيادة − يوم) وتُفتح نظيرتها بنفس الأبعاد والأولوية
       سارية من تاريخ الزيادة نفسه بالمبلغ المعدّل — جيل قديم مقفل وجيل جديد
       سارٍ، بلا تداخل وبلا فجوة. لا رأس قائمة هنا فالعملية جماعية على
       القواعد، وكلها في معاملة واحدة. الرحلات القائمة لا تتأثر أبدًا
       (Trip.FreightAmount لقطة محفوظة على الرحلة) — المعاينة تنبّه فقط
       بالرحلات المخططة بعد تاريخ الزيادة لأنها ستحتفظ بنولونها القديم.
       المعاينة والتطبيق يمران بنفس الحساب فتتطابق الأرقام، وأي مبلغ عدّله
       المستخدم في المعاينة يصل كتجاوز (Override) ويكسب. */

    public record IncreaseRequest(decimal Percent, string EffectiveDate,
        List<IncreaseOverride>? Overrides);

    public record IncreaseOverride(int RuleId, decimal NewAmount);

    public record IncreaseRow(int RuleId, string Route, decimal OldAmount, decimal NewAmount);

    private sealed class IncreasePlan
    {
        public required DateOnly Effective;
        public required List<DriverFreightRule> Rules;
        public required Dictionary<int, decimal> Amounts;
        public int ScheduledCount;
    }

    /* التقريب لأقرب عشرة لأعلى — الرقم المستدير أصلًا يبقى كما هو */
    private static decimal RoundUp10(decimal v) => Math.Ceiling(v / 10m) * 10m;

    private async Task<(string? Error, IncreasePlan? Plan)> BuildIncreaseAsync(
        IncreaseRequest? req, CancellationToken ct)
    {
        if (req is null) return ("البيانات غير كاملة", null);
        if (req.Percent == 0) return ("نسبة الزيادة لا يمكن أن تكون صفرًا", null);
        if (req.Percent <= -100) return ("النسبة يجب أن تكون أكبر من ‎-100%‎", null);
        if (req.Percent > 1000) return ("النسبة أكبر من الحد المسموح (1000%) — راجع الرقم", null);
        if (!DateOnly.TryParse(req.EffectiveDate, out var eff))
            return ("تاريخ الزيادة غير صالح", null);
        if (eff < DateOnly.FromDateTime(DateTime.UtcNow))
            return ("تاريخ الزيادة لا يمكن أن يكون في الماضي — اختر اليوم أو تاريخًا قادمًا", null);

        var all = await _db.DriverFreightRules.Where(r => !r.IsDeleted).ToListAsync(ct);
        /* تُزاد القواعد السارية في تاريخ الزيادة فقط — المنتهية والموقوفة
           تبقى تاريخًا، والمجدولة بعد التاريخ لا تُمس ولا تُزاد مرتين */
        var rules = all.Where(r => r.IsActive && r.ValidFrom <= eff &&
                                   (r.ValidTo == null || r.ValidTo >= eff)).ToList();
        if (rules.Count == 0)
            return ("لا توجد قواعد نولون سارية في تاريخ الزيادة — لم يُغيَّر شيء", null);

        var factor = 1m + req.Percent / 100m;
        var overrides = (req.Overrides ?? new()).GroupBy(o => o.RuleId)
            .ToDictionary(g => g.Key, g => g.Last());
        var amounts = new Dictionary<int, decimal>();
        foreach (var r in rules)
        {
            var amount = RoundUp10(r.Amount * factor);
            if (overrides.TryGetValue(r.DriverFreightRuleId, out var ov))
            {
                if (ov.NewAmount <= 0)
                    return ("يوجد مبلغ نولون غير صالح في المعاينة — يجب أن يكون أكبر من صفر", null);
                amount = ov.NewAmount;
            }
            amounts[r.DriverFreightRuleId] = amount;
        }

        return (null, new IncreasePlan
        {
            Effective = eff, Rules = rules, Amounts = amounts,
            ScheduledCount = all.Count(r => r.IsActive && r.ValidFrom > eff)
        });
    }

    private static bool SameDims(DriverFreightRule a, DriverFreightRule b) =>
        a.PortId == b.PortId && a.DestinationId == b.DestinationId &&
        a.TripTypeId == b.TripTypeId && a.TahteeqPortId == b.TahteeqPortId &&
        a.ContainerTypeId == b.ContainerTypeId;

    /* رحلات مخططة بتاريخ الزيادة أو بعده ولم تُنجز — ستحتفظ بنولونها
       القديم المحفوظ عليها، والتنبيه للعلم فقط ولا يغيّر شيئًا */
    private async Task<(int Count, List<string> Numbers)> PlannedTripsAsync(
        DateOnly eff, CancellationToken ct)
    {
        var from = eff.ToDateTime(TimeOnly.MinValue);
        var q = _db.Trips.AsNoTracking().Where(t => !t.IsDeleted &&
            (t.Status == "Planned" || t.Status == "Assigned" || t.Status == "Started") &&
            t.PlannedStartAt != null && t.PlannedStartAt >= from);
        var count = await q.CountAsync(ct);
        var numbers = count == 0 ? new List<string>() : await q
            .OrderBy(t => t.PlannedStartAt).ThenBy(t => t.TripId)
            .Select(t => t.TripNumber).Take(20).ToListAsync(ct);
        return (count, numbers);
    }

    /// <summary>معاينة الزيادة — حساب فقط، لا يكتب شيئًا.</summary>
    [HttpPost("increase-preview")]
    [Authorize(Policy = "PERM:MASTERDATA.MANAGE")]
    public async Task<IActionResult> IncreasePreview([FromBody] IncreaseRequest req, CancellationToken ct)
    {
        var (err, plan) = await BuildIncreaseAsync(req, ct);
        if (err is not null || plan is null) return BadRequest(new { message = err });

        var portIds = plan.Rules.Where(r => r.PortId != null).Select(r => r.PortId!.Value)
            .Concat(plan.Rules.Where(r => r.TahteeqPortId != null).Select(r => r.TahteeqPortId!.Value))
            .Distinct().ToList();
        var destIds = plan.Rules.Where(r => r.DestinationId != null)
            .Select(r => r.DestinationId!.Value).Distinct().ToList();
        var ttIds = plan.Rules.Where(r => r.TripTypeId != null)
            .Select(r => r.TripTypeId!.Value).Distinct().ToList();
        var ctIds = plan.Rules.Where(r => r.ContainerTypeId != null)
            .Select(r => r.ContainerTypeId!.Value).Distinct().ToList();

        var ports = (await _db.Ports.AsNoTracking().Where(p => portIds.Contains(p.PortId))
            .Select(p => new { p.PortId, p.NameAr }).ToListAsync(ct))
            .ToDictionary(x => x.PortId, x => x.NameAr);
        var dests = (await _db.Destinations.AsNoTracking().Where(d => destIds.Contains(d.DestinationId))
            .Select(d => new { d.DestinationId, d.NameAr }).ToListAsync(ct))
            .ToDictionary(x => x.DestinationId, x => x.NameAr);
        var ttypes = (await _db.TripTypes.AsNoTracking().Where(t => ttIds.Contains(t.TripTypeId))
            .Select(t => new { t.TripTypeId, t.NameAr }).ToListAsync(ct))
            .ToDictionary(x => x.TripTypeId, x => x.NameAr);
        var ctypes = (await _db.ContainerTypes.AsNoTracking().Where(c => ctIds.Contains(c.ContainerTypeId))
            .Select(c => new { c.ContainerTypeId, c.NameAr }).ToListAsync(ct))
            .ToDictionary(x => x.ContainerTypeId, x => x.NameAr);

        string RouteOf(DriverFreightRule r)
        {
            var from = r.PortId is not null && ports.TryGetValue(r.PortId.Value, out var pn) ? pn : "أي ميناء";
            var to   = r.DestinationId is not null && dests.TryGetValue(r.DestinationId.Value, out var dn) ? dn : "أي وجهة";
            var s = $"{from} ← {to}";
            if (r.TripTypeId is not null && ttypes.TryGetValue(r.TripTypeId.Value, out var tt)) s += $" · {tt}";
            if (r.TahteeqPortId is not null && ports.TryGetValue(r.TahteeqPortId.Value, out var th)) s += $" → تعتيق {th}";
            if (r.ContainerTypeId is not null && ctypes.TryGetValue(r.ContainerTypeId.Value, out var cn)) s += $" · {cn}";
            return s;
        }

        var rows = plan.Rules
            .OrderBy(r => r.Priority).ThenByDescending(r => r.ValidFrom)
            .Select(r => new IncreaseRow(r.DriverFreightRuleId, RouteOf(r),
                r.Amount, plan.Amounts[r.DriverFreightRuleId]))
            .ToList();

        var (tripCount, tripNumbers) = await PlannedTripsAsync(plan.Effective, ct);

        return Ok(new
        {
            effectiveDate      = plan.Effective.ToString("yyyy-MM-dd"),
            closingDate        = plan.Effective.AddDays(-1).ToString("yyyy-MM-dd"),
            ruleCount          = rows.Count,
            scheduledCount     = plan.ScheduledCount,
            plannedTripsCount  = tripCount,
            plannedTripNumbers = tripNumbers,
            rows
        });
    }

    /// <summary>
    /// اعتماد الزيادة — إقفال كل قاعدة سارية وفتح نظيرتها بالمبلغ الجديد،
    /// الكل في معاملة واحدة: إما يتم كله أو لا يتم شيء.
    /// </summary>
    [HttpPost("increase-apply")]
    [Authorize(Policy = "PERM:MASTERDATA.MANAGE")]
    public async Task<IActionResult> IncreaseApply([FromBody] IncreaseRequest req, CancellationToken ct)
    {
        var (err, plan) = await BuildIncreaseAsync(req, ct);
        if (err is not null || plan is null) return BadRequest(new { message = err });

        var eff = plan.Effective;
        var uid = CurrentUserId();

        /* قواعد مجدولة بعد تاريخ الزيادة بنفس الأبعاد: النظيرة الجديدة تنتهي
           عشية بدايتها حتى لا يتداخل جيلان مفعّلان لنفس المسار */
        var scheduled = await _db.DriverFreightRules.AsNoTracking()
            .Where(r => !r.IsDeleted && r.IsActive && r.ValidFrom > eff)
            .ToListAsync(ct);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            foreach (var r in plan.Rules)
            {
                var nextFrom = scheduled.Where(o => SameDims(o, r))
                    .Select(o => (DateOnly?)o.ValidFrom).Min();
                DateOnly? twinTo = r.ValidTo;
                if (nextFrom is not null)
                {
                    var cap = nextFrom.Value.AddDays(-1);
                    twinTo = twinTo is null || cap < twinTo ? cap : twinTo;
                }

                _db.DriverFreightRules.Add(new DriverFreightRule
                {
                    PortId          = r.PortId,
                    DestinationId   = r.DestinationId,
                    TripTypeId      = r.TripTypeId,
                    TahteeqPortId   = r.TahteeqPortId,
                    ContainerTypeId = r.ContainerTypeId,
                    Amount          = plan.Amounts[r.DriverFreightRuleId],
                    ValidFrom       = eff,
                    ValidTo         = twinTo,
                    Priority        = r.Priority,
                    IsActive        = true,
                    Notes           = r.Notes,
                    CreatedBy       = uid
                });

                /* إقفال القديمة عشية الزيادة — تبقى للقراءة والتاريخ */
                r.ValidTo   = eff.AddDays(-1);
                r.UpdatedAt = DateTime.UtcNow;
                r.UpdatedBy = uid;
            }

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return Ok(new
            {
                message = $"✅ طُبّقت الزيادة على {plan.Rules.Count} قاعدة نولون: " +
                          $"أُقفل الجيل القديم في {eff.AddDays(-1):yyyy-MM-dd}، " +
                          $"والجيل الجديد سارٍ من {eff:yyyy-MM-dd}"
            });
        }
        catch (DbUpdateException)
        {
            await tx.RollbackAsync(ct);
            return BadRequest(new { message = "تعذّر حفظ الزيادة — لم يُغيَّر شيء، حاول مرة أخرى" });
        }
    }

    // ═══════════════ validation ═══════════════

    private async Task<string?> ValidateAsync(Upsert? r, CancellationToken ct, int? currentId = null)
    {
        if (r is null) return "البيانات غير كاملة";
        if (r.Amount <= 0) return "مبلغ النولون لازم يكون أكبر من صفر";
        if (r.Priority < 0) return "الأولوية ماينفعش تكون بالسالب";
        if (!DateOnly.TryParse(r.ValidFrom, out var from)) return "تاريخ «ساري من» غير صالح";
        DateOnly? to = null;
        if (!string.IsNullOrWhiteSpace(r.ValidTo))
        {
            if (!DateOnly.TryParse(r.ValidTo, out var d)) return "تاريخ «ساري لحد» غير صالح";
            to = d;
            if (to < from) return "«ساري لحد» قبل «ساري من»";
        }

        // الأبعاد المختارة لازم تكون موجودة فعلًا
        if (r.PortId is > 0 && !await _db.Ports.AnyAsync(p => p.PortId == r.PortId, ct))
            return "الميناء مش موجود";
        if (r.DestinationId is > 0 && !await _db.Destinations.AnyAsync(d => d.DestinationId == r.DestinationId, ct))
            return "الوجهة مش موجودة";
        if (r.TripTypeId is > 0 && !await _db.TripTypes.AnyAsync(t => t.TripTypeId == r.TripTypeId, ct))
            return "نوع الرحلة مش موجود";
        if (r.TahteeqPortId is > 0 && !await _db.Ports.AnyAsync(p => p.PortId == r.TahteeqPortId, ct))
            return "التعتيق مش موجود";
        if (r.ContainerTypeId is > 0 && !await _db.ContainerTypes.AnyAsync(c => c.ContainerTypeId == r.ContainerTypeId, ct))
            return "نوع الحاوية مش موجود";

        /* قاعدة مكررة = نفس الأبعاد بالظبط + فترة متداخلة + شغالة —
           هيخلي الاقتراح التلقائي محتار من غير لازمة */
        var dup = await _db.DriverFreightRules.AsNoTracking().AnyAsync(x =>
            !x.IsDeleted && x.IsActive && x.PortId == r.PortId &&
            x.DestinationId == r.DestinationId && x.TripTypeId == r.TripTypeId &&
            x.TahteeqPortId == r.TahteeqPortId && x.ContainerTypeId == r.ContainerTypeId &&
            x.ValidFrom <= (to ?? DateOnly.MaxValue) && (x.ValidTo == null || x.ValidTo >= from) &&
            (currentId == null || x.DriverFreightRuleId != currentId), ct);
        if (dup) return "فيه قاعدة شغالة بنفس الأبعاد وفترة متداخلة — عدّل الموجودة بدل ما تعمل جديدة";

        return null;
    }
}
