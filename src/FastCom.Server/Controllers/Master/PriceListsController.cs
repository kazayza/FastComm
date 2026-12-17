using System.Security.Claims;
using FastCom.Domain.Entities;
using FastCom.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FastCom.Server.Controllers.Master;

/// <summary>
/// قوائم الأسعار وقواعد أسعار العملاء.
/// </summary>
/// <remarks>
/// <para>🔴 <b>القاعدة الأخص تكسب.</b> نفس منطق <c>price-suggest</c> في
/// <c>OperationsController</c> بالظبط:
/// <c>OrderByDescending(عدد الأبعاد المعبّاة).ThenBy(Priority).ThenByDescending(ValidFrom)</c>.
/// البعد الفاضي (NULL) معناه «أي قيمة».</para>
///
/// <para><b>الحذف ناعم</b> (<c>IsDeleted = 1</c>) — <c>price-suggest</c> بيعمل
/// فلتر <c>!IsDeleted &amp;&amp; IsActive</c> فالقاعدة المحذوفة بتبطّل فورًا.</para>
///
/// <para>🔴 <b>`PriceLists` مالهاش `IsDeleted`</b> — فقايمة فيها قواعد ماتتحذفش،
/// بتتعطّل بـ `ValidTo` بدل كده.</para>
/// </remarks>
[ApiController]
[Route("api/master/pricelists")]
[Authorize]
public class PriceListsController : ControllerBase
{
    private readonly FastComDbContext _db;
    public PriceListsController(FastComDbContext db) { _db = db; }

    private static int UserId(ClaimsPrincipal u) =>
        int.TryParse(u.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : -1;

    // ══════════════════════════════════════════════════════════════
    //  قوائم الأسعار  PriceLists
    // ══════════════════════════════════════════════════════════════

    public record ListItem(int PriceListId, string PriceListCode, string NameAr, string? NameEn,
        DateOnly ValidFrom, DateOnly? ValidTo, int RuleCount);

    public record ListUpsert(string PriceListCode, string NameAr, string? NameEn,
        string ValidFrom, string? ValidTo);

    [HttpGet]
    [Authorize(Policy = "PERM:PRICING.VIEW")]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var rows = await _db.PriceLists.AsNoTracking()
            .OrderBy(p => p.PriceListCode)
            .Select(p => new ListItem(p.PriceListId, p.PriceListCode, p.NameAr, p.NameEn,
                p.ValidFrom, p.ValidTo, 0))
            .ToListAsync(ct);

        var counts = await _db.CustomerPriceRules.AsNoTracking()
            .Where(r => !r.IsDeleted && r.PriceListId != null)
            .GroupBy(r => r.PriceListId!.Value).Select(g => new { Id = g.Key, N = g.Count() })
            .ToListAsync(ct);
        var map = counts.ToDictionary(x => (int)x.Id, x => x.N);

        return Ok(rows.Select(r => r with
        {
            RuleCount = map.TryGetValue(r.PriceListId, out var n) ? n : 0
        }).ToList());
    }

    [HttpPost]
    [Authorize(Policy = "PERM:PRICING.CREATE")]
    public async Task<IActionResult> Create([FromBody] ListUpsert req, CancellationToken ct)
    {
        var err = await ValidateListAsync(req, ct);
        if (err is not null) return BadRequest(new { message = err });

        var p = new PriceList
        {
            PriceListCode = req.PriceListCode.Trim().ToUpperInvariant(),
            NameAr        = req.NameAr.Trim(),
            NameEn        = req.NameEn?.Trim(),
            ValidFrom     = DateOnly.Parse(req.ValidFrom),
            ValidTo       = string.IsNullOrWhiteSpace(req.ValidTo) ? null : DateOnly.Parse(req.ValidTo),
            CreatedBy     = UserId(User)
        };
        _db.PriceLists.Add(p);
        await _db.SaveChangesAsync(ct);
        return Ok(new { id = p.PriceListId, message = $"✅ اتضافت قائمة الأسعار «{p.NameAr}»" });
    }

    [HttpPut("{id:int}")]
    [Authorize(Policy = "PERM:PRICING.EDIT")]
    public async Task<IActionResult> Update(int id, [FromBody] ListUpsert req, CancellationToken ct)
    {
        var p = await _db.PriceLists.FirstOrDefaultAsync(x => x.PriceListId == id, ct);
        if (p is null) return NotFound(new { message = "قائمة الأسعار غير موجودة" });

        var err = await ValidateListAsync(req, ct, id);
        if (err is not null) return BadRequest(new { message = err });

        var used = await _db.CustomerPriceRules.CountAsync(r => r.PriceListId == id && !r.IsDeleted, ct);
        if (used > 0 && !string.Equals(p.PriceListCode, req.PriceListCode.Trim(), StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = $"الكود مستخدم في {used} قاعدة — مايتغيرش" });

        p.PriceListCode = req.PriceListCode.Trim().ToUpperInvariant();
        p.NameAr        = req.NameAr.Trim();
        p.NameEn        = req.NameEn?.Trim();
        p.ValidFrom     = DateOnly.Parse(req.ValidFrom);
        p.ValidTo       = string.IsNullOrWhiteSpace(req.ValidTo) ? null : DateOnly.Parse(req.ValidTo);
        await _db.SaveChangesAsync(ct);
        return Ok(new { message = $"✅ اتعدّلت قائمة الأسعار «{p.NameAr}»" });
    }

