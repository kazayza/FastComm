using System.Security.Claims;
using FastCom.Domain.Entities;
using FastCom.Infrastructure.Persistence;
using FastCom.Server.Auth;
using FastCom.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FastCom.Server.Controllers.Operations;

/// <summary>
/// الحجوزات — طلب العميل قبل ما يتحول لعملية نقل.
/// الحالة: Draft → Confirmed → Assigned → InProgress → Completed (أو Cancelled).
/// </summary>
[ApiController]
[Route("api/bookings")]
[Authorize]
public class BookingsController : ControllerBase
{
    private readonly FastComDbContext _db;
    private readonly IAuditService _audit;
    private readonly INumberingService _numbers;
    private readonly IPermissionService _perms;

    public BookingsController(FastComDbContext db, INumberingService numbers, IPermissionService perms, IAuditService audit)
    { _db = db; _audit = audit; _numbers = numbers; _perms = perms; }

    private int CurrentUserId() =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : -1;

    private static string? B(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static DateOnly? D(string? s) => DateOnly.TryParse(s, out var d) ? d : null;

    /// <summary>BranchId من التوكن، ولو مافيش → أول فرع (الافتراضي MAIN).</summary>
    private async Task<int?> ResolveBranchIdAsync(CancellationToken ct)
    {
        if (int.TryParse(User.FindFirstValue("branchId"), out var b) && b > 0) return b;
        return await _db.Branches.AsNoTracking()
            .OrderBy(x => x.BranchId).Select(x => (int?)x.BranchId).FirstOrDefaultAsync(ct);
    }

    // ═══════════════ DTOs ═══════════════

    /* #82 — BookingContainerLineId = null يعنى سطر جديد، وقيمة يعنى سطر موجود بيتم تحديثه */
    public record BookingLineDto(int ContainerTypeId, int RequestedQty, decimal? WeightKg, string? Notes, decimal? GuaranteePerContainer,
        long? BookingContainerLineId = null);

    public record ContainerDetailDto(long? BookingContainerDetailId, long? ContainerId, string? ContainerNumber, string? SealNumber,
        string? ShippingLine, string? BLNumber, string? BookingReference, decimal? WeightKg, string? Notes,
        /* فهرس السطر الأم في مصفوفة Lines بتاعة الطلب — من غيره التفاصيل ما تتربطش بسطرها */
        int? LineIndex = null);

    public record BookingUpsert(
        int CustomerId, string? RequestedDate, int? ServiceId, int? PortId, int? DestinationId,
        int? TahteeqPortId, int? EndCustomerId, string? EndCustomerName, int? TripTypeId, string? CustomerReference, int? ContactId, string? Notes,
        List<BookingLineDto>? Lines, List<ContainerDetailDto>? ContainerDetails,
        int? GuaranteeSupplierId = null, int? ShippingAgentId = null,
        string? BookingReference = null, string? BLNumber = null);

    public record ListItem(
        long BookingId, string BookingNumber, string CustomerName, string? ServiceName,
        string? PortName, string? DestinationName, string? CustomerReference,
        DateOnly? RequestedDate, int ContainersQty, string Status, DateTime CreatedAt,
        string? TahteeqPortName);

    public record ContainerDetailItem(
        long BookingContainerDetailId, long? ContainerId, string? ContainerNumber,
        string? SealNumber, string? ShippingLine, string? BLNumber, string? BookingReference,
        decimal? WeightKg, string Status, string? Notes);

    public record LineItem(
        long BookingContainerLineId, int LineNo, int ContainerTypeId, string ContainerTypeName,
        int RequestedQty, int AssignedQty, decimal? WeightKg, string Status, string? Notes,
        List<ContainerDetailItem>? ContainerDetails, decimal? GuaranteePerContainer);

    public record Detail(
        long BookingId, string BookingNumber, int CustomerId, string CustomerName,
        string? RequestedDate, int? ServiceId, string? ServiceName, int? PortId, string? PortName,
        int? DestinationId, string? DestinationName, int? TahteeqPortId, string? TahteeqPortName,
        int? EndCustomerId, string? EndCustomerName, int? TripTypeId, string? TripTypeName,
        string? CustomerReference, int? ContactId, string? Notes, string Status, DateTime CreatedAt,
        int? ShippingAgentId, string? ShippingAgentName, int? GuaranteeSupplierId, string? GuaranteeSupplierName,
        string? BookingReference, string? BLNumber);

    public record DetailResponse(Detail Booking, List<LineItem> Lines);

    // ═══════════════ LIST ═══════════════

    [HttpGet]
    [Authorize(Policy = "PERM:BOOKING.VIEW")]
    public async Task<IActionResult> List(
        [FromQuery] string? status, [FromQuery] string? q, [FromQuery] int take = 200, CancellationToken ct = default)
    {
        if (take is < 1 or > 500) take = 200;

        var query = _db.Bookings.AsNoTracking().Where(b => !b.IsDeleted);

        if (!string.IsNullOrWhiteSpace(status) && status != "all")
            query = query.Where(b => b.Status == status);

        if (!string.IsNullOrWhiteSpace(q))
        {
            var s = q.Trim();
            query = query.Where(b =>
                b.BookingNumber.Contains(s) ||
                b.Customer.NameAr.Contains(s) ||
                (b.CustomerReference != null && b.CustomerReference.Contains(s)));
        }

        var rows = await query
            .OrderByDescending(b => b.BookingId)
            .Take(take)
            .Select(b => new ListItem(
                b.BookingId, b.BookingNumber, b.Customer.NameAr,
                b.Service != null ? b.Service.NameAr : null,
                b.Port != null ? b.Port.NameAr : null,
                b.Destination != null ? b.Destination.NameAr : null,
                b.CustomerReference,
                b.RequestedDate,
                b.BookingContainerLines.Where(l => l.Status != "Cancelled").Sum(l => l.RequestedQty),
                b.Status, b.CreatedAt,
                b.TahteeqPort != null ? b.TahteeqPort.NameAr : null))
            .ToListAsync(ct);

        return Ok(rows);
    }

    // ═══════════════ GET ONE ═══════════════

    [HttpGet("{id:long}")]
    [Authorize(Policy = "PERM:BOOKING.VIEW")]
    public async Task<IActionResult> Get(long id, CancellationToken ct)
    {
        var b = await _db.Bookings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.BookingId == id && !x.IsDeleted, ct);
        if (b is null) return NotFound(new { message = "الحجز مش موجود" });

        var customerName = await _db.Customers.AsNoTracking()
            .Where(c => c.CustomerId == b.CustomerId).Select(c => c.NameAr).FirstOrDefaultAsync(ct) ?? "";

        var lines = await _db.BookingContainerLines.AsNoTracking()
            .Where(l => l.BookingId == id)
            .OrderBy(l => l.LineNo)
            .Select(l => new LineItem(
                l.BookingContainerLineId, l.LineNo, l.ContainerTypeId, l.ContainerType.NameAr,
                l.RequestedQty, l.AssignedQty, l.WeightKg, l.Status, l.Notes, null, l.GuaranteePerContainer))
            .ToListAsync(ct);

        /* 🔴 الحاويات الفعلية */
        var lineIds = lines.Select(l => l.BookingContainerLineId).ToList();
        var details = await _db.BookingContainerDetails.AsNoTracking()
            .Where(d => lineIds.Contains(d.BookingContainerLineId))
            .OrderBy(d => d.BookingContainerDetailId)
            .Select(d => new { d.BookingContainerLineId, d.BookingContainerDetailId, d.ContainerId,
                d.ContainerNumberText, d.SealNumber, d.ShippingLine, BLNumber = d.Blnumber, d.BookingReference,
                d.WeightKg, d.Status, d.Notes })
            .ToListAsync(ct);

        /* نربط الحاويات بالسطور */
        var linesWithDetails = lines.Select(l => l with
        {
            ContainerDetails = details.Where(d => d.BookingContainerLineId == l.BookingContainerLineId)
                .Select(d => new ContainerDetailItem(
                    d.BookingContainerDetailId, d.ContainerId, d.ContainerNumberText,
                    d.SealNumber, d.ShippingLine, d.BLNumber, d.BookingReference,
                    d.WeightKg, d.Status, d.Notes))
                .ToList()
        }).ToList();

        var names = await LookupNamesAsync(b, ct);

        string? agentName = null, guarSupName = null;
        if (b.ShippingAgentId is not null)
            agentName = await _db.ShippingAgents.AsNoTracking()
                .Where(s => s.ShippingAgentId == b.ShippingAgentId)
                .Select(s => s.NameAr).FirstOrDefaultAsync(ct);
        if (b.GuaranteeSupplierId is not null)
            guarSupName = await _db.Suppliers.AsNoTracking()
                .Where(s => s.SupplierId == b.GuaranteeSupplierId)
                .Select(s => s.NameAr).FirstOrDefaultAsync(ct);

        var endCustomerDisplay = B(b.EndCustomerName) ?? names.EndCustomer;
        var detail = new Detail(
            b.BookingId, b.BookingNumber, b.CustomerId, customerName,
            b.RequestedDate?.ToString("yyyy-MM-dd"), b.ServiceId, names.Service,
            b.PortId, names.Port, b.DestinationId, names.Destination,
            b.TahteeqPortId, names.TahteeqPort, b.EndCustomerId, endCustomerDisplay, b.TripTypeId, names.TripType, b.CustomerReference, b.ContactId,
            b.Notes, b.Status, b.CreatedAt,
            b.ShippingAgentId, agentName, b.GuaranteeSupplierId, guarSupName,
            b.BookingReference, b.BLNumber);

        return Ok(new DetailResponse(detail, linesWithDetails));
    }

