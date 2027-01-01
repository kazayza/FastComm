using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using FastCom.Domain.Entities;
using FastCom.Infrastructure.Persistence;
using FastCom.Server.Services;

namespace FastCom.Server.Controllers.Finance;

/// <summary>
/// 📥 <b>الذمم الدائنة — فواتير الموردين</b> (<c>SupplierInvoices</c>).
///
/// <para>
/// الجداول دي كانت موجودة من أول الـ schema ومستخدمة **صفر** —
/// يعني الموردين كانوا مجرد «أسماء في دروبداون» من غير أي حسابات.
/// </para>
///
/// <para>
/// 🔐 <b>الصلاحيات:</b> <c>SUPPLIER.VIEW / CREATE / EDIT / DELETE</c> الموجودة —
/// فاتورة المورد جزء من إدارة المورد. <b>مافيش كود صلاحية جديد ⇒ مافيش SQL.</b>
/// </para>
///
/// <para>
/// 🔢 الترقيم مزروع أصلًا في <c>FastCom-schema.sql:2244</c>:
/// <c>('SUPPLIER_INVOICE','SINV-')</c> و<c>('SUPPLIER_PAYMENT','SPAY-')</c>.
/// </para>
/// </summary>
[ApiController]
[Route("api/supplier-invoices")]
[Authorize]
public class SupplierInvoicesController : ControllerBase
{
    private readonly FastComDbContext _db;
    private readonly IAuditService _audit;
    private readonly INumberingService _num;
    private readonly ILogger<SupplierInvoicesController> _log;

    public SupplierInvoicesController(
        FastComDbContext db, INumberingService num, ILogger<SupplierInvoicesController> log, IAuditService audit)
    { _db = db; _audit = audit;
        _num = num;
        _log = log;
    }

    /* ═══════════════ DTOs ═══════════════ */

    public record LineDto(long? SupplierInvoiceItemId, long? TripId, long? OperationId,
        int? ExpenseTypeId, string Description, decimal Quantity, decimal UnitPrice,
        decimal TaxRate, decimal LineSubtotal, decimal LineTax, decimal LineTotal,
        long? BookingContainerLineId = null);

    public record ItemDto(long SupplierInvoiceId, string SupplierInvoiceNumber,
        string? SupplierRefNumber, int SupplierId, string SupplierName,
        string InvoiceDate, string? DueDate, decimal SubTotal, decimal TaxTotal,
        decimal GrandTotal, decimal PaidAmount, decimal Balance,
        string Status, string PaymentStatus, string? Notes, int LineCount,
        /* #108 — أرقام الحاويات اليدوية مفصولة من الملاحظات على الخادم */
        string? ContainersText = null,
        /* #109 — إلغاء الاعتماد متاح لهذا الصف (يحسبه الخادم: أدمن + معتمدة + بلا أي دفعات) */
        bool CanUnapprove = false,
        /* #109 — ختم التحويل لفاتورة عميل مفصولًا من الملاحظات */
        string? ConvertedInvoiceNumber = null, string? ConvertedDate = null,
        bool ConvertedInvoiceCancelled = false);

    public record DetailDto(long SupplierInvoiceId, string SupplierInvoiceNumber,
        string? SupplierRefNumber, int SupplierId, string SupplierName, int BranchId,
        string InvoiceDate, string? DueDate, string CurrencyCode,
        decimal SubTotal, decimal TaxTotal, decimal GrandTotal, decimal PaidAmount,
        string Status, string PaymentStatus, string? Notes, List<LineDto> Lines,
        /* #108 — أرقام الحاويات اليدوية مفصولة من الملاحظات على الخادم */
        string? ContainersText = null,
        /* #109 — ختم التحويل لفاتورة عميل مفصولًا من الملاحظات */
        string? ConvertedInvoiceNumber = null, string? ConvertedDate = null);

    public record LineReq(long? TripId, long? OperationId, int? ExpenseTypeId,
        string? Description, decimal Quantity, decimal UnitPrice, decimal TaxRate,
        long? BookingContainerLineId = null);

    public record UpsertReq(int SupplierId, int BranchId, string? InvoiceDate,
        string? DueDate, string? SupplierRefNumber, string? Notes, List<LineReq>? Lines,
        /* #108 — أرقام الحاويات اليدوية (اختياري) — تُدمج في الملاحظات عند الحفظ */
        string? ContainersText = null);

    /* ═══════════════ LIST ═══════════════ */

