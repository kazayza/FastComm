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
/// فواتير العملاء — بتتبنى من بنود إيرادات العمليات.
/// <para>🔴 <c>LineSubtotal / LineTax / LineTotal</c> أعمدة محسوبة في SQL Server — ماتكتبهاش.</para>
/// <para>🔴 <c>PaidAmount / PaymentStatus</c> بيحسبهم <c>trg_PaymentAllocations_InvoiceSync</c>.</para>
/// <para>الحالة: <c>Draft → Approved → Issued → Sent</c> (+ <c>Cancelled</c> / <c>Returned</c>).</para>
/// </summary>
[ApiController]
[Route("api/invoices")]
[Authorize]
public class InvoicesController : ControllerBase
{
    private readonly FastComDbContext _db;
    private readonly INumberingService _numbers;
    private readonly IPermissionService _perms;

    private readonly Services.IAuditService _audit;

    public InvoicesController(FastComDbContext db, INumberingService numbers, IPermissionService perms,
                              Services.IAuditService audit)
    { _db = db; _numbers = numbers; _perms = perms; _audit = audit; }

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

    public record LineIn(long? OperationId, int? ServiceId, long? PriceRuleId, string? Description,
        decimal Quantity, decimal UnitPrice, decimal Discount, int? TaxRateId,
        /* 🔴 بند من مصروف قابل للتحميل — ExpenseId + نسبة الضريبة المباشرة (لو مافيش TaxRateId) */
        long? ExpenseId = null, decimal? TaxRate = null);

    public record InvoiceUpsert(int CustomerId, string? InvoiceDate, string? DueDate,
        string? Notes, List<LineIn>? Items, List<long>? OperationIds,
        /* #108 — أرقام الحاويات اليدوية (اختياري) — تُدمج في الملاحظات عند الحفظ */
        string? ContainersText = null,
        /* بيانات التحويل اليدوية للفاتورة المحوّلة من مورد: نص حر اختياري
           يظهر في الطباعة كما كُتب. في التعديل: الثلاثة null معًا = إبقاء
           المخزن، وقيمة مرسلة (ولو فارغة) = اعتمادها ومسح الفارغ منها. */
        string? ManualEndCustomer = null,
        string? ManualBookingNumber = null,
        string? ManualShippingAgent = null);

    public record CreditNoteRequest(long OriginalInvoiceId, string? ReasonCode,
        string? InvoiceDate, string? Notes, List<LineIn>? Items);

    public record StatusRequest(string? To);

    /// <summary>قنوات الإرسال المسموحة — <c>Email</c> مقفولة لحد ما SMTP يتوصّل.</summary>
    private static readonly string[] Channels = { "WhatsApp", "Portal", "Fax", "Manual" };

    public record SendRequest(string? Channel, string? Recipient, string? AttachmentPath);

    public record ListItem(long InvoiceId, string InvoiceNumber, string DocumentTypeCode,
        string CustomerName, DateOnly InvoiceDate, DateOnly? DueDate, decimal SubTotal,
        decimal TaxTotal, decimal GrandTotal, decimal PaidAmount, decimal Due,
        string Status, string PaymentStatus, int ItemsCount, int OperationsCount);

    /* #102 — += خط سير البند (تحميل/وجهة/تعتيق). ‏`InvoiceItem` مفيهوش أعمدة المسار،
       فالمرجع هو `OperationRevenueItem` المطابق لنفس (العملية + الخدمة). */
    public record LineOut(long InvoiceItemId, long? OperationId, string? OperationNumber,
        int? ServiceId, string Description, decimal Quantity, decimal UnitPrice, decimal Discount,
        int? TaxRateId, decimal TaxRate, decimal LineSubtotal, decimal LineTax, decimal LineTotal,
        long? ExpenseId, string? PortName, string? DestinationName, string? TahteeqName,
        /* #103 — اسم الخدمة نفسه. البيان (Description) بقى متعبّى بخط السير من #95،
           فالطباعة محتاجة اسم الخدمة من مصدر مستقل. */
        string? ServiceName,
        /* #104 — بيانات إيصال المصروف (لبنود المصروفات فقط) — تظهر في نسخة
           «المصروفات والإيصالات» من الطباعة. */
        string? ReceiptTypeName = null, string? ReferenceNumber = null);

    /* #104 — بيانات عملية واحدة لغرض الطباعة: رقم الحجز كما كتبه المستخدم
       وأرقام حاويات العملية. */
    public record OpPrintInfo(long OperationId, string OperationNumber,
        string? BookingReference, List<string> ContainerNumbers);

    public record Detail(long InvoiceId, string InvoiceNumber, string DocumentTypeCode,
        string InvoiceType, int CustomerId, string CustomerName, string? CustomerTaxNumber,
        string? DisplayCustomerName, string? InvoiceDate, string? DueDate, decimal SubTotal, decimal DiscountTotal,
        decimal TaxTotal, decimal GrandTotal, decimal PaidAmount, decimal Due,
        string Status, string PaymentStatus, string? Notes, string? OriginalInvoiceNumber,
        DateTime? IssuedAt, string CurrencyCode,
        /* #102 — أرقام الحجوزات المرتبطة بالفاتورة (عن طريق العمليات) — بتظهر في الطباعة */
        string? BookingNumbers,
        /* #104 — تفاصيل كل عملية للطباعة (رقم الحجز المدخل + الحاويات) */
        List<OpPrintInfo>? OperationInfos = null,
        /* #108 — أرقام الحاويات اليدوية مفصولة من الملاحظات (قائمة أرقام نظيفة) */
        List<string>? ManualContainers = null,
        /* الوكيل الملاحي مشتق من حجوزات عمليات الفاتورة (أسماء مميزة مفصولة)،
           وعند غيابه يُعرض اليدوي من بيانات التحويل */
        string? ShippingAgents = null,
        /* بيانات التحويل اليدوية كما خُزنت (لإعادة تعبئة نموذج التعديل) */
        string? ManualEndCustomer = null,
        string? ManualBookingNumber = null,
        string? ManualShippingAgent = null);

    public record OpRef(long OperationId, string OperationNumber, string CustomerName,
        decimal RevenueNet, string? InvoiceNumber,
        /* #104 — رقم الحجز كما كتبه المستخدم (ويسقط لكود النظام عند خلوّه)،
           العميل النهائي، الإجمالي القابل للفوترة، وعلامة الفوترة الجزئية */
        string? BookingReference = null, string? EndCustomerName = null,
        decimal BillableRevenue = 0, bool IsPartiallyInvoiced = false);

    public record InvOpt(long InvoiceId, string InvoiceNumber, decimal GrandTotal,
        decimal PaidAmount, decimal Due);

    public record OpLine(long? OperationId, string? OperationNumber, int? ServiceId,
        long? PriceRuleId, string Description, decimal Quantity, decimal UnitPrice,
        decimal Discount, int? TaxRateId);

    public record AllocOut(long PaymentId, string PaymentNumber, decimal AllocatedAmount,
        decimal SettlementDiscountAmount, string? SettlementDiscountReason);

    // ═══════════════ LIST ═══════════════

    [HttpGet]
    [Authorize(Policy = "PERM:INVOICE.VIEW")]
    public async Task<IActionResult> List(string? status, string? payStatus, int? customerId,
        string? docType, string? q, int take = 300, CancellationToken ct = default)
    {
        if (take <= 0 || take > 1000) take = 300;

        var query = _db.Invoices.AsNoTracking().Where(i => !i.IsDeleted);

        if (!string.IsNullOrWhiteSpace(status))   query = query.Where(i => i.Status == status);
        /* فلتر حالة السداد يُطبَّق بعد الاشتقاق من المبالغ أدناه، لا على الحالة المخزنة */
        if (customerId is not null)               query = query.Where(i => i.CustomerId == customerId);
        if (!string.IsNullOrWhiteSpace(docType))  query = query.Where(i => i.DocumentTypeCode == docType);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var s = q.Trim();
            query = query.Where(i => i.InvoiceNumber.Contains(s) || i.Customer.NameAr.Contains(s));
        }

        var raw = await query
            .OrderByDescending(i => i.InvoiceId)
            .Take(take)
            .Select(i => new
            {
                i.InvoiceId, i.InvoiceNumber, i.DocumentTypeCode,
                CustomerName = i.Customer.NameAr,
                i.InvoiceDate, i.DueDate, i.SubTotal, i.TaxTotal, i.GrandTotal, i.PaidAmount,
                i.Status,
                ItemsCount = _db.InvoiceItems.Count(x => x.InvoiceId == i.InvoiceId),
                OperationsCount = _db.InvoiceOperations.Count(x => x.InvoiceId == i.InvoiceId)
            })
            .ToListAsync(ct);

        /* حالة السداد والمتبقي مشتقان من المبالغ (شاملًا الضريبة) لا من
           الحالة المخزنة — فقد تتقادم وتُظهر «مدفوع» مع متبقٍّ قائم. */
        var rows = raw.Select(i => new ListItem(
            i.InvoiceId, i.InvoiceNumber, i.DocumentTypeCode, i.CustomerName,
            i.InvoiceDate, i.DueDate, i.SubTotal, i.TaxTotal,
            InvoiceMath.Total(i.SubTotal, i.TaxTotal, i.GrandTotal), i.PaidAmount,
            InvoiceMath.Remaining(i.SubTotal, i.TaxTotal, i.GrandTotal, i.PaidAmount),
            i.Status,
            InvoiceMath.PaymentStatus(i.SubTotal, i.TaxTotal, i.GrandTotal, i.PaidAmount),
            i.ItemsCount, i.OperationsCount)).ToList();