    /// <summary>
    /// 🔴 مافيش `IsDeleted` في `PriceLists` — فبنقفلها بـ `ValidTo = امبارح`.
    /// </summary>
    [HttpPost("{id:int}/close")]
    [Authorize(Policy = "PERM:PRICING.EDIT")]
    public async Task<IActionResult> Close(int id, CancellationToken ct)
    {
        var p = await _db.PriceLists.FirstOrDefaultAsync(x => x.PriceListId == id, ct);
        if (p is null) return NotFound(new { message = "قائمة الأسعار غير موجودة" });
        if (p.ValidTo is not null && p.ValidTo < DateOnly.FromDateTime(DateTime.UtcNow))
            return BadRequest(new { message = "القائمة مقفولة بالفعل" });

        p.ValidTo = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        await _db.SaveChangesAsync(ct);
        return Ok(new { message = $"✅ اتقفلت قائمة «{p.NameAr}» — مبقتش سارية" });
    }

    private async Task<string?> ValidateListAsync(ListUpsert? r, CancellationToken ct, int? cur = null)
    {
        if (r is null) return "البيانات غير كاملة";
        if (string.IsNullOrWhiteSpace(r.PriceListCode)) return "كود القائمة مطلوب";
        if (string.IsNullOrWhiteSpace(r.NameAr))        return "الاسم بالعربي مطلوب";
        if (r.PriceListCode.Trim().Length > 30) return "الكود أطول من 30 حرف";
        if (r.NameAr.Trim().Length > 150)       return "الاسم أطول من 150 حرف";
        if (!DateOnly.TryParse(r.ValidFrom, out var from)) return "تاريخ «ساري من» غير صالح";
        DateOnly? to = null;
        if (!string.IsNullOrWhiteSpace(r.ValidTo))
        {
            if (!DateOnly.TryParse(r.ValidTo, out var t)) return "تاريخ «ساري لغاية» غير صالح";
            to = t;
            if (to < from) return "«ساري لغاية» قبل «ساري من»";
        }
        if (await _db.PriceLists.AnyAsync(p => p.PriceListCode.ToLower() == r.PriceListCode.Trim().ToLower()
                && (cur == null || p.PriceListId != cur), ct))
            return $"الكود «{r.PriceListCode.Trim().ToUpperInvariant()}» موجود أصلًا";
        return null;
    }

    // ══════════════════════════════════════════════════════════════
    //  قواعد أسعار العملاء  CustomerPriceRules
    // ══════════════════════════════════════════════════════════════

    /* #83 — CustomerId = null ⇒ تعريفة عامة (مش مرتبطة بعميل) */
    public record RuleItem(long CustomerPriceRuleId, int? CustomerId, string CustomerName,
        int? PriceListId, string? PriceListName, int ServiceId, string ServiceName,
        int? PortId, string? PortName, int? DestinationId, string? DestinationName,
        int? TahteeqPortId, string? TahteeqPortName,
        int? ContainerTypeId, string? ContainerTypeName, int? TripTypeId, string? TripTypeName,
        decimal UnitPrice, decimal? CostPrice, int? TaxRateId, string? TaxRateName,
        DateOnly ValidFrom, DateOnly? ValidTo, int Priority, bool IsActive, string? Notes,
        int Specificity);

    public record RuleUpsert(int? CustomerId, int? PriceListId, int ServiceId,
        int? PortId, int? DestinationId, int? TahteeqPortId, int? ContainerTypeId, int? TripTypeId,
        decimal UnitPrice, decimal? CostPrice, int? TaxRateId,
        string ValidFrom, string? ValidTo, int Priority, bool IsActive, string? Notes);

    [HttpGet("{id:int}/rules")]
    [Authorize(Policy = "PERM:PRICING.VIEW")]
    public async Task<IActionResult> Rules(int id, [FromQuery] bool? activeOnly, CancellationToken ct)
    {
        var q = _db.CustomerPriceRules.AsNoTracking()
            .Where(r => !r.IsDeleted && r.PriceListId == id);
        if (activeOnly == true) q = q.Where(r => r.IsActive);

        var rows = await ProjectAsync(q, ct);
        return Ok(rows.OrderByDescending(r => r.Specificity).ThenBy(r => r.Priority).ToList());
    }