    [HttpGet]
    [Authorize(Policy = "PERM:SUPPLIER.VIEW")]
    public async Task<IActionResult> List(
        [FromQuery] string? q, [FromQuery] int? supplierId, [FromQuery] string? status,
        [FromQuery] string? from, [FromQuery] string? to, CancellationToken ct)
    {
        var query = _db.SupplierInvoices.AsNoTracking().Where(x => !x.IsDeleted);

        if (supplierId is > 0) query = query.Where(x => x.SupplierId == supplierId);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(x => x.Status == status);

        if (DateOnly.TryParse(from, out var f)) query = query.Where(x => x.InvoiceDate >= f);
        if (DateOnly.TryParse(to,   out var t)) query = query.Where(x => x.InvoiceDate <= t);

        if (!string.IsNullOrWhiteSpace(q))
        {
            var s = q.Trim();
            query = query.Where(x => x.SupplierInvoiceNumber.Contains(s)
                                     || (x.SupplierRefNumber != null && x.SupplierRefNumber.Contains(s))
                                     || x.Supplier.NameAr.Contains(s));
        }

        var rows = await query
            .OrderByDescending(x => x.SupplierInvoiceId)
            .Take(500)
            .Select(x => new
            {
                x.SupplierInvoiceId, x.SupplierInvoiceNumber, x.SupplierRefNumber,
                x.SupplierId, SupplierName = x.Supplier.NameAr,
                x.InvoiceDate, x.DueDate, x.SubTotal, x.TaxTotal,
                x.GrandTotal, x.PaidAmount, x.Status, x.PaymentStatus, x.Notes
            })
            .ToListAsync(ct);

        /* 🔴 عدد البنود باستعلام منفصل — GroupBy + Take مش بيتترجموا مع بعض في EF8 */
        var ids = rows.Select(r => r.SupplierInvoiceId).ToList();
        var counts = ids.Count == 0
            ? new Dictionary<long, int>()
            : (await _db.SupplierInvoiceItems.AsNoTracking()
                    .Where(i => ids.Contains(i.SupplierInvoiceId))
                    .GroupBy(i => i.SupplierInvoiceId)
                    .Select(g => new { Id = g.Key, N = g.Count() })
                    .ToListAsync(ct))
                .ToDictionary(x => x.Id, x => x.N);

        /* #109 — إلغاء الاعتماد: الصفوف المرشحة (معتمدة وبلا مدفوع) تُفحص
           تخصيصاتها باستعلام واحد — وجود أي تخصيص يمنع الإلغاء */
        var isAdmin = User.IsInRole("ADMIN");
        var candIds = rows.Where(r => r.Status == "Approved" && r.PaidAmount <= 0)
                          .Select(r => r.SupplierInvoiceId).ToList();
        var allocIds = candIds.Count == 0
            ? new HashSet<long>()
            : (await _db.SupplierInvoiceAllocations.AsNoTracking()
                    .Where(a => candIds.Contains(a.SupplierInvoiceId))
                    .Select(a => a.SupplierInvoiceId).Distinct().ToListAsync(ct))
                .ToHashSet();

        /* #109 — أختام التحويل تُستخرج من الملاحظات، وحالة فاتورة العميل
           المستهدفة (ملغاة؟) تُحسم باستعلام واحد على أرقامها */
        var stamps = rows.ToDictionary(r => r.SupplierInvoiceId,
                                       r => ContainerNotes.ExtractAll(r.Notes).Stamp);
        var convNumbers = stamps.Values.Where(s => s is not null)
            .Select(s => s!.InvoiceNumber).Distinct().ToList();
        var convCancelled = convNumbers.Count == 0
            ? new Dictionary<string, bool>()
            : (await _db.Invoices.AsNoTracking()
                    .Where(i => convNumbers.Contains(i.InvoiceNumber))
                    .Select(i => new { i.InvoiceNumber, i.Status, i.IsDeleted })
                    .ToListAsync(ct))
                .ToDictionary(x => x.InvoiceNumber,
                              x => x.Status == "Cancelled" || x.IsDeleted);

        /* #108+#109 — فصل الحاويات اليدوية وختم التحويل من الملاحظات قبل الإرسال للعميل */
        return Ok(rows.Select(r =>
        {
            var parts = ContainerNotes.ExtractAll(r.Notes);
            var stamp = stamps[r.SupplierInvoiceId];
            return new ItemDto(
                r.SupplierInvoiceId, r.SupplierInvoiceNumber, r.SupplierRefNumber,
                r.SupplierId, r.SupplierName,
                Iso(r.InvoiceDate), Iso(r.DueDate),
                r.SubTotal, r.TaxTotal,
                InvoiceMath.Total(r.SubTotal, r.TaxTotal, r.GrandTotal), r.PaidAmount,
                InvoiceMath.Remaining(r.SubTotal, r.TaxTotal, r.GrandTotal, r.PaidAmount),
                r.Status,
                InvoiceMath.PaymentStatus(r.SubTotal, r.TaxTotal, r.GrandTotal, r.PaidAmount),
                parts.CleanNotes,
                counts.TryGetValue(r.SupplierInvoiceId, out var n) ? n : 0,
                parts.ContainersText,
                isAdmin && r.Status == "Approved" && r.PaidAmount <= 0
                    && !allocIds.Contains(r.SupplierInvoiceId),
                stamp?.InvoiceNumber, stamp?.Date,
                stamp is not null && convCancelled.TryGetValue(stamp.InvoiceNumber, out var cc) && cc);
        }).ToList());
    }

    /* ═══════════════ DETAIL ═══════════════ */

    [HttpGet("{id:long}")]
    [Authorize(Policy = "PERM:SUPPLIER.VIEW")]
    public async Task<IActionResult> Detail(long id, CancellationToken ct)
    {
        var inv = await _db.SupplierInvoices.AsNoTracking()
            .FirstOrDefaultAsync(x => x.SupplierInvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "الفاتورة مش موجودة" });

        var sup = await _db.Suppliers.AsNoTracking()
            .Where(s => s.SupplierId == inv.SupplierId)
            .Select(s => s.NameAr).FirstOrDefaultAsync(ct) ?? "—";

        var lines = await _db.SupplierInvoiceItems.AsNoTracking()
            .Where(i => i.SupplierInvoiceId == id)
            .OrderBy(i => i.SupplierInvoiceItemId)
            .Select(i => new LineDto(i.SupplierInvoiceItemId, i.TripId, i.OperationId,
                i.ExpenseTypeId, i.Description, i.Quantity, i.UnitPrice, i.TaxRate,
                i.LineSubtotal ?? 0m, i.LineTax ?? 0m, i.LineTotal ?? 0m,
                i.BookingContainerLineId))
            .ToListAsync(ct);

        /* #108+#109 — فصل الحاويات اليدوية وختم التحويل من الملاحظات قبل الإرسال للعميل */
        var parts = ContainerNotes.ExtractAll(inv.Notes);