    private async Task<(string? Service, string? Port, string? Destination, string? TahteeqPort, string? EndCustomer, string? TripType)>
        LookupNamesAsync(Booking b, CancellationToken ct)
    {
        string? svc = null, port = null, dest = null, tah = null, endCust = null, tt = null;
        if (b.ServiceId is not null)
            svc = await _db.Services.AsNoTracking().Where(x => x.ServiceId == b.ServiceId)
                .Select(x => x.NameAr).FirstOrDefaultAsync(ct);
        if (b.PortId is not null)
            port = await _db.Ports.AsNoTracking().Where(x => x.PortId == b.PortId)
                .Select(x => x.NameAr).FirstOrDefaultAsync(ct);
        if (b.DestinationId is not null)
            dest = await _db.Destinations.AsNoTracking().Where(x => x.DestinationId == b.DestinationId)
                .Select(x => x.NameAr).FirstOrDefaultAsync(ct);
        if (b.TahteeqPortId is not null)
            tah = await _db.Ports.AsNoTracking().Where(x => x.PortId == b.TahteeqPortId)
                .Select(x => x.NameAr).FirstOrDefaultAsync(ct);
        if (b.EndCustomerId is not null)
            endCust = await _db.Customers.AsNoTracking().Where(x => x.CustomerId == b.EndCustomerId)
                .Select(x => x.NameAr).FirstOrDefaultAsync(ct);
        if (b.TripTypeId is not null)
            tt = await _db.TripTypes.AsNoTracking().Where(x => x.TripTypeId == b.TripTypeId)
                .Select(x => x.NameAr).FirstOrDefaultAsync(ct);
        return (svc, port, dest, tah, endCust, tt);
    }