    /// <summary>كل قواعد عميل معيّن — عشان شاشة العميل تعرض أسعاره.</summary>
    [HttpGet("rules/by-customer/{customerId:int}")]
    [Authorize(Policy = "PERM:PRICING.VIEW")]
    public async Task<IActionResult> RulesByCustomer(int customerId, CancellationToken ct)
    {
        var q = _db.CustomerPriceRules.AsNoTracking()
            .Where(r => !r.IsDeleted && r.CustomerId == customerId);
        return Ok(await ProjectAsync(q, ct));
    }

    /// <summary>قاعدة واحدة — للتعديل.</summary>
    [HttpGet("rules/{ruleId:long}")]
    [Authorize(Policy = "PERM:PRICING.VIEW")]
    public async Task<IActionResult> GetRule(long ruleId, CancellationToken ct)
    {
        var q = _db.CustomerPriceRules.AsNoTracking()
            .Where(r => !r.IsDeleted && r.CustomerPriceRuleId == ruleId);
        var rows = await ProjectAsync(q, ct);
        var r = rows.FirstOrDefault();
        return r is null ? NotFound(new { message = "القاعدة غير موجودة" }) : Ok(r);
    }

    [HttpPost("{id:int}/rules")]
    [Authorize(Policy = "PERM:PRICING.CREATE")]
    public async Task<IActionResult> CreateRule(int id, [FromBody] RuleUpsert req, CancellationToken ct)
    {
        if (!await _db.PriceLists.AnyAsync(p => p.PriceListId == id, ct))
            return NotFound(new { message = "قائمة الأسعار غير موجودة" });

        var err = await ValidateRuleAsync(req, ct);
        if (err is not null) return BadRequest(new { message = err });

        var r = new CustomerPriceRule
        {
            CustomerId      = req.CustomerId,
            PriceListId     = id,
            ServiceId       = req.ServiceId,
            PortId          = req.PortId,
            DestinationId   = req.DestinationId,
            TahteeqPortId   = req.TahteeqPortId,
            ContainerTypeId = req.ContainerTypeId,
            TripTypeId      = req.TripTypeId,
            UnitPrice       = req.UnitPrice,
            CostPrice       = req.CostPrice,
            TaxRateId       = req.TaxRateId,
            ValidFrom       = DateOnly.Parse(req.ValidFrom),
            ValidTo         = string.IsNullOrWhiteSpace(req.ValidTo) ? null : DateOnly.Parse(req.ValidTo),
            Priority        = req.Priority,
            IsActive        = req.IsActive,
            Notes           = req.Notes?.Trim(),
            CreatedBy       = UserId(User)
        };

        _db.CustomerPriceRules.Add(r);
        await _db.SaveChangesAsync(ct);
        return Ok(new { id = r.CustomerPriceRuleId, message = "✅ اتضافت قاعدة السعر" });
    }

    [HttpPut("rules/{ruleId:long}")]
    [Authorize(Policy = "PERM:PRICING.EDIT")]
    public async Task<IActionResult> UpdateRule(long ruleId, [FromBody] RuleUpsert req, CancellationToken ct)
    {
        var r = await _db.CustomerPriceRules.FirstOrDefaultAsync(x => x.CustomerPriceRuleId == ruleId && !x.IsDeleted, ct);
        if (r is null) return NotFound(new { message = "القاعدة غير موجودة" });

        var err = await ValidateRuleAsync(req, ct, ruleId);
        if (err is not null) return BadRequest(new { message = err });

        r.CustomerId      = req.CustomerId;
        r.ServiceId       = req.ServiceId;
        r.PortId          = req.PortId;
        r.DestinationId   = req.DestinationId;
        r.TahteeqPortId   = req.TahteeqPortId;
        r.ContainerTypeId = req.ContainerTypeId;
        r.TripTypeId      = req.TripTypeId;
        r.UnitPrice       = req.UnitPrice;
        r.CostPrice       = req.CostPrice;
        r.TaxRateId       = req.TaxRateId;
        r.ValidFrom       = DateOnly.Parse(req.ValidFrom);
        r.ValidTo         = string.IsNullOrWhiteSpace(req.ValidTo) ? null : DateOnly.Parse(req.ValidTo);
        r.Priority        = req.Priority;
        r.IsActive        = req.IsActive;
        r.Notes           = req.Notes?.Trim();
        r.UpdatedAt       = DateTime.UtcNow;
        r.UpdatedBy       = UserId(User);

        await _db.SaveChangesAsync(ct);
        return Ok(new { message = "✅ تم تحديث قاعدة السعر" });
    }

