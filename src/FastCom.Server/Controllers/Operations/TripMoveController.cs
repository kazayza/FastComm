using System.Security.Claims;
using System.Text.Json;
using FastCom.Domain.Entities;
using FastCom.Infrastructure.Persistence;
using FastCom.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FastCom.Server.Controllers.Operations;

/// <summary>
/// نقل رحلة من ملف عملية (ولو كان مغلقًا) إلى طلب نقل قائم أو جديد،
/// دون إعادة فتح الملف الأصلي ودون تغيير رقم الرحلة أو تواريخها أو نولونها.
/// </summary>
/// <remarks>
/// <para>لمدير النظام فقط، وبسبب مكتوب إلزامي. تنتقل مع الرحلة مصروفاتها
/// المرتبطة بالعملية الأصلية، وتوزيع تكلفتها، وعهدة سائقها المفتوحة
/// (مرتبطة بالرحلة نفسها فتبقى معها)، وحاويتها الفعلية إن أمكن تحديدها،
/// وسطر حاويات مطابق في حجز الطلب المستقبِل.</para>
/// <para>فاتورة عميل صادرة على العملية الأصلية تمنع النقل وتُسمّى برقمها؛
/// فاتورة المورد المعتمدة بنولون الرحلة لا تمنع لكنها تظهر تنبيهًا.
/// سطور إيراد العملية الأصلية لا تنتقل تلقائيًا — تُضاف في الطلب المستقبِل.</para>
/// <para>لا تغيير في بنية قاعدة البيانات: التاريخ يُكتب في ملاحظات العمليتين
/// وفي سجل المراجعة داخل المعاملة نفسها، ويُقرأ منه لعرضه في الملفين.</para>
/// </remarks>
[ApiController]
[Route("api/operations")]
[Authorize]
public class TripMoveController : ControllerBase
{
    private readonly FastComDbContext _db;
    private readonly INumberingService _numbers;

    public TripMoveController(FastComDbContext db, INumberingService numbers)
    { _db = db; _numbers = numbers; }

    private int CurrentUserId() =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : -1;

    private bool IsAdmin => User.IsInRole("ADMIN");

    /* سطور حاويات تُصلح حالتها بعد الحفظ الأول: مشغّل مزامنة العدد
       قد يعيد كتابة حالة السطر الأصلي عند إلغاء تفصيلته. */
    private readonly List<BookingContainerLine> _sourceLinesToCancel = new();
    private readonly List<BookingContainerLine> _createdTargetLines = new();

    private IActionResult NotAdmin() =>
        StatusCode(403, new { message = "نقل الرحلة لمدير النظام فقط" });

