using System.Security.Claims;
using FastCom.Domain.Entities;
using FastCom.Infrastructure.Persistence;
using FastCom.Server.Auth;
using FastCom.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FastCom.Server.Controllers.Finance;

/// <summary>
/// تحصيل العملاء — دفعة واحدة ممكن تتوزّع على كذا فاتورة.
/// <para>🔴 <c>Invoices.PaidAmount / PaymentStatus</c> بيحسبهم <c>trg_PaymentAllocations_InvoiceSync</c>
/// من <c>PaymentAllocations</c> — مش من الكود.</para>
/// <para>🔴 <c>CK_Payments_Amount</c> بيشترط <c>Amount &gt; 0</c> — فالإلغاء بيحوّل الحالة
/// لـ <c>Cancelled</c> ويشيل التوزيع، مش بيكتب دفعة سالبة.</para>
/// </summary>
[ApiController]
[Route("api/payments")]
[Authorize]
public class PaymentsController : ControllerBase
{
    private readonly FastComDbContext _db;
    private readonly INumberingService _numbers;
    private readonly ISettingsService _settings;
    private readonly ICashBook _cash;

    private readonly Services.IAuditService _audit;
    private readonly IPermissionService _perms;

    public PaymentsController(FastComDbContext db, INumberingService numbers, ISettingsService settings,
                              ICashBook cash, Services.IAuditService audit, IPermissionService perms)
    { _db = db; _numbers = numbers; _settings = settings; _cash = cash; _audit = audit; _perms = perms; }

    /* صلاحية خصم التسوية المستقلة — تُمنح لمدير النظام في سكريبت الإضافة،
       ويمنحها هو لمن يشاء من شاشة الأدوار والصلاحيات. */
    public const string SettlementDiscountPermission = "PAYMENT.SETTLEMENT_DISCOUNT";

    private int CurrentUserId() =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : -1;

    private static string? B(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static DateOnly D(string? s) =>
        DateOnly.TryParse(s, out var d) ? d : DateOnly.FromDateTime(DateTime.UtcNow);

    private static DateOnly? Dn(string? s) => DateOnly.TryParse(s, out var d) ? d : null;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd");
    private static string? IsoN(DateOnly? d) => d?.ToString("yyyy-MM-dd");

    private async Task<int?> ResolveBranchIdAsync(CancellationToken ct)
    {
        if (int.TryParse(User.FindFirstValue("branchId"), out var b) && b > 0) return b;
        return await _db.Branches.AsNoTracking()
            .OrderBy(x => x.BranchId).Select(x => (int?)x.BranchId).FirstOrDefaultAsync(ct);
    }

    // ═══════════════ DTOs ═══════════════

    /* Amount = المحصَّل نقدًا/بنكيًا فقط. SettlementDiscountAmount = خصم
       التسوية على نفس الفاتورة (لا يدخل الخزينة)، وسببه إلزامي عند وجوده. */
    public record AllocIn(long InvoiceId, decimal Amount,
        decimal SettlementDiscountAmount = 0, string? SettlementDiscountReason = null);

    public record PaymentUpsert(int CustomerId, string? PaymentDate, int PaymentMethodId,
        decimal Amount, string? ChequeNumber, string? ChequeDate, string? BankAccount,
        string? Notes, List<AllocIn>? Allocations);

    public record PaymentPatch(string? ChequeNumber, string? ChequeDate,
        string? BankAccount, string? Notes);

    public record ListItem(long PaymentId, string PaymentNumber, DateOnly PaymentDate,
        string CustomerName, string MethodName, decimal Amount, decimal Allocated,
        decimal Unallocated, string Status, string? ChequeNumber, int AllocationsCount);

    public record Detail(long PaymentId, string PaymentNumber, string? PaymentDate,
        int CustomerId, string CustomerName, int PaymentMethodId, string MethodName,
        decimal Amount, string? ChequeNumber, string? ChequeDate, string? BankAccount,
        string? Notes, string Status, decimal Allocated, decimal Unallocated);

    public record AllocOut(long PaymentAllocationId, long InvoiceId, string InvoiceNumber,
        decimal AllocatedAmount, decimal InvoiceTotal, decimal InvoicePaid,
        decimal SettlementDiscountAmount, string? SettlementDiscountReason);

    // ═══════════════ LIST ═══════════════

    [HttpGet]
    [Authorize(Policy = "PERM:PAYMENT.VIEW")]
    public async Task<IActionResult> List(string? status, int? customerId, string? q,
        int take = 300, CancellationToken ct = default)
    {
        if (take <= 0 || take > 1000) take = 300;

        var query = _db.Payments.AsNoTracking().Where(p => !p.IsDeleted);

        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(p => p.Status == status);
        if (customerId is not null)             query = query.Where(p => p.CustomerId == customerId);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var s = q.Trim();
            query = query.Where(p => p.PaymentNumber.Contains(s) ||
                                     p.Customer.NameAr.Contains(s) ||
                                     (p.ChequeNumber != null && p.ChequeNumber.Contains(s)));
        }

        var rows = await query
            .OrderByDescending(p => p.PaymentId)
            .Take(take)
            .Select(p => new ListItem(
                p.PaymentId, p.PaymentNumber, p.PaymentDate, p.Customer.NameAr,
                p.PaymentMethod.NameAr, p.Amount,
                _db.PaymentAllocations.Where(a => a.PaymentId == p.PaymentId)
                                      .Sum(a => (decimal?)a.AllocatedAmount) ?? 0,
                p.Amount - (_db.PaymentAllocations.Where(a => a.PaymentId == p.PaymentId)
                                      .Sum(a => (decimal?)a.AllocatedAmount) ?? 0),
                p.Status, p.ChequeNumber,
                _db.PaymentAllocations.Count(a => a.PaymentId == p.PaymentId)))
            .ToListAsync(ct);

        return Ok(rows);
    }