    // ═══════════════ CREATE ═══════════════

    [HttpPost]
    [Authorize(Policy = "PERM:BOOKING.CREATE")]
    public async Task<IActionResult> Create([FromBody] BookingUpsert req, CancellationToken ct)
    {
        var err = await ValidateAsync(req, ct);
        if (err is not null) return BadRequest(new { message = err });

        var branchId = await ResolveBranchIdAsync(ct);
        if (branchId is null) return BadRequest(new { message = "مافيش فرع معرّف في النظام" });

        var b = new Booking
        {
            BookingNumber   = await _numbers.NextAsync("BOOKING", ct),
            BranchId        = branchId.Value,
            CustomerId      = req.CustomerId,
            RequestedDate   = D(req.RequestedDate),
            ServiceId       = req.ServiceId,
            PortId          = req.PortId,
            DestinationId   = req.DestinationId,
            TahteeqPortId   = req.TahteeqPortId,
            EndCustomerId   = req.EndCustomerId,
            EndCustomerName = req.EndCustomerId is null ? B(req.EndCustomerName) : null,
            TripTypeId      = req.TripTypeId,
            CustomerReference = B(req.CustomerReference),
            BookingReference  = B(req.BookingReference),
            BLNumber          = B(req.BLNumber),
            ContactId       = req.ContactId,
            ShippingAgentId   = req.ShippingAgentId,
            GuaranteeSupplierId = req.GuaranteeSupplierId,
            Notes           = B(req.Notes),
            Status          = "Draft",
            CreatedBy       = CurrentUserId()
        };
        // 🔴 Atomicity: الحجز + بنوده في معاملة واحدة
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            _db.Bookings.Add(b);
            await _db.SaveChangesAsync(ct);

            var createdLines = AddLines(b.BookingId, req.Lines!, CurrentUserId());
            await _db.SaveChangesAsync(ct);   // معرفات السطور تتولد قبل ربط التفاصيل بيها
            AddContainerDetails(createdLines, req.ContainerDetails, CurrentUserId());
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }

        await _audit.LogAsync(FastCom.Server.Services.AuditActions.Create, "Booking", null, description: "إنشاء حجز", ct: ct);

        return Ok(new { id = b.BookingId, number = b.BookingNumber,
            message = $"✅ تم تسجيل الحجز برقم {b.BookingNumber}" });
    }

    // ═══════════════ UPDATE ═══════════════

    [HttpPut("{id:long}")]
    [Authorize(Policy = "PERM:BOOKING.EDIT")]
    public async Task<IActionResult> Update(long id, [FromBody] BookingUpsert req, CancellationToken ct)
    {
        var err = await ValidateAsync(req, ct);
        if (err is not null) return BadRequest(new { message = err });

        var b = await _db.Bookings.FirstOrDefaultAsync(x => x.BookingId == id && !x.IsDeleted, ct);
        if (b is null) return NotFound(new { message = "الحجز غير موجود" });

        if (b.Status is not ("Draft" or "Confirmed" or "Assigned"))
            {
            await _audit.LogAsync(FastCom.Server.Services.AuditActions.Update, "Booking", null, description: "تعديل حجز", ct: ct);
            return BadRequest(new { message = $"حالة الحجز «{b.Status}» لا تسمح بالتعديل — التعديل للحجوزات المسودة أو المؤكدة أو المُعيّنة فقط" });
            }

        b.CustomerId      = req.CustomerId;
        b.RequestedDate   = D(req.RequestedDate);
        b.ServiceId       = req.ServiceId;
        b.PortId          = req.PortId;
        b.DestinationId   = req.DestinationId;
        b.TahteeqPortId   = req.TahteeqPortId;
        b.EndCustomerId   = req.EndCustomerId;
        b.EndCustomerName = req.EndCustomerId is null ? B(req.EndCustomerName) : null;
        b.TripTypeId      = req.TripTypeId;
        b.CustomerReference = B(req.CustomerReference);
        b.BookingReference  = B(req.BookingReference);
        b.BLNumber          = B(req.BLNumber);
        b.ContactId       = req.ContactId;
        b.ShippingAgentId     = req.ShippingAgentId;
        b.GuaranteeSupplierId = req.GuaranteeSupplierId;
        b.Notes           = B(req.Notes);
        b.UpdatedAt       = DateTime.UtcNow;
        b.UpdatedBy       = CurrentUserId();

        /* #82 — الفحص (قراءة فقط) قبل المعاملة:
           السطور الموجودة + أي سطر له حاويات فعلية (ده ممنوع يتمسح) */
        List<BookingContainerLine> checkLines = new();
        HashSet<long> linesWithDetails = new();
        if (req.Lines is not null || req.ContainerDetails is not null)
        {
            checkLines = await _db.BookingContainerLines
                .Where(l => l.BookingId == id).ToListAsync(ct);
            if (checkLines.Count > 0)
            {
                var lineIds = checkLines.Select(l => l.BookingContainerLineId).ToList();
                linesWithDetails = (await _db.BookingContainerDetails.AsNoTracking()
                    .Where(d => lineIds.Contains(d.BookingContainerLineId))
                    .Select(d => d.BookingContainerLineId)
                    .Distinct().ToListAsync(ct)).ToHashSet();
            }
        }

        /* #82 — مفيش قفل للسطور تاني. بدل «امسح الكل وأعِد» (اللي كان بيتيم تفاصيل الحاويات)
           بنعمل مقارنة: الموجود بيتحدّث، الجديد بيتضاف، والمحذوف بيتشال بس لو ملوش تفاصيل. */

        // 🔴 Atomicity
        var keptLinesWithDetails = 0;
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            if (req.Lines is not null)
            {
                var map = DiffLines(id, req.Lines, checkLines, linesWithDetails, CurrentUserId(), out keptLinesWithDetails);
                await _db.SaveChangesAsync(ct);   // عشان السطور الجديدة تاخد معرّفها

                /* #82 — Upsert مش Add: السطور بقت بتفضل موجودة بعد التعديل،
                   فلو ضيفنا تفاصيل بـ Add هتتكرر كل مرة نحفظ.
                   Upsert بيطابق بالمعرّف → يعدّل الموجود، يضيف الجديد، ويمسح اللي اتشال. */
                var ordered = map.OrderBy(x => x.ReqIndex).Select(x => x.Line).ToList();
                if (req.ContainerDetails is not null)
                    UpsertContainerDetails(id, ordered, req.ContainerDetails, CurrentUserId());
            }
            else if (req.ContainerDetails is not null)
            {
                UpsertContainerDetails(id, checkLines.OrderBy(l => l.LineNo).ToList(), req.ContainerDetails, CurrentUserId());
            }

            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }

        return Ok(new { message = "تم حفظ التعديل", keptLinesWithDetails });
    }

    /* #82 — مقارنة السطور بدل مسحها وإعادة إنشائها.
       بيرجع خريطة (فهرس الطلب → السطر) للسطور الجديدة **والموجودة**،
       عشان تفاصيل الحاويات تتربط بسطرها الصح في الحالتين. */
    private List<(int ReqIndex, BookingContainerLine Line)> DiffLines(
        long bookingId, List<BookingLineDto> reqLines, List<BookingContainerLine> existing,
        HashSet<long> linesWithDetails, int userId, out int keptWithDetails)
    {
        keptWithDetails = 0;
        var map   = new List<(int, BookingContainerLine)>();
        var byId  = existing.ToDictionary(l => l.BookingContainerLineId);
        var seen  = new HashSet<long>();
        var no    = 0;

        for (var i = 0; i < reqLines.Count; i++)
        {
            var l = reqLines[i];
            if (l.RequestedQty < 1 || l.ContainerTypeId <= 0) continue;
            no++;

            if (l.BookingContainerLineId is not null && byId.TryGetValue(l.BookingContainerLineId.Value, out var cur))
            {
                // سطر موجود → حدّثه
                cur.ContainerTypeId       = l.ContainerTypeId;
                cur.RequestedQty          = l.RequestedQty;
                cur.WeightKg              = l.WeightKg is > 0 ? l.WeightKg : null;
                cur.GuaranteePerContainer = l.GuaranteePerContainer is > 0 ? l.GuaranteePerContainer : null;
                cur.Notes                 = B(l.Notes);
                cur.LineNo                = no;
                seen.Add(cur.BookingContainerLineId);
                map.Add((i, cur));
            }
            else
            {
                // سطر جديد → ضيفه
                var line = new BookingContainerLine
                {
                    BookingId             = bookingId,
                    LineNo                = no,
                    ContainerTypeId       = l.ContainerTypeId,
                    RequestedQty          = l.RequestedQty,
                    AssignedQty           = 0,
                    WeightKg              = l.WeightKg is > 0 ? l.WeightKg : null,
                    GuaranteePerContainer = l.GuaranteePerContainer is > 0 ? l.GuaranteePerContainer : null,
                    Status                = "Pending",
                    Notes                 = B(l.Notes),
                    CreatedBy             = userId
                };
                _db.BookingContainerLines.Add(line);
                map.Add((i, line));
            }
        }

        // السطور اللي اختفت من الطلب: بتتمسح بس لو ملهاش حاويات فعلية
        foreach (var old in existing.Where(l => !seen.Contains(l.BookingContainerLineId)))
        {
            // لو السطر له حاويات فعلية → ملحوط، مش هنيتّم تفاصيله
            // #102 — بس بنعدّه عشان الرد يقول للمستخدم إنه باقي، بدل ما يختفي الحذف بصمت
            if (linesWithDetails.Contains(old.BookingContainerLineId)) { keptWithDetails++; continue; }
            _db.BookingContainerLines.Remove(old);
        }
        return map;
    }

    /* بيرجع السطور اللي اتعملت فعلًا مربوطة بفهرسها في طلب الإدخال —
       عشان تفاصيل الحاويات تتربط بسطرها الحقيقي بعد الحفظ */
    private List<(int ReqIndex, BookingContainerLine Line)> AddLines(
        long bookingId, List<BookingLineDto> lines, int userId)
    {
        var created = new List<(int, BookingContainerLine)>();
        var no = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.RequestedQty < 1) continue;
            no++;
            var line = new BookingContainerLine
            {
                BookingId       = bookingId,
                LineNo          = no,
                ContainerTypeId = l.ContainerTypeId,
                RequestedQty    = l.RequestedQty,
                AssignedQty     = 0,
                WeightKg        = l.WeightKg is > 0 ? l.WeightKg : null,
                GuaranteePerContainer = l.GuaranteePerContainer is > 0 ? l.GuaranteePerContainer : null,
                Status          = "Pending",
                Notes           = B(l.Notes),
                CreatedBy       = userId
            };
            _db.BookingContainerLines.Add(line);
            created.Add((i, line));
        }
        return created;
    }

    private void AddContainerDetails(List<(int ReqIndex, BookingContainerLine Line)> createdLines,
                                     List<ContainerDetailDto>? details, int userId)
    {
        if (details is null || details.Count == 0 || createdLines.Count == 0) return;
        foreach (var d in details)
        {
            if (string.IsNullOrWhiteSpace(d.ContainerNumber) && d.ContainerId is null) continue;
            /* السطر الأم: بفهرس الطلب؛ ولو الفهرس غايب/بايظ والسطور سطر واحد يبقى هو */
            var parent = (d.LineIndex is int ix
                             ? createdLines.FirstOrDefault(x => x.ReqIndex == ix).Line
                             : null)
                         ?? (createdLines.Count == 1 ? createdLines[0].Line : createdLines[0].Line);
            _db.BookingContainerDetails.Add(new BookingContainerDetail
            {
                BookingContainerLineId = parent.BookingContainerLineId,
                ContainerId            = d.ContainerId,
                ContainerNumberText    = B(d.ContainerNumber),
                SealNumber             = B(d.SealNumber),
                ShippingLine           = B(d.ShippingLine),
                Blnumber               = B(d.BLNumber),
                BookingReference       = B(d.BookingReference),
                WeightKg               = d.WeightKg is > 0 ? d.WeightKg : null,
                Status                 = "Pending",
                Notes                  = B(d.Notes),
                CreatedBy              = userId
            });
        }
    }

    private void UpsertContainerDetails(long bookingId, List<BookingContainerLine> lines,
                                        List<ContainerDetailDto> details, int userId)
    {
        if (details.Count == 0 || lines.Count == 0) return;
        var lineIds = lines.Select(l => l.BookingContainerLineId).ToList();
        var existing = _db.BookingContainerDetails
            .Where(d => lineIds.Contains(d.BookingContainerLineId))
            .ToList();
        var seen = new HashSet<long>();

        foreach (var d in details)
        {
            if (string.IsNullOrWhiteSpace(d.ContainerNumber) && d.ContainerId is null && d.BookingContainerDetailId is null) continue;
            var parent = (d.LineIndex is int ix && ix >= 0 && ix < lines.Count)
                ? lines[ix]
                : lines[0];

            BookingContainerDetail? row = null;
            if (d.BookingContainerDetailId is long did)
                row = existing.FirstOrDefault(x => x.BookingContainerDetailId == did);
            if (row is not null)
            {
                row.ContainerId         = d.ContainerId;
                row.ContainerNumberText = B(d.ContainerNumber);
                row.SealNumber          = B(d.SealNumber);
                row.ShippingLine        = B(d.ShippingLine);
                row.Blnumber            = B(d.BLNumber);
                row.BookingReference    = B(d.BookingReference);
                row.WeightKg            = d.WeightKg is > 0 ? d.WeightKg : null;
                row.Notes               = B(d.Notes);
                row.UpdatedAt           = DateTime.UtcNow;
                row.UpdatedBy           = userId;
                seen.Add(row.BookingContainerDetailId);
            }
            else
            {
                _db.BookingContainerDetails.Add(new BookingContainerDetail
                {
                    BookingContainerLineId = parent.BookingContainerLineId,
                    ContainerId            = d.ContainerId,
                    ContainerNumberText    = B(d.ContainerNumber),
                    SealNumber             = B(d.SealNumber),
                    ShippingLine           = B(d.ShippingLine),
                    Blnumber               = B(d.BLNumber),
                    BookingReference       = B(d.BookingReference),
                    WeightKg               = d.WeightKg is > 0 ? d.WeightKg : null,
                    Status                 = "Pending",
                    Notes                  = B(d.Notes),
                    CreatedBy              = userId
                });
            }
        }

        // حذف التفاصيل التي أزالها المستخدم (لها Id ولم تُرسل)
        if (details.Count > 0)
        {
            var remove = existing.Where(e => !seen.Contains(e.BookingContainerDetailId)).ToList();
            if (remove.Count > 0) _db.BookingContainerDetails.RemoveRange(remove);
        }
    }

    // ═══════════════ STATUS ═══════════════

    [HttpPost("{id:long}/status")]
    public async Task<IActionResult> SetStatus(long id, [FromBody] StatusRequest req, CancellationToken ct)
    {
        var to = req?.To?.Trim();
        var policy = to switch
        {
            "Confirmed" => "BOOKING.CONFIRM",
            "Cancelled" => "BOOKING.CANCEL",
            "Assigned"  => "BOOKING.EDIT",
            "Draft"     => "BOOKING.EDIT",
            _           => null
        };
        if (policy is null)
            return BadRequest(new { message = "طلب غير صالح" });

        if (!await _perms.HasAsync(CurrentUserId(), policy, ct))
            return StatusCode(403, new { message = "ليس لديك صلاحية للحركة دي" });

        var b = await _db.Bookings.FirstOrDefaultAsync(x => x.BookingId == id && !x.IsDeleted, ct);
        if (b is null) return NotFound(new { message = "الحجز مش موجود" });

        if (!Allowed(b.Status, to!))
            return BadRequest(new { message = $"مش ممكن تنقل الحجز من {Ar(b.Status)} إلى {Ar(to!)}" });

        if (to == "Confirmed" && !await _db.BookingContainerLines.AnyAsync(l => l.BookingId == id, ct))
            return BadRequest(new { message = "ضيف حاوية واحدة على الأقل قبل التأكيد" });

        b.Status    = to!;
        b.UpdatedAt = DateTime.UtcNow;
        b.UpdatedBy = CurrentUserId();
        await _db.SaveChangesAsync(ct);

        return Ok(new { message = to == "Confirmed" ? "تم تأكيد الحجز"
                                : to == "Cancelled" ? "✅ اتلغى الحجز"
                                : "✅ اتحدثت الحالة" });
    }

    public record StatusRequest(string? To);

    /// <summary>الانتقالات المسموحة — Assigned/InProgress بتيجي من العمليات مش من هنا.</summary>
    private static bool Allowed(string from, string to) => (from, to) switch
    {
        ("Draft", "Confirmed")     => true,
        ("Draft", "Cancelled")     => true,
        ("Confirmed", "Cancelled") => true,
        ("Confirmed", "Draft")     => true,
        ("Cancelled", "Draft")     => true,
        _                          => false
    };

    private static string Ar(string s) => s switch
    {
        "Draft" => "مسودة", "Confirmed" => "مؤكد", "Assigned" => "متخصص",
        "InProgress" => "قيد التنفيذ", "Completed" => "مكتمل", "Cancelled" => "ملغي", _ => s
    };

    // ═══════════════ DELETE (ناعم) ═══════════════

    [HttpDelete("{id:long}")]
    [Authorize(Policy = "PERM:BOOKING.DELETE")]
    public async Task<IActionResult> Delete(long id, CancellationToken ct)
    {
        var b = await _db.Bookings.FirstOrDefaultAsync(x => x.BookingId == id && !x.IsDeleted, ct);
        if (b is null) return NotFound(new { message = "الحجز مش موجود" });

        if (b.Status is not ("Draft" or "Cancelled"))
            {
            await _audit.LogAsync(FastCom.Server.Services.AuditActions.Delete, "Booking", null, description: "حذف حجز", ct: ct);
            return BadRequest(new { message = $"حالة الحجز «{b.Status}» لا تسمح بالحذف — الحذف للمسودة أو الملغية بس" });
            }

        b.IsDeleted = true;
        b.DeletedAt = DateTime.UtcNow;
        b.DeletedBy = CurrentUserId();
        await _db.SaveChangesAsync(ct);
        return Ok(new { message = "✅ اتحذف الحجز" });
    }

    // ═══════════════ validation ═══════════════

    private async Task<string?> ValidateAsync(BookingUpsert? r, CancellationToken ct)
    {
        if (r is null) return "البيانات مش كاملة";
        if (r.CustomerId <= 0) return "لازم تختار العميل";

        var customerOk = await _db.Customers.AnyAsync(c => c.CustomerId == r.CustomerId && !c.IsDeleted, ct);
        if (!customerOk) return "العميل مش موجود";

        if (r.ContactId is not null)
        {
            var contactOk = await _db.CustomerContacts.AnyAsync(
                c => c.CustomerContactId == r.ContactId && c.CustomerId == r.CustomerId, ct);
            if (!contactOk) return "جهة الاتصال مش تابعة للعميل ده";
        }

        if (r.ServiceId is not null && !await _db.Services.AnyAsync(x => x.ServiceId == r.ServiceId, ct))
            return "الخدمة مش موجودة";
        if (r.PortId is not null && !await _db.Ports.AnyAsync(x => x.PortId == r.PortId, ct))
            return "الميناء مش موجود";
        if (r.DestinationId is not null && !await _db.Destinations.AnyAsync(x => x.DestinationId == r.DestinationId, ct))
            return "الجهة مش موجودة";
        if (r.TahteeqPortId is not null && !await _db.Ports.AnyAsync(x => x.PortId == r.TahteeqPortId, ct))
            return "ميناء التعتيق مش موجود";
        if (r.EndCustomerId is not null && !await _db.Customers.AnyAsync(x => x.CustomerId == r.EndCustomerId, ct))
            return "العميل النهائي مش موجود";
        if (r.TripTypeId is not null && !await _db.TripTypes.AnyAsync(x => x.TripTypeId == r.TripTypeId, ct))
            return "نوع الرحلة مش موجود";

        if (r.Lines is null || r.Lines.Count == 0) return "ضيف حاوية واحدة على الأقل";

        var typeIds = r.Lines.Select(l => l.ContainerTypeId).Distinct().ToList();
        var valid = await _db.ContainerTypes.Where(t => typeIds.Contains(t.ContainerTypeId))
            .Select(t => t.ContainerTypeId).ToListAsync(ct);
        if (valid.Count != typeIds.Count) return "فيه نوع حاوية مش موجود";

        foreach (var l in r.Lines)
        {
            if (l.RequestedQty < 1) return "عدد الحاويات لازم يكون 1 أو أكتر";
            if (l.RequestedQty > 200) return "عدد الحاويات في السطر كبير بشكل غير منطقي";
            if (l.WeightKg is < 0) return "الوزن ماينفعش يكون سالب";
        }

        return null;
    }
}