    /// <summary>حذف ناعم — القاعدة بتبطّل فورًا من `price-suggest`.</summary>
    [HttpDelete("rules/{ruleId:long}")]
    [Authorize(Policy = "PERM:PRICING.DELETE")]
    public async Task<IActionResult> DeleteRule(long ruleId, CancellationToken ct)
    {
        var r = await _db.CustomerPriceRules.FirstOrDefaultAsync(x => x.CustomerPriceRuleId == ruleId && !x.IsDeleted, ct);
        if (r is null) return NotFound(new { message = "القاعدة غير موجودة" });

        r.IsDeleted = true;
        r.UpdatedAt = DateTime.UtcNow;
        r.UpdatedBy = UserId(User);
        await _db.SaveChangesAsync(ct);
        return Ok(new { message = "✅ تم حذف قاعدة السعر " });
    }

    // ══════════════════════════════════════════════════════════════
    //  زيادة بنسبة — إغلاق القائمة وفتح قائمة جديدة من تاريخ الزيادة
    // ══════════════════════════════════════════════════════════════

    /* نموذج المالك: عند اعتماد الزيادة تُغلق القائمة القديمة
       (ValidTo = تاريخ الزيادة − يوم) وتُفتح قائمة جديدة سارية من تاريخ
       الزيادة نفسه بقواعد منسوخة بالأسعار المعدّلة — بلا تداخل وبلا فجوة،
       فلا تتنافس قائمتان في price-suggest. المستندات القائمة لا تتأثر
       (بنود الإيراد والفواتير تحفظ سعرها لقطة). المعاينة والتطبيق يمران
       بنفس الحساب (BuildIncreaseAsync) فتتطابق أرقام المعاينة مع المنفّذ،
       وأي سعر عدّله المستخدم في المعاينة يصل كتجاوز (Override) ويكسب. */

    public record IncreaseRequest(decimal Percent, string EffectiveDate, bool IncludeCost,
        string? NewCode, string? NewName, List<IncreaseOverride>? Overrides);

    public record IncreaseOverride(long RuleId, decimal NewUnitPrice, decimal? NewCostPrice);

    public record IncreaseRow(long RuleId, string CustomerName, string ServiceName, string Dims,
        decimal OldUnitPrice, decimal NewUnitPrice, decimal? OldCostPrice, decimal? NewCostPrice);

    private sealed class IncreasePlan
    {
        public required PriceList Source;
        public required DateOnly Effective;
        public required List<CustomerPriceRule> Rules;
        public required Dictionary<long, (decimal Unit, decimal? Cost)> Prices;
        public int ExcludedCount;
    }

    /* التقريب لأقرب عشرة لأعلى — الرقم المستدير أصلًا يبقى كما هو */
    private static decimal RoundUp10(decimal v) => Math.Ceiling(v / 10m) * 10m;

    private async Task<(string? Error, IncreasePlan? Plan)> BuildIncreaseAsync(
        int id, IncreaseRequest? req, CancellationToken ct)
    {
        if (req is null) return ("البيانات غير كاملة", null);
        if (req.Percent == 0) return ("نسبة الزيادة لا يمكن أن تكون صفرًا", null);
        if (req.Percent <= -100) return ("النسبة يجب أن تكون أكبر من ‎-100%‎", null);
        if (req.Percent > 1000) return ("النسبة أكبر من الحد المسموح (1000%) — راجع الرقم", null);
        if (!DateOnly.TryParse(req.EffectiveDate, out var eff))
            return ("تاريخ الزيادة غير صالح", null);
        if (eff < DateOnly.FromDateTime(DateTime.UtcNow))
            return ("تاريخ الزيادة لا يمكن أن يكون في الماضي — اختر اليوم أو تاريخًا قادمًا", null);

        var src = await _db.PriceLists.FirstOrDefaultAsync(p => p.PriceListId == id, ct);
        if (src is null) return ("قائمة الأسعار غير موجودة", null);
        if (src.IsDeleted || !src.IsActive)
            return ("القائمة غير مفعّلة — اختر قائمة سارية لتطبيق الزيادة عليها", null);
        if (eff <= src.ValidFrom)
            return ("تاريخ الزيادة يجب أن يكون بعد تاريخ بداية سريان القائمة", null);
        if (src.ValidTo is not null && src.ValidTo < eff)
            return ("القائمة منتهية قبل تاريخ الزيادة — لا يمكن تطبيق الزيادة عليها", null);

        var all = await _db.CustomerPriceRules
            .Where(r => r.PriceListId == id && !r.IsDeleted)
            .ToListAsync(ct);
        /* تُنسخ القواعد السارية في تاريخ الزيادة فقط — المنتهية والموقوفة
           والمجدولة بعد التاريخ تبقى في القائمة القديمة تاريخًا كما هي */
        var rules = all.Where(r => r.IsActive && r.ValidFrom <= eff &&
                                   (r.ValidTo == null || r.ValidTo >= eff)).ToList();
        if (rules.Count == 0)
            return ("لا توجد قواعد سارية في هذه القائمة في تاريخ الزيادة — لم يُنشأ شيء", null);

        var factor = 1m + req.Percent / 100m;
        var overrides = (req.Overrides ?? new()).GroupBy(o => o.RuleId)
            .ToDictionary(g => g.Key, g => g.Last());
        var prices = new Dictionary<long, (decimal, decimal?)>();
        foreach (var r in rules)
        {
            var unit = RoundUp10(r.UnitPrice * factor);
            decimal? cost = r.CostPrice is null ? null
                : req.IncludeCost ? RoundUp10(r.CostPrice.Value * factor) : r.CostPrice;
            if (overrides.TryGetValue(r.CustomerPriceRuleId, out var ov))
            {
                if (ov.NewUnitPrice < 0) return ("يوجد سعر بيع سالب في المعاينة — راجع الأرقام", null);
                if (ov.NewCostPrice is < 0) return ("يوجد سعر تكلفة سالب في المعاينة — راجع الأرقام", null);
                unit = ov.NewUnitPrice;
                if (ov.NewCostPrice is not null) cost = ov.NewCostPrice;
            }
            prices[r.CustomerPriceRuleId] = (unit, cost);
        }

        return (null, new IncreasePlan
        {
            Source = src, Effective = eff, Rules = rules, Prices = prices,
            ExcludedCount = all.Count - rules.Count
        });
    }