    // ═══════════════ GET ONE ═══════════════

    [HttpGet("{id:long}")]
    [Authorize(Policy = "PERM:PAYMENT.VIEW")]
    public async Task<IActionResult> Get(long id, CancellationToken ct)
    {
        var p = await _db.Payments.AsNoTracking()
            .FirstOrDefaultAsync(x => x.PaymentId == id && !x.IsDeleted, ct);
        if (p is null) return NotFound(new { message = "الدفعة مش موجودة" });

        var allocated = await _db.PaymentAllocations.AsNoTracking()
            .Where(a => a.PaymentId == id)
            .SumAsync(a => (decimal?)a.AllocatedAmount, ct) ?? 0;

        var allocs = await _db.PaymentAllocations.AsNoTracking()
            .Where(a => a.PaymentId == id)
            .Select(a => new AllocOut(a.PaymentAllocationId, a.InvoiceId, a.Invoice.InvoiceNumber,
                a.AllocatedAmount, a.Invoice.GrandTotal, a.Invoice.PaidAmount,
                a.SettlementDiscountAmount, a.SettlementDiscountReason))
            .ToListAsync(ct);

        var cust = await _db.Customers.AsNoTracking()
            .Where(c => c.CustomerId == p.CustomerId)
            .Select(c => c.NameAr).FirstOrDefaultAsync(ct);

        var method = await _db.PaymentMethods.AsNoTracking()
            .Where(m => m.PaymentMethodId == p.PaymentMethodId)
            .Select(m => m.NameAr).FirstOrDefaultAsync(ct);

        var detail = new Detail(p.PaymentId, p.PaymentNumber, Iso(p.PaymentDate),
            p.CustomerId, cust ?? "—", p.PaymentMethodId, method ?? "—", p.Amount,
            p.ChequeNumber, IsoN(p.ChequeDate), p.BankAccount, p.Notes, p.Status,
            allocated, p.Amount - allocated);

        return Ok(new { Payment = detail, Allocations = allocs });
    }