    private static string? B(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /* إلحاق سطر تاريخي بالملاحظات دون تجاوز حد العمود — عند الضيق يُقصّ
       أقدم النص ويبقى السطر الجديد كاملًا. */
    private static string AppendNote(string? existing, string line, int max)
    {
        if (string.IsNullOrWhiteSpace(existing))
            return line.Length <= max ? line : line[..max];
        var joined = existing.TrimEnd() + "\n" + line;
        if (joined.Length <= max) return joined;
        var keep = max - line.Length - 2;
        return keep > 0 ? "…" + existing[^keep..] + "\n" + line : line[..max];
    }

    // ═══════════════ DTOs ═══════════════

    public record MoveTarget(long OperationId, string OperationNumber, string? BookingNumber,
        string? BookingReference, int CustomerId, string CustomerName, string Status);

    public record CustodyInfo(string CustodyNumber, decimal Remaining, string Status);
    public record ContainerInfo(string? ContainerNumber, string? TypeName);

    public record MovePreviewDto(
        long TripId, string TripNumber, string TripStatus,
        long SourceOperationId, string SourceOperationNumber, string SourceStatus,
        int SourceCustomerId, string SourceCustomerName,
        int? ShippingAgentId, string? BookingReference, string? BLNumber,
        List<string> BlockingInvoices, List<string> DraftInvoices,
        List<string> SupplierInvoices, List<CustodyInfo> OpenCustodies,
        int ExpensesCount, decimal ExpensesTotal, List<ContainerInfo> Containers,
        int OtherLinksCount);

    public record NewRequestDto(int CustomerId, int? ShippingAgentId,
        string? BookingReference, string? BLNumber);

    public record MoveTripRequest(string? Reason, long? TargetOperationId,
        NewRequestDto? NewRequest);

    public record MoveHistoryLine(DateTime CreatedAt, string TripNumber, string Line);

    // ═══════════════ أهداف النقل: طلبات قائمة غير مغلقة ═══════════════

    [HttpGet("move-targets")]
    public async Task<IActionResult> MoveTargets([FromQuery] long excludeOperationId,
        CancellationToken ct)
    {
        if (!IsAdmin) return NotAdmin();

        var rows = await _db.Operations.AsNoTracking()
            .Where(o => !o.IsDeleted && o.OperationId != excludeOperationId
                        && o.Status != "Closed" && o.Status != "Cancelled")
            .OrderByDescending(o => o.OperationId)
            .Take(300)
            .Select(o => new MoveTarget(o.OperationId, o.OperationNumber,
                o.Booking != null ? o.Booking.BookingNumber : null,
                o.Booking != null ? o.Booking.BookingReference : null,
                o.CustomerId, o.Customer.NameAr, o.Status))
            .ToListAsync(ct);
        return Ok(rows);
    }

    // ═══════════════ معاينة: الموانع والتنبيهات قبل التنفيذ ═══════════════

    [HttpGet("{id:long}/trips/{tripId:long}/move-preview")]
    public async Task<IActionResult> MovePreview(long id, long tripId, CancellationToken ct)
    {
        if (!IsAdmin) return NotAdmin();

        var ctx = await LoadContextAsync(id, tripId, ct);
        if (ctx is null)
            return NotFound(new { message = "الرحلة غير مرتبطة بهذا الملف" });

        var (source, trip, _) = ctx.Value;
        var blocking = await BlockingInvoicesAsync(id, tripId, ct);
        var drafts = await DraftInvoicesAsync(id, tripId, ct);
        var supplier = await SupplierInvoiceNumbersAsync(tripId, ct);
        var custodies = await OpenCustodiesAsync(tripId, ct);
        var expenses = await TripExpensesAsync(id, tripId, ct);
        var containers = await TripContainersAsync(id, tripId, ct);

        Booking? booking = source.BookingId is null ? null
            : await _db.Bookings.AsNoTracking()
                .FirstOrDefaultAsync(b => b.BookingId == source.BookingId, ct);
        var customerName = await _db.Customers.AsNoTracking()
            .Where(c => c.CustomerId == source.CustomerId).Select(c => c.NameAr)
            .FirstOrDefaultAsync(ct) ?? "";

        var containerInfos = new List<ContainerInfo>();
        foreach (var oc in containers)
        {
            var number = oc.BookingContainerDetail?.ContainerNumberText
                         ?? oc.Container?.ContainerNumber;
            var typeName = oc.BookingContainerDetail?.BookingContainerLine?.ContainerType?.NameAr
                           ?? oc.Container?.ContainerType?.NameAr;
            containerInfos.Add(new ContainerInfo(number, typeName));
        }

        return Ok(new MovePreviewDto(trip.TripId, trip.TripNumber, trip.Status,
            source.OperationId, source.OperationNumber, source.Status,
            source.CustomerId, customerName,
            booking?.ShippingAgentId, booking?.BookingReference, booking?.BLNumber,
            blocking, drafts, supplier, custodies,
            expenses.Count, expenses.Where(e => e.Status != "Cancelled").Sum(e => e.Amount),
            containerInfos,
            await _db.TripOperations.CountAsync(to => to.TripId == tripId
                && to.OperationId != id && to.Status != "Cancelled", ct)));
    }

    // ═══════════════ سجل النقل كما يظهر في ملف العملية ═══════════════

    [HttpGet("{id:long}/trip-move-history")]
    [Authorize(Policy = "PERM:OPERATION.VIEW")]
    public async Task<IActionResult> MoveHistory(long id, CancellationToken ct)
    {
        var sourceMark = $"\"sourceOperationId\":{id},";
        var targetMark = $"\"targetOperationId\":{id},";
        var logs = await _db.AuditLogs.AsNoTracking()
            .Where(a => a.EntityType == "TripMove"
                        && ((a.OldValues != null && a.OldValues.Contains(sourceMark))
                            || (a.NewValues != null && a.NewValues.Contains(targetMark))))
            .OrderByDescending(a => a.AuditLogId)
            .Take(100)
            .Select(a => new { a.CreatedAt, a.OldValues, a.NewValues, a.Description })
            .ToListAsync(ct);

        var lines = new List<MoveHistoryLine>();
        foreach (var log in logs)
        {
            var oldV = ParseJson(log.OldValues);
            var newV = ParseJson(log.NewValues);
            if (oldV is null || newV is null) continue;

            var sourceId = GetLong(oldV.Value, "sourceOperationId");
            var targetId = GetLong(newV.Value, "targetOperationId");
            if (sourceId != id && targetId != id) continue;

            var tripNumber = GetString(newV.Value, "tripNumber") ?? "";
            var reason = GetString(newV.Value, "reason") ?? "";
            var date = log.CreatedAt.ToString("yyyy-MM-dd");
            var line = sourceId == id
                ? $"نُقلت الرحلة {tripNumber} إلى الطلب {GetString(newV.Value, "targetOperationNumber")} بتاريخ {date} — السبب: {reason}"
                : $"الرحلة {tripNumber} واردة من الطلب {GetString(oldV.Value, "sourceOperationNumber")} بتاريخ {date} — السبب: {reason}";
            lines.Add(new MoveHistoryLine(log.CreatedAt, tripNumber, line));
        }
        return Ok(lines);
    }

    private static JsonElement? ParseJson(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        try { return JsonDocument.Parse(s).RootElement.Clone(); }
        catch { return null; }
    }

    private static long? GetLong(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : null;

    private static string? GetString(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    // ═══════════════ تنفيذ النقل ═══════════════

    [HttpPost("{id:long}/trips/{tripId:long}/move")]
    public async Task<IActionResult> Move(long id, long tripId,
        [FromBody] MoveTripRequest req, CancellationToken ct)
    {
        if (!IsAdmin) return NotAdmin();

        var reason = B(req?.Reason);
        if (reason is null)
            return BadRequest(new { message = "سبب النقل مطلوب" });
        if (reason.Length > 400)
            return BadRequest(new { message = "سبب النقل طويل — اختصره" });
        if ((req!.TargetOperationId is null) == (req.NewRequest is null))
            return BadRequest(new { message = "اختر طلبًا قائمًا أو إنشاء طلب جديد" });

        var ctx = await LoadContextAsync(id, tripId, ct, tracked: true);
        if (ctx is null)
            return NotFound(new { message = "الرحلة غير مرتبطة بهذا الملف" });
        var (source, trip, link) = ctx.Value;

        if (source.Status == "Cancelled")
            return BadRequest(new { message = "الملف الأصلي ملغى — لا يُنقل منه" });
        if (trip.Status == "Cancelled")
            return BadRequest(new { message = "الرحلة ملغاة — لا تُنقل" });

        /* فاتورة عميل صادرة تشمل العملية أو مصروفات الرحلة: منع صريح بالرقم */
        var blocking = await BlockingInvoicesAsync(id, tripId, ct);
        if (blocking.Count > 0)
            return BadRequest(new
            {
                message = $"لا يمكن النقل: توجد فاتورة عميل صادرة على هذا الملف ({string.Join("، ", blocking)}). " +
                          "المعالجة تكون بإشعار دائن وفاتورة جديدة، لا بنقل الرحلة."
            });

        Operation? target = null;
        Booking? newBooking = null;
        string? newBookingNumber = null, newOperationNumber = null;

        if (req.TargetOperationId is long targetId)
        {
            if (targetId == id)
                return BadRequest(new { message = "الطلب المستقبِل هو الملف نفسه" });
            target = await _db.Operations
                .FirstOrDefaultAsync(o => o.OperationId == targetId && !o.IsDeleted, ct);
            if (target is null)
                return NotFound(new { message = "الطلب المستقبِل غير موجود" });
            if (target.Status is "Closed" or "Cancelled")
                return BadRequest(new { message = "الطلب المستقبِل مغلق أو ملغى — اختر طلبًا مفتوحًا أو أنشئ طلبًا جديدًا" });
            var already = await _db.TripOperations.AnyAsync(
                to => to.TripId == tripId && to.OperationId == targetId && to.Status != "Cancelled", ct);
            if (already)
                return BadRequest(new { message = "الرحلة مرتبطة بالطلب المستقبِل بالفعل" });
        }
        else
        {
            var nr = req.NewRequest!;
            if (nr.CustomerId <= 0 ||
                !await _db.Customers.AnyAsync(c => c.CustomerId == nr.CustomerId && !c.IsDeleted, ct))
                return BadRequest(new { message = "اختر عميل الطلب الجديد" });
            if (nr.ShippingAgentId is int agentId &&
                !await _db.ShippingAgents.AnyAsync(a => a.ShippingAgentId == agentId, ct))
                return BadRequest(new { message = "الوكيل المختار غير موجود" });

            var reference = B(nr.BookingReference);
            if (reference is not null && nr.ShippingAgentId is not null &&
                await _db.Bookings.AnyAsync(b => !b.IsDeleted
                    && b.ShippingAgentId == nr.ShippingAgentId
                    && b.BookingReference == reference, ct))
                return BadRequest(new { message = "رقم حجز الوكيل هذا مسجل من قبل للوكيل نفسه — راجع الرقم" });

            /* الأرقام قبل فتح المعاملة، كما في الإنشاء السريع */
            newBookingNumber = await _numbers.NextAsync("BOOKING", ct);
            newOperationNumber = await _numbers.NextAsync("OPERATION", ct);
        }

        var sourceCostBefore = source.ActualCost;
        var targetCostBefore = target?.ActualCost ?? 0m;
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var expensesMoved = 0;
        var containersMoved = 0;
        var custodyNumbers = new List<string>();

        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            // ── إنشاء الطلب الجديد عند الحاجة ──
            if (target is null)
            {
                var nr = req.NewRequest!;
                var sourceBooking = source.BookingId is null ? null
                    : await _db.Bookings.AsNoTracking()
                        .FirstOrDefaultAsync(b => b.BookingId == source.BookingId, ct);
                var sameCustomer = nr.CustomerId == source.CustomerId;

                newBooking = new Booking
                {
                    BookingNumber = newBookingNumber!,
                    BranchId = source.BranchId,
                    CustomerId = nr.CustomerId,
                    BookingDate = DateTime.UtcNow,
                    RequestedDate = trip.PlannedStartAt is { } ps
                        ? DateOnly.FromDateTime(ps) : DateOnly.FromDateTime(DateTime.UtcNow),
                    ServiceId = source.ServiceId,
                    PortId = trip.PortId ?? source.PortId,
                    DestinationId = trip.DestinationId ?? source.DestinationId,
                    TahteeqPortId = trip.TahteeqPortId ?? source.TahteeqPortId,
                    TripTypeId = trip.TripTypeId ?? source.TripTypeId,
                    BookingReference = B(nr.BookingReference),
                    BLNumber = B(nr.BLNumber),
                    ShippingAgentId = nr.ShippingAgentId,
                    GuaranteeSupplierId = sourceBooking?.GuaranteeSupplierId,
                    EndCustomerId = sameCustomer ? sourceBooking?.EndCustomerId : null,
                    EndCustomerName = sameCustomer ? sourceBooking?.EndCustomerName : null,
                    ContactId = sameCustomer ? sourceBooking?.ContactId : null,
                    Status = "Confirmed",
                    Notes = $"أُنشئ لنقل الرحلة {trip.TripNumber} من الطلب {source.OperationNumber} بتاريخ {today} — السبب: {reason}",
                    CreatedBy = CurrentUserId()
                };
                _db.Bookings.Add(newBooking);
                await _db.SaveChangesAsync(ct);

                target = new Operation
                {
                    OperationNumber = newOperationNumber!,
                    BranchId = source.BranchId,
                    BookingId = newBooking.BookingId,
                    CustomerId = nr.CustomerId,
                    ServiceId = source.ServiceId,
                    PortId = trip.PortId ?? source.PortId,
                    DestinationId = trip.DestinationId ?? source.DestinationId,
                    TahteeqPortId = trip.TahteeqPortId ?? source.TahteeqPortId,
                    TripTypeId = trip.TripTypeId ?? source.TripTypeId,
                    PlannedDate = trip.PlannedStartAt ?? source.PlannedDate,
                    Status = trip.Status == "Completed" ? "Delivered"
                        : trip.Status == "Started" ? "InTransit" : "Assigned",
                    ActualDeliveryAt = trip.ActualEndAt,
                    Notes = $"الرحلة {trip.TripNumber} واردة من الطلب {source.OperationNumber} بتاريخ {today} — السبب: {reason}",
                    CreatedBy = CurrentUserId()
                };
                _db.Operations.Add(target);
                await _db.SaveChangesAsync(ct);
            }

            // ── رابط الرحلة نفسه ينتقل — الرقم والتواريخ والنولون كما هي ──
            var cancelledLink = await _db.TripOperations.FirstOrDefaultAsync(
                to => to.TripId == tripId && to.OperationId == target.OperationId
                      && to.Status == "Cancelled", ct);
            if (cancelledLink is not null)
            {
                _db.TripOperations.Remove(cancelledLink);
                await _db.SaveChangesAsync(ct);
            }

            var nextSeq = await _db.TripOperations
                .Where(to => to.OperationId == target.OperationId)
                .Select(to => (int?)to.SequenceNo).MaxAsync(ct) ?? 0;
            link.OperationId = target.OperationId;
            link.SequenceNo = nextSeq + 1;
            link.Notes = AppendNote(link.Notes,
                $"نُقلت من الطلب {source.OperationNumber} إلى الطلب {target.OperationNumber} بتاريخ {today} — السبب: {reason}", 500);

            // ── المصروفات المرتبطة بالرحلة وبالعملية الأصلية ──
            var expenses = await _db.Expenses
                .Where(e => e.TripId == tripId && e.OperationId == id && !e.IsDeleted)
                .ToListAsync(ct);
            foreach (var e in expenses)
            {
                e.OperationId = target.OperationId;
                e.UpdatedAt = DateTime.UtcNow;
                e.UpdatedBy = CurrentUserId();
            }
            expensesMoved = expenses.Count;

            // ── بنود فاتورة المورد: الالتزام كما هو، والنسبة للعملية تتغير ──
            var supplierItems = await _db.SupplierInvoiceItems
                .Where(si => si.TripId == tripId && si.OperationId == id)
                .ToListAsync(ct);
            foreach (var si in supplierItems) si.OperationId = target.OperationId;

            // ── توزيع تكلفة الرحلة ──
            var allocationTouched = await MoveAllocationAsync(id, tripId, target.OperationId, ct);

            // ── العهدة المفتوحة تبقى مرتبطة بالرحلة فتنتقل معها ──
            var custodies = await _db.DriverCustodies
                .Where(c => c.TripId == tripId && !c.IsDeleted
                            && (c.Status == "Open" || c.Status == "PartiallySettled"
                                || c.Status == "Submitted" || c.Status == "Approved"))
                .ToListAsync(ct);
            foreach (var c in custodies)
            {
                c.Notes = AppendNote(c.Notes,
                    $"نُقلت الرحلة {trip.TripNumber} إلى الطلب {target.OperationNumber} بتاريخ {today} — السبب: {reason}", 500);
                c.UpdatedAt = DateTime.UtcNow;
                c.UpdatedBy = CurrentUserId();
                custodyNumbers.Add(c.CustodyNumber);
            }
            if (custodyNumbers.Count > 0)
            {
                var custodyIds = custodies.Select(c => c.CustodyId).ToList();
                var cash = await _db.CashTransactions
                    .Where(t => t.CustodyId != null && custodyIds.Contains(t.CustodyId.Value)
                                && t.OperationId == id && !t.IsDeleted)
                    .ToListAsync(ct);
                foreach (var t in cash) t.OperationId = target.OperationId;
            }

            // ── الحاويات وسطر مطابق في حجز المستقبِل ──
            containersMoved = await MoveContainersAsync(source, trip, target, today, reason, ct);

            // ── سطر تاريخي في الملفين — الأصلي يبقى على حالته ولو مغلقًا ──
            source.Notes = AppendNote(source.Notes,
                $"نُقلت الرحلة {trip.TripNumber} إلى الطلب {target.OperationNumber} بتاريخ {today} — السبب: {reason}", 1000);
            source.UpdatedAt = DateTime.UtcNow;
            source.UpdatedBy = CurrentUserId();
            if (newBooking is null)
            {
                target.Notes = AppendNote(target.Notes,
                    $"الرحلة {trip.TripNumber} واردة من الطلب {source.OperationNumber} بتاريخ {today} — السبب: {reason}", 1000);
            }
            target.UpdatedAt = DateTime.UtcNow;
            target.UpdatedBy = CurrentUserId();

            await _db.SaveChangesAsync(ct);

            /* تثبيت حالة سطور الحاويات بعد مشغّل مزامنة العدد */
            var lineStatusFixed = false;
            foreach (var line in _sourceLinesToCancel)
                if (line.Status != "Cancelled") { line.Status = "Cancelled"; lineStatusFixed = true; }
            foreach (var line in _createdTargetLines)
            {
                var assigned = await _db.BookingContainerLines.AsNoTracking()
                    .Where(l => l.BookingContainerLineId == line.BookingContainerLineId)
                    .Select(l => l.AssignedQty).FirstOrDefaultAsync(ct);
                var status = assigned <= 0 ? "Pending"
                    : assigned >= line.RequestedQty ? "Assigned" : "PartiallyAssigned";
                if (line.Status != status) { line.Status = status; lineStatusFixed = true; }
            }
            if (lineStatusFixed) await _db.SaveChangesAsync(ct);

            /* إعادة حساب تكلفة الطرفين: تحديث المصروفات والتوزيع يشغّل
               حساب التكلفة في قاعدة البيانات. وإن لم يكن للرحلة مصروف
               ولا توزيع، تُلمس عملية التوزيع بسطر صفري يُحذف فورًا
               حتى يُعاد حساب الطرفين على أي حال. */
            if (expensesMoved == 0 && !allocationTouched)
            {
                foreach (var opId in new[] { id, target.OperationId })
                {
                    var pulse = new TripCostAllocation
                    {
                        TripId = tripId, OperationId = opId,
                        AllocationBasis = "Manual", AllocationPercent = 0,
                        AllocatedAmount = 0, CreatedBy = CurrentUserId()
                    };
                    _db.TripCostAllocations.Add(pulse);
                    await _db.SaveChangesAsync(ct);
                    _db.TripCostAllocations.Remove(pulse);
                    await _db.SaveChangesAsync(ct);
                }
            }

            var sourceCostAfter = await _db.Operations.AsNoTracking()
                .Where(o => o.OperationId == id).Select(o => o.ActualCost)
                .FirstOrDefaultAsync(ct);
            var targetCostAfter = await _db.Operations.AsNoTracking()
                .Where(o => o.OperationId == target.OperationId).Select(o => o.ActualCost)
                .FirstOrDefaultAsync(ct);

            // ── سجل المراجعة داخل المعاملة نفسها ──
            _db.AuditLogs.Add(new AuditLog
            {
                UserId = CurrentUserId() > 0 ? CurrentUserId() : null,
                Action = AuditActions.Update,
                EntityType = "TripMove",
                EntityId = trip.TripNumber,
                OldValues = JsonSerializer.Serialize(new
                {
                    sourceOperationId = id,
                    sourceOperationNumber = source.OperationNumber,
                    sourceCustomerId = source.CustomerId,
                    sourceActualCostBefore = sourceCostBefore,
                    targetActualCostBefore = targetCostBefore
                }),
                NewValues = JsonSerializer.Serialize(new
                {
                    tripId,
                    tripNumber = trip.TripNumber,
                    targetOperationId = target.OperationId,
                    targetOperationNumber = target.OperationNumber,
                    targetCustomerId = target.CustomerId,
                    targetBookingNumber = newBooking?.BookingNumber,
                    reason,
                    expensesMoved,
                    containersMoved,
                    openCustodies = custodyNumbers,
                    sourceActualCostAfter = sourceCostAfter,
                    targetActualCostAfter = targetCostAfter
                }),
                Description = $"نقل الرحلة {trip.TripNumber} من الطلب {source.OperationNumber} " +
                              $"إلى الطلب {target.OperationNumber} — السبب: {reason}",
                CreatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);

            return Ok(new
            {
                message = $"تم نقل الرحلة {trip.TripNumber} إلى الطلب {target.OperationNumber}",
                targetOperationId = target.OperationId,
                targetOperationNumber = target.OperationNumber,
                targetBookingNumber = newBooking?.BookingNumber,
                expensesMoved,
                containersMoved,
                openCustodies = custodyNumbers
            });
        }
        catch
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }
    }

    /* توزيع التكلفة: سطر العملية الأصلية ينتقل، وإن وُجد سطر للمستقبِل
       على الرحلة نفسها يُدمج فيه. وإن لم يوجد توزيع أصلًا وكانت للرحلة
       مصروفات عامة غير مرتبطة بعملية وأصبحت الرحلة في المستقبِل وحده،
       يُنشأ توزيع كامل عليه حتى تحمل تكلفتها. */
    private async Task<bool> MoveAllocationAsync(long sourceId, long tripId,
        long targetId, CancellationToken ct)
    {
        var sourceAlloc = await _db.TripCostAllocations
            .FirstOrDefaultAsync(a => a.TripId == tripId && a.OperationId == sourceId, ct);
        if (sourceAlloc is not null)
        {
            var targetAlloc = await _db.TripCostAllocations
                .FirstOrDefaultAsync(a => a.TripId == tripId && a.OperationId == targetId, ct);
            if (targetAlloc is null)
            {
                sourceAlloc.OperationId = targetId;
                sourceAlloc.UpdatedAt = DateTime.UtcNow;
                sourceAlloc.UpdatedBy = CurrentUserId();
            }
            else
            {
                targetAlloc.AllocatedAmount += sourceAlloc.AllocatedAmount;
                targetAlloc.AllocationPercent = Math.Min(100m,
                    targetAlloc.AllocationPercent + sourceAlloc.AllocationPercent);
                targetAlloc.UpdatedAt = DateTime.UtcNow;
                targetAlloc.UpdatedBy = CurrentUserId();
                _db.TripCostAllocations.Remove(sourceAlloc);
            }
            return true;
        }

        var anyAlloc = await _db.TripCostAllocations.AnyAsync(a => a.TripId == tripId, ct);
        if (anyAlloc) return false;

        var otherLinks = await _db.TripOperations.CountAsync(
            to => to.TripId == tripId && to.OperationId != sourceId
                  && to.OperationId != targetId && to.Status != "Cancelled", ct);
        if (otherLinks > 0) return false;

        var generalTotal = await _db.Expenses
            .Where(e => e.TripId == tripId && e.OperationId == null
                        && e.Status != "Cancelled" && !e.IsDeleted)
            .SumAsync(e => (decimal?)e.Amount, ct) ?? 0m;
        if (generalTotal <= 0) return false;

        _db.TripCostAllocations.Add(new TripCostAllocation
        {
            TripId = tripId, OperationId = targetId, AllocationBasis = "Manual",
            AllocationPercent = 100m, AllocatedAmount = generalTotal,
            Notes = "توزيع كامل عند نقل الرحلة",
            CreatedBy = CurrentUserId()
        });
        return true;
    }

    /* الحاويات: لا رابط صريحًا بين الرحلة والحاوية، فتُحدَّد حاوية الرحلة
       بترتيبها بين رحلات الملف متى تساوى عدد الرحلات والحاويات، أو كل
       الحاويات إن كانت الرحلة وحدها في الملف. وإن تعذّر التحديد لا تُنقل
       حاوية بعينها، ويُنشأ سطر مطابق بعدد حاوية واحدة في حجز المستقبِل
       متى وُجد سطر في حجز الأصل. السطر الأصلي يُنقص عدده، وإن صار صفرًا
       يُعلَّم ملغى بملاحظة النقل — لا حذف صامت. */
    private async Task<int> MoveContainersAsync(Operation source, Trip trip,
        Operation target, string today, string reason, CancellationToken ct)
    {
        var containers = await TripContainersAsync(source.OperationId, trip.TripId, ct, tracked: true);
        var targetBooking = target.BookingId is null ? null
            : await _db.Bookings.FirstOrDefaultAsync(b => b.BookingId == target.BookingId, ct);

        var nextSeq = await _db.OperationContainers
            .Where(oc => oc.OperationId == target.OperationId)
            .Select(oc => (int?)oc.MovementSequence).MaxAsync(ct) ?? 0;

        var nextLineNo = targetBooking is null ? 0
            : await _db.BookingContainerLines
                .Where(l => l.BookingId == targetBooking.BookingId)
                .Select(l => (int?)l.LineNo).MaxAsync(ct) ?? 0;

        var createdLines = new Dictionary<int, BookingContainerLine>();

        async Task<BookingContainerLine?> TargetLineAsync(int containerTypeId,
            BookingContainerLine? from)
        {
            if (targetBooking is null) return null;
            if (createdLines.TryGetValue(containerTypeId, out var existing))
            {
                existing.RequestedQty += 1;
                return existing;
            }
            var line = new BookingContainerLine
            {
                BookingId = targetBooking.BookingId,
                LineNo = ++nextLineNo,
                ContainerTypeId = containerTypeId,
                RequestedQty = 1,   // الحاوية الأولى، ويُزاد مع كل حاوية أخرى
                WeightKg = from?.WeightKg,
                GuaranteePerContainer = from?.GuaranteePerContainer,
                Status = "Pending",
                Notes = $"واردة مع الرحلة {trip.TripNumber} من الطلب {source.OperationNumber} بتاريخ {today} — السبب: {reason}",
                CreatedBy = CurrentUserId()
            };
            _db.BookingContainerLines.Add(line);
            await _db.SaveChangesAsync(ct);
            createdLines[containerTypeId] = line;
            _createdTargetLines.Add(line);
            return line;
        }

        foreach (var oc in containers)
        {
            var detail = oc.BookingContainerDetail;
            var sourceLine = detail?.BookingContainerLine;
            var typeId = sourceLine?.ContainerTypeId ?? oc.Container?.ContainerTypeId;

            if (typeId is int tid && await TargetLineAsync(tid, sourceLine) is { } newLine)
            {
                var newDetail = new BookingContainerDetail
                {
                    BookingContainerLineId = newLine.BookingContainerLineId,
                    ContainerId = detail?.ContainerId ?? oc.ContainerId,
                    ContainerNumberText = detail?.ContainerNumberText ?? oc.Container?.ContainerNumber,
                    SealNumber = detail?.SealNumber,
                    ShippingLine = detail?.ShippingLine,
                    Blnumber = detail?.Blnumber ?? oc.Blnumber,
                    BookingReference = detail?.BookingReference,
                    WeightKg = detail?.WeightKg,
                    Status = detail?.Status is "Cancelled" ? "Pending" : detail?.Status ?? "Pending",
                    Notes = $"واردة مع الرحلة {trip.TripNumber} من الطلب {source.OperationNumber} بتاريخ {today}",
                    CreatedBy = CurrentUserId()
                };
                _db.BookingContainerDetails.Add(newDetail);
                await _db.SaveChangesAsync(ct);
                oc.BookingContainerDetailId = newDetail.BookingContainerDetailId;
            }

            if (detail is not null)
            {
                detail.Status = "Cancelled";
                detail.Notes = AppendNote(detail.Notes,
                    $"نُقلت مع الرحلة {trip.TripNumber} إلى الطلب {target.OperationNumber} بتاريخ {today}", 500);
                detail.UpdatedAt = DateTime.UtcNow;
                detail.UpdatedBy = CurrentUserId();
            }
            if (sourceLine is not null)
                ReduceSourceLine(sourceLine, 1, trip, target, today);

            oc.OperationId = target.OperationId;
            oc.MovementSequence = ++nextSeq;
            oc.Notes = AppendNote(oc.Notes,
                $"نُقلت مع الرحلة {trip.TripNumber} من الطلب {source.OperationNumber} بتاريخ {today}", 500);
        }

        /* تعذّر تحديد حاوية بعينها: سطر مطابق واحد في المستقبِل
           يقابله إنقاص سطر الأصل، متى وُجد الطرفان. */
        if (containers.Count == 0 && source.BookingId is not null && targetBooking is not null)
        {
            var sourceLine = await _db.BookingContainerLines
                .Where(l => l.BookingId == source.BookingId && l.Status != "Cancelled")
                .OrderBy(l => l.LineNo)
                .FirstOrDefaultAsync(ct);
            if (sourceLine is not null &&
                await TargetLineAsync(sourceLine.ContainerTypeId, sourceLine) is { } newLine)
            {
                ReduceSourceLine(sourceLine, 1, trip, target, today);
            }
        }

        return containers.Count;
    }

    private void ReduceSourceLine(BookingContainerLine line, int qty,
        Trip trip, Operation target, string today)
    {
        if (line.RequestedQty > qty)
        {
            line.RequestedQty -= qty;
            line.Notes = AppendNote(line.Notes,
                $"نُقلت حاوية مع الرحلة {trip.TripNumber} إلى الطلب {target.OperationNumber} بتاريخ {today}", 500);
        }
        else
        {
            line.Status = "Cancelled";
            if (!_sourceLinesToCancel.Contains(line)) _sourceLinesToCancel.Add(line);
            line.Notes = AppendNote(line.Notes,
                $"نُقلت مع الرحلة {trip.TripNumber} إلى الطلب {target.OperationNumber} بتاريخ {today}", 500);
        }
    }

    // ═══════════════ استعلامات مشتركة ═══════════════

    private async Task<(Operation Source, Trip Trip, TripOperation Link)?> LoadContextAsync(
        long operationId, long tripId, CancellationToken ct, bool tracked = false)
    {
        var linkQuery = tracked ? _db.TripOperations : _db.TripOperations.AsNoTracking();
        var link = await linkQuery.FirstOrDefaultAsync(
            to => to.OperationId == operationId && to.TripId == tripId
                  && to.Status != "Cancelled", ct);
        if (link is null) return null;

        var opQuery = tracked ? _db.Operations : _db.Operations.AsNoTracking();
        var source = await opQuery.FirstOrDefaultAsync(
            o => o.OperationId == operationId && !o.IsDeleted, ct);
        var tripQuery = tracked ? _db.Trips : _db.Trips.AsNoTracking();
        var trip = await tripQuery.FirstOrDefaultAsync(
            t => t.TripId == tripId && !t.IsDeleted, ct);
        if (source is null || trip is null) return null;
        return (source, trip, link);
    }

    /* فواتير عميل صادرة أو مُرسلة على العملية أو على مصروفات الرحلة.
       الإشعارات الدائنة مستثناة. */
    private async Task<List<string>> BlockingInvoicesAsync(long operationId, long tripId,
        CancellationToken ct)
    {
        var tripExpenseIds = await _db.Expenses.AsNoTracking()
            .Where(e => e.TripId == tripId).Select(e => e.ExpenseId).ToListAsync(ct);

        var byOperation = await _db.InvoiceOperations.AsNoTracking()
            .Where(io => io.OperationId == operationId
                         && !io.Invoice.IsDeleted
                         && io.Invoice.DocumentTypeCode != "CreditNote"
                         && (io.Invoice.Status == "Issued" || io.Invoice.Status == "Sent"))
            .Select(io => io.Invoice.InvoiceNumber).ToListAsync(ct);

        var byItem = await _db.InvoiceItems.AsNoTracking()
            .Where(ii => (ii.OperationId == operationId
                          || (ii.ExpenseId != null && tripExpenseIds.Contains(ii.ExpenseId.Value)))
                         && !ii.Invoice.IsDeleted
                         && ii.Invoice.DocumentTypeCode != "CreditNote"
                         && (ii.Invoice.Status == "Issued" || ii.Invoice.Status == "Sent"))
            .Select(ii => ii.Invoice.InvoiceNumber).ToListAsync(ct);

        return byOperation.Concat(byItem).Distinct().OrderBy(n => n).ToList();
    }

    private async Task<List<string>> DraftInvoicesAsync(long operationId, long tripId,
        CancellationToken ct)
    {
        var tripExpenseIds = await _db.Expenses.AsNoTracking()
            .Where(e => e.TripId == tripId).Select(e => e.ExpenseId).ToListAsync(ct);

        var byOperation = await _db.InvoiceOperations.AsNoTracking()
            .Where(io => io.OperationId == operationId
                         && !io.Invoice.IsDeleted
                         && io.Invoice.DocumentTypeCode != "CreditNote"
                         && (io.Invoice.Status == "Draft" || io.Invoice.Status == "Approved"))
            .Select(io => io.Invoice.InvoiceNumber).ToListAsync(ct);

        var byItem = await _db.InvoiceItems.AsNoTracking()
            .Where(ii => (ii.OperationId == operationId
                          || (ii.ExpenseId != null && tripExpenseIds.Contains(ii.ExpenseId.Value)))
                         && !ii.Invoice.IsDeleted
                         && ii.Invoice.DocumentTypeCode != "CreditNote"
                         && (ii.Invoice.Status == "Draft" || ii.Invoice.Status == "Approved"))
            .Select(ii => ii.Invoice.InvoiceNumber).ToListAsync(ct);

        return byOperation.Concat(byItem).Distinct().OrderBy(n => n).ToList();
    }

    private async Task<List<string>> SupplierInvoiceNumbersAsync(long tripId, CancellationToken ct) =>
        await _db.SupplierInvoiceItems.AsNoTracking()
            .Where(si => si.TripId == tripId && !si.SupplierInvoice.IsDeleted
                         && si.SupplierInvoice.Status == "Approved")
            .Select(si => si.SupplierInvoice.SupplierInvoiceNumber)
            .Distinct().OrderBy(n => n).ToListAsync(ct);

    private async Task<List<CustodyInfo>> OpenCustodiesAsync(long tripId, CancellationToken ct) =>
        await _db.DriverCustodies.AsNoTracking()
            .Where(c => c.TripId == tripId && !c.IsDeleted
                        && (c.Status == "Open" || c.Status == "PartiallySettled"
                            || c.Status == "Submitted" || c.Status == "Approved"))
            .OrderBy(c => c.CustodyId)
            .Select(c => new CustodyInfo(c.CustodyNumber,
                c.AmountIssued + c.AdditionalDue - c.AmountSpent - c.AmountReturned,
                c.Status))
            .ToListAsync(ct);

    private async Task<List<Expense>> TripExpensesAsync(long operationId, long tripId,
        CancellationToken ct) =>
        await _db.Expenses.AsNoTracking()
            .Where(e => e.TripId == tripId && e.OperationId == operationId && !e.IsDeleted)
            .ToListAsync(ct);

    private async Task<List<OperationContainer>> TripContainersAsync(long operationId,
        long tripId, CancellationToken ct, bool tracked = false)
    {
        var links = await _db.TripOperations.AsNoTracking()
            .Where(to => to.OperationId == operationId && to.Status != "Cancelled")
            .OrderBy(to => to.SequenceNo).ThenBy(to => to.TripId)
            .Select(to => to.TripId).ToListAsync(ct);
        var index = links.IndexOf(tripId);
        if (index < 0) return new List<OperationContainer>();

        var query = tracked ? _db.OperationContainers : _db.OperationContainers.AsNoTracking();
        var containers = await query
            .Include(oc => oc.Container).ThenInclude(c => c!.ContainerType)
            .Include(oc => oc.BookingContainerDetail)
                .ThenInclude(d => d!.BookingContainerLine)
                .ThenInclude(l => l.ContainerType)
            .Where(oc => oc.OperationId == operationId && oc.Status != "Cancelled")
            .OrderBy(oc => oc.MovementSequence).ThenBy(oc => oc.OperationContainerId)
            .ToListAsync(ct);

        if (links.Count == 1) return containers;
        if (containers.Count == links.Count) return new List<OperationContainer> { containers[index] };
        return new List<OperationContainer>();
    }
}