    private async Task<string> SuggestCodeAsync(PriceList src, DateOnly eff, CancellationToken ct)
    {
        var suffix = $"-{eff:yyMM}";
        for (var n = 1; ; n++)
        {
            var tail = n == 1 ? suffix : $"{suffix}-{n}";
            var baseCode = src.PriceListCode;
            if (baseCode.Length + tail.Length > 30) baseCode = baseCode[..(30 - tail.Length)];
            var candidate = baseCode + tail;
            if (!await _db.PriceLists.AnyAsync(
                    p => p.PriceListCode.ToLower() == candidate.ToLower(), ct))
                return candidate;
        }
    }

    private static string SuggestName(PriceList src, DateOnly eff)
    {
        var name = $"{src.NameAr} — من {eff:yyyy-MM-dd}";
        return name.Length > 150 ? name[..150] : name;
    }

    private static string DimsOf(RuleItem r)
    {
        var d = new List<string>();
        if (!string.IsNullOrWhiteSpace(r.PortName))          d.Add(r.PortName!);
        if (!string.IsNullOrWhiteSpace(r.DestinationName))   d.Add(r.DestinationName!);
        if (!string.IsNullOrWhiteSpace(r.TahteeqPortName))   d.Add("تعتيق: " + r.TahteeqPortName!);
        if (!string.IsNullOrWhiteSpace(r.ContainerTypeName)) d.Add(r.ContainerTypeName!);
        if (!string.IsNullOrWhiteSpace(r.TripTypeName))      d.Add(r.TripTypeName!);
        return d.Count == 0 ? "— بدون أبعاد —" : string.Join(" · ", d);
    }

    /// <summary>معاينة الزيادة — حساب فقط، لا يكتب شيئًا.</summary>
    [HttpPost("{id:int}/increase-preview")]
    [Authorize(Policy = "PERM:PRICING.EDIT")]
    public async Task<IActionResult> IncreasePreview(int id, [FromBody] IncreaseRequest req, CancellationToken ct)
    {
        var (err, plan) = await BuildIncreaseAsync(id, req, ct);
        if (err is not null || plan is null) return BadRequest(new { message = err });

        var ids = plan.Rules.Select(r => r.CustomerPriceRuleId).ToList();
        var items = await ProjectAsync(
            _db.CustomerPriceRules.AsNoTracking().Where(r => ids.Contains(r.CustomerPriceRuleId)), ct);
        var byId = items.ToDictionary(i => i.CustomerPriceRuleId);
        var rows = plan.Rules
            .OrderByDescending(r => byId[r.CustomerPriceRuleId].Specificity)
            .ThenBy(r => r.Priority)
            .Select(r =>
            {
                var i = byId[r.CustomerPriceRuleId];
                var (unit, cost) = plan.Prices[r.CustomerPriceRuleId];
                return new IncreaseRow(r.CustomerPriceRuleId, i.CustomerName, i.ServiceName,
                    DimsOf(i), r.UnitPrice, unit, r.CostPrice, cost);
            }).ToList();

        return Ok(new
        {
            sourceName    = plan.Source.NameAr,
            effectiveDate = plan.Effective.ToString("yyyy-MM-dd"),
            closingDate   = plan.Effective.AddDays(-1).ToString("yyyy-MM-dd"),
            suggestedCode = await SuggestCodeAsync(plan.Source, plan.Effective, ct),
            suggestedName = SuggestName(plan.Source, plan.Effective),
            ruleCount     = rows.Count,
            excludedCount = plan.ExcludedCount,
            rows
        });
    }