    /// <summary>عملاء التحصيل — بصلاحية المدفوعات.</summary>
    [HttpGet("customers")]
    [Authorize(Policy = "PERM:PAYMENT.VIEW")]
    public async Task<IActionResult> Customers(CancellationToken ct) =>
        Ok(await _db.Customers.AsNoTracking()
            .Where(c => !c.IsDeleted && c.IsActive)
            .OrderBy(c => c.NameAr)
            .Select(c => new CustOpt(c.CustomerId, c.NameAr, c.CustomerCode))
            .ToListAsync(ct));

    public record CustOpt(int Id, string Label, string Code);

    /// <summary>فواتير العميل المفتوحة — اللي الدفعة هتتوزّع عليها.</summary>
    [HttpGet("open-invoices")]
    [Authorize(Policy = "PERM:PAYMENT.VIEW")]
    public async Task<IActionResult> OpenInvoices(int customerId, CancellationToken ct)
    {
        if (customerId <= 0) return BadRequest(new { message = "اختار العميل" });

        var rows = await _db.Invoices.AsNoTracking()
            .Where(i => !i.IsDeleted && i.CustomerId == customerId &&
                        i.Status != "Cancelled" && i.Status != "Draft" &&
                        i.PaymentStatus != "Paid")
            .OrderBy(i => i.InvoiceDate).ThenBy(i => i.InvoiceId)
            .Select(i => new
            {
                i.InvoiceId, i.InvoiceNumber, i.InvoiceDate, i.GrandTotal, i.PaidAmount,
                IsTaxInvoice = i.InvoiceType == "Tax" || i.TaxTotal > 0,
                DiscountSoFar = _db.PaymentAllocations
                    .Where(a => a.InvoiceId == i.InvoiceId && a.Payment.Status == "Posted" &&
                                !a.Payment.IsDeleted)
                    .Sum(a => (decimal?)a.SettlementDiscountAmount) ?? 0
            })
            .ToListAsync(ct);

        var (pct, capAmount) = await SettlementDiscountCapsAsync(ct);
        return Ok(rows
            .Select(r => new OpenInv(r.InvoiceId, r.InvoiceNumber, r.InvoiceDate, r.GrandTotal,
                r.PaidAmount, r.GrandTotal - r.PaidAmount, r.IsTaxInvoice,
                r.IsTaxInvoice ? 0 : Math.Max(0,
                    SettlementDiscountCap(r.GrandTotal, pct, capAmount) - r.DiscountSoFar)))
            .Where(r => r.Due != 0));
    }

    public record OpenInv(long InvoiceId, string InvoiceNumber, DateOnly InvoiceDate,
                          decimal GrandTotal, decimal PaidAmount, decimal Due,
                          bool IsTaxInvoice, decimal SettlementDiscountCapRemaining);

    // ═══════════════ CREATE ═══════════════

