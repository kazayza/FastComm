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
/// الرحلات — سائق + عربية (+ مقطورة) وبينفّذوا كذا عملية في نفس الخروج.
/// <para>الرحلة هي المستوى اللي بتتعمل عليه العهدة، وبتتوزّع منه التكلفة على العمليات.</para>
/// </summary>
[ApiController]
[Route("api/trips")]
[Authorize]
public class TripsController : ControllerBase
{
    private readonly FastComDbContext _db;
    private readonly IAuditService _audit;
    private readonly INumberingService _numbers;
    private readonly IPermissionService _perms;

    public TripsController(FastComDbContext db, INumberingService numbers, IPermissionService perms, IAuditService audit)
    { _db = db; _audit = audit; _numbers = numbers; _perms = perms; }

    private int CurrentUserId() =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : -1;

    private static string? B(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static DateTime? Dt(string? s) => DateTime.TryParse(s, out var d) ? d : null;

    private static decimal? Dec(string? s) => decimal.TryParse(s, out var d) && d >= 0 ? d : null;

    private async Task<int?> ResolveBranchIdAsync(CancellationToken ct)
    {
        if (int.TryParse(User.FindFirstValue("branchId"), out var b) && b > 0) return b;
        return await _db.Branches.AsNoTracking()
            .OrderBy(x => x.BranchId).Select(x => (int?)x.BranchId).FirstOrDefaultAsync(ct);
    }

    // ═══════════════ DTOs ═══════════════

    public record TripOpDto(long OperationId, int SequenceNo, string? PickupAt, string? DeliveryAt, string? Notes);

    /* #82 — النولون الكلي = FreightAmount + OvernightAmount + TransferAmount
       العميل بيحسب المجموع ويبعته في FreightAmount؛ الاثنين هنا للتفصيل بس */
    public record TripUpsert(int DriverId, int VehicleId, int? TrailerId, int? TripTypeId,
        string? PlannedStartAt, string? Notes, decimal? FreightAmount,
        decimal? OvernightAmount = null, decimal? TransferAmount = null,
        int? PortId = null, int? DestinationId = null, int? TahteeqPortId = null,
        List<TripOpDto>? Operations = null);

    public record ListItem(long TripId, string TripNumber, string DriverName, string VehiclePlate,
        string? TrailerPlate, int OperationsCount, decimal DirectCost, decimal AllocatedCost,
        string Status, DateTime? PlannedStartAt, DateTime? ActualStartAt, DateTime? ActualEndAt);

    public record OpLine(long TripOperationId, long OperationId, string OperationNumber,
        string CustomerName, string Route, int SequenceNo, string? PickupAt, string? DeliveryAt,
        string Status, decimal RevenueNet);

    public record AllocLine(long TripCostAllocationId, long OperationId, string OperationNumber,
        string AllocationBasis, decimal AllocationPercent, decimal AllocatedAmount, decimal RevenueNet);

    public record Detail(long TripId, string TripNumber, int DriverId, string DriverName,
        int VehicleId, string VehiclePlate, int? TrailerId, string? TrailerPlate,
        int? TripTypeId, int? PortId, int? DestinationId, int? TahteeqPortId,
        string? PlannedStartAt, string? ActualStartAt, string? ActualEndAt,
        decimal? StartOdometer, decimal? EndOdometer, decimal? TotalDistanceKm,
        decimal? FreightAmount, decimal? OvernightAmount, decimal? TransferAmount,
        string? Notes, string Status, decimal DirectCost,
        /* 🔴 `DirectCost` = **كل** مصروفات الرحلة. `DistributableCost` = اللي بيتوزّع بس
           (المصروفات العامة اللي `OperationId` بتاعها فاضي).
           الاتنين لازم يبانوا — وإلا المستخدم بيشوف 9,500 ويتوزّع 4,500 ويلخبط. */
        decimal DistributableCost);

    public record DetailResponse(Detail Trip, List<OpLine> Operations, List<AllocLine> Allocations);

    public record StartRequest(string? ActualStartAt, string? StartOdometer);

    /* تصحيح نولون رحلة مكتملة — للأدمن فقط، بسبب إلزامي وسجل تدقيق.
       يُعدَّل النولون نفسه والمبيت والتحويلة كلٌّ على حدة، أيًّا منها أو جميعها.
       FreightAmount المحفوظ هو الإجمالي (نولون + مبيت + تحويلة). */
    public record FreightCorrectionRequest(decimal? NewFreightBaseAmount,
        decimal? NewOvernightAmount, decimal? NewTransferAmount, string? Reason);
    public record CompleteRequest(string? ActualEndAt, string? EndOdometer);
    public record DistributeRequest(string Basis, List<AllocInput>? Manual);
    public record AllocInput(long OperationId, decimal Percent);

    // ═══════════════ LIST ═══════════════

    [HttpGet]
    [Authorize(Policy = "PERM:TRIP.VIEW")]
    public async Task<IActionResult> List([FromQuery] string? status, [FromQuery] string? q,
        [FromQuery] int take = 200, CancellationToken ct = default)
    {
        if (take is < 1 or > 500) take = 200;

        var query = _db.Trips.AsNoTracking().Where(t => !t.IsDeleted);

        if (!string.IsNullOrWhiteSpace(status) && status != "all")
            query = query.Where(t => t.Status == status);

        if (!string.IsNullOrWhiteSpace(q))
        {
            var s = q.Trim();
            query = query.Where(t =>
                t.TripNumber.Contains(s) ||
                t.Driver.FullName.Contains(s) ||
                t.Vehicle.PlateNumber.Contains(s));
        }

        var rows = await query
            .OrderByDescending(t => t.TripId)
            .Take(take)
            .Select(t => new ListItem(
                t.TripId, t.TripNumber, t.Driver.FullName, t.Vehicle.PlateNumber,
                t.Trailer != null ? t.Trailer.PlateNumber : null,
                t.TripOperations.Count,
                _db.Expenses.Where(e => e.TripId == t.TripId && e.Status != "Cancelled" && !e.IsDeleted)
                            .Sum(e => (decimal?)e.Amount) ?? 0m,
                _db.TripCostAllocations.Where(a => a.TripId == t.TripId)
                            .Sum(a => (decimal?)a.AllocatedAmount) ?? 0m,
                t.Status, t.PlannedStartAt, t.ActualStartAt, t.ActualEndAt))
            .ToListAsync(ct);

        return Ok(rows);
    }

    // ═══════════════ GET ONE ═══════════════

    [HttpGet("{id:long}")]
    [Authorize(Policy = "PERM:TRIP.VIEW")]
    public async Task<IActionResult> Get(long id, CancellationToken ct)
    {
        var t = await _db.Trips.AsNoTracking()
            .FirstOrDefaultAsync(x => x.TripId == id && !x.IsDeleted, ct);
        if (t is null) return NotFound(new { message = "الرحلة مش موجودة" });

        var driverName = await _db.Drivers.AsNoTracking()
            .Where(d => d.DriverId == t.DriverId).Select(d => d.FullName).FirstOrDefaultAsync(ct) ?? "";
        var plate = await _db.Vehicles.AsNoTracking()
            .Where(v => v.VehicleId == t.VehicleId).Select(v => v.PlateNumber).FirstOrDefaultAsync(ct) ?? "";
        string? trailerPlate = null;
        if (t.TrailerId is not null)
            trailerPlate = await _db.Trailers.AsNoTracking()
                .Where(x => x.TrailerId == t.TrailerId)
                .Select(x => x.PlateNumber ?? x.TrailerCode).FirstOrDefaultAsync(ct);

        var ops = await _db.TripOperations.AsNoTracking()
            .Where(to => to.TripId == id)
            .OrderBy(to => to.SequenceNo)
            .Select(to => new OpLine(to.TripOperationId, to.OperationId, to.Operation.OperationNumber,
                to.Operation.Customer.NameAr,
                (to.Operation.Port != null ? to.Operation.Port.NameAr : "—") + " ← " +
                (to.Operation.Destination != null ? to.Operation.Destination.NameAr : "—"),
                to.SequenceNo,
                to.PickupAt != null ? to.PickupAt.Value.ToString("yyyy-MM-ddTHH:mm") : null,
                to.DeliveryAt != null ? to.DeliveryAt.Value.ToString("yyyy-MM-ddTHH:mm") : null,
                to.Status, to.Operation.RevenueNet))
            .ToListAsync(ct);

        var allocs = await _db.TripCostAllocations.AsNoTracking()
            .Where(a => a.TripId == id)
            .OrderBy(a => a.Operation.OperationNumber)
            .Select(a => new AllocLine(a.TripCostAllocationId, a.OperationId, a.Operation.OperationNumber,
                a.AllocationBasis, a.AllocationPercent, a.AllocatedAmount, a.Operation.RevenueNet))
            .ToListAsync(ct);

        /* ⚠️ `directCost` هنا = **كل** مصروفات الرحلة (بما فيها المرتبطة بعمليات)،
           لأن ده عرض تفصيلي للرحلة نفسها.
           🔴 ماتستخدمش الرقم ده في حساب تكلفة العمليات — التوزيع
           (`allocate-cost`) بيستثني `OperationId != null` عشان مايتعدّش مرتين. */
        var directCost = await _db.Expenses
            .Where(e => e.TripId == id && e.Status != "Cancelled" && !e.IsDeleted)
            .SumAsync(e => (decimal?)e.Amount, ct) ?? 0m;

        /* 🔴 اللي بيتوزّع فعلًا = المصروفات العامة بس (OperationId فاضي).
           لازم يطابق `total` في distribute — وإلا الأرقام مش هتتطابق. */
        var distributableCost = await _db.Expenses
            .Where(e => e.TripId == id && e.OperationId == null
                        && e.Status != "Cancelled" && !e.IsDeleted)
            .SumAsync(e => (decimal?)e.Amount, ct) ?? 0m;

        var detail = new Detail(t.TripId, t.TripNumber, t.DriverId, driverName,
            t.VehicleId, plate, t.TrailerId, trailerPlate, t.TripTypeId,
            t.PortId, t.DestinationId, t.TahteeqPortId,
            t.PlannedStartAt?.ToString("yyyy-MM-ddTHH:mm"),
            t.ActualStartAt?.ToString("yyyy-MM-ddTHH:mm"),
            t.ActualEndAt?.ToString("yyyy-MM-ddTHH:mm"),
            t.StartOdometer, t.EndOdometer, t.TotalDistanceKm,
            t.FreightAmount, t.OvernightAmount, t.TransferAmount,
            t.Notes, t.Status, directCost, distributableCost);

        return Ok(new DetailResponse(detail, ops, allocs));
    }

    // ═══════════════ عمليات جاهزة تتربط برحلة ═══════════════

    [HttpGet("available-operations")]
    [Authorize(Policy = "PERM:TRIP.ASSIGN")]
    public async Task<IActionResult> AvailableOperations([FromQuery] long? exceptTripId, CancellationToken ct)
    {
        /* 🔴 العملية الواحدة ممكن تركب على أكتر من رحلة (قرار المالك: عملية
           واحدة للحجز وجواها كل رحلاته — كل رحلة بشوية من حاوياته)، فمافيش
           استبعاد لعملية مربوطة برحلة تانية. exceptTripId بيتبعت للتوافق بس. */
        var rows = await _db.Operations.AsNoTracking()
            .Where(o => !o.IsDeleted &&
                        (o.Status == "Pending" || o.Status == "Assigned"))
            .OrderByDescending(o => o.OperationId)
            .Take(150)
            .Select(o => new
            {
                o.OperationId, o.OperationNumber,
                CustomerName = o.Customer.NameAr,
                Route = (o.Port != null ? o.Port.NameAr : "—") + " ← " +
                        (o.Destination != null ? o.Destination.NameAr : "—") +
                        (o.TahteeqPort != null ? " ← تعتيق: " + o.TahteeqPort.NameAr : ""),
                o.PortId, o.DestinationId, o.TahteeqPortId, o.TripTypeId,
                o.RevenueNet
            })
            .ToListAsync(ct);

        return Ok(rows);
    }

    // ═══════════════ CREATE ═══════════════

    [HttpPost]
    [Authorize(Policy = "PERM:TRIP.CREATE")]
    public async Task<IActionResult> Create([FromBody] TripUpsert req, CancellationToken ct)
    {
        var err = await ValidateAsync(req, ct);
        if (err is not null) return BadRequest(new { message = err });

        var conflict = await ResourceConflictAsync(req.DriverId, req.VehicleId, Dt(req.PlannedStartAt), null, ct);
        if (conflict is not null) return BadRequest(new { message = conflict });

        var branchId = await ResolveBranchIdAsync(ct);
        if (branchId is null) return BadRequest(new { message = "مافيش فرع معرّف في النظام" });

        var t = new Trip
        {
            TripNumber    = await _numbers.NextAsync("TRIP", ct),
            BranchId      = branchId.Value,
            DriverId      = req.DriverId,
            VehicleId     = req.VehicleId,
            TrailerId     = req.TrailerId,
            TripTypeId    = req.TripTypeId,
            PortId        = req.PortId,
            DestinationId = req.DestinationId,
            TahteeqPortId = req.TahteeqPortId,
            PlannedStartAt = Dt(req.PlannedStartAt),
            FreightAmount  = req.FreightAmount is > 0 ? req.FreightAmount : null,
            OvernightAmount = req.OvernightAmount is > 0 ? req.OvernightAmount : null,
            TransferAmount  = req.TransferAmount is > 0 ? req.TransferAmount : null,
            Notes         = B(req.Notes),
            Status        = "Planned",
            CreatedBy     = CurrentUserId()
        };
        // 🔴 Atomicity: الرحلة + ربط العمليات في معاملة واحدة
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            _db.Trips.Add(t);
            await _db.SaveChangesAsync(ct);

            if (req.Operations is { Count: > 0 })
                await AttachOperationsAsync(t.TripId, req.Operations, ct);

            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);

            await _audit.LogAsync(FastCom.Server.Services.AuditActions.Create, "Trip", null, description: "إنشاء رحلة", ct: ct);

            return Ok(new { id = t.TripId, number = t.TripNumber,
                message = $"✅ اتفتحت الرحلة برقم {t.TripNumber}" });
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }
    }

    // ═══════════════ UPDATE ═══════════════

    [HttpPut("{id:long}")]
    [Authorize(Policy = "PERM:TRIP.EDIT")]
    public async Task<IActionResult> Update(long id, [FromBody] TripUpsert req, CancellationToken ct)
    {
        var err = await ValidateAsync(req, ct);
        if (err is not null) return BadRequest(new { message = err });

        var t = await _db.Trips.FirstOrDefaultAsync(x => x.TripId == id && !x.IsDeleted, ct);
        if (t is null) return NotFound(new { message = "الرحلة مش موجودة" });

        if (t.Status is "Completed" or "Cancelled")
            {
            await _audit.LogAsync(FastCom.Server.Services.AuditActions.Update, "Trip", null, description: "تعديل رحلة", ct: ct);
            return BadRequest(new { message = "الرحلة مكتملة أو ملغية — ماينفعش تتعدل" });
            }

        var conflictU = await ResourceConflictAsync(req.DriverId, req.VehicleId,
            Dt(req.PlannedStartAt) ?? t.PlannedStartAt, id, ct);
        if (conflictU is not null) return BadRequest(new { message = conflictU });

        t.DriverId      = req.DriverId;
        t.VehicleId     = req.VehicleId;
        t.TrailerId     = req.TrailerId;
        t.TripTypeId    = req.TripTypeId;
        t.PortId        = req.PortId;
        t.DestinationId = req.DestinationId;
        t.TahteeqPortId = req.TahteeqPortId;
        t.PlannedStartAt = Dt(req.PlannedStartAt);
        t.FreightAmount  = req.FreightAmount is > 0 ? req.FreightAmount : null;
        t.OvernightAmount = req.OvernightAmount is > 0 ? req.OvernightAmount : null;
        t.TransferAmount  = req.TransferAmount is > 0 ? req.TransferAmount : null;
        t.Notes         = B(req.Notes);
        t.UpdatedAt     = DateTime.UtcNow;
        t.UpdatedBy     = CurrentUserId();

        // 🔴 Atomicity: تعديل الرحلة كامل (الربط + الترتيب) في معاملة واحدة
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            if (req.Operations is not null)
            {
                var keep = req.Operations.Select(o => o.OperationId).ToList();

                // اللي اتشال من الرحلة → يرجع قيد الانتظار
                var removed = await _db.TripOperations
                    .Where(to => to.TripId == id && !keep.Contains(to.OperationId))
                    .ToListAsync(ct);
                if (removed.Count > 0)
                {
                    _db.TripOperations.RemoveRange(removed);
                    await _db.SaveChangesAsync(ct);
                    await SetOperationsStatusAsync(removed.Select(r => r.OperationId).ToList(), "Pending", ct);
                }

                await AttachOperationsAsync(id, req.Operations, ct);
            }

            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }

        return Ok(new { message = "✅ تم حفظ التعديل" });
    }

    // ═══════════════ تصحيح نولون رحلة مكتملة (أدمن فقط) ═══════════════

    private async Task<(decimal Settled, string? DraftInvoice, string? BlockingInvoice)>
        FreightCorrectionFactsAsync(long tripId, CancellationToken ct)
    {
        /* ما سُوّي فعلًا من سلفة النولون: حركات FreightSettle على عهد الرحلة
           + سلف نولون مدفوعة من عهد تشغيل (تُخصم في كشف السيارة) */
        var settledCustody = await _db.CustodyTransactions.AsNoTracking()
            .Where(x => x.TransactionType == "FreightSettle" &&
                        x.Custody != null && x.Custody.TripId == tripId && !x.Custody.IsDeleted)
            .SumAsync(x => (decimal?)x.Amount, ct) ?? 0m;
        var settledOps = await _db.Expenses.AsNoTracking()
            .Where(e => !e.IsDeleted && e.TripId == tripId && e.CustodyId != null &&
                        e.ExpenseType.IsFreightAdvance && e.Status != "Cancelled")
            .SumAsync(e => (decimal?)e.Amount, ct) ?? 0m;

        var invoices = await _db.SupplierInvoiceItems.AsNoTracking()
            .Where(i => i.TripId == tripId && i.SupplierInvoice != null &&
                        !i.SupplierInvoice.IsDeleted && i.SupplierInvoice.Status != "Cancelled")
            .Select(i => new { i.SupplierInvoice!.SupplierInvoiceNumber,
                               i.SupplierInvoice.Status, i.SupplierInvoice.PaidAmount })
            .Distinct().ToListAsync(ct);
        var blocking = invoices.FirstOrDefault(i => i.Status != "Draft" || i.PaidAmount > 0);
        var draft = invoices.FirstOrDefault(i => i.Status == "Draft" && i.PaidAmount <= 0);
        return (settledCustody + settledOps, draft?.SupplierInvoiceNumber,
                blocking?.SupplierInvoiceNumber);
    }

    [HttpGet("{id:long}/freight-correction-info")]
    public async Task<IActionResult> FreightCorrectionInfo(long id, CancellationToken ct)
    {
        if (!User.IsInRole("ADMIN"))
            return StatusCode(403, new { message = "تصحيح نولون رحلة مكتملة للأدمن فقط" });
        var t = await _db.Trips.AsNoTracking()
            .FirstOrDefaultAsync(x => x.TripId == id && !x.IsDeleted, ct);
        if (t is null) return NotFound(new { message = "الرحلة غير موجودة" });
        var (settled, draft, blocking) = await FreightCorrectionFactsAsync(id, ct);
        return Ok(new
        {
            tripNumber = t.TripNumber, status = t.Status,
            freightAmount = t.FreightAmount ?? 0m,
            freightBaseAmount = (t.FreightAmount ?? 0m)
                - (t.OvernightAmount ?? 0m) - (t.TransferAmount ?? 0m),
            overnightAmount = t.OvernightAmount ?? 0m,
            transferAmount = t.TransferAmount ?? 0m,
            settledAdvance = settled,
            draftInvoiceNumber = draft,
            blockingInvoiceNumber = blocking
        });
    }

    [HttpPost("{id:long}/freight-correction")]
    public async Task<IActionResult> FreightCorrection(
        long id, [FromBody] FreightCorrectionRequest req, CancellationToken ct)
    {
        if (!User.IsInRole("ADMIN"))
            return StatusCode(403, new { message = "تصحيح نولون رحلة مكتملة للأدمن فقط" });
        var reason = B(req.Reason);
        if (reason is null)
            return BadRequest(new { message = "سبب التصحيح إلزامي" });
        if (req.NewFreightBaseAmount is null || req.NewFreightBaseAmount < 0)
            return BadRequest(new { message = "مبلغ النولون يجب ألا يقل عن صفر" });
        if (req.NewOvernightAmount is null || req.NewOvernightAmount < 0)
            return BadRequest(new { message = "مبلغ المبيت يجب ألا يقل عن صفر" });
        if (req.NewTransferAmount is null || req.NewTransferAmount < 0)
            return BadRequest(new { message = "مبلغ التحويلة يجب ألا يقل عن صفر" });

        var t = await _db.Trips.FirstOrDefaultAsync(x => x.TripId == id && !x.IsDeleted, ct);
        if (t is null) return NotFound(new { message = "الرحلة غير موجودة" });
        if (t.Status != "Completed")
            return BadRequest(new { message = t.Status == "Cancelled"
                ? "الرحلة ملغية — لا يُصحَّح نولونها"
                : "الرحلة لم تكتمل بعد — عدّل النولون من الشاشة مباشرة" });

        var oldOvernight = t.OvernightAmount ?? 0m;
        var oldTransfer = t.TransferAmount ?? 0m;
        var oldAmount = t.FreightAmount ?? 0m;
        var oldFreightBase = oldAmount - oldOvernight - oldTransfer;
        var newFreightBase = req.NewFreightBaseAmount.Value;
        var newOvernight = req.NewOvernightAmount.Value;
        var newTransfer = req.NewTransferAmount.Value;
        var newAmount = newFreightBase + newOvernight + newTransfer;
        if (newAmount <= 0)
            return BadRequest(new { message = "إجمالي حساب السيارة الجديد يجب أن يكون أكبر من صفر" });
        if (newFreightBase == oldFreightBase && newOvernight == oldOvernight
            && newTransfer == oldTransfer)
            return BadRequest(new { message = "لا تغيير في أي مبلغ — عدّل النولون أو المبيت أو التحويلة" });

        var (settled, draft, blocking) = await FreightCorrectionFactsAsync(id, ct);
        if (blocking is not null)
            return BadRequest(new { message =
                $"الرحلة داخلة في فاتورة نقل مورد معتمدة أو مدفوعة ({blocking}) — التصحيح ممنوع حتى تُعالج الفاتورة" });
        if (newAmount < settled)
            return BadRequest(new { message =
                $"المبلغ الجديد ({newAmount:N2} ج.م) أقل مما سُوّي أو دُفع من سلفة النولون ({settled:N2} ج.م)" });

        t.FreightAmount = newAmount;
        t.OvernightAmount = newOvernight > 0 ? newOvernight : null;
        t.TransferAmount = newTransfer > 0 ? newTransfer : null;
        t.UpdatedAt = DateTime.UtcNow;
        t.UpdatedBy = CurrentUserId();
        await _db.SaveChangesAsync(ct);

        /* الكشوف والتقارير وتكلفة العملية تُشتق حيًا من مبلغ الرحلة،
           فلا سجل تابع يُعاد حسابه؛ فاتورة المسودة وحدها لا تتغير تلقائيًا */
        await _audit.LogAsync(AuditActions.Update, "Trip", t.TripId.ToString(),
            oldValues: "{\"FreightBaseAmount\":" + oldFreightBase.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ",\"OvernightAmount\":" + oldOvernight.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ",\"TransferAmount\":" + oldTransfer.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ",\"FreightAmount\":" + oldAmount.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}",
            newValues: "{\"FreightBaseAmount\":" + newFreightBase.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ",\"OvernightAmount\":" + newOvernight.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ",\"TransferAmount\":" + newTransfer.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ",\"FreightAmount\":" + newAmount.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}",
            description: $"تصحيح نولون رحلة مكتملة {t.TripNumber}: النولون من {oldFreightBase:N2} إلى {newFreightBase:N2}، والمبيت من {oldOvernight:N2} إلى {newOvernight:N2}، والتحويلة من {oldTransfer:N2} إلى {newTransfer:N2}، والإجمالي من {oldAmount:N2} إلى {newAmount:N2} ج.م — السبب: {reason}",
            ct: ct);

        return Ok(new
        {
            message = $"تم تصحيح نولون الرحلة {t.TripNumber}: الإجمالي من {oldAmount:N2} إلى {newAmount:N2} ج.م",
            oldAmount, newAmount, oldFreightBase, newFreightBase,
            oldOvernight, newOvernight, oldTransfer, newTransfer, transferAmount = newTransfer,
            draftInvoiceNumber = draft
        });
    }

    /* 🔴 فحص تعارض الموارد: نفس العربية أو نفس السائق على رحلة تانية شغالة
       في نفس اليوم (مخططة) أو لسه على الطريق (بدأت ولسه ما رجعتش) */
    private async Task<string?> ResourceConflictAsync(int driverId, int vehicleId,
        DateTime? plannedStart, long? exceptTripId, CancellationToken ct)
    {
        var active = await _db.Trips.AsNoTracking()
            .Where(t => !t.IsDeleted && t.Status != "Cancelled" && t.Status != "Completed" &&
                        (exceptTripId == null || t.TripId != exceptTripId) &&
                        (t.VehicleId == vehicleId || t.DriverId == driverId))
            /* #82 — اللوحة جوه نفس الاستعلام عشان تظهر في رسالة التحذير */
            .Select(t => new { t.TripId, t.TripNumber, t.VehicleId, t.DriverId,
                               Plate = t.Vehicle.PlateNumber,
                               t.PlannedStartAt, t.ActualStartAt, t.ActualEndAt })
            .ToListAsync(ct);

        foreach (var t in active)
        {
            var onRoad = t.ActualStartAt is not null && t.ActualEndAt is null;
            var sameDay = plannedStart is not null && t.PlannedStartAt is not null &&
                          t.PlannedStartAt.Value.Date == plannedStart.Value.Date;
            if (!onRoad && !sameDay) continue;

            if (t.VehicleId == vehicleId)
                return $"العربية [{t.Plate}] محجوزة على الرحلة {t.TripNumber}" +
                       (onRoad ? " — بدأت ولسه ما رجعتش" : $" في نفس اليوم ({plannedStart:yyyy-MM-dd})") +
                       " — غيّر بداية الرحلة أو اختار عربية تانية.";
            return $"السائق ده على الرحلة {t.TripNumber} بالعربية [{t.Plate}]" +
                   (onRoad ? " — بدأت ولسه ما رجعتش" : $" في نفس اليوم ({plannedStart:yyyy-MM-dd})") +
                   " — غيّر بداية الرحلة أو اختار سائق تاني.";
        }
        return null;
    }

    /* #82 — فحص التعارض من غير حفظ: العميل بيناده لما يختار عربية/سائق/تاريخ
       ويعرض **تحذير** فيه رقم اللوحة — مش بيمنع الحفظ، بس بيقول لازم تغيّر البداية */
    [HttpGet("availability-check")]
    [Authorize(Policy = "PERM:TRIP.VIEW")]
    public async Task<IActionResult> AvailabilityCheck(
        [FromQuery] int? vehicleId, [FromQuery] int? driverId,
        [FromQuery] string? date, [FromQuery] long? exceptTripId, CancellationToken ct = default)
    {
        var msg = await ResourceConflictAsync(
            driverId ?? 0, vehicleId ?? 0, Dt(date), exceptTripId, ct);
        return Ok(new { Conflicted = msg is not null, Message = msg });
    }

    private async Task AttachOperationsAsync(long tripId, List<TripOpDto> ops, CancellationToken ct)
    {
        var existing = await _db.TripOperations
            .Where(to => to.TripId == tripId).ToListAsync(ct);

        var seq = 0;
        foreach (var o in ops.OrderBy(x => x.SequenceNo))
        {
            seq++;
            var line = existing.FirstOrDefault(x => x.OperationId == o.OperationId);
            if (line is null)
            {
                _db.TripOperations.Add(new TripOperation
                {
                    TripId      = tripId,
                    OperationId = o.OperationId,
                    SequenceNo  = seq,
                    PickupAt    = Dt(o.PickupAt),
                    DeliveryAt  = Dt(o.DeliveryAt),
                    Status      = "Assigned",
                    Notes       = B(o.Notes),
                    CreatedBy   = CurrentUserId()
                });
            }
            else
            {
                line.SequenceNo = seq;
                line.PickupAt   = Dt(o.PickupAt);
                line.DeliveryAt = Dt(o.DeliveryAt);
            }
        }

        await SetOperationsStatusAsync(ops.Select(o => o.OperationId).Distinct().ToList(), "Assigned", ct);
    }

    /// <summary>
    /// تسجيل حركة للحاويات المسجلة (ذات ContainerId) التابعة لعمليات الرحلة —
    /// تفعيل لجدول حركات الحاويات الذي لم يكن له أي كاتب في النظام.
    /// تُستدعى داخل معاملة بدء/إنهاء الرحلة، والحفظ بيد المستدعي.
    /// </summary>
    private async Task WriteContainerMovementsAsync(List<long> operationIds, string movementType,
        DateTime when, CancellationToken ct)
    {
        if (operationIds.Count == 0) return;

        var opcs = await _db.OperationContainers
            .Where(oc => operationIds.Contains(oc.OperationId) && oc.ContainerId != null)
            .Select(oc => new { oc.OperationId, oc.ContainerId })
            .ToListAsync(ct);
        if (opcs.Count == 0) return;

        var ops = await _db.Operations
            .Where(o => operationIds.Contains(o.OperationId))
            .Select(o => new { o.OperationId, o.BookingId, o.PortId })
            .ToListAsync(ct);
        var opMap = ops.ToDictionary(o => o.OperationId);

        foreach (var oc in opcs)
        {
            opMap.TryGetValue(oc.OperationId, out var op);
            _db.ContainerMovements.Add(new ContainerMovement
            {
                ContainerId  = oc.ContainerId!.Value,
                MovementType = movementType,
                BookingId    = op?.BookingId,
                OperationId  = oc.OperationId,
                PortId       = op?.PortId,
                MovementDate = when,
                CreatedAt    = DateTime.UtcNow,
                CreatedBy    = CurrentUserId()
            });
        }
    }

    private async Task SetOperationsStatusAsync(List<long> ids, string status, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        var list = await _db.Operations
            .Where(o => ids.Contains(o.OperationId) && !o.IsDeleted).ToListAsync(ct);
        foreach (var o in list)
        {
            // مانرجّعش عملية اتسلّمت أو اتقفلت
            if (o.Status is "Delivered" or "Closed" or "Cancelled") continue;
            o.Status    = status;
            o.UpdatedAt = DateTime.UtcNow;
            o.UpdatedBy = CurrentUserId();
        }
    }

    // ═══════════════ STATUS ═══════════════

    [HttpPost("{id:long}/start")]
    [Authorize(Policy = "PERM:TRIP.EDIT")]
    public async Task<IActionResult> Start(long id, [FromBody] StartRequest? req, CancellationToken ct)
    {
        var t = await _db.Trips.FirstOrDefaultAsync(x => x.TripId == id && !x.IsDeleted, ct);
        if (t is null) return NotFound(new { message = "الرحلة مش موجودة" });
        if (t.Status is not ("Planned" or "Assigned"))
            return BadRequest(new { message = "طلب غير صالح" });

        if (!await _db.TripOperations.AnyAsync(to => to.TripId == id && to.Status != "Cancelled", ct))
            return BadRequest(new { message = "اربط عملية واحدة على الأقل بالرحلة" });

        /* تاريخ البدء المؤكد من حوار التأكيد؛ وغيابه يرجع للمخطط لا للحظة الضغط */
        var start = Dt(req?.ActualStartAt) ?? t.PlannedStartAt ?? DateTime.UtcNow;
        if (start > DateTime.UtcNow.AddDays(1))
            return BadRequest(new { message = "تاريخ بدء الرحلة في المستقبل — راجعه" });
        var odo = Dec(req?.StartOdometer);

        // 🔴 Atomicity: تحريك الرحلة + تحديث حالة العمليات في معاملة واحدة
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            t.ActualStartAt  = start;
            t.StartOdometer  = odo;
            t.Status         = "Started";
            t.UpdatedAt      = DateTime.UtcNow;
            t.UpdatedBy      = CurrentUserId();
            await _db.SaveChangesAsync(ct);

            var ids = await _db.TripOperations.Where(to => to.TripId == id)
                .Select(to => to.OperationId).ToListAsync(ct);
            await WriteContainerMovementsAsync(ids, "OutForDelivery", start, ct);
            await SetOperationsStatusAsync(ids, "InTransit", ct);
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }

        return Ok(new { message = "✅ الرحلة اتحركت" });
    }

    [HttpPost("{id:long}/complete")]
    [Authorize(Policy = "PERM:TRIP.EDIT")]
    public async Task<IActionResult> Complete(long id, [FromBody] CompleteRequest? req, CancellationToken ct)
    {
        var t = await _db.Trips.FirstOrDefaultAsync(x => x.TripId == id && !x.IsDeleted, ct);
        if (t is null) return NotFound(new { message = "الرحلة مش موجودة" });
        if (t.Status is not ("Started" or "Assigned" or "Planned"))
            {
            await _audit.LogAsync(FastCom.Server.Services.AuditActions.Close, "Trip", null, description: "إنهاء رحلة", ct: ct);
            return BadRequest(new { message = $"حالة الرحلة «{t.Status}» لا تسمح بالإنهاء" });
            }

        /* تاريخ الإنهاء المؤكد من حوار التأكيد؛ وغيابه الآن */
        var end = Dt(req?.ActualEndAt) ?? DateTime.UtcNow;
        if (end > DateTime.UtcNow.AddDays(1))
            return BadRequest(new { message = "تاريخ إنهاء الرحلة في المستقبل — راجعه" });
        /* إنهاء بلا بدء مسجل: البدء هو المخطط (أو الإنهاء نفسه) حتى يؤرخ
           النولون في الكشوف بتاريخ الرحلة لا بتاريخ الإنهاء وحده */
        t.ActualStartAt ??= t.PlannedStartAt ?? end;
        var odo = Dec(req?.EndOdometer);

        // CK_Trips_Dates / CK_Trips_Odometer
        if (t.ActualStartAt is not null && end < t.ActualStartAt)
            return BadRequest(new { message = "وقت النهاية قبل البداية" });
        if (odo is not null && t.StartOdometer is not null && odo < t.StartOdometer)
            return BadRequest(new { message = "عداد النهاية أقل من البداية" });

        // 🔴 Atomicity: إتمام الرحلة + تسليم العمليات في معاملة واحدة
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            t.ActualEndAt = end;
            t.EndOdometer = odo;
            if (odo is not null && t.StartOdometer is not null)
                t.TotalDistanceKm = odo.Value - t.StartOdometer.Value;
            t.Status    = "Completed";
            t.UpdatedAt = DateTime.UtcNow;
            t.UpdatedBy = CurrentUserId();
            await _db.SaveChangesAsync(ct);

            var ids = await _db.TripOperations.Where(to => to.TripId == id)
                .Select(to => to.OperationId).ToListAsync(ct);
            await WriteContainerMovementsAsync(ids, "Delivered", end, ct);
            await SetOperationsStatusAsync(ids, "Delivered", ct);
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }

        return Ok(new { message = "✅ الرحلة خلصت — العمليات بقت مسلّمة" });
    }

    [HttpPost("{id:long}/cancel")]
    [Authorize(Policy = "PERM:TRIP.CANCEL")]
    public async Task<IActionResult> Cancel(long id, CancellationToken ct)
    {
        var t = await _db.Trips.FirstOrDefaultAsync(x => x.TripId == id && !x.IsDeleted, ct);
        if (t is null) return NotFound(new { message = "الرحلة مش موجودة" });
        if (t.Status is "Completed") return BadRequest(new { message = "الرحلة خلصت — ماينفعش تتلغى" });
        if (t.Status is "Cancelled") return BadRequest(new { message = "الرحلة ملغاة بالفعل" });

        var hasCustody = await _db.DriverCustodies
            .AnyAsync(c => c.TripId == id && !c.IsDeleted, ct);
        if (hasCustody) return BadRequest(new { message = "فيه عهدة على الرحلة — سوّيها الأول" });

        // 🔴 Atomicity: إلغاء الرحلة + إرجاع العمليات قيد الانتظار في معاملة واحدة
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            /* توزيعات تكلفة الرحلة الملغاة تُحذف كما في حذف الرحلة — بقاؤها
               يبقي تكلفة وهمية على عملياتها لأن مشغّل التكلفة يجمعها كلها */
            var allocs = await _db.TripCostAllocations.Where(a => a.TripId == id).ToListAsync(ct);
            _db.TripCostAllocations.RemoveRange(allocs);

            t.Status    = "Cancelled";
            t.UpdatedAt = DateTime.UtcNow;
            t.UpdatedBy = CurrentUserId();
            await _db.SaveChangesAsync(ct);

            var ids = await _db.TripOperations.Where(to => to.TripId == id)
                .Select(to => to.OperationId).ToListAsync(ct);
            await SetOperationsStatusAsync(ids, "Pending", ct);
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }

        await _audit.LogAsync(FastCom.Server.Services.AuditActions.Cancel, "Trip", null, description: "إلغاء رحلة", ct: ct);

        return Ok(new { message = "✅ اتلغت الرحلة والعمليات رجعت قيد الانتظار" });
    }

    // ═══════════════ توزيع تكلفة الرحلة ═══════════════

    [HttpPost("{id:long}/distribute")]
    [Authorize(Policy = "PERM:TRIP.EDIT")]
    public async Task<IActionResult> Distribute(long id, [FromBody] DistributeRequest req, CancellationToken ct)
    {
        var basis = req?.Basis?.Trim();
        if (basis is not ("Manual" or "Weight" or "ContainerCount" or "RevenueShare"))
            return BadRequest(new { message = "طريقة التوزيع مش صالحة" });

        var t = await _db.Trips.FirstOrDefaultAsync(x => x.TripId == id && !x.IsDeleted, ct);
        if (t is null) return NotFound(new { message = "الرحلة مش موجودة" });
        if (t.Status is "Cancelled" or "Completed")
            return BadRequest(new { message = "الرحلة مكتملة أو ملغية — التوزيع بيتم على رحلة شغالة بس" });

        var opIds = await _db.TripOperations.Where(to => to.TripId == id)
            .Select(to => to.OperationId).ToListAsync(ct);
        if (opIds.Count == 0)
            return BadRequest(new { message = "لايوجد عمليات مربوطة بالرحلة" });

        /* عملية مقفولة/ملغية ماينفعش تاخد تكلفة — التوزيع يتلغي لحد ما الرابط يتشال */
        var blockedOps = await _db.Operations.AsNoTracking()
            .Where(o => opIds.Contains(o.OperationId) && !o.IsDeleted &&
                        (o.Status == "Closed" || o.Status == "Cancelled"))
            .Select(o => o.OperationNumber).ToListAsync(ct);
        if (blockedOps.Count > 0)
            return BadRequest(new { message = $"في عمليات مقفولة أو ملغية مربوطة بالرحلة ({string.Join("، ", blockedOps)}) — فك ربطها قبل التوزيع" });

        /* 🔴 باغ العدّ المزدوج — اتصلح.

           المصروف اللي عليه `TripId` **و** `OperationId` كان بيتعدّ مرتين:
             1) مرة في `DirectCost`  (trg_Expenses_OpCostSync)
             2) ومرة تاني جوه `AllocatedAmount` (لأن التوزيع كان بياخده ضمن `total`)
           → `Operations.ActualCost = DirectCost + AllocCost` كان بيطلع مضخّم.

           القاعدة: المصروف المرتبط بعملية **مباشرةً** مالوش دخل بتوزيع تكلفة الرحلة.
           اللي بيتوزّع هو مصروفات الرحلة العامة بس (`OperationId IS NULL`). */
        var total = await _db.Expenses
            .Where(e => e.TripId == id && e.OperationId == null
                        && e.Status != "Cancelled" && !e.IsDeleted)
            .SumAsync(e => (decimal?)e.Amount, ct) ?? 0m;
        if (total <= 0)
            return BadRequest(new { message = "مافيش مصروفات عامة على الرحلة — سجل المصروفات الأول (المصروفات المرتبطة بعملية مباشرةً بتتحسب عليها من غير توزيع)" });

        var ops = await _db.Operations.AsNoTracking()
            .Where(o => opIds.Contains(o.OperationId))
            .Select(o => new { o.OperationId, o.RevenueNet })
            .ToListAsync(ct);

        // ── الأوزان ──
        decimal[] weights = new decimal[ops.Count];
        if (basis == "RevenueShare")
        {
            for (var i = 0; i < ops.Count; i++) weights[i] = ops[i].RevenueNet > 0 ? ops[i].RevenueNet : 0m;
            if (weights.Sum() <= 0)
                return BadRequest(new { message = "الإيراد كله صفر — استخدم التوزيع المتساوي (Manual)" });
        }
        else if (basis == "ContainerCount")
        {
            var counts = await _db.OperationContainers
                .Where(oc => opIds.Contains(oc.OperationId) && oc.Status != "Cancelled")
                .GroupBy(oc => oc.OperationId)
                .Select(g => new { OperationId = g.Key, Cnt = g.Count() })
                .ToListAsync(ct);
            for (var i = 0; i < ops.Count; i++)
                weights[i] = counts.FirstOrDefault(c => c.OperationId == ops[i].OperationId)?.Cnt ?? 0;
            if (weights.Sum() <= 0)
                return BadRequest(new { message = "مافيش حاويات مربوطة بالعمليات — استخدم التوزيع المتساوي" });
        }
        else // Manual / Weight بدون أوزان → متساوي
        {
            for (var i = 0; i < ops.Count; i++) weights[i] = 1m;
        }

        // ── Manual: النسب من المستخدم ──
        if (basis == "Manual" && req!.Manual is { Count: > 0 })
        {
            var sumPct = req.Manual.Sum(m => m.Percent);
            if (sumPct <= 0 || sumPct > 100.0001m)
                return BadRequest(new { message = "مجموع النسب لازم يكون 100%" });
            for (var i = 0; i < ops.Count; i++)
            {
                var m = req.Manual.FirstOrDefault(x => x.OperationId == ops[i].OperationId);
                weights[i] = m?.Percent ?? 0m;
            }
        }

        var wSum = weights.Sum();
        if (wSum <= 0) return BadRequest(new { message = "مافيش أساس للتوزيع" });

        // ── احسب المبالغ، والباقي يتحط على آخر عملية عشان المجموع = المصروفات بالظبط ──
        var amounts = new decimal[ops.Count];
        var running = 0m;
        for (var i = 0; i < ops.Count; i++)
        {
            amounts[i] = i == ops.Count - 1
                ? total - running
                : Math.Round(total * weights[i] / wSum, 4, MidpointRounding.AwayFromZero);
            running += amounts[i];
        }

        // 🔴 Atomicity: توزيع التكلفة (حذف القديم + إضافة الجديد) في معاملة واحدة
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            var old = await _db.TripCostAllocations.Where(a => a.TripId == id).ToListAsync(ct);
            _db.TripCostAllocations.RemoveRange(old);
            await _db.SaveChangesAsync(ct);      // الـ trigger بيصفّر ActualCost

            for (var i = 0; i < ops.Count; i++)
            {
                _db.TripCostAllocations.Add(new TripCostAllocation
                {
                    TripId            = id,
                    OperationId       = ops[i].OperationId,
                    AllocationBasis   = basis!,
                    AllocationPercent = Math.Round(weights[i] / wSum * 100m, 4, MidpointRounding.AwayFromZero),
                    AllocatedAmount   = amounts[i] < 0 ? 0 : amounts[i],
                    CreatedBy         = CurrentUserId()
                });
            }
            await _db.SaveChangesAsync(ct);      // الـ trigger بيحدّث ActualCost لكل عملية

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }

        return Ok(new { message = $"✅ اتوزّعت {total:N2} على {ops.Count} عملية", total });
    }

    // ═══════════════ اقتراح نولون النقله (أجرة السائق — تكلفة) ═══════════════

    public record FreightSuggestion(decimal Amount, long? RuleId, string Source);

    [HttpGet("freight-suggest")]
    [Authorize(Policy = "PERM:TRIP.VIEW")]
    public async Task<IActionResult> FreightSuggest(
        [FromQuery] int? portId, [FromQuery] int? destinationId, [FromQuery] int? tripTypeId,
        /* #82 — التعتيق + نوع الحاوية بقوا جزء من مطابقة القاعدة */
        [FromQuery] int? tahteeqPortId, [FromQuery] int? containerTypeId,
        [FromQuery] string? date, CancellationToken ct = default)
    {
        var on = DateOnly.TryParse(date, out var d) ? d : DateOnly.FromDateTime(DateTime.UtcNow);

        // القاعدة الفاضية (NULL) = "أي قيمة" — نفس منطق قواعد تسعير العميل
        var rules = await _db.DriverFreightRules.AsNoTracking()
            .Where(r => !r.IsDeleted && r.IsActive &&
                        r.ValidFrom <= on && (r.ValidTo == null || r.ValidTo >= on))
            .ToListAsync(ct);

        var match = rules
            .Where(r => portId == null || r.PortId == null || r.PortId == portId)
            .Where(r => destinationId == null || r.DestinationId == null || r.DestinationId == destinationId)
            .Where(r => tripTypeId == null || r.TripTypeId == null || r.TripTypeId == tripTypeId)
            .Where(r => tahteeqPortId == null || r.TahteeqPortId == null || r.TahteeqPortId == tahteeqPortId)
            .Where(r => containerTypeId == null || r.ContainerTypeId == null || r.ContainerTypeId == containerTypeId)
            // الأخص يكسب، وبعدين الأولوية (الأصغر أعلى)، وبعدين الأحدث
            .OrderByDescending(r => (r.PortId is not null ? 1 : 0) + (r.DestinationId is not null ? 1 : 0)
                                  + (r.TripTypeId is not null ? 1 : 0)
                                  + (r.TahteeqPortId is not null ? 1 : 0)
                                  + (r.ContainerTypeId is not null ? 1 : 0))
            .ThenBy(r => r.Priority)
            .ThenByDescending(r => r.ValidFrom)
            .FirstOrDefault();

        if (match is null)
            return Ok(new FreightSuggestion(0m, null, "لا توجد قاعدة مطابقة — أدخل النولون يدويًا"));

        return Ok(new FreightSuggestion(match.Amount, match.DriverFreightRuleId, "جدول نوالين السائقين"));
    }

    // ═══════════════ DELETE (ناعم) ═══════════════

    [HttpDelete("{id:long}")]
    [Authorize(Policy = "PERM:TRIP.CANCEL")]
    public async Task<IActionResult> Delete(long id, CancellationToken ct)
    {
        var t = await _db.Trips.FirstOrDefaultAsync(x => x.TripId == id && !x.IsDeleted, ct);
        if (t is null) return NotFound(new { message = "الرحلة مش موجودة" });
        if (t.Status is not ("Planned" or "Cancelled"))
            return BadRequest(new { message = "طلب غير صالح" });

        if (await _db.DriverCustodies.AnyAsync(c => c.TripId == id && !c.IsDeleted, ct))
            return BadRequest(new { message = "فيه عهدة على الرحلة" });

        // 🔴 Atomicity: حذف الرحلة + روابطها + توزيعاتها + إرجاع العمليات في معاملة واحدة
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            var links = await _db.TripOperations.Where(to => to.TripId == id).ToListAsync(ct);
            _db.TripOperations.RemoveRange(links);

            var allocs = await _db.TripCostAllocations.Where(a => a.TripId == id).ToListAsync(ct);
            _db.TripCostAllocations.RemoveRange(allocs);

            t.IsDeleted = true;
            t.DeletedAt = DateTime.UtcNow;
            t.DeletedBy = CurrentUserId();
            await _db.SaveChangesAsync(ct);

            await SetOperationsStatusAsync(links.Select(l => l.OperationId).ToList(), "Pending", ct);
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }

        return Ok(new { message = "✅ اتحذفت الرحلة" });
    }

    // ═══════════════ validation ═══════════════

    private async Task<string?> ValidateAsync(TripUpsert? r, CancellationToken ct)
    {
        if (r is null) return "البيانات مش كاملة";
        if (r.DriverId <= 0) return "لازم تختار السائق";
        if (r.VehicleId <= 0) return "لازم تختار العربية";

        var driver = await _db.Drivers.AsNoTracking()
            .FirstOrDefaultAsync(d => d.DriverId == r.DriverId, ct);
        if (driver is null || driver.IsDeleted) return "السائق مش موجود";
        if (driver.Status != "Active") return "السائق مش نشط";

        var vehicle = await _db.Vehicles.AsNoTracking()
            .FirstOrDefaultAsync(v => v.VehicleId == r.VehicleId, ct);
        if (vehicle is null || vehicle.IsDeleted) return "العربية مش موجودة";
        if (vehicle.Status is "OutOfService") return "العربية خارج الخدمة";

        if (r.TrailerId is not null)
        {
            var tr = await _db.Trailers.AsNoTracking()
                .FirstOrDefaultAsync(x => x.TrailerId == r.TrailerId, ct);
            if (tr is null || tr.IsDeleted) return "المقطورة مش موجودة";
            if (tr.Status is "OutOfService") return "المقطورة خارج الخدمة";
        }

        if (r.TripTypeId is not null && !await _db.TripTypes.AnyAsync(x => x.TripTypeId == r.TripTypeId, ct))
            return "نوع الرحلة مش موجود";

        if (r.Operations is { Count: > 0 })
        {
            var ids = r.Operations.Select(o => o.OperationId).Distinct().ToList();
            if (ids.Count != r.Operations.Count) return "فيه عملية مكررة في القائمة";

            var found = await _db.Operations
                .Where(o => ids.Contains(o.OperationId) && !o.IsDeleted)
                .Select(o => o.OperationId).ToListAsync(ct);
            if (found.Count != ids.Count) return "فيه عملية مش موجودة";
        }

        return null;
    }
}