    /// <summary>
    /// اعتماد الزيادة — قائمة جديدة + قواعد منسوخة + إغلاق القديمة،
    /// الكل في معاملة واحدة: إما يتم كله أو لا يتم شيء.
    /// </summary>
    [HttpPost("{id:int}/increase-apply")]
    [Authorize(Policy = "PERM:PRICING.EDIT")]
    public async Task<IActionResult> IncreaseApply(int id, [FromBody] IncreaseRequest req, CancellationToken ct)
    {
        var (err, plan) = await BuildIncreaseAsync(id, req, ct);
        if (err is not null || plan is null) return BadRequest(new { message = err });

        var code = (req.NewCode ?? "").Trim();
        var name = (req.NewName ?? "").Trim();
        if (code.Length == 0)  return BadRequest(new { message = "كود القائمة الجديدة مطلوب" });
        if (code.Length > 30)  return BadRequest(new { message = "الكود أطول من 30 حرفًا" });
        if (name.Length == 0)  return BadRequest(new { message = "اسم القائمة الجديدة مطلوب" });
        if (name.Length > 150) return BadRequest(new { message = "الاسم أطول من 150 حرفًا" });
        if (await _db.PriceLists.AnyAsync(p => p.PriceListCode.ToLower() == code.ToLower(), ct))
            return BadRequest(new { message = $"الكود «{code.ToUpperInvariant()}» موجود أصلًا — اختر كودًا آخر" });

        var src = plan.Source;
        var eff = plan.Effective;
        var uid = UserId(User);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            var list = new PriceList
            {
                PriceListCode = code.ToUpperInvariant(),
                NameAr        = name,
                NameEn        = src.NameEn,
                CurrencyCode  = string.IsNullOrWhiteSpace(src.CurrencyCode) ? "EGP" : src.CurrencyCode,
                ValidFrom     = eff,
                ValidTo       = src.ValidTo,
                IsActive      = true,
                IsDeleted     = false,
                CreatedBy     = uid
            };
            _db.PriceLists.Add(list);
            await _db.SaveChangesAsync(ct);

            foreach (var r in plan.Rules)
            {
                var (unit, cost) = plan.Prices[r.CustomerPriceRuleId];
                _db.CustomerPriceRules.Add(new CustomerPriceRule
                {
                    CustomerId      = r.CustomerId,
                    PriceListId     = list.PriceListId,
                    ServiceId       = r.ServiceId,
                    PortId          = r.PortId,
                    DestinationId   = r.DestinationId,
                    TahteeqPortId   = r.TahteeqPortId,
                    ContainerTypeId = r.ContainerTypeId,
                    TripTypeId      = r.TripTypeId,
                    UnitPrice       = unit,
                    CostPrice       = cost,
                    TaxRateId       = r.TaxRateId,
                    ValidFrom       = eff,
                    ValidTo         = r.ValidTo,
                    Priority        = r.Priority,
                    IsActive        = true,
                    Notes           = r.Notes,
                    CreatedBy       = uid
                });
            }

            /* إغلاق القديمة عشية الزيادة — بعد نسخ قواعدها، وتبقى للقراءة والتاريخ */
            src.ValidTo = eff.AddDays(-1);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return Ok(new
            {
                id = list.PriceListId,
                message = $"✅ طُبّقت الزيادة: أُنشئت قائمة «{name}» سارية من {eff:yyyy-MM-dd} " +
                          $"بعدد {plan.Rules.Count} قاعدة، وأُغلقت قائمة «{src.NameAr}» في {eff.AddDays(-1):yyyy-MM-dd}"
            });
        }
        catch (DbUpdateException)
        {
            await tx.RollbackAsync(ct);
            return BadRequest(new { message = "تعذّر حفظ القائمة الجديدة — قد يكون الكود مستخدمًا، جرّب كودًا آخر" });
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  معاينة المطابقة — «لو العميل ده طلب الخدمة دي، هياخد سعر كام؟»
    // ══════════════════════════════════════════════════════════════

    [HttpGet("{id:int}/match")]
    [Authorize(Policy = "PERM:PRICING.VIEW")]
    public async Task<IActionResult> Match(int id, [FromQuery] int customerId, [FromQuery] int serviceId,
        [FromQuery] int? portId, [FromQuery] int? destinationId,
        [FromQuery] int? tahteeqPortId, [FromQuery] int? containerTypeId, [FromQuery] int? tripTypeId,
        [FromQuery] string? date, CancellationToken ct)
    {
        /* #83 — الخدمة مطلوبة. العميل اختياري: صفر = معاينة التعريفة العامة */
        if (serviceId <= 0)
            return BadRequest(new { message = "الخدمة مطلوبة" });

        var on = DateOnly.TryParse(date, out var d) ? d : DateOnly.FromDateTime(DateTime.UtcNow);

        /* القائمة نفسها لازم تكون سارية في التاريخ ده — معاينة قائمة مقفولة
           ما ينفعش تطلع سعر الـ price-suggest الحقيقي عمره ما هيديه */
        var list = await _db.PriceLists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.PriceListId == id, ct);
        if (list is null) return NotFound(new { message = "قائمة الأسعار مش موجودة" });
        if (list.IsDeleted || !list.IsActive || list.ValidFrom > on ||
            (list.ValidTo != null && list.ValidTo < on))
            return Ok(new { matched = false, rule = (RuleItem?)null, checked_ = 0 });

        /* #83 — بنقارن بقواعد العميل **والتعريفة العامة** — وقاعدة العميل تكسب دايمًا */
        var q = _db.CustomerPriceRules.AsNoTracking()
            .Where(r => !r.IsDeleted && r.IsActive && r.PriceListId == id &&
                        (r.CustomerId == customerId || r.CustomerId == null) && r.ServiceId == serviceId &&
                        r.ValidFrom <= on && (r.ValidTo == null || r.ValidTo >= on));
        var all = await ProjectAsync(q, ct);

        /* 🔴 نفس منطق price-suggest — الأخص تكسب، والبُعد الناقص في الطلب
           ما يطابقش قاعدة محدّداه (القاعدة العامة بس) */
        var match = all
            .Where(r => r.PortId == null || (portId != null && r.PortId == portId))
            .Where(r => r.DestinationId == null || (destinationId != null && r.DestinationId == destinationId))
            .Where(r => r.TahteeqPortId == null || (tahteeqPortId != null && r.TahteeqPortId == tahteeqPortId))
            .Where(r => r.TripTypeId == null || (tripTypeId != null && r.TripTypeId == tripTypeId))
            .Where(r => r.ContainerTypeId == null || (containerTypeId != null && r.ContainerTypeId == containerTypeId))
            .OrderByDescending(r => r.CustomerId is not null)
            .ThenByDescending(r => r.Specificity)
            .ThenBy(r => r.Priority)
            .ThenByDescending(r => r.ValidFrom)
            .FirstOrDefault();

        return Ok(new
        {
            matched  = match is not null,
            rule     = match,
            checked_ = all.Count
        });
    }