    [HttpPost]
    [Authorize(Policy = "PERM:PAYMENT.CREATE")]
    public async Task<IActionResult> Create([FromBody] PaymentUpsert req, CancellationToken ct)
    {
        if (req?.Allocations?.Any(a => a.SettlementDiscountAmount > 0) == true &&
            !await _perms.HasAsync(CurrentUserId(), SettlementDiscountPermission, ct))
            return StatusCode(403, new
            {
                message = "ليس لديك صلاحية خصم التسوية عند التحصيل. اطلب منحك صلاحية PAYMENT.SETTLEMENT_DISCOUNT من مدير النظام."
            });

        var err = await ValidateAsync(req, ct);
        if (err is not null) return BadRequest(new { message = err });

        var branchId = await ResolveBranchIdAsync(ct);
        if (branchId is null) return BadRequest(new { message = "مافيش فرع معرّف في النظام" });

        var p = new Payment
        {
            PaymentNumber   = await _numbers.NextAsync("PAYMENT", ct),
            BranchId        = branchId.Value,
            CustomerId      = req.CustomerId,
            PaymentDate     = D(req.PaymentDate),
            PaymentMethodId = req.PaymentMethodId,
            Amount          = req.Amount,
            ChequeNumber    = B(req.ChequeNumber),
            ChequeDate      = Dn(req.ChequeDate),
            BankAccount     = B(req.BankAccount),
            Status          = "Posted",
            Notes           = B(req.Notes),
            CreatedBy       = CurrentUserId()
        };
        // 🔴 Atomicity: الدفعة + التوزيع في معاملة واحدة — لو فشل أي جزء،
        //    كل حاجة بترجع (بما فيها تأثير الـ Trigger اللي بيحسب المديونية).
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            _db.Payments.Add(p);
            await _db.SaveChangesAsync(ct);

            var allocated = 0m;
            foreach (var a in req.Allocations!)
            {
                _db.PaymentAllocations.Add(new PaymentAllocation
                {
                    PaymentId       = p.PaymentId,
                    InvoiceId       = a.InvoiceId,
                    AllocatedAmount = a.Amount,
                    SettlementDiscountAmount = a.SettlementDiscountAmount,
                    SettlementDiscountReason = a.SettlementDiscountAmount > 0
                        ? B(a.SettlementDiscountReason) : null,
                    CreatedAt       = DateTime.UtcNow,
                    CreatedBy       = CurrentUserId()
                });
                allocated += a.Amount;
            }
            await _db.SaveChangesAsync(ct);

            /* 🔴 الخزينة — الدفعة **النقدية** بتعمل إيض تلقائي.
               الشيكات والتحويلات والبطاقات `IsCashBased = 0` فمابتدخلش الخزينة
               (دي بتتحول كاش لاحقًا بحركة مستقلة).
               ⚠️ الحركة جوه **نفس المعاملة** — فلو فشل أي جزء الكل بيرجع. */
            var toTreasury = false;
            var method = await _db.PaymentMethods.AsNoTracking()
                .FirstOrDefaultAsync(m => m.PaymentMethodId == req.PaymentMethodId, ct);
            if (method is { IsCashBased: true })
            {
                toTreasury = await _cash.ReceiptAsync(new CashEntry(
                    ReferenceNumber : $"PAY:{p.PaymentNumber}",
                    Amount          : p.Amount,
                    PaymentMethodId : p.PaymentMethodId,
                    CustomerId      : p.CustomerId,
                    InvoiceId       : req.Allocations!.Count == 1 ? req.Allocations[0].InvoiceId : 0,
                    Description     : req.Allocations!.Count == 1
                        ? $"تحصيل {p.PaymentNumber} على فاتورة"
                        : $"تحصيل {p.PaymentNumber} على {req.Allocations.Count} فواتير",
                    Date            : p.PaymentDate), ct);
                if (toTreasury) await _db.SaveChangesAsync(ct);
            }

            await _db.Database.CommitTransactionAsync(ct);

            /* سجل مراجعة لكل خصم تسوية — بعد الالتزام حتى لا يُسجَّل ما تراجع. */
            foreach (var a in (req.Allocations ?? new List<AllocIn>()).Where(x => x.SettlementDiscountAmount > 0))
            {
                var invNo = await _db.Invoices.AsNoTracking()
                    .Where(i => i.InvoiceId == a.InvoiceId)
                    .Select(i => i.InvoiceNumber).FirstOrDefaultAsync(ct);
                await _audit.LogAsync(Services.AuditActions.Settle, "PaymentAllocation",
                    p.PaymentId.ToString(),
                    newValues: $"Invoice={invNo} Collected={a.Amount} SettlementDiscount={a.SettlementDiscountAmount} Reason={B(a.SettlementDiscountReason)}",
                    description: $"خصم تسوية {a.SettlementDiscountAmount:N2} على الفاتورة {invNo} مع التحصيل {p.PaymentNumber} — السبب: {B(a.SettlementDiscountReason)}",
                    ct: ct);
            }

            var left = req.Amount - allocated;
            var baseMsg = left > 0
                ? $"✅ تم تسجيل الدفعة {p.PaymentNumber} — فاضل {left:N2} مش متوزّع على فواتير"
                : $"✅ تم تسجيل الدفعة {p.PaymentNumber}";
            return Ok(new
            {
                id = p.PaymentId,
                number = p.PaymentNumber,
                message = toTreasury ? baseMsg + " — واتسجل أيضا في الخزينة" : baseMsg
            });
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }
    }

    // ═══════════════ UPDATE — بيانات الدفعة بس ═══════════════

    [HttpPut("{id:long}")]
    [Authorize(Policy = "PERM:PAYMENT.EDIT")]
    public async Task<IActionResult> Update(long id, [FromBody] PaymentPatch req, CancellationToken ct)
    {
        var p = await _db.Payments.FirstOrDefaultAsync(x => x.PaymentId == id && !x.IsDeleted, ct);
        if (p is null) return NotFound(new { message = "الدفعة مش موجودة" });
        if (p.Status != "Posted") return BadRequest(new { message = "الدفعة ملغية — مافيش تعديل" });

        var method = await _db.PaymentMethods.AsNoTracking()
            .FirstAsync(m => m.PaymentMethodId == p.PaymentMethodId, ct);

        p.ChequeNumber = B(req.ChequeNumber);
        p.ChequeDate   = Dn(req.ChequeDate);
        p.BankAccount  = B(req.BankAccount);
        p.Notes        = B(req.Notes);

        // CK_Payments_ChequeNeedsNo
        if (p.ChequeDate is not null && p.ChequeNumber is null)
            return BadRequest(new { message = "الشيك لازم يكون له رقم" });
        if (method.RequiresChequeNo && p.ChequeNumber is null)
            return BadRequest(new { message = $"طريقة «{method.NameAr}» محتاجة رقم شيك" });

        p.UpdatedAt = DateTime.UtcNow;
        p.UpdatedBy = CurrentUserId();
        await _db.SaveChangesAsync(ct);

        return Ok(new { message = "✅ اتعدّلت الدفعة" });
    }

    // ═══════════════ إلغاء دفعة ═══════════════

    [HttpPost("{id:long}/void")]
    [Authorize(Policy = "PERM:PAYMENT.VOID")]
    public async Task<IActionResult> Void(long id, CancellationToken ct)
    {
        var p = await _db.Payments.FirstOrDefaultAsync(x => x.PaymentId == id && !x.IsDeleted, ct);
        if (p is null) return NotFound(new { message = "الدفعة مش موجودة" });
        if (p.Status == "Cancelled") return BadRequest(new { message = "الدفعة ملغية أصلًا" });

        // لازم التوزيع يتشال — عشان الترِجر يعيد حساب المديونية على الفواتير
        var allocs = await _db.PaymentAllocations
            .Where(a => a.PaymentId == id).ToListAsync(ct);

        // 🔴 Atomicity: حذف التوزيع + إلغاء الدفعة لازم يتحصلوا مع بعض
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            _db.PaymentAllocations.RemoveRange(allocs);

            /* 🔴 لو الدفعة كانت عملت إيض في الخزينة — يتلغى معاه.
               `VoidByReferenceAsync` بيخلي `Status = "Void"` والـ trigger بيظبط الرصيد. */
            await _cash.VoidByReferenceAsync($"PAY:{p.PaymentNumber}", ct);

            p.Status    = "Cancelled";
            p.UpdatedAt = DateTime.UtcNow;
            p.UpdatedBy = CurrentUserId();
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }

        /* 🔴 سجل المراجعة — **بعد الـ Commit** عشان لو حصل rollback
              الـ audit مايتسجلش لحاجة محصلتش. */
        var voidedDiscount = allocs.Sum(a => a.SettlementDiscountAmount);
        await _audit.LogAsync(Services.AuditActions.Cancel, "Payment", p.PaymentId.ToString(),
            oldValues: $"Number={p.PaymentNumber} Amount={p.Amount} SettlementDiscount={voidedDiscount}",
            description: voidedDiscount > 0
                ? $"إلغاء الدفعة {p.PaymentNumber} ورجوع المديونية على الفواتير، وعكس خصم تسوية قدره {voidedDiscount:N2}"
                : $"إلغاء الدفعة {p.PaymentNumber} ورجوع المديونية على الفواتير", ct: ct);

        return Ok(new { message = $"❌ اتلغت الدفعة {p.PaymentNumber} ورجعت المديونية على الفواتير" });
    }

    // ═══════════════ Helpers ═══════════════

    private async Task<string?> ValidateAsync(PaymentUpsert? r, CancellationToken ct)
    {
        if (r is null) return "البيانات مش كاملة";
        if (r.CustomerId <= 0) return "اختار العميل";
        if (r.Amount <= 0) return "المبلغ لازم يكون أكتر من صفر";
        /* 🔴 كان hard-coded — بقى من `PAYMENT.MAX_AMOUNT`. 0 = من غير سقف. */
        var payMax = await _settings.GetDecimalAsync(SettingKeys.PaymentMaxAmount,
                                                    SettingDefaults.PaymentMaxAmount, ct);
        if (payMax > 0 && r.Amount > payMax)
            return $"المبلغ أكبر من سقف التحصيل المسموح ({payMax:N0})";

        var cust = await _db.Customers.AsNoTracking()
            .FirstOrDefaultAsync(c => c.CustomerId == r.CustomerId && !c.IsDeleted, ct);
        if (cust is null) return "العميل مش موجود";

        var method = await _db.PaymentMethods.AsNoTracking()
            .FirstOrDefaultAsync(m => m.PaymentMethodId == r.PaymentMethodId && m.IsActive, ct);
        if (method is null) return "طريقة الدفع مش موجودة";

        // CK_Payments_ChequeNeedsNo
        if (r.ChequeDate is not null && string.IsNullOrWhiteSpace(r.ChequeNumber))
            return "الشيك لازم يكون له رقم";
        if (method.RequiresChequeNo && string.IsNullOrWhiteSpace(r.ChequeNumber))
            return $"طريقة «{method.NameAr}» محتاجة رقم شيك";

        if (r.Allocations is { Count: > 0 })
        {
            var total = r.Allocations.Sum(a => a.Amount);
            if (total > r.Amount)
                return $"الموزّع {total:N2} أكتر من مبلغ الدفعة {r.Amount:N2}";

            var (discPct, discCapAmount) = await SettlementDiscountCapsAsync(ct);
            foreach (var a in r.Allocations)
            {
                if (a.Amount <= 0) return "مبلغ التوزيع لازم يكون أكتر من صفر";
                if (a.SettlementDiscountAmount < 0) return "خصم التسوية لا يكون سالبًا";
                if (a.SettlementDiscountAmount > 0 &&
                    string.IsNullOrWhiteSpace(a.SettlementDiscountReason))
                    return "سبب خصم التسوية إلزامي";
                if (a.SettlementDiscountReason is { Length: > 500 })
                    return "سبب خصم التسوية طويل — 500 حرف أقصى حد";

                var inv = await _db.Invoices.AsNoTracking()
                    .FirstOrDefaultAsync(i => i.InvoiceId == a.InvoiceId && !i.IsDeleted, ct);
                if (inv is null) return "في فاتورة مش موجودة";
                if (inv.CustomerId != r.CustomerId)
                    return $"الفاتورة {inv.InvoiceNumber} لعميل تاني";
                if (inv.Status == "Cancelled")
                    return $"الفاتورة {inv.InvoiceNumber} ملغية";
                if (inv.Status == "Draft")
                    return $"الفاتورة {inv.InvoiceNumber} لسه مسودة — صدّرها الأول";

                if (a.SettlementDiscountAmount > 0)
                {
                    /* الفاتورة الضريبية لا تُسوّى بخصم صامت: الضريبة يجب أن
                       تُخفَّض بمستند مقابل، وهو الإشعار الدائن القائم. */
                    if (inv.InvoiceType == "Tax" || inv.TaxTotal > 0)
                        return $"الفاتورة {inv.InvoiceNumber} فاتورة ضريبية، فلا يجوز عليها خصم تسوية عند التحصيل. أصدر إشعارًا دائنًا بقيمة الفرق من شاشة الفواتير، ثم حصّل الباقي.";
                    if (inv.DocumentTypeCode != "Invoice")
                        return $"خصم التسوية يكون على فاتورة عادية فقط، و{inv.InvoiceNumber} ليست كذلك.";
                }

                /* المسوّى سابقًا = المحصَّل + خصومات التسوية السابقة، وهو
                   نفسه PaidAmount الذي يحسبه المشغّل. */
                var settled = await _db.PaymentAllocations.AsNoTracking()
                    .Where(x => x.InvoiceId == inv.InvoiceId && x.Payment.Status == "Posted" &&
                                !x.Payment.IsDeleted)
                    .SumAsync(x => (decimal?)(x.AllocatedAmount + x.SettlementDiscountAmount), ct) ?? 0;

                if (settled + a.Amount + a.SettlementDiscountAmount > inv.GrandTotal)
                    return $"{inv.InvoiceNumber}: المتبقي {inv.GrandTotal - settled:N2} بس، والمحصَّل مع خصم التسوية لا يتجاوزانه";

                if (a.SettlementDiscountAmount > 0)
                {
                    /* السقف تراكمي على الفاتورة كلها حتى لا يُجزَّأ الخصم
                       على دفعات للتحايل عليه. */
                    var discountSoFar = await _db.PaymentAllocations.AsNoTracking()
                        .Where(x => x.InvoiceId == inv.InvoiceId && x.Payment.Status == "Posted" &&
                                    !x.Payment.IsDeleted)
                        .SumAsync(x => (decimal?)x.SettlementDiscountAmount, ct) ?? 0;
                    var cap = SettlementDiscountCap(inv.GrandTotal, discPct, discCapAmount);
                    if (discountSoFar + a.SettlementDiscountAmount > cap)
                        return $"{inv.InvoiceNumber}: خصم التسوية تجاوز السقف المسموح {cap:N2} على هذه الفاتورة" +
                               (discountSoFar > 0 ? $"، وقد سبق منح {discountSoFar:N2} منها" : "") +
                               ". ما فوق السقف يحتاج تعديل إعدادات السقف من مدير النظام أو إشعارًا دائنًا.";
                }
            }

            var dup = r.Allocations.GroupBy(a => a.InvoiceId).Any(g => g.Count() > 1);
            if (dup) return "في فاتورة مكررة في التوزيع";
        }

        return null;
    }

    private async Task<(decimal Percent, decimal Amount)> SettlementDiscountCapsAsync(CancellationToken ct) =>
        (await _settings.GetDecimalAsync(SettingKeys.SettlementDiscountMaxPercent,
                                         SettingDefaults.SettlementDiscountMaxPercent, ct),
         await _settings.GetDecimalAsync(SettingKeys.SettlementDiscountMaxAmount,
                                         SettingDefaults.SettlementDiscountMaxAmount, ct));

    /* السقف = الأقل من النسبة من قيمة الفاتورة والمبلغ الثابت.
       صفر أو أقل في أحدهما يلغي ذلك الحد وحده، وكلاهما كذلك يعني لا خصم. */
    private static decimal SettlementDiscountCap(decimal invoiceTotal, decimal percent, decimal amount)
    {
        var caps = new List<decimal>();
        if (percent > 0) caps.Add(Math.Round(invoiceTotal * percent / 100m, 2, MidpointRounding.AwayFromZero));
        if (amount > 0) caps.Add(amount);
        return caps.Count == 0 ? 0 : caps.Min();
    }
}