        return Ok(new DetailDto(
            inv.SupplierInvoiceId, inv.SupplierInvoiceNumber, inv.SupplierRefNumber,
            inv.SupplierId, sup, inv.BranchId,
            Iso(inv.InvoiceDate), Iso(inv.DueDate), inv.CurrencyCode,
            inv.SubTotal, inv.TaxTotal, inv.GrandTotal, inv.PaidAmount,
            inv.Status, inv.PaymentStatus, parts.CleanNotes, lines, parts.ContainersText,
            parts.Stamp?.InvoiceNumber, parts.Stamp?.Date));
    }

    /* ═══════════════ #107 — تحويل لفاتورة عميل ═══════════════ */

    /// <summary>
    /// ‏#107 — بنود فاتورة المورد **بصيغة سطور فاتورة عميل** — عشان شاشة
    /// ‏`InvoiceForm` تستوردها وتسيب المالك يعدّل الأسعار قبل الحفظ.
    /// 🔴 **قراءة فقط — مافيش أي كتابة هنا.** الفاتورة الجديدة بتتحفظ من
    /// شاشة فواتير العملاء بالطريق العادي (نفس validate ونفس ترقيم).
    /// </summary>
    [HttpGet("{id:long}/to-customer-lines")]
    [Authorize(Policy = "PERM:SUPPLIER.VIEW")]
    public async Task<IActionResult> ToCustomerLines(long id, CancellationToken ct)
    {
        var inv = await _db.SupplierInvoices.AsNoTracking()
            .FirstOrDefaultAsync(x => x.SupplierInvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "الفاتورة مش موجودة" });
        if (inv.Status == "Cancelled")
            return BadRequest(new { message = "الفاتورة ملغاة — ما تتحولش لفاتورة عميل" });

        /* 🔴 خريطة الحقول:
             ✅ Description · Quantity · UnitPrice · TaxRate  ← بتتنقل زي ما هي
             ➖ Discount = 0        — مافيش عمود خصم في فاتورة المورد
             ➖ TaxRateId = null    — المورد بيخزّن **النسبة المباشرة** فبننقلها هي
             ❌ ExpenseTypeId       — ده نوع **مصروف**، وفاتورة العميل بتاخد `ServiceId`
             ❌ TripId              — مافيش عمود مقابل في `InvoiceItems`
             ❌ OperationId         — **مقصود**. `InvoicesController.ValidateAsync` بترفض
                أي عملية **اتفوترت قبل كده** («العمليات دي مفوترة قبل كده») وأي عملية
                `op.CustomerId != r.CustomerId` («العملية لعميل تاني»). وفاتورة المورد
                غالبًا على عملية **مفوترة للعميل أصلًا** ⇒ الحفظ كان هيفشل.
                ⇒ البنود المحوَّلة **بنود نص حر** من غير ربط عملية. */
        var lines = await _db.SupplierInvoiceItems.AsNoTracking()
            .Where(i => i.SupplierInvoiceId == id)
            .OrderBy(i => i.SupplierInvoiceItemId)
            .Select(i => new ToCustomerLine(null, null, null, null,
                i.Description, i.Quantity, i.UnitPrice, 0m, null, null, i.TaxRate))
            .ToListAsync(ct);

        if (lines.Count == 0)
            return BadRequest(new { message = "الفاتورة مافيهاش بنود تتحول" });

        /* #108 — الاستجابة كائن { Lines, ContainersText }: أرقام الحاويات اليدوية
           المسجلة على فاتورة المورد تتنقل مع التحويل عشان تظهر في فاتورة العميل.
           المستهلك الوحيد هو استيراد `InvoiceForm` — حُدّث في نفس الحزمة. */
        return Ok(new
        {
            Lines = lines,
            ContainersText = ContainerNotes.Extract(inv.Notes).ContainersText
        });
    }

    /// <summary>‏#107 — أسماء الحقول مطابقة لـ`LineForm` في `InvoiceForm.razor`.</summary>
    public record ToCustomerLine(long? OperationId, string? OperationNumber, int? ServiceId,
        long? PriceRuleId, string Description, decimal Quantity, decimal UnitPrice,
        decimal Discount, int? TaxRateId, long? ExpenseId, decimal? TaxRate);

    /* ═══════════════ ضمان الحاويات — #35 ═══════════════ */

    /* #110 — BookingReference: مرجع الحجز الذي كتبه المستخدم، مُحَلّ خادميًا
       بسقوطه إلى BookingNumber عند فراغه (نفس اتفاقية طباعة #104). */
    public record GuarBooking(long BookingId, string BookingNumber, string BookingReference,
        string CustomerName, int LineCount, decimal TotalGuarantee);

    public record GuarLine(long BookingContainerLineId, string ContainerTypeName,
        int Quantity, decimal GuaranteePerContainer, decimal LineTotal);

    private IQueryable<long> BilledGuarLines =>
        _db.SupplierInvoiceItems
            .Where(i => i.BookingContainerLineId != null && !i.SupplierInvoice.IsDeleted
                        && i.SupplierInvoice.Status != "Cancelled")
            .Select(i => i.BookingContainerLineId!.Value);

    /* #110 — مرجع الحجز المعروض: ما كتبه المستخدم، وإلا رقم النظام (اتفاقية #104) */
    private static string RefOf(string? reference, string number) =>
        string.IsNullOrWhiteSpace(reference) ? number : reference.Trim();

    /// <summary>حجوزات مورد الضمان = هذا المورد وفيها سطور ضمان لسه ما اتفوترتش.</summary>
    [HttpGet("guarantee-bookings")]
    [Authorize(Policy = "PERM:SUPPLIER.VIEW")]
    public async Task<IActionResult> GuaranteeBookings(int supplierId, CancellationToken ct = default)
    {
        var billed = BilledGuarLines;

        var rows = await _db.Bookings.AsNoTracking()
            .Where(b => !b.IsDeleted && b.Status != "Cancelled" &&
                        b.GuaranteeSupplierId == supplierId &&
                        b.BookingContainerLines.Any(l =>
                            l.Status != "Cancelled" && l.GuaranteePerContainer != null &&
                            l.GuaranteePerContainer > 0 && !billed.Contains(l.BookingContainerLineId)))
            .OrderByDescending(b => b.BookingId)
            .Select(b => new
            {
                b.BookingId,
                b.BookingNumber,
                b.BookingReference,
                CustomerName = b.Customer.NameAr,
                Lines = b.BookingContainerLines
                    .Where(l => l.Status != "Cancelled" && l.GuaranteePerContainer != null &&
                                l.GuaranteePerContainer > 0 && !billed.Contains(l.BookingContainerLineId))
                    .Select(l => new { l.GuaranteePerContainer, l.RequestedQty })
                    .ToList()
            })
            .ToListAsync(ct);

        return Ok(rows.Select(b => new GuarBooking(b.BookingId, b.BookingNumber,
            RefOf(b.BookingReference, b.BookingNumber), b.CustomerName,
            b.Lines.Count, b.Lines.Sum(l => l.GuaranteePerContainer!.Value * l.RequestedQty))).ToList());
    }

    /// <summary>سطور الضمان غير المفوترة لحجز — فقط لو مورد ضمان الحجز = مورد الفاتورة.</summary>
    [HttpGet("guarantee-lines")]
    [Authorize(Policy = "PERM:SUPPLIER.VIEW")]
    public async Task<IActionResult> GuaranteeLines(long bookingId, int supplierId, CancellationToken ct = default)
    {
        var ok = await _db.Bookings.AsNoTracking()
            .AnyAsync(b => b.BookingId == bookingId && !b.IsDeleted &&
                           b.GuaranteeSupplierId == supplierId, ct);
        if (!ok) return Ok(new List<GuarLine>());

        var billed = BilledGuarLines;

        return Ok(await _db.BookingContainerLines.AsNoTracking()
            .Where(l => l.BookingId == bookingId && l.Status != "Cancelled" &&
                        l.GuaranteePerContainer != null && l.GuaranteePerContainer > 0 &&
                        !billed.Contains(l.BookingContainerLineId))
            .OrderBy(l => l.LineNo)
            .Select(l => new GuarLine(l.BookingContainerLineId, l.ContainerType.NameAr,
                l.RequestedQty, l.GuaranteePerContainer!.Value,
                l.GuaranteePerContainer.Value * l.RequestedQty))
            .ToListAsync(ct));
    }

    /* ═══════════════ CREATE ═══════════════ */

    [HttpPost]
    [Authorize(Policy = "PERM:SUPPLIER.CREATE")]
    public async Task<IActionResult> Create([FromBody] UpsertReq req, CancellationToken ct)
    {
        var err = await ValidateAsync(req, ct);
        if (err is not null) return BadRequest(new { message = err });

        var number = await _num.NextAsync("SUPPLIER_INVOICE", ct);
        var (sub, tax, lines) = Build(req.Lines!);

        var inv = new SupplierInvoice
        {
            SupplierInvoiceNumber = number,
            SupplierRefNumber     = B(req.SupplierRefNumber),
            BranchId              = req.BranchId,
            SupplierId            = req.SupplierId,
            InvoiceDate           = ParseDate(req.InvoiceDate) ?? DateOnly.FromDateTime(DateTime.Today),
            DueDate               = ParseDate(req.DueDate),
            CurrencyCode          = "EGP",
            SubTotal              = sub,
            TaxTotal              = tax,
            GrandTotal            = sub + tax,
            PaidAmount            = 0m,
            Status                = "Draft",
            PaymentStatus         = "Unpaid",
            /* #108 — دمج الحاويات اليدوية في الملاحظات (الطول مُتحقق منه في ValidateAsync) */
            Notes                 = ContainerNotes.Compose(B(req.Notes), req.ContainersText),
            IsDeleted             = false,
            CreatedAt             = DateTime.UtcNow,
            CreatedBy             = UserId()
        };

        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            _db.SupplierInvoices.Add(inv);
            await _db.SaveChangesAsync(ct);

            foreach (var l in lines)
            {
                l.SupplierInvoiceId = inv.SupplierInvoiceId;
                _db.SupplierInvoiceItems.Add(l);
            }
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception ex)
        {
            await _db.Database.RollbackTransactionAsync(ct);
            _log.LogError(ex, "فشل إنشاء فاتورة مورد");
            await _audit.LogAsync(FastCom.Server.Services.AuditActions.Create, "SupplierInvoice", null, description: "إنشاء فاتورة مورد", ct: ct);
            return BadRequest(new { message = "فشل الحفظ: " + ex.Message });
        }

        return Ok(new { message = $"✅ تم تسجيل الفاتورة {number}", id = inv.SupplierInvoiceId });
    }

    /* ═══════════════ #66 — فاتورة نقل المورد: مولدة من كشف حساب المركبات ═══════════════ */

    public record FromStatementReq(int SupplierId, string? From, string? To);

    [HttpPost("from-vehicle-statement")]
    [Authorize(Policy = "PERM:SUPPLIER.CREATE")]
    public async Task<IActionResult> FromVehicleStatement([FromBody] FromStatementReq req, CancellationToken ct)
    {
        var sup = await _db.Suppliers.AsNoTracking()
            .FirstOrDefaultAsync(s => s.SupplierId == req.SupplierId && !s.IsDeleted, ct);
        if (sup is null) return BadRequest(new { message = "المورد غير موجود" });

        if (!DateTime.TryParse(req.From, out var from) || !DateTime.TryParse(req.To, out var to) || to <= from)
            return BadRequest(new { message = "حدد الفترة من شاشة ملف العربية الأول" });

        var vehicleIds = await _db.Vehicles.AsNoTracking()
            .Where(v => !v.IsDeleted && v.SupplierId == req.SupplierId)
            .Select(v => v.VehicleId).ToListAsync(ct);
        if (vehicleIds.Count == 0)
            return BadRequest(new { message = "مافيش مركبات مسجلة على المورد المالك ده" });

        /* رحلات الفترة اللي نولونها متسجل — الإجمالي لكل رحلة (خصومات السلف بتتحاسب في الكشف والدفعات) */
        var trips = await _db.Trips.AsNoTracking()
            .Where(t => !t.IsDeleted && vehicleIds.Contains(t.VehicleId) &&
                        t.ActualEndAt != null && t.ActualEndAt >= from && t.ActualEndAt < to &&
                        t.FreightAmount > 0)
            .OrderBy(t => t.ActualEndAt)
            .Select(t => new
            {
                t.TripId, t.TripNumber, t.ActualEndAt, t.FreightAmount,
                Plate = t.Vehicle != null ? t.Vehicle.PlateNumber : null
            })
            .ToListAsync(ct);
        if (trips.Count == 0)
            return BadRequest(new { message = "مافيش رحلات منتهية بنولون مسجل في الفترة دي على مركبات المورد" });

        /* الرحلة الواحدة ماتتفوترش مرتين */
        var tripIds = trips.Select(t => t.TripId).ToList();
        var billed = await _db.SupplierInvoiceItems.AsNoTracking()
            .Where(i => i.TripId != null && tripIds.Contains(i.TripId.Value) &&
                        i.SupplierInvoice != null && i.SupplierInvoice.Status != "Cancelled" &&
                        !i.SupplierInvoice.IsDeleted)
            .Select(i => i.TripId!.Value).Distinct().ToListAsync(ct);

        var fresh = trips.Where(t => !billed.Contains(t.TripId)).ToList();
        if (fresh.Count == 0)
            return BadRequest(new { message = "كل رحلات الفترة دي متفوترة بالفعل في فواتير سابقة" });

        /* سطر لكل رحلة — النقل غير خاضع للضريبة (TaxRate = 0) */
        var lines = fresh.Select(t => new LineReq(
            t.TripId, null, null,
            $"نولون رحلة {t.TripNumber} — {t.ActualEndAt:dd/MM/yyyy}" + (string.IsNullOrEmpty(t.Plate) ? "" : $" — {t.Plate}"),
            1, t.FreightAmount!.Value, 0)).ToList();

        int? branchId = null;
        var bClaim = User.Claims.FirstOrDefault(c => c.Type == "branchId")?.Value;
        if (int.TryParse(bClaim, out var bc) && bc > 0) branchId = bc;
        branchId ??= await _db.Branches.AsNoTracking().OrderBy(x => x.BranchId)
                        .Select(x => (int?)x.BranchId).FirstOrDefaultAsync(ct);
        if (branchId is null) return BadRequest(new { message = "مافيش فرع معرّف في النظام" });

        var (sub, tax, built) = Build(lines);
        var number = await _num.NextAsync("SUPPLIER_INVOICE", ct);

        var inv = new SupplierInvoice
        {
            SupplierInvoiceNumber = number,
            BranchId              = branchId.Value,
            SupplierId            = req.SupplierId,
            InvoiceDate           = DateOnly.FromDateTime(DateTime.Today),
            CurrencyCode          = "EGP",
            SubTotal              = sub,
            TaxTotal              = tax,
            GrandTotal            = sub + tax,
            PaidAmount            = 0m,
            Status                = "Draft",
            PaymentStatus         = "Unpaid",
            Notes                 = $"نولون نقل — {fresh.Count} رحلة · فترة {from:dd/MM/yyyy} إلى {to.AddDays(-1):dd/MM/yyyy}",
            IsDeleted             = false,
            CreatedAt             = DateTime.UtcNow,
            CreatedBy             = UserId()
        };

        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            _db.SupplierInvoices.Add(inv);
            await _db.SaveChangesAsync(ct);
            foreach (var l in built)
            {
                l.SupplierInvoiceId = inv.SupplierInvoiceId;
                _db.SupplierInvoiceItems.Add(l);
            }
            await _db.SaveChangesAsync(ct);
            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception ex)
        {
            await _db.Database.RollbackTransactionAsync(ct);
            _log.LogError(ex, "فشل توليد فاتورة نقل المورد");
            return BadRequest(new { message = "فشل إنشاء الفاتورة: " + ex.Message });
        }

        await _audit.LogAsync(FastCom.Server.Services.AuditActions.Create, "SupplierInvoice",
            inv.SupplierInvoiceId.ToString(),
            description: $"فاتورة نقل من كشف المركبات — مورد {sup.NameAr} — {fresh.Count} رحلة", ct: ct);

        return Ok(new { message = $"اتعملت الفاتورة {number} — {fresh.Count} رحلة بإجمالي {sub:N2} ج.م", id = inv.SupplierInvoiceId });
    }

    /* ═══════════════ UPDATE ═══════════════ */

    [HttpPut("{id:long}")]
    [Authorize(Policy = "PERM:SUPPLIER.EDIT")]
    public async Task<IActionResult> Update(long id, [FromBody] UpsertReq req, CancellationToken ct)
    {
        var inv = await _db.SupplierInvoices
            .FirstOrDefaultAsync(x => x.SupplierInvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "الفاتورة غير موجودة" });

        /* 🔴 المعتمدة ما تتعدّلش — الأرقام اتبنت عليها دفعات */
        if (inv.Status != "Draft")
            {
            await _audit.LogAsync(FastCom.Server.Services.AuditActions.Update, "SupplierInvoice", null, description: "تعديل فاتورة مورد", ct: ct);
            return BadRequest(new { message = "لا يمكن تعديل فاتورة مورد غير مسودة — التعديل للمسودات فقط" });
            }

        var err = await ValidateAsync(req, ct, id);
        if (err is not null) return BadRequest(new { message = err });

        var (sub, tax, lines) = Build(req.Lines!);

        /* #109 — ختم التحويل المسجل على الفاتورة يُحفَظ كما هو عند التعديل:
           الدمج يعيد بناء الملاحظات من (نظيفة + حاويات) فبدون إعادة الختم
           كان التعديل سيمحوه. الطول يُعاد فحصه بعد إعادته. */
        var keptStamp = ContainerNotes.ExtractAll(inv.Notes).Stamp;
        var composedNotes = ContainerNotes.Compose(B(req.Notes), req.ContainersText, keptStamp);
        if (composedNotes is { Length: > ContainerNotes.MaxLength })
            return BadRequest(new { message = "النص الكلي للملاحظات والحاويات تجاوز الحد المسموح — اختصر الملاحظات" });

        inv.SupplierRefNumber = B(req.SupplierRefNumber);
        inv.SupplierId        = req.SupplierId;
        inv.BranchId          = req.BranchId;
        inv.InvoiceDate       = ParseDate(req.InvoiceDate) ?? inv.InvoiceDate;
        inv.DueDate           = ParseDate(req.DueDate);
        inv.SubTotal          = sub;
        inv.TaxTotal          = tax;
        inv.GrandTotal        = sub + tax;
        /* #108+#109 — دمج الحاويات اليدوية (وختم التحويل المحفوظ) في الملاحظات */
        inv.Notes             = composedNotes;
        inv.UpdatedAt         = DateTime.UtcNow;
        inv.UpdatedBy         = UserId();

        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            var old = await _db.SupplierInvoiceItems
                .Where(i => i.SupplierInvoiceId == id).ToListAsync(ct);
            _db.SupplierInvoiceItems.RemoveRange(old);

            foreach (var l in lines)
            {
                l.SupplierInvoiceItemId = 0;
                l.SupplierInvoiceId     = id;
                _db.SupplierInvoiceItems.Add(l);
            }

            await _db.SaveChangesAsync(ct);
            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception ex)
        {
            await _db.Database.RollbackTransactionAsync(ct);
            _log.LogError(ex, "فشل تعديل فاتورة مورد {Id}", id);
            return BadRequest(new { message = "فشل الحفظ: " + ex.Message });
        }

        return Ok(new { message = "✅ تم تحديث الفاتورة" });
    }

    /* ═══════════════ APPROVE ═══════════════ */

    [HttpPost("{id:long}/approve")]
    [Authorize(Policy = "PERM:SUPPLIER.EDIT")]
    public async Task<IActionResult> Approve(long id, CancellationToken ct)
    {
        var inv = await _db.SupplierInvoices
            .FirstOrDefaultAsync(x => x.SupplierInvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "الفاتورة غير موجودة" });

        if (inv.Status != "Draft")
            {
            await _audit.LogAsync(FastCom.Server.Services.AuditActions.Approve, "SupplierInvoice", null, description: "اعتماد فاتورة مورد", ct: ct);
            return BadRequest(new { message = "لا يمكن اعتماد فاتورة مورد غير مسودة" });
            }
        if (inv.GrandTotal <= 0)
            return BadRequest(new { message = "الفاتورة فاضية — ضيف بند واحد على الأقل" });

        inv.Status      = "Approved";
        inv.ApprovedAt  = DateTime.UtcNow;
        inv.ApprovedBy  = UserId();
        inv.UpdatedAt   = DateTime.UtcNow;
        inv.UpdatedBy   = UserId();

        await _db.SaveChangesAsync(ct);
        return Ok(new { message = "✅ تم اعتماد الفاتورة" });
    }

    /* ═══════════════ #109 — إلغاء الاعتماد (أدمن فقط، وبلا أي دفعات) ═══════════════ */

    /// <summary>
    /// ‏#109 — إلغاء اعتماد فاتورة مورد: يرجعها «مسودة» ليتمكن الأدمن من
    /// تعديلها ثم إعادة اعتمادها.
    /// 🔴 الشروط تُفرَض هنا كلها مهما أظهرت القائمة الزر أو أخفته:
    /// ‏(1) المستدعي مدير نظام — بنفس آلية النظام القائمة
    /// ‏<c>User.IsInRole("ADMIN")</c> (سابقة `PermissionAuthorization` ومتحكمات
    /// العهد والمصروفات — لا صلاحية جديدة ولا زرع في القاعدة)،
    /// ‏(2) الفاتورة معتمدة، (3) لا مدفوعات إطلاقًا: <c>PaidAmount == 0</c>
    /// ولا أي صف تخصيصات — بأمر المالك: عليها مدفوعات ⇒ لا إلغاء ولا تعديل.
    /// </summary>
    [HttpPost("{id:long}/unapprove")]
    [Authorize(Policy = "PERM:SUPPLIER.EDIT")]
    public async Task<IActionResult> Unapprove(long id, CancellationToken ct)
    {
        if (!User.IsInRole("ADMIN"))
            return BadRequest(new { message = "إلغاء الاعتماد متاح لمدير النظام فقط" });

        var inv = await _db.SupplierInvoices
            .FirstOrDefaultAsync(x => x.SupplierInvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "الفاتورة غير موجودة" });

        if (inv.Status != "Approved")
            return BadRequest(new { message = "الفاتورة ليست معتمدة — لا يمكن إلغاء اعتمادها" });

        if (inv.PaidAmount > 0 ||
            await _db.SupplierInvoiceAllocations.AnyAsync(a => a.SupplierInvoiceId == id, ct))
            return BadRequest(new { message = "لا يمكن إلغاء اعتماد فاتورة عليها مدفوعات" });

        inv.Status      = "Draft";
        inv.ApprovedAt  = null;
        inv.ApprovedBy  = null;
        inv.UpdatedAt   = DateTime.UtcNow;
        inv.UpdatedBy   = UserId();

        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(FastCom.Server.Services.AuditActions.Reopen, "SupplierInvoice",
            id.ToString(), description: "إلغاء اعتماد فاتورة مورد", ct: ct);

        return Ok(new { message = "✅ تم إلغاء اعتماد الفاتورة — رجعت مسودة" });
    }

    /* ═══════════════ #109 — ختم التحويل لفاتورة عميل ═══════════════ */

    public record MarkConvertedReq(long InvoiceId, string? InvoiceNumber);

    /// <summary>
    /// ‏#109 — ختم «محوّلة» على فاتورة المورد بعد حفظ فاتورة العميل التي
    /// وُلدت من تحويلها فعلًا. الختم كتلة ثانية في الملاحظات (بعد كتلة
    /// الحاويات) بنفس آلية #108 — بلا أي تغيير في قاعدة البيانات.
    /// أحدث تحويل يكسب، والختم بنفس رقم فاتورة العميل عملية بلا أثر (idempotent).
    /// </summary>
    [HttpPost("{id:long}/mark-converted")]
    [Authorize(Policy = "PERM:INVOICE.CREATE")]
    public async Task<IActionResult> MarkConverted(long id, [FromBody] MarkConvertedReq req,
        CancellationToken ct)
    {
        var inv = await _db.SupplierInvoices
            .FirstOrDefaultAsync(x => x.SupplierInvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "فاتورة المورد غير موجودة" });

        /* رقم فاتورة العميل يُؤخذ من سجلها نفسه — ما يُرسله العميل لا يُوثق به */
        var custInv = await _db.Invoices.AsNoTracking()
            .FirstOrDefaultAsync(i => i.InvoiceId == req.InvoiceId && !i.IsDeleted, ct);
        if (custInv is null) return BadRequest(new { message = "فاتورة العميل غير موجودة" });

        var parts = ContainerNotes.ExtractAll(inv.Notes);
        if (parts.Stamp is not null && parts.Stamp.InvoiceNumber == custInv.InvoiceNumber)
            return Ok(new { message = "الختم مسجل أصلًا" });

        var stamp = new ContainerNotes.ConversionStamp(
            custInv.InvoiceNumber,
            DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd",
                CultureInfo.InvariantCulture));
        var composed = ContainerNotes.Compose(parts.CleanNotes, parts.ContainersText, stamp);
        if (composed is { Length: > ContainerNotes.MaxLength })
            return BadRequest(new { message = "النص الكلي للملاحظات والحاويات تجاوز الحد المسموح — اختصر الملاحظات" });

        inv.Notes     = composed;
        inv.UpdatedAt = DateTime.UtcNow;
        inv.UpdatedBy = UserId();
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(FastCom.Server.Services.AuditActions.Update, "SupplierInvoice",
            id.ToString(),
            description: $"ختم تحويل فاتورة مورد إلى فاتورة عميل {custInv.InvoiceNumber}", ct: ct);

        return Ok(new { message = $"✅ تم ختم التحويل إلى فاتورة العميل {custInv.InvoiceNumber}" });
    }

    /* ═══════════════ CANCEL ═══════════════ */

    [HttpPost("{id:long}/cancel")]
    [Authorize(Policy = "PERM:SUPPLIER.EDIT")]
    public async Task<IActionResult> Cancel(long id, CancellationToken ct)
    {
        var inv = await _db.SupplierInvoices
            .FirstOrDefaultAsync(x => x.SupplierInvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "الفاتورة غير موجودة" });

        if (inv.Status is "Cancelled")
            {
            await _audit.LogAsync(FastCom.Server.Services.AuditActions.Cancel, "SupplierInvoice", null, description: "إلغاء فاتورة مورد", ct: ct);
            return BadRequest(new { message = "الفاتورة ملغاة أصلًا" });
            }

        /* 🔴 المدفوعة ما تتلغاش — فيه فلوس اتحركت */
        if (inv.PaidAmount > 0)
            return BadRequest(new
            {
                message = $"اتدفع منها {inv.PaidAmount:N2} — ابطل الدفعات الأول"
            });

        inv.Status    = "Cancelled";
        inv.UpdatedAt = DateTime.UtcNow;
        inv.UpdatedBy = UserId();

        await _db.SaveChangesAsync(ct);
        return Ok(new { message = "✅ تم إلغاء الفاتورة" });
    }

    /* ═══════════════ DELETE (ناعم — مسودة بس) ═══════════════ */

    [HttpDelete("{id:long}")]
    [Authorize(Policy = "PERM:SUPPLIER.DELETE")]
    public async Task<IActionResult> Delete(long id, CancellationToken ct)
    {
        var inv = await _db.SupplierInvoices
            .FirstOrDefaultAsync(x => x.SupplierInvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "الفاتورة غير موجودة" });

        if (inv.Status != "Draft")
            {
            await _audit.LogAsync(FastCom.Server.Services.AuditActions.Delete, "SupplierInvoice", null, description: "حذف فاتورة مورد", ct: ct);
            return BadRequest(new { message = "لا يمكن حذف فاتورة مورد غير مسودة — الحذف للمسودات فقط" });
            }

        inv.IsDeleted = true;
        inv.DeletedAt = DateTime.UtcNow;
        inv.DeletedBy = UserId();

        await _db.SaveChangesAsync(ct);
        return Ok(new { message = "✅ تم حذف الفاتورة" });
    }

    /* ═══════════════ helpers ═══════════════ */

    /// <summary>بيحسب البنود — <c>decimal?</c> في الـ schema فبنحط قيمة دايمًا.</summary>
    private static (decimal Sub, decimal Tax, List<SupplierInvoiceItem> Lines) Build(List<LineReq> req)
    {
        decimal sub = 0m, tax = 0m;
        var list = new List<SupplierInvoiceItem>(req.Count);

        foreach (var r in req)
        {
            var lineSub = Math.Round(r.Quantity * r.UnitPrice, 4);
            var lineTax = Math.Round(lineSub * r.TaxRate / 100m, 4);

            sub += lineSub;
            tax += lineTax;

            list.Add(new SupplierInvoiceItem
            {
                TripId        = r.TripId,
                OperationId   = r.OperationId,
                ExpenseTypeId = r.ExpenseTypeId,
                Description   = B(r.Description) ?? "—",
                Quantity      = r.Quantity,
                UnitPrice     = r.UnitPrice,
                TaxRate       = r.TaxRate,
                LineSubtotal  = lineSub,
                LineTax       = lineTax,
                LineTotal     = lineSub + lineTax,
                BookingContainerLineId = r.BookingContainerLineId
            });
        }

        return (sub, tax, list);
    }

    /* #110 — excludeId: عند التعديل تُستثنى الفاتورة الجاري تعديلها من فحص
       ازدواج سطور الضمان حتى تبقى سطورها الخاصة قابلة للحفظ. */
    private async Task<string?> ValidateAsync(UpsertReq r, CancellationToken ct, long? excludeId = null)
    {
        if (r.SupplierId <= 0) return "لازم تختار المورد";
        if (r.BranchId <= 0)   return "لازم تختار الفرع";

        if (!await _db.Suppliers.AnyAsync(s => s.SupplierId == r.SupplierId && !s.IsDeleted, ct))
            return "المورد غير موجود";
        if (!await _db.Branches.AnyAsync(b => b.BranchId == r.BranchId && !b.IsDeleted, ct))
            return "الفرع غير موجود";

        if (r.Lines is null || r.Lines.Count == 0) return "لازم بند واحد على الأقل";

        foreach (var l in r.Lines)
        {
            if (l.Quantity <= 0)  return "الكمية لازم تكون أكبر من صفر";
            if (l.UnitPrice < 0)  return "سعر الوحدة ماينفعش يكون سالب";
            if (l.TaxRate < 0)    return "نسبة الضريبة ماينفعش تكون سالبة";
            if (l.TaxRate > 100)  return "نسبة الضريبة ماينفعش تعدى 100%";
        }

        /* #110 — منع ازدواج فوترة سطر الضمان عند الحفظ نفسه، لا عند الاختيار فقط:
           أي سطر ضمان ظهر على فاتورة مورد أخرى غير محذوفة وغير ملغاة يُرفض —
           بنفس تعريف BilledGuarLines (المسودات محسوبة مفوترة). يعمل خادميًا
           مهما أرسل العميل، ويستثني الفاتورة الجاري تعديلها (excludeId). */
        var guarIds = r.Lines.Where(l => l.BookingContainerLineId is not null)
                             .Select(l => l.BookingContainerLineId!.Value)
                             .Distinct().ToList();
        if (guarIds.Count > 0)
        {
            var conflict = await _db.SupplierInvoiceItems.AsNoTracking()
                .Where(i => i.BookingContainerLineId != null
                            && guarIds.Contains(i.BookingContainerLineId.Value)
                            && !i.SupplierInvoice.IsDeleted
                            && i.SupplierInvoice.Status != "Cancelled"
                            && (excludeId == null || i.SupplierInvoiceId != excludeId.Value))
                .Select(i => new
                {
                    Ref = i.BookingContainerLine!.Booking.BookingReference,
                    Num = i.BookingContainerLine!.Booking.BookingNumber
                })
                .FirstOrDefaultAsync(ct);
            if (conflict is not null)
                return $"سطر ضمان مستخدم من قبل في فاتورة مورد أخرى: حجز {RefOf(conflict.Ref, conflict.Num)}";
        }

        var d = ParseDate(r.DueDate);
        var i = ParseDate(r.InvoiceDate);
        if (d is not null && i is not null && d < i)
            return "تاريخ الاستحقاق قبل تاريخ الفاتورة";

        /* #108 — حد عمود الملاحظات (1000) بعد دمج كتلة الحاويات اليدوية */
        var composed = ContainerNotes.Compose(B(r.Notes), r.ContainersText);
        if (composed is { Length: > ContainerNotes.MaxLength })
            return "النص الكلي للملاحظات والحاويات تجاوز الحد المسموح — اختصر الملاحظات";

        return null;
    }

    /// <summary>Empty → <c>null</c> (الأعمدة nullable).</summary>
    private static string? B(string? s)
    {
        var t = s?.Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }

    private static DateOnly? ParseDate(string? s) =>
        DateOnly.TryParse(s, out var d) ? d : null;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? Iso(DateOnly? d) =>
        d is null ? null : d.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Ar(string s) => s switch
    {
        "Draft"         => "مسودة",
        "Approved"      => "معتمدة",
        "PartiallyPaid" => "مدفوعة جزئيًا",
        "Paid"          => "مدفوعة",
        "Cancelled"     => "ملغاة",
        _               => s
    };

    private int? UserId()
    {
        var v = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return int.TryParse(v, out var id) ? id : null;
    }
}