    // ══════════════════════════════════════════════════════════════

    /// <summary>
    /// الإسقاط المشترك — بيجيب الأسماء مع الأبعاد، ويحسب `Specificity`
    /// (عدد الأبعاد المعبّاة) اللي بيحدد أنهي قاعدة تكسب.
    /// </summary>
    private async Task<List<RuleItem>> ProjectAsync(IQueryable<CustomerPriceRule> q, CancellationToken ct)
    {
        var raw = await q.ToListAsync(ct);
        if (raw.Count == 0) return new();

        /* #83 — التعريفة العامة ملهاش عميل ⇒ ما ندوّرش على null */
        var custIds = raw.Where(r => r.CustomerId != null).Select(r => r.CustomerId!.Value).Distinct().ToList();
        var svcIds  = raw.Select(r => r.ServiceId).Distinct().ToList();
        var listIds = raw.Where(r => r.PriceListId != null).Select(r => r.PriceListId!.Value).Distinct().ToList();
        var portIds = raw.Where(r => r.PortId != null).Select(r => r.PortId!.Value).Distinct().ToList();
        var destIds = raw.Where(r => r.DestinationId != null).Select(r => r.DestinationId!.Value).Distinct().ToList();
        var tahIds  = raw.Where(r => r.TahteeqPortId != null).Select(r => r.TahteeqPortId!.Value).Distinct().ToList();
        var ctIds   = raw.Where(r => r.ContainerTypeId != null).Select(r => r.ContainerTypeId!.Value).Distinct().ToList();
        var ttIds   = raw.Where(r => r.TripTypeId != null).Select(r => r.TripTypeId!.Value).Distinct().ToList();

        /* 🔴 بنجيب القواميس باستعلامات منفصلة — GroupBy + Join بعد
           الاستعلام مش بيتترجم في EF8. */
        var cust = (await _db.Customers.AsNoTracking().Where(c => custIds.Contains(c.CustomerId))
            .Select(c => new { c.CustomerId, c.NameAr }).ToListAsync(ct)).ToDictionary(x => x.CustomerId, x => x.NameAr);
        var svc = (await _db.Services.AsNoTracking().Where(s => svcIds.Contains(s.ServiceId))
            .Select(s => new { s.ServiceId, s.NameAr }).ToListAsync(ct)).ToDictionary(x => x.ServiceId, x => x.NameAr);
        var lst = (await _db.PriceLists.AsNoTracking().Where(p => listIds.Contains(p.PriceListId))
            .Select(p => new { p.PriceListId, p.NameAr }).ToListAsync(ct)).ToDictionary(x => x.PriceListId, x => x.NameAr);
        var prt = (await _db.Ports.AsNoTracking().Where(p => portIds.Contains(p.PortId))
            .Select(p => new { p.PortId, p.NameAr }).ToListAsync(ct)).ToDictionary(x => x.PortId, x => x.NameAr);
        var dst = (await _db.Destinations.AsNoTracking().Where(d => destIds.Contains(d.DestinationId))
            .Select(d => new { d.DestinationId, d.NameAr }).ToListAsync(ct)).ToDictionary(x => x.DestinationId, x => x.NameAr);
        var tah = (await _db.Ports.AsNoTracking().Where(t => tahIds.Contains(t.PortId))
            .Select(t => new { t.PortId, t.NameAr }).ToListAsync(ct)).ToDictionary(x => x.PortId, x => x.NameAr);
        var cty = (await _db.ContainerTypes.AsNoTracking().Where(c => ctIds.Contains(c.ContainerTypeId))
            .Select(c => new { c.ContainerTypeId, c.NameAr }).ToListAsync(ct)).ToDictionary(x => x.ContainerTypeId, x => x.NameAr);
        var ttp = (await _db.TripTypes.AsNoTracking().Where(t => ttIds.Contains(t.TripTypeId))
            .Select(t => new { t.TripTypeId, t.NameAr }).ToListAsync(ct)).ToDictionary(x => x.TripTypeId, x => x.NameAr);

        return raw.Select(r =>
        {
            var spec = (r.PortId is not null ? 1 : 0) + (r.DestinationId is not null ? 1 : 0)
                     + (r.TahteeqPortId is not null ? 1 : 0)
                     + (r.TripTypeId is not null ? 1 : 0) + (r.ContainerTypeId is not null ? 1 : 0);
            return new RuleItem(
                r.CustomerPriceRuleId, r.CustomerId,
                r.CustomerId is null ? "تعريفة عامة"
                    : cust.TryGetValue(r.CustomerId.Value, out var cn) ? cn : "?",
                r.PriceListId,
                r.PriceListId is not null && lst.TryGetValue(r.PriceListId.Value, out var ln) ? ln : null,
                r.ServiceId,
                svc.TryGetValue(r.ServiceId, out var sn) ? sn : "?",
                r.PortId,        r.PortId        is not null && prt.TryGetValue(r.PortId.Value, out var pn) ? pn : null,
                r.DestinationId, r.DestinationId is not null && dst.TryGetValue(r.DestinationId.Value, out var dn) ? dn : null,
                r.TahteeqPortId, r.TahteeqPortId is not null && tah.TryGetValue(r.TahteeqPortId.Value, out var th) ? th : null,
                r.ContainerTypeId, r.ContainerTypeId is not null && cty.TryGetValue(r.ContainerTypeId.Value, out var tn) ? tn : null,
                r.TripTypeId,    r.TripTypeId    is not null && ttp.TryGetValue(r.TripTypeId.Value, out var tt) ? tt : null,
                r.UnitPrice, r.CostPrice, r.TaxRateId, null,
                r.ValidFrom, r.ValidTo, r.Priority, r.IsActive, r.Notes, spec);
        }).ToList();
    }