        if (!string.IsNullOrWhiteSpace(payStatus))
            rows = rows.Where(r => r.PaymentStatus == payStatus).ToList();

        return Ok(rows);
    }

    // ═══════════════ GET ONE ═══════════════

    [HttpGet("{id:long}")]
    [Authorize(Policy = "PERM:INVOICE.VIEW")]
    public async Task<IActionResult> Get(long id, CancellationToken ct)
    {
        var i = await _db.Invoices.AsNoTracking()
            .FirstOrDefaultAsync(x => x.InvoiceId == id && !x.IsDeleted, ct);
        if (i is null) return NotFound(new { message = "الفاتورة مش موجودة" });

        var cust = await _db.Customers.AsNoTracking()
            .Where(c => c.CustomerId == i.CustomerId)
            .Select(c => new { c.NameAr, c.TaxNumber })
            .FirstOrDefaultAsync(ct);

        var items = (await _db.InvoiceItems.AsNoTracking()
            .Where(x => x.InvoiceId == id)
            .OrderBy(x => x.InvoiceItemId)
            .Select(x => new LineOut(x.InvoiceItemId, x.OperationId,
                x.Operation != null ? x.Operation.OperationNumber : null,
                x.ServiceId, x.Description, x.Quantity, x.UnitPrice, x.Discount,
                x.TaxRateId, x.TaxRate,
                x.LineSubtotal ?? 0, x.LineTax ?? 0, x.LineTotal ?? 0, x.ExpenseId,
                null, null, null,
                x.Service != null ? x.Service.NameAr : null,
                /* #104 — بيانات الإيصال تُملأ لاحقًا من المصروفات (استعلام مستقل) */
                null, null))
            .ToListAsync(ct));

        /* #102 — خط سير كل بند: من `OperationRevenueItems` بتاعة العمليات المرتبطة.
           المطابقة على (العملية + الخدمة). بنجيبها في استعلام واحد مستقل عشان
           EF ما يترجمش subquery جوه Select الرئيسي. */
        var routeOpIds = items.Where(x => x.OperationId is not null)
                              .Select(x => x.OperationId!.Value).Distinct().ToList();
        if (routeOpIds.Count > 0)
        {
            var routeRows = await _db.OperationRevenueItems.AsNoTracking()
                .Where(r => routeOpIds.Contains(r.OperationId))
                .OrderBy(r => r.OperationRevenueItemId)
                .Select(r => new
                {
                    r.OperationId,
                    r.ServiceId,
                    PortName = r.Port != null ? r.Port.NameAr : null,
                    DestName = r.Destination != null ? r.Destination.NameAr : null,
                    TahName  = r.TahteeqPort != null ? r.TahteeqPort.NameAr : null
                })
                .ToListAsync(ct);

            var routeMap = new Dictionary<(long, int), (string?, string?, string?)>();
            foreach (var r in routeRows)
            {
                var key = (r.OperationId, r.ServiceId);
                if (!routeMap.ContainsKey(key)) routeMap[key] = (r.PortName, r.DestName, r.TahName);
            }

            items = items.Select(x =>
                x.OperationId is long oid && x.ServiceId is int sid && routeMap.TryGetValue((oid, sid), out var rt)
                    ? x with { PortName = rt.Item1, DestinationName = rt.Item2, TahteeqName = rt.Item3 }
                    : x).ToList();
        }

        var ops = await _db.InvoiceOperations.AsNoTracking()
            .Where(x => x.InvoiceId == id)
            .Select(x => new { x.OperationId, x.Operation.OperationNumber })
            .ToListAsync(ct);

        string? originalNo = null;
        if (i.OriginalInvoiceId is not null)
            originalNo = await _db.Invoices.AsNoTracking()
                .Where(o => o.InvoiceId == i.OriginalInvoiceId)
                .Select(o => o.InvoiceNumber).FirstOrDefaultAsync(ct);

        // End-customer name for display (free-text or linked customer on first operation's booking); accounting stays on CustomerId.
        string? displayCustomerName = null;
        var invOpIds = ops.Select(o => o.OperationId).ToList();
        if (invOpIds.Count > 0)
        {
            displayCustomerName = await (
                from o in _db.Operations.AsNoTracking()
                join b in _db.Bookings.AsNoTracking() on o.BookingId equals b.BookingId
                where invOpIds.Contains(o.OperationId)
                orderby o.OperationId
                select b.EndCustomerName ?? (b.EndCustomerId != null
                    ? _db.Customers.Where(c => c.CustomerId == b.EndCustomerId).Select(c => c.NameAr).FirstOrDefault()
                    : null)
            ).FirstOrDefaultAsync(x => x != null, ct);
        }
        /* بيانات التحويل اليدوية (فاتورة محوّلة بلا عملية): تملأ الفراغ فقط،
           والمشتق من حجوزات العمليات يغلب دائمًا فلا تتغير فاتورة قائمة */
        var storedParts = ContainerNotes.ExtractAll(i.Notes);
        var manualInfo = storedParts.Info;
        displayCustomerName ??= manualInfo?.EndCustomer;
        displayCustomerName ??= cust?.NameAr ?? "—";

        /* #102 — أرقام الحجوزات: الفاتورة ← عمليات ← حجز. ‏Distinct لأن أكتر من
           عملية ممكن تكون على نفس الحجز.
           #104 — يُعرض رقم الحجز كما كتبه المستخدم (BookingReference)، وعند
           خلوّه يسقط احتياطيًا إلى كود الحجز الداخلي للنظام. */
        string? bookingNumbers = null;
        string? shippingAgents = null;
        List<OpPrintInfo> opInfos = new();
        if (invOpIds.Count > 0)
        {
            var bkRows = await _db.Operations.AsNoTracking()
                .Where(o => invOpIds.Contains(o.OperationId) && o.BookingId != null)
                .Select(o => new
                {
                    o.OperationId,
                    o.OperationNumber,
                    BookingId = o.BookingId!.Value,
                    o.Booking!.BookingReference,
                    o.Booking.BookingNumber,
                    AgentName = o.Booking.ShippingAgent != null
                        ? o.Booking.ShippingAgent.NameAr : null
                })
                .ToListAsync(ct);

            var agentList = bkRows.Select(x => x.AgentName?.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct().OrderBy(x => x).ToList();
            if (agentList.Count > 0) shippingAgents = string.Join(" · ", agentList);

            string RefOf(string? reference, string number) =>
                string.IsNullOrWhiteSpace(reference) ? number : reference.Trim();

            var bkList = bkRows.Select(x => RefOf(x.BookingReference, x.BookingNumber))
                               .Distinct().OrderBy(x => x).ToList();
            if (bkList.Count > 0) bookingNumbers = string.Join(" · ", bkList);

            /* أرقام حاويات كل عملية تُشتق من تفاصيل الحاويات الفعلية في حجز
               العملية مباشرة، لا من نسخة العملية المنسوخة وقت إنشائها — فما
               أُضيف إلى الحجز بعد إنشاء العملية يظهر في الفاتورة، وسطر
               «2 حاوية» يعطي رقميه الفعليين كليهما. الرقم من سجل الحاوية إن
               وُجد، وإلا من نص الحاوية في تفصيلة الحجز. */
            var bookingIds = bkRows.Select(x => x.BookingId).Distinct().ToList();
            var detailRows = await _db.BookingContainerDetails.AsNoTracking()
                .Where(d => bookingIds.Contains(d.BookingContainerLine.BookingId))
                .OrderBy(d => d.BookingContainerLine.LineNo)
                .ThenBy(d => d.BookingContainerDetailId)
                .Select(d => new
                {
                    BookingId = d.BookingContainerLine.BookingId,
                    Number = d.Container != null ? d.Container.ContainerNumber
                           : d.ContainerNumberText
                })
                .ToListAsync(ct);

            var byBooking = detailRows.Where(c => !string.IsNullOrWhiteSpace(c.Number))
                .GroupBy(c => c.BookingId)
                .ToDictionary(g => g.Key,
                              g => g.Select(c => c.Number!.Trim()).Distinct().ToList());

            var contMap = bkRows
                .Where(x => byBooking.ContainsKey(x.BookingId))
                .ToDictionary(x => x.OperationId, x => byBooking[x.BookingId]);

            /* عملية بلا حجز (أو حجز بلا تفاصيل): تُقرأ حاوياتها من نسخة
               العملية نفسها حتى لا يختفي ما كان ظاهرًا. */
            var fallbackOpIds = invOpIds.Where(id => !contMap.ContainsKey(id)).ToList();
            if (fallbackOpIds.Count > 0)
            {
                var ocRows = await _db.OperationContainers.AsNoTracking()
                    .Where(oc => fallbackOpIds.Contains(oc.OperationId))
                    .OrderBy(oc => oc.MovementSequence).ThenBy(oc => oc.OperationContainerId)
                    .Select(oc => new
                    {
                        oc.OperationId,
                        Number = oc.Container != null ? oc.Container.ContainerNumber
                               : oc.BookingContainerDetail != null ? oc.BookingContainerDetail.ContainerNumberText
                               : null
                    })
                    .ToListAsync(ct);
                foreach (var g in ocRows.Where(c => !string.IsNullOrWhiteSpace(c.Number))
                             .GroupBy(c => c.OperationId))
                    contMap[g.Key] = g.Select(c => c.Number!.Trim()).Distinct().ToList();
            }

            var refMap = bkRows.ToDictionary(x => x.OperationId,
                                             x => RefOf(x.BookingReference, x.BookingNumber));
            opInfos = ops.OrderBy(x => x.OperationId)
                .Select(x => new OpPrintInfo(x.OperationId, x.OperationNumber,
                    refMap.TryGetValue(x.OperationId, out var bref) ? bref : null,
                    contMap.TryGetValue(x.OperationId, out var nums) ? nums : new List<string>()))
                .ToList();
        }

        /* #104 — بيانات إيصال كل بند مصروف: نوع الإيصال ورقمه المرجعي من
           المصروف الأصلي، باستعلام مستقل كما في إثراء خط السير أعلاه. */
        var expIds = items.Where(x => x.ExpenseId is not null)
                          .Select(x => x.ExpenseId!.Value).Distinct().ToList();
        if (expIds.Count > 0)
        {
            var expRows = await _db.Expenses.AsNoTracking()
                .Where(e => expIds.Contains(e.ExpenseId))
                .Select(e => new
                {
                    e.ExpenseId,
                    ReceiptTypeName = e.ReceiptType != null ? e.ReceiptType.NameAr : null,
                    e.ReferenceNumber
                })
                .ToListAsync(ct);
            var expMap = expRows.ToDictionary(e => e.ExpenseId);
            items = items.Select(x =>
                x.ExpenseId is long eid && expMap.TryGetValue(eid, out var er)
                    ? x with { ReceiptTypeName = er.ReceiptTypeName, ReferenceNumber = er.ReferenceNumber }
                    : x).ToList();
        }

        /* #108 — فصل الحاويات اليدوية من الملاحظات: العميل يستلم ملاحظات نظيفة
           والأرقام قائمة مستقلة للطباعة والتفاصيل ونموذج التعديل */
        var cleanNotes = storedParts.CleanNotes;
        var manualContainers = ContainerNotes.SplitNumbers(storedParts.ContainersText);
        bookingNumbers ??= manualInfo?.BookingNumber;
        shippingAgents ??= manualInfo?.ShippingAgent;

        var detail = new Detail(i.InvoiceId, i.InvoiceNumber, i.DocumentTypeCode, i.InvoiceType,
            i.CustomerId, cust?.NameAr ?? "—", cust?.TaxNumber,
            displayCustomerName,
            Iso(i.InvoiceDate), IsoN(i.DueDate), i.SubTotal, i.DiscountTotal, i.TaxTotal,
            InvoiceMath.Total(i.SubTotal, i.TaxTotal, i.GrandTotal), i.PaidAmount,
            InvoiceMath.Remaining(i.SubTotal, i.TaxTotal, i.GrandTotal, i.PaidAmount),
            i.Status,
            InvoiceMath.PaymentStatus(i.SubTotal, i.TaxTotal, i.GrandTotal, i.PaidAmount),
            cleanNotes, originalNo, i.IssuedAt, i.CurrencyCode,
            bookingNumbers, opInfos,
            ManualContainers: manualContainers.Count > 0 ? manualContainers : null,
            ShippingAgents: shippingAgents,
            ManualEndCustomer: manualInfo?.EndCustomer,
            ManualBookingNumber: manualInfo?.BookingNumber,
            ManualShippingAgent: manualInfo?.ShippingAgent);

        return Ok(new
        {
            Invoice    = detail,
            Items      = items,
            Operations = ops.Select(o => new { o.OperationId, o.OperationNumber }),
            Allocations = await _db.PaymentAllocations.AsNoTracking()
                .Where(a => a.InvoiceId == id)
                .Select(a => new AllocOut(a.PaymentId, a.Payment.PaymentNumber, a.AllocatedAmount,
                    a.SettlementDiscountAmount, a.SettlementDiscountReason))
                .ToListAsync(ct)
        });
    }

    // ═══════════════ عمليات قابلة للفوترة ═══════════════

    /// <summary>عمليات العميل اللي ليها بنود إيرادات — مع رقم الفاتورة لو اتفوترت.
    /// #104 — تُستبعد العملية المفوترة بالكامل (مرتبطة بفاتورة قائمة ولا يتبقى لها
    /// مصروف محمّل غير مفوتر)، وتُوسم المفوترة جزئيًا، ويُرفق رقم الحجز كما كتبه
    /// المستخدم والعميل النهائي والإجمالي القابل للفوترة.</summary>
    [HttpGet("billable-operations")]
    [Authorize(Policy = "PERM:INVOICE.VIEW")]
    public async Task<IActionResult> BillableOperations(int customerId, CancellationToken ct)
    {
        if (customerId <= 0) return BadRequest(new { message = "اختار العميل" });

        var rows = await _db.Operations.AsNoTracking()
            .Where(o => !o.IsDeleted && o.CustomerId == customerId &&
                        o.Status != "Cancelled" && o.Status != "Pending")
            .OrderByDescending(o => o.OperationId)
            .Take(200)
            .Select(o => new
            {
                o.OperationId, o.OperationNumber,
                CustomerName = o.Customer.NameAr,
                o.RevenueNet, o.BillableRevenue, o.BookingId,
                InvoiceNumber = _db.InvoiceOperations
                    .Where(io => io.OperationId == o.OperationId && !io.Invoice.IsDeleted &&
                                 io.Invoice.Status != "Cancelled")
                    .Select(io => io.Invoice.InvoiceNumber)
                    .FirstOrDefault()
            })
            .ToListAsync(ct);

        var opIds = rows.Select(r => r.OperationId).ToList();
        if (opIds.Count == 0) return Ok(new List<OpRef>());

        /* رقم الحجز المدخل والعميل النهائي لكل حجز — بنفس نمط بناء اسم العرض في Get */
        var bookingIds = rows.Where(r => r.BookingId != null)
                             .Select(r => r.BookingId!.Value).Distinct().ToList();
        var bookingMap = new Dictionary<long, (string? Reference, string Number, string? EndName)>();
        if (bookingIds.Count > 0)
        {
            var bk = await _db.Bookings.AsNoTracking()
                .Where(b => bookingIds.Contains(b.BookingId))
                .Select(b => new
                {
                    b.BookingId, b.BookingReference, b.BookingNumber,
                    EndName = b.EndCustomerName ?? (b.EndCustomerId != null
                        ? _db.Customers.Where(c => c.CustomerId == b.EndCustomerId)
                                       .Select(c => c.NameAr).FirstOrDefault()
                        : null)
                })
                .ToListAsync(ct);
            bookingMap = bk.ToDictionary(b => (long)b.BookingId,
                                         b => (b.BookingReference, b.BookingNumber, b.EndName));
        }

        /* المصروفات المحمّلة لكل عملية وما فُوتر منها فعلًا — لتحديد الكاملة والجزئية */
        var billableExps = await _db.Expenses.AsNoTracking()
            .Where(e => e.OperationId != null && opIds.Contains(e.OperationId.Value) &&
                        !e.IsDeleted && e.Status != "Cancelled" && e.BillableAmount != null)
            .Select(e => new { e.ExpenseId, OperationId = e.OperationId!.Value })
            .ToListAsync(ct);

        var billedExpIds = new HashSet<long>();
        if (billableExps.Count > 0)
        {
            var expIdList = billableExps.Select(e => e.ExpenseId).ToList();
            billedExpIds = (await _db.InvoiceItems.AsNoTracking()
                .Where(i => i.ExpenseId != null && expIdList.Contains(i.ExpenseId.Value) &&
                            !i.Invoice.IsDeleted && i.Invoice.Status != "Cancelled")
                .Select(i => i.ExpenseId!.Value)
                .Distinct().ToListAsync(ct)).ToHashSet();
        }

        var unbilledByOp = billableExps.Where(e => !billedExpIds.Contains(e.ExpenseId))
                                       .GroupBy(e => e.OperationId)
                                       .ToDictionary(g => g.Key, g => g.Count());
        var billedByOp = billableExps.Where(e => billedExpIds.Contains(e.ExpenseId))
                                      .GroupBy(e => e.OperationId)
                                      .ToDictionary(g => g.Key, g => g.Count());

        var result = new List<OpRef>();
        foreach (var r in rows)
        {
            var unbilled = unbilledByOp.TryGetValue(r.OperationId, out var u) ? u : 0;
            var billed = billedByOp.TryGetValue(r.OperationId, out var b) ? b : 0;

            /* مفوترة بالكامل: مرتبطة بفاتورة قائمة (حارس ValidateAsync يمنع
               إعادة فوترتها) ولا يتبقى لها أي مصروف محمّل غير مفوتر */
            var fullyInvoiced = r.InvoiceNumber != null && unbilled == 0;
            if (fullyInvoiced) continue;

            var partial = r.InvoiceNumber != null || billed > 0;

            string? bookingRef = null;
            string? endName = null;
            if (r.BookingId is long bid && bookingMap.TryGetValue(bid, out var bkInfo))
            {
                bookingRef = string.IsNullOrWhiteSpace(bkInfo.Reference)
                    ? bkInfo.Number : bkInfo.Reference.Trim();
                endName = bkInfo.EndName;
            }

            result.Add(new OpRef(r.OperationId, r.OperationNumber, r.CustomerName,
                r.RevenueNet, r.InvoiceNumber, bookingRef, endName,
                r.BillableRevenue, partial));
        }

        return Ok(result.Where(r => r.RevenueNet > 0 || r.InvoiceNumber != null ||
                                    r.IsPartiallyInvoiced));
    }

    /// <summary>بنود إيرادات عملية — عشان نملا سطور الفاتورة منها.</summary>
    [HttpGet("operations/{opId:long}/lines")]
    [Authorize(Policy = "PERM:INVOICE.VIEW")]
    public async Task<IActionResult> OperationLines(long opId, CancellationToken ct)
    {
        var rows = await _db.OperationRevenueItems.AsNoTracking()
            .Where(r => r.OperationId == opId)
            .OrderBy(r => r.OperationRevenueItemId)
            .Select(r => new OpLine(r.OperationId, r.Operation.OperationNumber, r.ServiceId,
                r.PriceRuleId, r.Description ?? r.Service.NameAr,
                r.Quantity, r.UnitPrice, r.Discount, r.TaxRateId))
            .ToListAsync(ct);

        return Ok(rows);
    }

    /// <summary>عملاء للفوترة — بصلاحية الفواتير (مش CUSTOMER.VIEW).</summary>
    [HttpGet("customers")]
    [Authorize(Policy = "PERM:INVOICE.VIEW")]
    public async Task<IActionResult> Customers(CancellationToken ct) =>
        Ok(await _db.Customers.AsNoTracking()
            .Where(c => !c.IsDeleted && c.IsActive)
            .OrderBy(c => c.NameAr)
            .Select(c => new CustOpt(c.CustomerId, c.NameAr, c.CustomerCode, c.PaymentTermId))
            .ToListAsync(ct));

    public record CustOpt(int Id, string Label, string Code, int? PaymentTermId);

    /// <summary>الخدمات — للسطور اليدوية.</summary>
    [HttpGet("services")]
    [Authorize(Policy = "PERM:INVOICE.VIEW")]
    public async Task<IActionResult> Services(CancellationToken ct) =>
        Ok(await _db.Services.AsNoTracking()
            .OrderBy(s => s.ServiceCode)
            .Select(s => new SvcOpt(s.ServiceId, s.NameAr, s.Unit, s.TaxRateId))
            .ToListAsync(ct));

    public record SvcOpt(int Id, string Label, string Unit, int? TaxRateId);

    /// <summary>نسب الضريبة — بنسخ منها الـ Snapshot على السطر.</summary>
    [HttpGet("tax-rates")]
    [Authorize(Policy = "PERM:INVOICE.VIEW")]
    public async Task<IActionResult> TaxRates(CancellationToken ct) =>
        Ok(await _db.TaxRates.AsNoTracking()
            .Where(t => t.IsActive)
            .OrderBy(t => t.TaxRateId)
            .Select(t => new TxOpt(t.TaxRateId, t.Code + " — " + t.Rate.ToString("0.##") + "%", t.Rate))
            .ToListAsync(ct));

    public record TxOpt(int Id, string Label, decimal Rate);

    /// <summary>فواتير العميل المفتوحة — بتظهر في شاشة التحصيل.</summary>
    [HttpGet("open")]
    [Authorize(Policy = "PERM:INVOICE.VIEW")]
    public async Task<IActionResult> Open(int customerId, CancellationToken ct)
    {
        if (customerId <= 0) return BadRequest(new { message = "اختار العميل" });

        var raw = await _db.Invoices.AsNoTracking()
            .Where(i => !i.IsDeleted && i.CustomerId == customerId &&
                        i.Status != "Cancelled" && i.Status != "Draft")
            .OrderBy(i => i.InvoiceDate).ThenBy(i => i.InvoiceId)
            .Select(i => new { i.InvoiceId, i.InvoiceNumber, i.SubTotal, i.TaxTotal, i.GrandTotal, i.PaidAmount })
            .ToListAsync(ct);

        var rows = raw
            .Select(i => new InvOpt(i.InvoiceId, i.InvoiceNumber,
                InvoiceMath.Total(i.SubTotal, i.TaxTotal, i.GrandTotal), i.PaidAmount,
                InvoiceMath.Remaining(i.SubTotal, i.TaxTotal, i.GrandTotal, i.PaidAmount)))
            .Where(r => r.Due > 0)
            .ToList();

        return Ok(rows);
    }

    // ═══════════════ CREATE ═══════════════

    [HttpPost]
    [Authorize(Policy = "PERM:INVOICE.CREATE")]
    public async Task<IActionResult> Create([FromBody] InvoiceUpsert req, CancellationToken ct)
    {
        var err = await ValidateAsync(req, isCredit: false, excludeInvoiceId: null, ct);
        if (err is not null) return BadRequest(new { message = err });

        var branchId = await ResolveBranchIdAsync(ct);
        if (branchId is null) return BadRequest(new { message = "مافيش فرع معرّف في النظام" });

        var cust = await _db.Customers.AsNoTracking()
            .FirstAsync(c => c.CustomerId == req.CustomerId, ct);

        var invDate = D(req.InvoiceDate);
        var due = Dn(req.DueDate) ?? await DefaultDueDateAsync(cust.PaymentTermId, invDate, ct);

        var inv = new Invoice
        {
            InvoiceNumber    = await _numbers.NextAsync("INVOICE", ct),
            BranchId         = branchId.Value,
            CustomerId       = req.CustomerId,
            InvoiceDate      = invDate,
            DueDate          = due,
            DocumentTypeCode = "Invoice",
            // 🔴 InvoiceType العمود الوحيد NOT NULL **من غير DEFAULT** في Invoices،
            //    وكان بيتحط بعد أول SaveChanges → SQL Error 515 (NULL).
            //    بنحط NonTax مبدئيًا وبنعدّله بعد ما البنود تتحسب.
            InvoiceType      = "NonTax",
            Status           = "Draft",
            PaymentStatus    = "Unpaid",
            CurrencyCode     = "EGP",
            /* #108 — دمج الحاويات اليدوية في الملاحظات (الطول مُتحقق منه في ValidateAsync) */
            Notes            = ContainerNotes.Compose(B(req.Notes), req.ContainersText,
                                   null, InfoOf(req)),
            CreatedBy        = CurrentUserId()
        };
        // 🔴 Atomicity: الفاتورة + البنود + الربط بالعمليات في معاملة واحدة
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            _db.Invoices.Add(inv);
            await _db.SaveChangesAsync(ct);

            var rates = await RatesAsync(req.Items!, ct);
            AddLines(inv, req.Items!, rates);
            await AddOperationLinksAsync(inv, req, ct);
            RecalcTotals(inv, req.Items!, rates);
            inv.InvoiceType = inv.TaxTotal > 0 ? "Tax" : "NonTax";
            inv.UpdatedAt   = DateTime.UtcNow;
            inv.UpdatedBy   = CurrentUserId();
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);

            var warning = await CreditLimitWarningAsync(cust, inv.GrandTotal, ct);

            return Ok(new { id = inv.InvoiceId, number = inv.InvoiceNumber,
                message = warning is null
                    ? $"✅ تم حفظ الفاتورة برقم {inv.InvoiceNumber}"
                    : $"✅ تم حفظ الفاتورة برقم {inv.InvoiceNumber} — {warning}" });
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }
    }

    /// <summary>
    /// تنبيه حد الائتمان عند إنشاء فاتورة: لا يمنع الحفظ، لكنه يجعل تجاوز
    /// العميل حدّه مرئيًا في رسالة الحفظ نفسها بدل حدٍّ مخزن بلا أي أثر.
    /// الفاتورة الجديدة مسودة فلا تدخل في مجموع المفتوح — تُضاف قيمتها يدويًا.
    /// </summary>
    private async Task<string?> CreditLimitWarningAsync(Customer cust, decimal newInvoiceTotal,
        CancellationToken ct)
    {
        if (cust.CreditLimit <= 0) return null;

        var open = await _db.Invoices.AsNoTracking()
            .Where(i => i.CustomerId == cust.CustomerId && !i.IsDeleted
                        && i.Status != "Draft" && i.Status != "Cancelled")
            .SumAsync(i => (decimal?)(i.GrandTotal - i.PaidAmount), ct) ?? 0m;

        /* #106 — الرصيد الافتتاحي يدخل المستحق بنفس أساس التوزيعات */
        var exposure = open + cust.OpeningBalance + newInvoiceTotal;
        if (exposure <= cust.CreditLimit) return null;

        return $"تنبيه: العميل «{cust.NameAr}» تجاوز حد الائتمان — الحد {cust.CreditLimit:N0} ج.م والمستحق بعد هذه الفاتورة {exposure:N0} ج.م";
    }

    // ═══════════════ UPDATE ═══════════════

    [HttpPut("{id:long}")]
    [Authorize(Policy = "PERM:INVOICE.EDIT")]
    public async Task<IActionResult> Update(long id, [FromBody] InvoiceUpsert req, CancellationToken ct)
    {
        var inv = await _db.Invoices.FirstOrDefaultAsync(x => x.InvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "الفاتورة مش موجودة" });

        /* #109 — `ContainersText == null` في طلب التعديل معناها «اترك كتلة
           الحاويات المخزنة كما هي»: حقل الحاويات لا يظهر في نموذج التعديل
           إلا للفاتورة المحوّلة أو الحاملة لحاويات أصلًا، فغيابه من الطلب
           ليس مسحًا. تُستكمل القيمة الفعلية من المخزن قبل التحقق والدمج —
           أما سلسلة فارغة صريحة فتعني مسح الكتلة كما في #108. */
        var stored = ContainerNotes.ExtractAll(inv.Notes);
        var effective = req;
        if (effective.ContainersText is null)
            effective = effective with { ContainersText = stored.ContainersText };
        if (effective.ManualEndCustomer is null
            && effective.ManualBookingNumber is null
            && effective.ManualShippingAgent is null
            && stored.Info is not null)
            effective = effective with
            {
                ManualEndCustomer   = stored.Info.EndCustomer,
                ManualBookingNumber = stored.Info.BookingNumber,
                ManualShippingAgent = stored.Info.ShippingAgent
            };

        var err = await ValidateAsync(effective, isCredit: false, excludeInvoiceId: id, ct);
        if (err is not null) return BadRequest(new { message = err });

        if (inv.Status is not ("Draft" or "Approved"))
            return BadRequest(new { message = "الفاتورة اتصدرت — مافيش تعديل" });
        if (await _db.PaymentAllocations.AnyAsync(a => a.InvoiceId == id, ct))
            return BadRequest(new { message = "في دفعات متربطة بالفاتورة — الغِ الدفعات الأول" });

        // 🔴 Atomicity: تعديل الفاتورة كامل (حذف البنود القديمة + بناء الجديدة) في معاملة واحدة
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            var old = await _db.InvoiceItems.Where(x => x.InvoiceId == id).ToListAsync(ct);
            _db.InvoiceItems.RemoveRange(old);
            var oldOps = await _db.InvoiceOperations.Where(x => x.InvoiceId == id).ToListAsync(ct);
            _db.InvoiceOperations.RemoveRange(oldOps);
            await _db.SaveChangesAsync(ct);

            inv.CustomerId  = req.CustomerId;
            inv.InvoiceDate = D(req.InvoiceDate);
            inv.DueDate     = Dn(req.DueDate) ?? inv.DueDate;
            /* #108+#109 — دمج الحاويات اليدوية في الملاحظات بالقيمة الفعلية
               (المُرسلة أو المحفوظة من المخزن — الطول مُتحقق منه في ValidateAsync) */
            inv.Notes       = ContainerNotes.Compose(B(effective.Notes), effective.ContainersText,
                                  null, InfoOf(effective));

            var rates = await RatesAsync(req.Items!, ct);
            AddLines(inv, req.Items!, rates);
            await AddOperationLinksAsync(inv, req, ct);
            RecalcTotals(inv, req.Items!, rates);
            inv.InvoiceType = inv.TaxTotal > 0 ? "Tax" : "NonTax";
            inv.UpdatedAt   = DateTime.UtcNow;
            inv.UpdatedBy   = CurrentUserId();
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);

            return Ok(new { message = "✅ تم تعديل الفاتورة" });
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }
    }

    // ═══════════════ مصروفات قابلة للتحميل على الفاتورة ═══════════════

    public record BillableExpense(long ExpenseId, string ExpenseNumber, DateTime ExpenseDate,
        string ExpenseTypeName, string? Description, decimal ActualAmount,
        decimal BillableAmount, decimal BillableTaxRate,
        string? ReceiptTypeName = null, string? ReferenceNumber = null);

    public record AddExpensesRequest(List<long> ExpenseIds);

    /// <summary>مصروفات العملية اللي قيمتها المحمّلة على العميل معبّاة (BillableAmount) ومش متفوترة لسه.</summary>
    [HttpGet("billable-expenses")]
    [Authorize(Policy = "PERM:INVOICE.VIEW")]
    public async Task<IActionResult> BillableExpenses(
        [FromQuery] long operationId, CancellationToken ct = default)
    {
        // البند المرتبط بمصروف على فاتورة ملغية مش بيمنع إعادة التحميل
        var billed = _db.InvoiceItems
            .Where(i => i.ExpenseId != null && i.Invoice.Status != "Cancelled")
            .Select(i => i.ExpenseId!.Value);

        return Ok(await _db.Expenses.AsNoTracking()
            .Where(e => !e.IsDeleted && e.Status != "Cancelled" &&
                        e.OperationId == operationId &&
                        e.BillableAmount != null &&
                        !billed.Contains(e.ExpenseId))
            .OrderBy(e => e.ExpenseDate)
            .Select(e => new BillableExpense(e.ExpenseId, e.ExpenseNumber, e.ExpenseDate,
                e.ExpenseType.NameAr, e.Description, e.Amount,
                e.BillableAmount!.Value, e.BillableTaxRate,
                e.ReceiptType != null ? e.ReceiptType.NameAr : null,
                e.ReferenceNumber))
            .ToListAsync(ct));
    }

    private static string BuildBillableExpenseLineDescription(string expenseNumber, string expenseTypeName,
        string? receiptTypeName, string? referenceNumber, string? description)
    {
        var hasReceipt = !string.IsNullOrWhiteSpace(receiptTypeName) || !string.IsNullOrWhiteSpace(referenceNumber);
        var parts = new List<string>();
        if (hasReceipt)
        {
            var receipt = "إيصالات - " + (string.IsNullOrWhiteSpace(receiptTypeName) ? "إيصال" : receiptTypeName.Trim());
            if (!string.IsNullOrWhiteSpace(referenceNumber)) receipt += " " + referenceNumber.Trim();
            parts.Add(receipt);
        }
        if (!string.IsNullOrWhiteSpace(expenseTypeName)) parts.Add(expenseTypeName.Trim());
        if (!string.IsNullOrWhiteSpace(description)) parts.Add(description.Trim());
        return string.Join(" — ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    /// <summary>يضيف المصروفات المختارة كبنود على الفاتورة بالقيمة القابلة للتحميل (مش القيمة الفعلية).</summary>
    [HttpPost("{id:long}/add-expenses")]
    [Authorize(Policy = "PERM:INVOICE.EDIT")]
    public async Task<IActionResult> AddExpenses(long id, [FromBody] AddExpensesRequest req, CancellationToken ct)
    {
        if (req.ExpenseIds is null || req.ExpenseIds.Count == 0)
            return BadRequest(new { message = "اختر مصروف واحد على الأقل" });

        var inv = await _db.Invoices.FirstOrDefaultAsync(x => x.InvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "الفاتورة مش موجودة" });
        if (inv.Status is not ("Draft" or "Approved"))
            return BadRequest(new { message = "الفاتورة اتصدرت — مافيش تعديل" });
        if (await _db.PaymentAllocations.AnyAsync(a => a.InvoiceId == id, ct))
            return BadRequest(new { message = "في دفعات متربطة بالفاتورة — الغِ الدفعات الأول" });

        var ids = req.ExpenseIds.Distinct().ToList();
        var expenses = await _db.Expenses.AsNoTracking()
            .Include(e => e.ExpenseType)
            .Include(e => e.ReceiptType)
            .Where(e => ids.Contains(e.ExpenseId) && !e.IsDeleted && e.Status != "Cancelled" &&
                        e.BillableAmount != null)
            .Select(e => new
            {
                e.ExpenseId, e.OperationId, e.ExpenseNumber, e.Description, e.ReferenceNumber,
                e.BillableAmount, e.BillableTaxRate,
                TypeName = e.ExpenseType != null ? e.ExpenseType.NameAr : "",
                ReceiptTypeName = e.ReceiptType != null ? e.ReceiptType.NameAr : null
            })
            .ToListAsync(ct);
        if (expenses.Count == 0)
            return BadRequest(new { message = "مافيش مصروفات صالحة للإضافة (لازم تكون لها قيمة محمّلة)" });

        var billed = await _db.InvoiceItems
            .Where(i => i.ExpenseId != null && ids.Contains(i.ExpenseId.Value) &&
                        i.Invoice.Status != "Cancelled")
            .Select(i => i.ExpenseId!.Value).Distinct().ToListAsync(ct);
        if (billed.Count > 0)
            return BadRequest(new { message = "فيه مصروفات متضافة على فاتورة قبل كده" });

        // لازم المصروفات تكون على عمليات لنفس عميل الفاتورة
        var opIds = expenses.Where(e => e.OperationId != null)
                            .Select(e => e.OperationId!.Value).Distinct().ToList();
        var foreign = await _db.Operations.AsNoTracking()
            .CountAsync(o => opIds.Contains(o.OperationId) && o.CustomerId != inv.CustomerId, ct);
        if (foreign > 0)
            return BadRequest(new { message = "فيه مصروفات على عملية لعميل تاني غير عميل الفاتورة" });

        // نسبة الضريبة → TaxRateId من الجدول (لو موجودة لنفس التاريخ) وإلا النسبة بتتحط مباشرة
        var wantedRates = expenses.Where(e => e.BillableTaxRate > 0)
                                  .Select(e => e.BillableTaxRate).Distinct().ToList();
        var rateMap = new List<(decimal Rate, int TaxRateId)>();
        if (wantedRates.Count > 0)
        {
            rateMap = (await _db.TaxRates.AsNoTracking()
                    .Where(t => t.IsActive && wantedRates.Contains(t.Rate) &&
                                t.ValidFrom <= inv.InvoiceDate &&
                                (t.ValidTo == null || t.ValidTo >= inv.InvoiceDate))
                    .Select(t => new { t.Rate, t.TaxRateId })
                    .ToListAsync(ct))
                .Select(t => (t.Rate, t.TaxRateId)).ToList();
        }

        // 🔴 Atomicity: البنود + ربط العمليات + المجاميع في معاملة واحدة
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            var newItems = new List<InvoiceItem>();
            foreach (var e in expenses)
            {
                int? taxId = null;
                if (e.BillableTaxRate > 0)
                {
                    var hit = rateMap.FirstOrDefault(r => r.Rate == e.BillableTaxRate);
                    if (hit.TaxRateId > 0) taxId = hit.TaxRateId;
                }
                newItems.Add(new InvoiceItem
                {
                    ExpenseId   = e.ExpenseId,
                    OperationId = e.OperationId,
                    Description = BuildBillableExpenseLineDescription(e.ExpenseNumber, e.TypeName, e.ReceiptTypeName, e.ReferenceNumber, e.Description),
                    Quantity    = 1,
                    UnitPrice   = e.BillableAmount!.Value,
                    Discount    = 0,
                    TaxRateId   = taxId,
                    TaxRate     = e.BillableTaxRate
                });
            }
            foreach (var item in newItems)
                inv.InvoiceItems.Add(item);

            var linked = await _db.InvoiceOperations.AsNoTracking()
                .Where(x => x.InvoiceId == id).Select(x => x.OperationId).ToListAsync(ct);
            foreach (var oid in opIds.Where(o => !linked.Contains(o)))
                inv.InvoiceOperations.Add(new InvoiceOperation
                {
                    OperationId = oid,
                    CreatedAt   = DateTime.UtcNow,
                    CreatedBy   = CurrentUserId()
                });

            // المجاميع = البنود القديمة + الجديدة (الكولكشن مش محمّل — بنجيب القديمة استعلام)
            var oldItems = await _db.InvoiceItems.AsNoTracking()
                .Where(x => x.InvoiceId == id)
                .Select(x => new { x.Quantity, x.UnitPrice, x.Discount, x.TaxRate })
                .ToListAsync(ct);

            decimal Sub(IEnumerable<(decimal Q, decimal U, decimal D)> xs) => xs.Sum(i => i.Q * i.U - i.D);
            var oldT = oldItems.Select(i => (i.Quantity, i.UnitPrice, i.Discount)).ToList();
            var newT = newItems.Select(i => (i.Quantity, i.UnitPrice, i.Discount)).ToList();
            var allT = oldItems.Select(i => (i.Quantity, i.UnitPrice, i.Discount, i.TaxRate))
                .Concat(newItems.Select(i => (i.Quantity, i.UnitPrice, i.Discount, i.TaxRate))).ToList();

            inv.SubTotal      = Sub(oldT) + Sub(newT);
            inv.DiscountTotal = oldItems.Sum(i => i.Discount) + newItems.Sum(i => i.Discount);
            inv.TaxTotal      = allT.Sum(i => (i.Quantity * i.UnitPrice - i.Discount) * i.TaxRate / 100m);
            inv.GrandTotal    = inv.SubTotal + inv.TaxTotal;
            inv.InvoiceType   = inv.TaxTotal > 0 ? "Tax" : "NonTax";
            inv.UpdatedAt     = DateTime.UtcNow;
            inv.UpdatedBy     = CurrentUserId();
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
            return Ok(new { message = $"اتضافت {expenses.Count} مصروف على الفاتورة", added = expenses.Count });
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }
    }

    // ═══════════════ إشعار دائن ═══════════════

    [HttpPost("credit-note")]
    [Authorize(Policy = "PERM:INVOICE.CREDITNOTE")]
    public async Task<IActionResult> CreditNote([FromBody] CreditNoteRequest req, CancellationToken ct)
    {
        if (req is null) return BadRequest(new { message = "البيانات مش كاملة" });

        var original = await _db.Invoices.AsNoTracking()
            .FirstOrDefaultAsync(i => i.InvoiceId == req.OriginalInvoiceId && !i.IsDeleted, ct);
        if (original is null) return BadRequest(new { message = "الفاتورة الأصلية مش موجودة" });
        if (original.Status is "Draft" or "Cancelled")
            return BadRequest(new { message = "الفاتورة الأصلية مش مصدّرة — مايطلعش عليها إشعار دائن" });
        if (original.DocumentTypeCode == "CreditNote")
            return BadRequest(new { message = "الإشعار الدائن مايطلعش على إشعار دائن" });

        var lines = req.Items is { Count: > 0 } ? req.Items : await OriginalLinesNegatedAsync(original.InvoiceId, ct);
        if (lines.Count == 0) return BadRequest(new { message = "مافيش بنود للإشعار الدائن" });

        foreach (var l in lines)
            if (l.Quantity >= 0)
                return BadRequest(new { message = "بنود الإشعار الدائن لازم تكون بكمية سالبة" });

        var rates = await RatesAsync(lines, ct);

        // CK_Invoices_Sign — نتحقق قبل ما نلمس الداتابيز
        var creditTotal = lines.Sum(l => (l.Quantity * l.UnitPrice - l.Discount) *
            (l.TaxRateId is not null && rates.TryGetValue(l.TaxRateId.Value, out var r) ? r : 0m) / 100m
            + l.Quantity * l.UnitPrice - l.Discount);
        if (creditTotal > 0)
            return BadRequest(new { message = "الإشعار الدائن طلع بمبلغ موجب — راجع البنود" });

        /* 🔴 سقف تراكمي: مجموع الإشعارات الدائنة على الفاتورة (القائمة وهذا
           الإشعار) لا يتجاوز قيمة الفاتورة الأصلية — بلا سقف كان يمكن إصدار
           إشعارات متكررة تفوق قيمة الفاتورة أضعافًا */
        var priorCredit = await _db.Invoices.AsNoTracking()
            .Where(i => i.OriginalInvoiceId == original.InvoiceId
                        && i.DocumentTypeCode == "CreditNote"
                        && !i.IsDeleted && i.Status != "Cancelled")
            .SumAsync(i => (decimal?)i.GrandTotal, ct) ?? 0m;
        if (Math.Abs(priorCredit) + Math.Abs(creditTotal) > original.GrandTotal + 0.01m)
            return BadRequest(new
            {
                message = $"تجاوز سقف الإشعارات الدائنة: قيمة الفاتورة الأصلية {original.GrandTotal:N2} ج.م، " +
                          $"وصدر عليها إشعارات سابقة بقيمة {Math.Abs(priorCredit):N2} ج.م، " +
                          $"وهذا الإشعار بقيمة {Math.Abs(creditTotal):N2} ج.م"
            });

        var branchId = await ResolveBranchIdAsync(ct);
        if (branchId is null) return BadRequest(new { message = "مافيش فرع معرّف في النظام" });

        var inv = new Invoice
        {
            InvoiceNumber     = await _numbers.NextAsync("CREDITNOTE", ct),
            BranchId          = branchId.Value,
            CustomerId        = original.CustomerId,
            InvoiceDate       = D(req.InvoiceDate),
            DueDate           = null,
            DocumentTypeCode  = "CreditNote",
            OriginalInvoiceId = original.InvoiceId,
            ReasonCode        = B(req.ReasonCode),
            InvoiceType       = "NonTax",   // 🔴 نفس مشكلة Create — NOT NULL من غير DEFAULT
            Status            = "Draft",
            PaymentStatus     = "Unpaid",
            CurrencyCode      = "EGP",
            Notes             = B(req.Notes),
            CreatedBy         = CurrentUserId()
        };
        // 🔴 Atomicity: الإشعار الدائن + بنوده في معاملة واحدة
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            _db.Invoices.Add(inv);
            await _db.SaveChangesAsync(ct);

            AddLines(inv, lines, rates);
            RecalcTotals(inv, lines, rates);
            inv.InvoiceType = inv.TaxTotal < 0 ? "Tax" : "NonTax";
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);

            return Ok(new { id = inv.InvoiceId, number = inv.InvoiceNumber,
                message = $"✅ اتعمل إشعار دائن برقم {inv.InvoiceNumber} على {original.InvoiceNumber}" });
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }
    }

    // ═══════════════ تغيير الحالة ═══════════════

    [HttpPost("{id:long}/status")]
    [Authorize]
    public async Task<IActionResult> SetStatus(long id, [FromBody] StatusRequest req, CancellationToken ct)
    {
        var to = req?.To;
        if (to is not ("Approved" or "Issued" or "Sent" or "Cancelled" or "Returned"))
            return BadRequest(new { message = "الحالة المطلوبة مش معروفة" });

        // كل انتقال بصلاحية مستقلة
        var need = to switch
        {
            "Approved"  => "INVOICE.APPROVE",
            "Issued"    => "INVOICE.ISSUE",
            "Sent"      => "INVOICE.SEND",
            "Cancelled" => "INVOICE.CANCEL",
            _           => "INVOICE.EDIT"
        };
        if (!await _perms.HasAsync(CurrentUserId(), need, ct))
            return Forbid();

        var inv = await _db.Invoices.FirstOrDefaultAsync(x => x.InvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "الفاتورة مش موجودة" });

        /* 🔴 الحالة القديمة — لازم تتقرا **قبل** التعديل عشان سجل المراجعة */
        var prevStatus = inv.Status;

        switch (to)
        {
            case "Cancelled":
                if (inv.Status == "Cancelled") return BadRequest(new { message = "الفاتورة ملغية أصلًا" });
                if (await _db.PaymentAllocations.AnyAsync(a => a.InvoiceId == id, ct))
                    return BadRequest(new { message = "في دفعات متربطة بالفاتورة — الغِ الدفعات الأول" });
                break;
            case "Returned":
                if (inv.Status is not ("Issued" or "Sent"))
                    return BadRequest(new { message = "المرتجع بيكون على فاتورة مصدّرة" });
                if (await _db.PaymentAllocations.AnyAsync(a => a.InvoiceId == id, ct))
                    return BadRequest(new { message = "في دفعات متربطة بالفاتورة — الغِ الدفعات الأول" });
                break;
            default:
                if (!CanAdvance(inv.Status, to))
                    return BadRequest(new { message = $"مينفعش تنقل من {Ar(inv.Status)} إلى {Ar(to)}" });
                break;
        }

        if (to == "Issued" && inv.IssuedAt is null)
        { inv.IssuedAt = DateTime.UtcNow; inv.IssuedBy = CurrentUserId(); }

        inv.Status    = to;
        inv.UpdatedAt = DateTime.UtcNow;
        inv.UpdatedBy = CurrentUserId();
        await _db.SaveChangesAsync(ct);

        /* 🔴 سجل المراجعة — تغيير حالة فاتورة.
         *    ⚠️ `global::` لازم: الكلاس فيه action اسمه Services(ct) فبيخفي
         *    الـ namespace `FastCom.Server.Services` → CS0119 من غيره. */
        await _audit.LogAsync(global::FastCom.Server.Services.AuditActions.Update,
            "Invoice", inv.InvoiceId.ToString(),
            oldValues: $"Status={prevStatus}", newValues: $"Status={to}",
            description: $"تغيير حالة الفاتورة {inv.InvoiceNumber} إلى {Ar(to)}", ct: ct);

        return Ok(new { message = $"✅ بقت {Ar(to)}" });
    }

    // ═══════════════ تسليم الفاتورة للعميل ═══════════════

    /// <summary>
    /// بيسجّل إن الفاتورة اتسلّمت للعميل ويحوّلها «مُرسلة».
    /// <para>🔴 مافيش إرسال إيميل حقيقي لسه — <c>Email</c> مش في القنوات المتاحة
    /// عشان <c>MailKit</c> مش متثبّت. لما يتوصّل SMTP نضيفها.</para>
    /// </summary>
    [HttpPost("{id:long}/send")]
    [Authorize(Policy = "PERM:INVOICE.SEND")]
    public async Task<IActionResult> Send(long id, [FromBody] SendRequest? req, CancellationToken ct)
    {
        var channel = string.IsNullOrWhiteSpace(req?.Channel) ? "Manual" : req!.Channel!.Trim();
        if (!Channels.Contains(channel))
            return BadRequest(new { message = "قناة التسليم لازم تكون واتساب أو بوابة العميل أو فاكس أو تسليم يدوي" });

        var recipient = B(req?.Recipient);
        if (recipient is null) return BadRequest(new { message = "اكتب اسم أو رقم أو إيميل المستلم" });
        if (recipient.Length > 254) return BadRequest(new { message = "اسم المستلم أطول من 254 حرف" });

        var inv = await _db.Invoices.FirstOrDefaultAsync(x => x.InvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "الفاتورة مش موجودة" });
        if (inv.Status is "Draft" or "Cancelled")
            return BadRequest(new { message = "الفاتورة لازم تكون معتمدة أو مصدّرة قبل التسليم" });

        _db.InvoiceSendLogs.Add(new InvoiceSendLog
        {
            InvoiceId      = id,
            SentBy         = CurrentUserId(),
            Recipient      = recipient,
            Channel        = channel,
            Status         = "Success",
            AttachmentPath = B(req?.AttachmentPath)
        });

        if (inv.Status != "Sent")
        {
            inv.Status    = "Sent";
            inv.UpdatedAt = DateTime.UtcNow;
            inv.UpdatedBy = CurrentUserId();
            if (inv.IssuedAt is null) { inv.IssuedAt = DateTime.UtcNow; inv.IssuedBy = CurrentUserId(); }
        }
        await _db.SaveChangesAsync(ct);

        /* 🔴 سجل المراجعة — تسليم الفاتورة */
        await _audit.LogAsync(global::FastCom.Server.Services.AuditActions.Send,
            "Invoice", inv.InvoiceId.ToString(),
            newValues: $"Channel={channel}",
            description: $"تسليم الفاتورة {inv.InvoiceNumber} ({ChannelAr(channel)})", ct: ct);

        return Ok(new { message = $"✅ اتسلّمت الفاتورة {inv.InvoiceNumber} ({ChannelAr(channel)})" });
    }

    /// <summary>سجل تسليم فاتورة.</summary>
    [HttpGet("{id:long}/send-logs")]
    [Authorize(Policy = "PERM:INVOICE.VIEW")]
    public async Task<IActionResult> SendLogs(long id, CancellationToken ct) =>
        Ok(await _db.InvoiceSendLogs.AsNoTracking()
            .Where(l => l.InvoiceId == id)
            .OrderByDescending(l => l.SentAt)
            .Select(l => new SendLogOut(l.InvoiceSendLogId, l.SentAt, l.Recipient,
                                        l.Channel, l.Status, l.ErrorMessage))
            .ToListAsync(ct));

    public record SendLogOut(long Id, DateTime SentAt, string Recipient,
                             string Channel, string Status, string? ErrorMessage);

    private static string ChannelAr(string c) => c switch
    {
        "WhatsApp" => "واتساب", "Portal" => "بوابة العميل", "Fax" => "فاكس",
        "Manual" => "تسليم يدوي", "Email" => "إيميل", _ => c
    };

    // ═══════════════ حذف ═══════════════

    [HttpDelete("{id:long}")]
    [Authorize(Policy = "PERM:INVOICE.DELETE")]
    public async Task<IActionResult> Delete(long id, CancellationToken ct)
    {
        var inv = await _db.Invoices.FirstOrDefaultAsync(x => x.InvoiceId == id && !x.IsDeleted, ct);
        if (inv is null) return NotFound(new { message = "الفاتورة مش موجودة" });
        if (inv.Status != "Draft")
            return BadRequest(new { message = "المسودة بس هي اللي بتتحذف" });
        if (await _db.PaymentAllocations.AnyAsync(a => a.InvoiceId == id, ct))
            return BadRequest(new { message = "في دفعات متربطة بالفاتورة" });

        var items = await _db.InvoiceItems.Where(x => x.InvoiceId == id).ToListAsync(ct);
        _db.InvoiceItems.RemoveRange(items);
        var ops = await _db.InvoiceOperations.Where(x => x.InvoiceId == id).ToListAsync(ct);
        _db.InvoiceOperations.RemoveRange(ops);

        inv.IsDeleted = true;
        inv.DeletedAt = DateTime.UtcNow;
        inv.DeletedBy = CurrentUserId();
        await _db.SaveChangesAsync(ct);

        /* 🔴 سجل المراجعة — حذف الفاتورة (Invoice مافيهاش TotalWithTax — الاسم GrandTotal) */
        await _audit.LogAsync(global::FastCom.Server.Services.AuditActions.Delete,
            "Invoice", inv.InvoiceId.ToString(),
            oldValues: $"Number={inv.InvoiceNumber} Total={inv.GrandTotal}",
            description: $"حذف الفاتورة {inv.InvoiceNumber}", ct: ct);

        return Ok(new { message = "🗑️ اتحذفت الفاتورة" });
    }

    // ═══════════════ Helpers ═══════════════

    private static bool CanAdvance(string from, string to) => (from, to) switch
    {
        ("Draft", "Approved")   => true,
        ("Draft", "Issued")     => true,
        ("Approved", "Issued")  => true,
        ("Issued", "Sent")      => true,
        _                       => false
    };

    private static string Ar(string s) => s switch
    {
        "Draft" => "مسودة", "Approved" => "معتمدة", "Issued" => "مصدّرة", "Sent" => "مُرسلة",
        "Cancelled" => "ملغية", "Returned" => "مرتجعة", _ => s
    };

    private async Task<DateOnly?> DefaultDueDateAsync(int? termId, DateOnly from, CancellationToken ct)
    {
        if (termId is null) return null;
        var days = await _db.PaymentTerms.AsNoTracking()
            .Where(t => t.PaymentTermId == termId)
            .Select(t => (int?)t.DueDays).FirstOrDefaultAsync(ct);
        return days is null ? null : from.AddDays(days.Value);
    }

    private async Task<List<LineIn>> OriginalLinesNegatedAsync(long invoiceId, CancellationToken ct) =>
        await _db.InvoiceItems.AsNoTracking()
            .Where(x => x.InvoiceId == invoiceId)
            .OrderBy(x => x.InvoiceItemId)
            .Select(x => new LineIn(null, x.ServiceId, x.PriceRuleId, "مرتجع: " + x.Description,
                                    -x.Quantity, x.UnitPrice, -x.Discount, x.TaxRateId,
                                    null, x.TaxRate))
            .ToListAsync(ct);

    /// <summary>بيحط السطور + بينسخ نسبة الضريبة من TaxRates (Snapshot).</summary>
    private void AddLines(Invoice inv, List<LineIn> lines, Dictionary<int, decimal> rates)
    {
        foreach (var l in lines)
        {
            inv.InvoiceItems.Add(new InvoiceItem
            {
                OperationId = l.OperationId,
                ServiceId   = l.ServiceId,
                PriceRuleId = l.PriceRuleId,
                Description = (B(l.Description) ?? "بند")!,
                Quantity    = l.Quantity,
                UnitPrice   = l.UnitPrice,
                Discount    = l.Discount,
                TaxRateId   = l.TaxRateId,
                TaxRate     = l.TaxRateId is not null && rates.TryGetValue(l.TaxRateId.Value, out var r) ? r : (l.TaxRate ?? 0),
                ExpenseId   = l.ExpenseId
            });
        }
    }

    private async Task AddOperationLinksAsync(Invoice inv, InvoiceUpsert req, CancellationToken ct)
    {
        var ids = (req.OperationIds ?? new List<long>())
            .Union(req.Items?.Where(l => l.OperationId is not null)
                            .Select(l => l.OperationId!.Value) ?? Enumerable.Empty<long>())
            .Distinct().ToList();
        if (ids.Count == 0) return;

        var valid = await _db.Operations.AsNoTracking()
            .Where(o => ids.Contains(o.OperationId) && !o.IsDeleted && o.CustomerId == inv.CustomerId)
            .Select(o => o.OperationId).ToListAsync(ct);

        foreach (var oid in valid)
            inv.InvoiceOperations.Add(new InvoiceOperation
            {
                OperationId = oid,
                CreatedAt   = DateTime.UtcNow,
                CreatedBy   = CurrentUserId()
            });
    }

    /// <summary>بيحسب مجاميع الفاتورة من السطور — الأعمدة دي مش محسوبة في SQL Server.</summary>
    private static void RecalcTotals(Invoice inv, List<LineIn> lines, Dictionary<int, decimal> rates)
    {
        decimal Rate(LineIn l) => l.TaxRateId is not null && rates.TryGetValue(l.TaxRateId.Value, out var r) ? r : (l.TaxRate ?? 0m);

        inv.SubTotal      = lines.Sum(l => l.Quantity * l.UnitPrice - l.Discount);
        inv.DiscountTotal = lines.Sum(l => l.Discount);
        inv.TaxTotal      = lines.Sum(l => (l.Quantity * l.UnitPrice - l.Discount) * Rate(l) / 100m);
        inv.GrandTotal    = inv.SubTotal + inv.TaxTotal;
    }

    private async Task<Dictionary<int, decimal>> RatesAsync(List<LineIn> lines, CancellationToken ct)
    {
        var ids = lines.Where(l => l.TaxRateId is not null)
                       .Select(l => l.TaxRateId!.Value).Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<int, decimal>();
        return await _db.TaxRates.AsNoTracking()
            .Where(t => ids.Contains(t.TaxRateId) && t.IsActive)
            .ToDictionaryAsync(t => t.TaxRateId, t => t.Rate, ct);
    }

    /// <summary>بيانات التحويل اليدوية من طلب الحفظ (نص حر كما كُتب).</summary>
    private static ContainerNotes.ConversionInfo? InfoOf(InvoiceUpsert r) =>
        new(r.ManualEndCustomer, r.ManualBookingNumber, r.ManualShippingAgent);

    private async Task<string?> ValidateAsync(InvoiceUpsert? r, bool isCredit,
        long? excludeInvoiceId, CancellationToken ct)
    {
        if (r is null) return "البيانات مش كاملة";
        if (r.CustomerId <= 0) return "اختار العميل";
        if (r.Items is null || r.Items.Count == 0) return "الفاتورة لازم يكون فيها بند واحد على الأقل";
        if (r.Items.Count > 200) return "بنود كتير — 200 بند أقصى حد";

        /* #108 — حد عمود الملاحظات (1000) بعد دمج كتلة الحاويات اليدوية */
        var composedNotes = ContainerNotes.Compose(B(r.Notes), r.ContainersText, null, InfoOf(r));
        if (composedNotes is { Length: > ContainerNotes.MaxLength })
            return "النص الكلي للملاحظات والحاويات وبيانات التحويل تجاوز الحد المسموح — اختصر الملاحظات";

        var cust = await _db.Customers.AsNoTracking()
            .FirstOrDefaultAsync(c => c.CustomerId == r.CustomerId && !c.IsDeleted, ct);
        if (cust is null) return "العميل مش موجود";

        foreach (var l in r.Items)
        {
            if (string.IsNullOrWhiteSpace(l.Description)) return "وصف البند مطلوب";
            if (l.Quantity == 0) return "الكمية مينفعش تكون صفر";
            if (isCredit && l.Quantity > 0) return "بنود الإشعار الدائن لازم تكون سالبة";
            if (l.UnitPrice < 0) return "سعر الوحدة مينفعش يكون سالب";
            if (isCredit)
            {
                if (l.Discount > 0) return "خصم الإشعار الدائن لازم يكون سالب زي الكمية";
                if (l.Discount < l.Quantity * l.UnitPrice)
                    return "الخصم أكبر من قيمة البند";
            }
            else
            {
                if (l.Discount < 0) return "الخصم مينفعش يكون سالب";
                if (l.Discount > l.Quantity * l.UnitPrice)
                    return "الخصم أكبر من قيمة البند";
            }

            if (l.TaxRateId is not null &&
                !await _db.TaxRates.AnyAsync(t => t.TaxRateId == l.TaxRateId && t.IsActive, ct))
                return "نسبة الضريبة مش موجودة";

            if (l.OperationId is not null)
            {
                var op = await _db.Operations.AsNoTracking()
                    .FirstOrDefaultAsync(o => o.OperationId == l.OperationId && !o.IsDeleted, ct);
                if (op is null) return "العملية مش موجودة";
                if (op.CustomerId != r.CustomerId)
                    return $"العملية {op.OperationNumber} لعميل تاني";
            }

            if (l.ServiceId is not null &&
                !await _db.Services.AnyAsync(s => s.ServiceId == l.ServiceId, ct))
                return "الخدمة مش موجودة";
        }

        // مانفوترش نفس العملية مرتين
        var opIds = r.Items.Where(l => l.OperationId is not null)
                           .Select(l => l.OperationId!.Value).Distinct().ToList();
        opIds.AddRange(r.OperationIds ?? new List<long>());
        opIds = opIds.Distinct().ToList();

        if (opIds.Count > 0)
        {
            var taken = await _db.InvoiceOperations.AsNoTracking()
                .Where(io => opIds.Contains(io.OperationId) &&
                             !io.Invoice.IsDeleted && io.Invoice.Status != "Cancelled" &&
                             (excludeInvoiceId == null || io.InvoiceId != excludeInvoiceId))
                .Select(io => io.Operation.OperationNumber).ToListAsync(ct);
            if (taken.Count > 0)
                return $"العمليات دي مفوترة قبل كده: {string.Join("، ", taken.Distinct())}";
        }

        // #105 — نفس المصروف مايتكررش على فاتورتين: الحارس اللي فوق على مستوى
        // العملية بس، فمصروف اتحمّل تلقائيًا هنا ممكن يكون اتفوتر في مسودة تانية
        // بين التحميل والحفظ. بنفحص كل ExpenseId مرسَل ضد بنود فواتير قائمة
        // غير ملغية (وبنستبعد الفاتورة اللي بتتعدل نفسها).
        var expIds = r.Items.Where(l => l.ExpenseId is not null)
                            .Select(l => l.ExpenseId!.Value).Distinct().ToList();
        if (expIds.Count > 0)
        {
            var billedExp = await _db.InvoiceItems.AsNoTracking()
                .Where(i => i.ExpenseId != null && expIds.Contains(i.ExpenseId.Value) &&
                            i.Invoice.Status != "Cancelled" &&
                            (excludeInvoiceId == null || i.InvoiceId != excludeInvoiceId))
                .Select(i => i.ExpenseId!.Value).Distinct().ToListAsync(ct);
            if (billedExp.Count > 0)
            {
                var nums = await _db.Expenses.AsNoTracking()
                    .Where(e => billedExp.Contains(e.ExpenseId))
                    .Select(e => e.ExpenseNumber).ToListAsync(ct);
                return $"المصروفات دي على فاتورة قبل كده: {string.Join("، ", nums)}";
            }
        }

        return null;
    }
}