    private async Task<string?> ValidateRuleAsync(RuleUpsert? r, CancellationToken ct, long? cur = null)
    {
        if (r is null) return "البيانات غير كاملة";
        /* #83 — العميل اختياري: null = تعريفة عامة بتطبق على كل العملاء
           🔴 #96 — كان `is <= 0` بيرفض null، فـ«بدون عميل (تعريفة عامة)» اللي
           الـ UI بيوفره كان **مستحيل يتحفظ** (رسالة «العميل غير صالح»).
           null = تعريفة عامة مقصودة · صفر أو سالب = غلط */
        if (r.CustomerId is < 0) return "العميل غير صالح";
        if (r.ServiceId <= 0)  return "الخدمة مطلوبة";
        if (r.UnitPrice < 0)   return "السعر ماينفعش يكون سالب";
        if (r.CostPrice is < 0) return "التكلفة ماينفعش تكون سالب";
        if (r.Priority < 1 || r.Priority > 9999) return "الأولوية لازم تكون بين 1 و 9999";
        if (r.Notes is { Length: > 500 }) return "الملاحظات أطول من 500 حرف";

        if (!DateOnly.TryParse(r.ValidFrom, out var from)) return "تاريخ «ساري من» غير صالح";
        if (!string.IsNullOrWhiteSpace(r.ValidTo))
        {
            if (!DateOnly.TryParse(r.ValidTo, out var to)) return "تاريخ «ساري لغاية» غير صالح";
            if (to < from) return "«ساري لغاية» قبل «ساري من»";
        }

        if (r.CustomerId is int cid && !await _db.Customers.AnyAsync(c => c.CustomerId == cid && !c.IsDeleted, ct))
            return "العميل غير موجود";
        if (!await _db.Services.AnyAsync(s => s.ServiceId == r.ServiceId && !s.IsDeleted, ct))
            return "الخدمة غير موجودة";
        if (r.TaxRateId is not null && !await _db.TaxRates.AnyAsync(t => t.TaxRateId == r.TaxRateId && t.IsActive, ct))
            return "نسبة الضريبة غير موجودة";

        return null;
    }
}
