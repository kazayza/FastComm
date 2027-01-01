using System.Security.Claims;
using FastCom.Domain.Entities;
using FastCom.Infrastructure.Persistence;
using FastCom.Server.Auth;
using FastCom.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;

namespace FastCom.Server.Controllers.Finance;

/// <summary>
/// الخزينة — الصناديق النقدية وحركاتها.
/// <para>🔴 <c>CashBoxes.CurrentBalance</c> بيحسبه <c>trg_CashTransactions_BalanceSync</c>
/// من الحركات <c>Posted</c> وغير المحذوفة — ماتكتبهوش من الكود.</para>
/// <para>التحويل بين خزينتين = حركتين (<c>TransferOut</c> + <c>TransferIn</c>) مربوطتين بـ
/// <c>TransferGroupId</c> — والإلغاء بيلغيهم مع بعض.</para>
/// </summary>
[ApiController]
[Route("api/treasury")]
[Authorize]
public class TreasuryController : ControllerBase
{
    private readonly FastComDbContext _db;
    private readonly IAuditService _audit;
    private readonly IPermissionService _perms;
    private readonly ISettingsService _settings;

    public TreasuryController(FastComDbContext db, IPermissionService perms, ISettingsService settings, IAuditService audit)
    { _db = db; _audit = audit; _perms = perms; _settings = settings; }

    private int CurrentUserId() =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : -1;

    private static string? B(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static DateTime Dt(string? s) => DateTime.TryParse(s, out var d) ? d : DateTime.Now;

    private async Task<int?> ResolveBranchIdAsync(CancellationToken ct)
    {
        if (int.TryParse(User.FindFirstValue("branchId"), out var b) && b > 0) return b;
        return await _db.Branches.AsNoTracking()
            .OrderBy(x => x.BranchId).Select(x => (int?)x.BranchId).FirstOrDefaultAsync(ct);
    }

    // ═══════════════ DTOs ═══════════════

    public record TransferRequest(int FromCashBoxId, int ToCashBoxId, string? TxDate,
        decimal Amount, string? Description);

    public record BoxOut(int CashBoxId, string Code, string NameAr, decimal OpeningBalance,
        decimal CurrentBalance, string CurrencyCode, int TxCount, bool IsActive, string Status,
        int? ResponsibleEmployeeId, string? ResponsibleEmployeeName, string BoxKind);

    public record BoxUpsert(string? Code, string? NameAr, string? NameEn, int? ResponsibleEmployeeId,
        decimal OpeningBalance, bool? IsActive, string? BoxKind = null);

    public record ReopenRequest(decimal OpeningBalance);

    public record EmpOpt(int Id, string Label);

    public record TxOut(long CashTransactionId, DateTime TransactionDate, string TransactionType,
        int CashBoxId, string CashBoxName, decimal Amount, string? MethodName,
        string? CustomerName, string? SupplierName, string? InvoiceNumber, string? CustodyNumber,
        string? CounterpartName, string? ChequeNumber, string? ReferenceNumber,
        string? Description, string Status,
        long? InvoiceId, long? CustodyId, int? VehicleId, string? RefAr);

    public record BoxOpt(int Id, string Label, string Code, decimal CurrentBalance);

    // ── كشف حساب العميل ──

    public record StmtLine(DateTime Date, string Kind, string Ref, string? Description,
        decimal Debit, decimal Credit, decimal Balance,
        string? SubRef = null, string? Plate = null, string? Driver = null,
        string? BookingRef = null, long? TripId = null, long? OperationId = null);

    /* قسم نولون سيارات المورد — مورد النقل فقط (له سيارات).
       الاتجاه باتجاه كشف المورد: النولون دائن (له)، والسلف والدفعات مدين (عليه)،
       والموجب = مستحق للمورد. Opening = صافي ما قبل الفترة، وClosing = صافي القسم. */
    public record FreightSection(int VehicleCount, decimal Opening, List<StmtLine> Lines,
        decimal TotalDebit, decimal TotalCredit, decimal Closing);

    public record StatementOut(string CustomerName, decimal Opening, List<StmtLine> Lines,
        decimal TotalDebit, decimal TotalCredit, decimal Closing);

    public record SupplierStatementOut(string SupplierName, decimal Opening, List<StmtLine> Lines,
        decimal TotalDebit, decimal TotalCredit, decimal Closing,
        FreightSection? Freight = null, decimal? GrandClosing = null);

    /* نتيجة بناء كشف طرف (عميل/مورد) — مصدر واحد للعرض والتصدير */
    private record PartyStmt(string Name, string Code, decimal Opening, List<StmtLine> Lines,
        decimal TotalDebit, decimal TotalCredit, decimal Closing,
        FreightSection? Freight = null)
    {
        /* الختامي الكلي = ختامي الفواتير + صافي النولون غير المفوتر */
        public decimal? GrandClosing => Freight is null ? null : Closing + Freight.Closing;
    }

    // ═══════════════ الصناديق ═══════════════

    [HttpGet("boxes")]
    [Authorize(Policy = "PERM:TREASURY.VIEW")]
    public async Task<IActionResult> Boxes(CancellationToken ct)
    {
        var boxes = await _db.CashBoxes.AsNoTracking()
            .Where(b => !b.IsDeleted)
            .OrderBy(b => b.CashBoxId)
            .Select(b => new BoxOut(b.CashBoxId, b.Code, b.NameAr, b.OpeningBalance,
                b.CurrentBalance, b.CurrencyCode,
                _db.CashTransactions.Count(t => t.CashBoxId == b.CashBoxId &&
                                                t.Status == "Posted" && !t.IsDeleted),
                b.IsActive, b.Status, b.ResponsibleEmployeeId,
                b.ResponsibleEmployeeId != null
                    ? _db.Employees.Where(e => e.EmployeeId == b.ResponsibleEmployeeId)
                                   .Select(e => e.FullNameAr).FirstOrDefault()
                    : null,
                b.BoxKind))
            .ToListAsync(ct);

        return Ok(boxes);
    }

    /// <summary>الصناديق المفتوحة — للدروبداون. المقفولة ماتظهرش.</summary>
    [HttpGet("box-options")]
    [Authorize(Policy = "PERM:TREASURY.VIEW")]
    public async Task<IActionResult> BoxOptions(CancellationToken ct) =>
        Ok(await _db.CashBoxes.AsNoTracking()
            .Where(b => !b.IsDeleted && b.IsActive && b.Status == "Open")
            .OrderBy(b => b.CashBoxId)
            .Select(b => new BoxOpt(b.CashBoxId, b.NameAr, b.Code, b.CurrentBalance))
            .ToListAsync(ct));

    /// <summary>الموظفين — لدروبداون «المسؤول عن الخزينة».</summary>
    [HttpGet("employees")]
    [Authorize(Policy = "PERM:TREASURY.VIEW")]
    public async Task<IActionResult> Employees(CancellationToken ct) =>
        Ok(await _db.Employees.AsNoTracking()
            .Where(e => !e.IsDeleted)
            .OrderBy(e => e.FullNameAr)
            .Select(e => new EmpOpt(e.EmployeeId, e.FullNameAr))
            .ToListAsync(ct));

    /// <summary>كود الخزينة الرئيسية — عشان الشاشة تعرف أنهي واحدة ماتتقفلش.</summary>
    [HttpGet("default-box")]
    [Authorize(Policy = "PERM:TREASURY.VIEW")]
    public async Task<IActionResult> DefaultBox(CancellationToken ct)
    {
        var code = await _settings.GetStringAsync(SettingKeys.TreasuryDefaultBox,
                                                 SettingDefaults.TreasuryDefaultBox, ct);
        return Ok(new { code = string.IsNullOrWhiteSpace(code) ? SettingDefaults.TreasuryDefaultBox : code });
    }

    // ═══════════════ دفتر الحركات ═══════════════

    [HttpGet("transactions")]
    [Authorize(Policy = "PERM:TREASURY.VIEW")]
    public async Task<IActionResult> Transactions(int? cashBoxId, string? type, string? status,
        DateTime? from, DateTime? to, string? q, int take = 300, CancellationToken ct = default)
    {
        if (take <= 0 || take > 1000) take = 300;

        var query = _db.CashTransactions.AsNoTracking().Where(t => !t.IsDeleted);

        if (cashBoxId is not null) query = query.Where(t => t.CashBoxId == cashBoxId);
        if (!string.IsNullOrWhiteSpace(type))   query = query.Where(t => t.TransactionType == type);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(t => t.Status == status);
        if (from is not null) query = query.Where(t => t.TransactionDate >= from);
        if (to   is not null) query = query.Where(t => t.TransactionDate < to.Value.AddDays(1));
        if (!string.IsNullOrWhiteSpace(q))
        {
            var s = q.Trim();
            query = query.Where(t =>
                (t.Description != null && t.Description.Contains(s)) ||
                (t.ReferenceNumber != null && t.ReferenceNumber.Contains(s)) ||
                (t.ChequeNumber != null && t.ChequeNumber.Contains(s)));
        }

        var rows = await query
            .OrderByDescending(t => t.TransactionDate).ThenByDescending(t => t.CashTransactionId)
            .Take(take)
            .Select(t => new TxOut(
                t.CashTransactionId, t.TransactionDate, t.TransactionType,
                t.CashBoxId, t.CashBox.NameAr, t.Amount,
                t.PaymentMethod != null ? t.PaymentMethod.NameAr : null,
                t.Customer != null ? t.Customer.NameAr : null,
                t.Supplier != null ? t.Supplier.NameAr : null,
                t.Invoice != null ? t.Invoice.InvoiceNumber : null,
                t.Custody != null ? t.Custody.CustodyNumber : null,
                t.CounterpartCashBox != null ? t.CounterpartCashBox.NameAr : null,
                t.ChequeNumber, t.ReferenceNumber, t.Description, t.Status,
                t.InvoiceId, t.CustodyId, t.VehicleId, null))
            .ToListAsync(ct);

        return Ok(rows.Select(x => x with { RefAr = RefAr(x.ReferenceNumber) }).ToList());
    }

    // ═══════════════ تحويل بين خزينتين ═══════════════

    [HttpPost("transfer")]
    [Authorize(Policy = "PERM:TREASURY.TRANSFER")]
    public async Task<IActionResult> Transfer([FromBody] TransferRequest req, CancellationToken ct)
    {
        if (req is null) return BadRequest(new { message = "البيانات مش كاملة" });
        if (req.Amount <= 0) return BadRequest(new { message = "المبلغ لازم يكون أكتر من صفر" });
        var trMaxT = await _settings.GetDecimalAsync(SettingKeys.TreasuryMaxAmount,
                                                     SettingDefaults.TreasuryMaxAmount, ct);
        if (trMaxT > 0 && req.Amount > trMaxT)
            return BadRequest(new { message = $"المبلغ أكبر من سقف حركة الخزينة المسموح ({trMaxT:N0})" });
        if (req.FromCashBoxId == req.ToCashBoxId)
            return BadRequest(new { message = "الخزينة المصروفة والمستلمة ماينفعش يكونوا نفس الخزينة" });

        var from = await _db.CashBoxes.AsNoTracking()
            .FirstOrDefaultAsync(b => b.CashBoxId == req.FromCashBoxId && !b.IsDeleted, ct);
        if (from is null) return BadRequest(new { message = "الخزينة المصروفة مش موجودة" });
        if (!from.IsActive) return BadRequest(new { message = $"«{from.NameAr}» متوقفة" });
        if (from.Status != "Open") return BadRequest(new { message = $"«{from.NameAr}» مقفولة — التحويل من الخزائن المفتوحة بس" });

        var to = await _db.CashBoxes.AsNoTracking()
            .FirstOrDefaultAsync(b => b.CashBoxId == req.ToCashBoxId && !b.IsDeleted, ct);
        if (to is null) return BadRequest(new { message = "الخزينة المستلمة مش موجودة" });
        if (!to.IsActive) return BadRequest(new { message = $"«{to.NameAr}» متوقفة" });
        if (to.Status != "Open") return BadRequest(new { message = $"«{to.NameAr}» مقفولة — التحويل للخزائن المفتوحة بس" });

        if (req.Amount > from.CurrentBalance)
            return BadRequest(new { message = $"رصيد «{from.NameAr}» {from.CurrentBalance:N2} — مش كفاية" });

        var branchId = await ResolveBranchIdAsync(ct);
        if (branchId is null) return BadRequest(new { message = "مافيش فرع معرّف في النظام" });

        var group = Guid.NewGuid();
        var when  = Dt(req.TxDate);
        var desc  = B(req.Description) ?? $"تحويل من {from.NameAr} إلى {to.NameAr}";
        var uid   = CurrentUserId();

        // 🔴 Atomicity: حركتي التحويل (TransferOut + TransferIn) لازم يتحصلوا مع بعض
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            _db.CashTransactions.AddRange(
                new CashTransaction
                {
                    BranchId = branchId.Value, CashBoxId = from.CashBoxId, TransactionDate = when,
                    TransactionType = "TransferOut", Amount = req.Amount,
                    TransferGroupId = group, CounterpartCashBoxId = to.CashBoxId,
                    Description = desc, Status = "Posted", CreatedBy = uid
                },
                new CashTransaction
                {
                    BranchId = branchId.Value, CashBoxId = to.CashBoxId, TransactionDate = when,
                    TransactionType = "TransferIn", Amount = req.Amount,
                    TransferGroupId = group, CounterpartCashBoxId = from.CashBoxId,
                    Description = desc, Status = "Posted", CreatedBy = uid
                });
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }

        return Ok(new { message = $"اتحوّل {req.Amount:N2} من {from.NameAr} إلى {to.NameAr}" });
    }

    // ═══════════════ إلغاء حركة ═══════════════

    [HttpPost("transactions/{id:long}/void")]
    [Authorize(Policy = "PERM:TREASURY.VOID")]
    public async Task<IActionResult> Void(long id, CancellationToken ct)
    {
        var t = await _db.CashTransactions.FirstOrDefaultAsync(x => x.CashTransactionId == id && !x.IsDeleted, ct);
        if (t is null) return NotFound(new { message = "الحركة مش موجودة" });
        if (t.Status == "Void") return BadRequest(new { message = "الحركة ملغية أصلًا" });

        /* 🔴 #48-1: حركة مرتبطة بمستند (فاتورة/مصروف/عهدة/دفعة/تسوية صندوق) —
           إلغاؤها من هنا كان بينزّل الرصيد ويسيب المستند قائم = الدفاتر بتفصل.
           الإلغاء الصحيح من شاشة المستند نفسه (هناك بيُلغي الحركة كمان). */
        var refNo = t.ReferenceNumber ?? "";
        var linked = t.InvoiceId is not null || t.CustodyId is not null ||
                     refNo.StartsWith("PAY:") || refNo.StartsWith("SPAY:") ||
                     refNo.StartsWith("EXP:") || refNo.StartsWith("CUST-ISSUE:") ||
                     refNo.StartsWith("VEHPAY:") || refNo.StartsWith("SPAYV:") ||
                     refNo.StartsWith("BOXSETTLE-");
        if (linked)
            return BadRequest(new { message = "الحركة مرتبطة بمستند (قبض/مصروف/عهدة/دفعة/تسوية) — الإلغاء يتم من شاشة المستند نفسه حتى تظل الأرصدة متطابقة" });

        // التحويل = حركتين — بيتلغوا مع بعض
        var targets = new List<CashTransaction> { t };
        if (t.TransferGroupId is not null)
        {
            var group = t.TransferGroupId.Value;
            targets = await _db.CashTransactions
                .Where(x => x.TransferGroupId == group && !x.IsDeleted && x.Status == "Posted")
                .ToListAsync(ct);
        }

        // 🔴 Atomicity: كل حركات التحويل (أو الحركة الواحدة) بتتلغي مع بعض
        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            foreach (var x in targets) x.Status = "Void";
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }

        await _audit.LogAsync(FastCom.Server.Services.AuditActions.Cancel, "CashTransaction", null, description: "إلغاء حركة خزينة", ct: ct);

        return Ok(new
        {
            message = targets.Count > 1
                ? $"اتلغى التحويل ({targets.Count} حركات) والأرصدة اتظبطت"
                : "اتلغت الحركة والرصيد اتظبط"
        });
    }

    // ═══════════════ #48 — كشف حساب الصندوق (رصيد أول/آخر المدة) ═══════════════

    public record BoxStmtLine(DateTime Date, string Kind, string Ref, string? Description,
        string? Counterpart, decimal Debit, decimal Credit, decimal Balance);

    public record BoxStmtOut(string BoxName, string BoxCode, decimal Opening,
        List<BoxStmtLine> Lines, decimal TotalDebit, decimal TotalCredit, decimal Closing);

    /// <summary>🔴 المرجع بالعربي — بدل كود PAY:/EXP:/... المستخدم يشوف نوع الحركة.</summary>
    private static string? RefAr(string? r)
    {
        if (string.IsNullOrWhiteSpace(r)) return null;
        if (r.StartsWith("PAY:"))         return "قبض فاتورة — " + r[4..];
        if (r.StartsWith("SPAY:"))        return "دفعة مورد — " + r[5..];
        if (r.StartsWith("EXP:"))         return "مصروف — " + r[4..];
        if (r.StartsWith("CUST-ISSUE:"))  return "سلفة عهدة — " + r[11..];
        if (r.StartsWith("CUST-REFUND:")) return "رد باقي عهدة — " + r[12..];
        if (r.StartsWith("VEHPAY:"))      return "دفعة مركبة";
        /* #105 — دفعة نولون على مورد مالك (كشف مجمع) — بادئة مستقلة عن `SPAY:`
           لأن دي ملهاش سجل في `SupplierPayments` ولا بتتوزع على فواتير. */
        if (r.StartsWith("SPAYV:"))       return "دفعة نولون مورد";
        if (r.StartsWith("BOXSETTLE-"))   return "تسوية صندوق";
        return r;
    }

    private static string KindArBox(string k) => k switch
    {
        "Receipt"     => "قبض",
        "Payment"     => "صرف",
        "TransferIn"  => "تحويل وارد",
        "TransferOut" => "تحويل صادر",
        _ => "حركة مالية"
    };

    private async Task<BoxStmtOut?> BuildBoxStatementAsync(int cashBoxId, DateTime? from,
        DateTime? to, CancellationToken ct)
    {
        var box = await _db.CashBoxes.AsNoTracking()
            .FirstOrDefaultAsync(b => b.CashBoxId == cashBoxId && !b.IsDeleted, ct);
        if (box is null) return null;

        var start = (from ?? new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1)).Date;
        var end   = (to ?? start.AddMonths(1)).Date;
        if (end <= start) end = start.AddMonths(1);

        /* الرصيد المرحّل = الافتتاحي + صافي كل الحركات قبل الفترة (نفس معادلة التريجّر) */
        var netBefore = await _db.CashTransactions.AsNoTracking()
            .Where(t => t.CashBoxId == cashBoxId && t.Status == "Posted" && !t.IsDeleted &&
                        t.TransactionDate < start)
            .Select(t => t.TransactionType == "Receipt" || t.TransactionType == "TransferIn"
                ? t.Amount : -t.Amount)
            .SumAsync(ct);
        var opening = box.OpeningBalance + netBefore;

        var txs = await _db.CashTransactions.AsNoTracking()
            .Where(t => t.CashBoxId == cashBoxId && t.Status == "Posted" && !t.IsDeleted &&
                        t.TransactionDate >= start && t.TransactionDate < end)
            .OrderBy(t => t.TransactionDate).ThenBy(t => t.CashTransactionId)
            .Select(t => new
            {
                t.TransactionDate, t.TransactionType, t.ReferenceNumber, t.Description, t.Amount,
                Counterpart = t.CounterpartCashBox != null ? t.CounterpartCashBox.NameAr
                    : t.Customer != null ? t.Customer.NameAr
                    : t.Supplier != null ? t.Supplier.NameAr : null
            })
            .ToListAsync(ct);

        var lines = new List<BoxStmtLine>();
        var bal = opening;
        foreach (var t in txs)
        {
            var isIn = t.TransactionType is "Receipt" or "TransferIn";
            bal += isIn ? t.Amount : -t.Amount;
            lines.Add(new BoxStmtLine(t.TransactionDate, t.TransactionType,
                RefAr(t.ReferenceNumber) ?? "—", t.Description, t.Counterpart,
                isIn ? t.Amount : 0, isIn ? 0 : t.Amount, bal));
        }

        return new BoxStmtOut(box.NameAr, box.Code, opening, lines,
            lines.Sum(l => l.Debit), lines.Sum(l => l.Credit), bal);
    }

    [HttpGet("boxes/{id:int}/statement")]
    [Authorize(Policy = "PERM:TREASURY.VIEW")]
    public async Task<IActionResult> BoxStatement(int id, [FromQuery] DateTime? from,
        [FromQuery] DateTime? to, CancellationToken ct)
    {
        var s = await BuildBoxStatementAsync(id, from, to, ct);
        if (s is null) return NotFound(new { message = "الصندوق غير موجود" });
        return Ok(s);
    }

    [HttpGet("boxes/{id:int}/export")]
    [Authorize(Policy = "PERM:TREASURY.VIEW")]
    public async Task<IActionResult> BoxExport(int id, [FromQuery] DateTime? from,
        [FromQuery] DateTime? to, CancellationToken ct)
    {
        var s = await BuildBoxStatementAsync(id, from, to, ct);
        if (s is null) return NotFound(new { message = "الصندوق غير موجود" });

        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("كشف صندوق");
        ws.RightToLeft = true;

        ws.Cell(1, 1).Value = $"كشف حساب صندوق — {s.BoxName} ({s.BoxCode})";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;

        var heads = new[] { "التاريخ", "النوع", "المرجع", "البيان", "الطرف المقابل", "مدين", "دائن", "الرصيد" };
        for (var i = 0; i < heads.Length; i++)
        {
            var hc = ws.Cell(3, i + 1);
            hc.Value = heads[i];
            hc.Style.Font.Bold = true;
            hc.Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF3FA");
            hc.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        }

        var r = 4;
        ws.Cell(r, 4).Value = "رصيد مُرحّل من فترات سابقة";
        ws.Cell(r, 4).Style.Font.Bold = true;
        ws.Cell(r, 8).Value = s.Opening;
        ws.Cell(r, 8).Style.Font.Bold = true;
        r++;
        foreach (var l in s.Lines)
        {
            ws.Cell(r, 1).Value = l.Date.ToString("yyyy-MM-dd");
            ws.Cell(r, 2).Value = KindArBox(l.Kind);
            ws.Cell(r, 3).Value = l.Ref;
            ws.Cell(r, 4).Value = l.Description;
            ws.Cell(r, 5).Value = l.Counterpart;
            ws.Cell(r, 6).Value = l.Debit;
            ws.Cell(r, 7).Value = l.Credit;
            ws.Cell(r, 8).Value = l.Balance;
            r++;
        }
        ws.Cell(r, 4).Value = "الإجمالي";
        ws.Cell(r, 6).Value = s.TotalDebit;
        ws.Cell(r, 7).Value = s.TotalCredit;
        ws.Cell(r, 8).Value = s.Closing;
        for (var i = 4; i <= 8; i++) ws.Cell(r, i).Style.Font.Bold = true;

        ws.Columns(1, 8).AdjustToContents(1, Math.Max(r, 5));
        ws.Column(6).Width = 14; ws.Column(7).Width = 14; ws.Column(8).Width = 14;
        ws.Range(4, 6, r, 8).Style.NumberFormat.Format = "#,##0.00";

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"box-{s.BoxCode}-{DateTime.Today:yyyyMM}.xlsx");
    }

    // ═══════════════ كشف حساب العميل ═══════════════

    [HttpGet("customer-statement")]
    [Authorize]
    public async Task<IActionResult> CustomerStatement(int customerId, DateTime? from,
        DateTime? to, CancellationToken ct)
    {
        var uid = CurrentUserId();
        if (!await _perms.HasAsync(uid, "CUSTOMER.STATEMENT", ct) &&
            !await _perms.HasAsync(uid, "TREASURY.VIEW", ct))
            return Forbid();
        if (customerId <= 0) return BadRequest(new { message = "اختار العميل" });
        var s = await BuildCustomerStatementAsync(customerId, from, to, ct);
        if (s is null) return NotFound(new { message = "العميل مش موجود" });
        return Ok(new StatementOut(s.Name, s.Opening, s.Lines, s.TotalDebit, s.TotalCredit, s.Closing));
    }

    [HttpGet("customer-statement/export")]
    [Authorize]
    public async Task<IActionResult> CustomerStatementExport(int customerId, DateTime? from,
        DateTime? to, CancellationToken ct)
    {
        var uid = CurrentUserId();
        if (!await _perms.HasAsync(uid, "CUSTOMER.STATEMENT", ct) &&
            !await _perms.HasAsync(uid, "TREASURY.VIEW", ct))
            return Forbid();
        if (customerId <= 0) return BadRequest(new { message = "اختار العميل" });
        var s = await BuildCustomerStatementAsync(customerId, from, to, ct);
        if (s is null) return NotFound(new { message = "العميل مش موجود" });
        return StatementExcel(s, supplierMode: false, from, to);
    }

    private async Task<PartyStmt?> BuildCustomerStatementAsync(int customerId, DateTime? from,
        DateTime? to, CancellationToken ct)
    {
        var cust = await _db.Customers.AsNoTracking()
            .FirstOrDefaultAsync(c => c.CustomerId == customerId && !c.IsDeleted, ct);
        if (cust is null) return null;

        var end = to ?? DateTime.UtcNow.Date.AddDays(1);
        var fromDate = DateOnly.FromDateTime(from ?? DateTime.MinValue);
        var endDate = DateOnly.FromDateTime(end);

        // رصيد أول المدة = كل اللي فات قبل «من»
        var openingInvoices = await _db.Invoices.AsNoTracking()
            .Where(i => !i.IsDeleted && i.CustomerId == customerId && i.Status != "Cancelled" &&
                        i.Status != "Draft" && i.InvoiceDate < DateOnly.FromDateTime(from ?? DateTime.MinValue))
            .SumAsync(i => (decimal?)i.GrandTotal, ct) ?? 0;

        var openingPayments = await _db.Payments.AsNoTracking()
            .Where(p => !p.IsDeleted && p.CustomerId == customerId && p.Status == "Posted" &&
                        p.PaymentDate < DateOnly.FromDateTime(from ?? DateTime.MinValue))
            .SumAsync(p => (decimal?)p.Amount, ct) ?? 0;

        /* خصومات تسوية ما قبل المدة تخفض الرصيد المرحل مثل التحصيل،
           لكنها ليست نقدًا دخل الخزينة. */
        var openingDiscounts = await _db.PaymentAllocations.AsNoTracking()
            .Where(a => a.SettlementDiscountAmount > 0 &&
                        a.Payment.CustomerId == customerId && a.Payment.Status == "Posted" &&
                        !a.Payment.IsDeleted &&
                        a.Payment.PaymentDate < DateOnly.FromDateTime(from ?? DateTime.MinValue))
            .SumAsync(a => (decimal?)a.SettlementDiscountAmount, ct) ?? 0;

        var opening = openingInvoices - openingPayments - openingDiscounts;

        /* #106 — الرصيد الافتتاحي المخزن على العميل (موقع الإشارة):
           - بلا تاريخ أو تاريخه قبل بداية المدة: يُطوى داخل «رصيد أول المدة».
           - تاريخه داخل المدة: يظهر سطر حركة «رصيد افتتاحي» بترتيبه الزمني.
           - تاريخه بعد نهاية المدة: لم يحن بعد — يُستبعد من هذا الكشف. */
        StmtLine? openingLine = null;
        if (cust.OpeningBalance != 0)
        {
            if (cust.OpeningBalanceDate is null || cust.OpeningBalanceDate.Value < fromDate)
            {
                opening += cust.OpeningBalance;
            }
            else if (cust.OpeningBalanceDate.Value < endDate)
            {
                openingLine = new StmtLine(
                    cust.OpeningBalanceDate.Value.ToDateTime(TimeOnly.MinValue),
                    "OpeningBalance", "—", "رصيد افتتاحي",
                    cust.OpeningBalance > 0 ? cust.OpeningBalance : 0,
                    cust.OpeningBalance < 0 ? -cust.OpeningBalance : 0, 0);
            }
        }

        var invoices = await _db.Invoices.AsNoTracking()
            .Where(i => !i.IsDeleted && i.CustomerId == customerId &&
                        i.Status != "Cancelled" && i.Status != "Draft" &&
                        i.InvoiceDate >= DateOnly.FromDateTime(from ?? DateTime.MinValue) &&
                        i.InvoiceDate < DateOnly.FromDateTime(end))
            .OrderBy(i => i.InvoiceDate).ThenBy(i => i.InvoiceId)
            .Select(i => new { i.InvoiceDate, i.InvoiceNumber, i.DocumentTypeCode, i.GrandTotal, i.Notes })
            .ToListAsync(ct);

        var payments = await _db.Payments.AsNoTracking()
            .Where(p => !p.IsDeleted && p.CustomerId == customerId && p.Status == "Posted" &&
                        p.PaymentDate >= DateOnly.FromDateTime(from ?? DateTime.MinValue) &&
                        p.PaymentDate < DateOnly.FromDateTime(end))
            .OrderBy(p => p.PaymentDate).ThenBy(p => p.PaymentId)
            .Select(p => new { p.PaymentDate, p.PaymentNumber, p.Amount, p.ChequeNumber, p.Notes })
            .ToListAsync(ct);

        /* سطر مستقل لكل خصم تسوية بجانب سطر التحصيل: دائن يخفض رصيد
           العميل، وبيانه سببه ورقم سند التحصيل الذي رافقه. */
        var discounts = await _db.PaymentAllocations.AsNoTracking()
            .Where(a => a.SettlementDiscountAmount > 0 &&
                        a.Payment.CustomerId == customerId && a.Payment.Status == "Posted" &&
                        !a.Payment.IsDeleted &&
                        a.Payment.PaymentDate >= DateOnly.FromDateTime(from ?? DateTime.MinValue) &&
                        a.Payment.PaymentDate < DateOnly.FromDateTime(end))
            .OrderBy(a => a.Payment.PaymentDate).ThenBy(a => a.PaymentAllocationId)
            .Select(a => new
            {
                a.Payment.PaymentDate, a.Payment.PaymentNumber,
                a.Invoice.InvoiceNumber, a.SettlementDiscountAmount,
                a.SettlementDiscountReason
            })
            .ToListAsync(ct);

        var lines = invoices
            .Select(i => new StmtLine(i.InvoiceDate.ToDateTime(TimeOnly.MinValue),
                i.DocumentTypeCode == "CreditNote" ? "CreditNote" : "Invoice",
                /* #108 — بيان سطر الفاتورة = ملاحظاتها نظيفة من كتلة الحاويات اليدوية */
                i.InvoiceNumber, ContainerNotes.Extract(i.Notes).CleanNotes, i.GrandTotal, 0, 0))
            .Concat(payments.Select(p => new StmtLine(p.PaymentDate.ToDateTime(TimeOnly.MinValue),
                "Payment", p.PaymentNumber,
                p.ChequeNumber != null ? "شيك " + p.ChequeNumber : p.Notes, 0, p.Amount, 0)))
            .Concat(discounts.Select(d => new StmtLine(d.PaymentDate.ToDateTime(TimeOnly.MinValue),
                "SettlementDiscount", d.InvoiceNumber,
                $"مع سند التحصيل {d.PaymentNumber} — السبب: {d.SettlementDiscountReason}",
                0, d.SettlementDiscountAmount, 0)))
            .OrderBy(l => l.Date)
            .ToList();

        /* #106 — زرع سطر الرصيد الافتتاحي في موضعه الزمني (قبل حركات يومه) */
        if (openingLine is not null)
        {
            var idx = lines.FindIndex(l => l.Date >= openingLine.Date);
            if (idx < 0) lines.Add(openingLine); else lines.Insert(idx, openingLine);
        }

        var bal = opening;
        for (var i = 0; i < lines.Count; i++)
        {
            bal += lines[i].Debit - lines[i].Credit;
            lines[i] = lines[i] with { Balance = bal };
        }

        return new PartyStmt(cust.NameAr, cust.CustomerCode, opening, lines,
            lines.Sum(l => l.Debit), lines.Sum(l => l.Credit), bal);
    }

    // ═══════════════ كشف حساب المورد ═══════════════
    /* مرآة كشف العميل باتجاه المورد: فاتورة المورد دائن (له)، والدفع مدين
       (عليه)، والموجب = مستحق للمورد. الرصيد الافتتاحي المخزن موجب =
       مستحق للمورد. قواعد الطي بالفترة نفسها حرفيًا. */

    [HttpGet("supplier-statement")]
    [Authorize]
    public async Task<IActionResult> SupplierStatement(int supplierId, DateTime? from,
        DateTime? to, CancellationToken ct)
    {
        var uid = CurrentUserId();
        if (!await _perms.HasAsync(uid, "SUPPLIER.STATEMENT", ct) &&
            !await _perms.HasAsync(uid, "TREASURY.VIEW", ct))
            return Forbid();
        if (supplierId <= 0) return BadRequest(new { message = "اختار المورد" });
        var s = await BuildSupplierStatementAsync(supplierId, from, to, ct);
        if (s is null) return NotFound(new { message = "المورد مش موجود" });
        return Ok(new SupplierStatementOut(s.Name, s.Opening, s.Lines, s.TotalDebit, s.TotalCredit, s.Closing, s.Freight, s.GrandClosing));
    }

    [HttpGet("supplier-statement/export")]
    [Authorize]
    public async Task<IActionResult> SupplierStatementExport(int supplierId, DateTime? from,
        DateTime? to, CancellationToken ct)
    {
        var uid = CurrentUserId();
        if (!await _perms.HasAsync(uid, "SUPPLIER.STATEMENT", ct) &&
            !await _perms.HasAsync(uid, "TREASURY.VIEW", ct))
            return Forbid();
        if (supplierId <= 0) return BadRequest(new { message = "اختار المورد" });
        var s = await BuildSupplierStatementAsync(supplierId, from, to, ct);
        if (s is null) return NotFound(new { message = "المورد مش موجود" });
        return StatementExcel(s, supplierMode: true, from, to);
    }

    private async Task<PartyStmt?> BuildSupplierStatementAsync(int supplierId, DateTime? from,
        DateTime? to, CancellationToken ct)
    {
        var sup = await _db.Suppliers.AsNoTracking()
            .FirstOrDefaultAsync(s => s.SupplierId == supplierId && !s.IsDeleted, ct);
        if (sup is null) return null;

        var end = to ?? DateTime.UtcNow.Date.AddDays(1);
        var fromDate = DateOnly.FromDateTime(from ?? DateTime.MinValue);
        var endDate = DateOnly.FromDateTime(end);

        // رصيد أول المدة = فواتير ما قبل «من» − مدفوعات ما قبلها
        var openingInvoices = await _db.SupplierInvoices.AsNoTracking()
            .Where(i => !i.IsDeleted && i.SupplierId == supplierId && i.Status != "Cancelled" &&
                        i.Status != "Draft" && i.InvoiceDate < fromDate)
            .SumAsync(i => (decimal?)i.GrandTotal, ct) ?? 0;

        var openingPayments = await _db.SupplierPayments.AsNoTracking()
            .Where(p => !p.IsDeleted && p.SupplierId == supplierId && p.Status == "Posted" &&
                        p.PaymentDate < fromDate)
            .SumAsync(p => (decimal?)p.Amount, ct) ?? 0;

        var opening = openingInvoices - openingPayments;

        StmtLine? openingLine = null;
        if (sup.OpeningBalance != 0)
        {
            if (sup.OpeningBalanceDate is null || sup.OpeningBalanceDate.Value < fromDate)
            {
                opening += sup.OpeningBalance;
            }
            else if (sup.OpeningBalanceDate.Value < endDate)
            {
                openingLine = new StmtLine(
                    sup.OpeningBalanceDate.Value.ToDateTime(TimeOnly.MinValue),
                    "OpeningBalance", "—", "رصيد افتتاحي",
                    sup.OpeningBalance < 0 ? -sup.OpeningBalance : 0,
                    sup.OpeningBalance > 0 ? sup.OpeningBalance : 0, 0);
            }
        }

        var invoices = await _db.SupplierInvoices.AsNoTracking()
            .Where(i => !i.IsDeleted && i.SupplierId == supplierId &&
                        i.Status != "Cancelled" && i.Status != "Draft" &&
                        i.InvoiceDate >= fromDate && i.InvoiceDate < endDate)
            .OrderBy(i => i.InvoiceDate).ThenBy(i => i.SupplierInvoiceId)
            .Select(i => new { i.InvoiceDate, i.SupplierInvoiceNumber, i.GrandTotal, i.Notes })
            .ToListAsync(ct);

        var payments = await _db.SupplierPayments.AsNoTracking()
            .Where(p => !p.IsDeleted && p.SupplierId == supplierId && p.Status == "Posted" &&
                        p.PaymentDate >= fromDate && p.PaymentDate < endDate)
            .OrderBy(p => p.PaymentDate).ThenBy(p => p.SupplierPaymentId)
            .Select(p => new { p.PaymentDate, p.SupplierPaymentNumber, p.Amount, p.ChequeNumber, p.Notes })
            .ToListAsync(ct);

        var lines = invoices
            .Select(i => new StmtLine(i.InvoiceDate.ToDateTime(TimeOnly.MinValue),
                "Invoice", i.SupplierInvoiceNumber,
                ContainerNotes.Extract(i.Notes).CleanNotes, 0, i.GrandTotal, 0))
            .Concat(payments.Select(p => new StmtLine(p.PaymentDate.ToDateTime(TimeOnly.MinValue),
                "Payment", p.SupplierPaymentNumber,
                p.ChequeNumber != null ? "شيك " + p.ChequeNumber : p.Notes, p.Amount, 0, 0)))
            .OrderBy(l => l.Date)
            .ToList();

        if (openingLine is not null)
        {
            var idx = lines.FindIndex(l => l.Date >= openingLine.Date);
            if (idx < 0) lines.Add(openingLine); else lines.Insert(idx, openingLine);
        }

        var bal = opening;
        for (var i = 0; i < lines.Count; i++)
        {
            bal += lines[i].Credit - lines[i].Debit;
            lines[i] = lines[i] with { Balance = bal };
        }

        var freight = await BuildFreightSectionAsync(supplierId, from, end, ct);

        return new PartyStmt(sup.NameAr, sup.SupplierCode, opening, lines,
            lines.Sum(l => l.Debit), lines.Sum(l => l.Credit), bal, freight);
    }

    /* ═══════════════ قسم نولون سيارات المورد ═══════════════
       نفس مكونات كشف حساب السيارات حرفيًا (نولون كامل − سلف عهدة بصافي
       ردودها − مصاريف طريق − سلف تشغيل − مصروفات سيارة − دفعات نولون)
       لكن باتجاه كشف المورد، ومجمعة على كل سيارات المورد، وباستبعاد
       نولون الرحلات المفوترة في فاتورة معتمدة حتى لا يُحسب مرتين:
       الرحلة تنتقل لقسم الفواتير عند اعتماد فاتورتها، والختامي الكلي
       لا يتغير. المسودة لا تنقل الرحلة (ليست في قسم الفواتير بعد).
       سلف الرحلة المفوترة تبقى خصمًا هنا لأن الفاتورة بإجمالي النولون.
       تاريخ النولون تاريخ الرحلة المُدخل كما في كشف السيارات، والنسبة لمالك
       السيارة وحده. الفترة: ما قبل «من» يُطوى في مرحّل القسم. */
    private async Task<FreightSection?> BuildFreightSectionAsync(int supplierId,
        DateTime? from, DateTime end, CancellationToken ct)
    {
        var vehicles = await _db.Vehicles.AsNoTracking()
            .Where(v => !v.IsDeleted && v.SupplierId == supplierId)
            .OrderBy(v => v.PlateNumber)
            .Select(v => new { v.VehicleId, v.PlateNumber })
            .ToListAsync(ct);
        if (vehicles.Count == 0) return null;
        var vehicleIds = vehicles.Select(v => v.VehicleId).ToList();
        var plateOf = vehicles.ToDictionary(v => v.VehicleId, v => v.PlateNumber);
        var start = (from ?? DateTime.MinValue).Date;
        var endD = end.Date;

        /* الرحلات المفوترة في فاتورة غير مسودة وغير ملغاة وتاريخها قبل نهاية
           الفترة — نولونها في قسم الفواتير لا هنا */
        var endDateOnly = DateOnly.FromDateTime(endD);
        var billedTripIds = await _db.SupplierInvoiceItems.AsNoTracking()
            .Where(i => i.TripId != null && i.SupplierInvoice != null &&
                        !i.SupplierInvoice.IsDeleted &&
                        i.SupplierInvoice.Status != "Cancelled" &&
                        i.SupplierInvoice.Status != "Draft" &&
                        i.SupplierInvoice.InvoiceDate < endDateOnly)
            .Select(i => i.TripId!.Value).Distinct().ToListAsync(ct);
        var billed = billedTripIds.ToHashSet();

        var trips = await _db.Trips.AsNoTracking()
            .Where(t => !t.IsDeleted && vehicleIds.Contains(t.VehicleId) &&
                        (t.ActualStartAt ?? t.ActualEndAt) != null &&
                        (t.PlannedStartAt ?? t.ActualStartAt ?? t.ActualEndAt) < endD)
            .OrderBy(t => t.PlannedStartAt ?? t.ActualStartAt ?? t.ActualEndAt)
            .Select(t => new
            {
                t.TripId, t.VehicleId,
                Date = (t.PlannedStartAt ?? t.ActualStartAt ?? t.ActualEndAt)!.Value,
                t.TripNumber,
                Freight = t.FreightAmount ?? 0m,
                BookingNumber = _db.TripOperations
                    .Where(x => x.TripId == t.TripId && x.Operation != null && x.Operation.Booking != null)
                    .Select(x => x.Operation!.Booking!.BookingNumber)
                    .FirstOrDefault(),
                BookingRef = _db.TripOperations
                    .Where(x => x.TripId == t.TripId && x.Operation != null && x.Operation.Booking != null)
                    .Select(x => x.Operation!.Booking!.BookingReference)
                    .FirstOrDefault(),
                OperationId = _db.TripOperations
                    .Where(x => x.TripId == t.TripId)
                    .Select(x => (long?)x.OperationId)
                    .FirstOrDefault(),
                Dest = t.Destination != null ? t.Destination.NameAr : null,
                Driver = t.Driver != null ? t.Driver.FullName : null
            })
            .ToListAsync(ct);

        /* سلف عهد السائق: سطر لكل عهدة بتاريخ تسجيلها لا بتاريخ الرحلة */
        var custodies = await _db.DriverCustodies.AsNoTracking()
            .Where(c => !c.IsDeleted && c.OwnerType == "Driver" &&
                        c.Trip != null && !c.Trip.IsDeleted &&
                        vehicleIds.Contains(c.Trip.VehicleId) && c.CustodyDate < endD)
            .OrderBy(c => c.CustodyDate)
            .Select(c => new
            {
                c.CustodyDate, c.CustodyNumber, c.AllocationType,
                Net = c.AmountIssued - c.AmountReturned,
                VehicleId = c.Trip!.VehicleId,
                c.TripId, TripNumber = c.Trip.TripNumber,
                BookingNumber = _db.TripOperations
                    .Where(x => x.TripId == c.TripId && x.Operation != null && x.Operation.Booking != null)
                    .Select(x => x.Operation!.Booking!.BookingNumber)
                    .FirstOrDefault(),
                BookingRef = _db.TripOperations
                    .Where(x => x.TripId == c.TripId && x.Operation != null && x.Operation.Booking != null)
                    .Select(x => x.Operation!.Booking!.BookingReference)
                    .FirstOrDefault(),
                OperationId = _db.TripOperations
                    .Where(x => x.TripId == c.TripId)
                    .Select(x => (long?)x.OperationId)
                    .FirstOrDefault(),
                Driver = c.Trip.Driver != null ? c.Trip.Driver.FullName : null
            })
            .ToListAsync(ct);

        /* سلف نولون من عهد تشغيل: سطر لكل مصروف بتاريخه */
        var opsAdvances = await _db.Expenses.AsNoTracking()
            .Where(PettyExpense.NotPetty)
            .Where(e => !e.IsDeleted && e.CustodyId != null &&
                        e.ExpenseType.IsFreightAdvance && e.Status != "Cancelled" &&
                        e.Trip != null && !e.Trip.IsDeleted &&
                        vehicleIds.Contains(e.Trip.VehicleId) && e.ExpenseDate < endD)
            .OrderBy(e => e.ExpenseDate)
            .Select(e => new
            {
                e.ExpenseDate, e.ExpenseNumber, e.Amount,
                VehicleId = e.Trip!.VehicleId,
                e.TripId, TripNumber = e.Trip.TripNumber,
                BookingNumber = _db.TripOperations
                    .Where(x => x.TripId == e.TripId && x.Operation != null && x.Operation.Booking != null)
                    .Select(x => x.Operation!.Booking!.BookingNumber)
                    .FirstOrDefault(),
                BookingRef = _db.TripOperations
                    .Where(x => x.TripId == e.TripId && x.Operation != null && x.Operation.Booking != null)
                    .Select(x => x.Operation!.Booking!.BookingReference)
                    .FirstOrDefault(),
                OperationId = _db.TripOperations
                    .Where(x => x.TripId == e.TripId)
                    .Select(x => (long?)x.OperationId)
                    .FirstOrDefault(),
                Driver = e.Trip.Driver != null ? e.Trip.Driver.FullName : null
            })
            .ToListAsync(ct);

        var expenses = await _db.Expenses.AsNoTracking()
            .Where(PettyExpense.NotPetty)
            .Where(e => !e.IsDeleted && e.VehicleId != null && vehicleIds.Contains(e.VehicleId.Value) &&
                        e.CustodyId == null && e.ExpenseDate < endD && e.Status != "Cancelled")
            .OrderBy(e => e.ExpenseDate)
            .Select(e => new
            {
                e.ExpenseDate, e.ExpenseNumber, e.Description, e.Amount,
                VehicleId = e.VehicleId!.Value,
                Driver = e.Driver != null ? e.Driver.FullName : null
            })
            .ToListAsync(ct);

        /* دفعات النولون: على سيارة (VEHPAY) أو على المورد (SPAYV) —
           دفعات الفواتير SPAY في قسم الفواتير أصلًا فلا تدخل هنا */
        var payments = await _db.CashTransactions.AsNoTracking()
            .Where(t => !t.IsDeleted && t.Status == "Posted" && t.TransactionDate < endD &&
                        ((t.VehicleId != null && vehicleIds.Contains(t.VehicleId.Value)) ||
                         (t.SupplierId == supplierId && t.ReferenceNumber != null &&
                          t.ReferenceNumber.StartsWith("SPAYV:"))))
            .OrderBy(t => t.TransactionDate)
            .Select(t => new
            {
                t.TransactionDate, t.ReferenceNumber, t.Description, t.Amount, t.VehicleId
            })
            .ToListAsync(ct);

        var all = new List<StmtLine>();
        foreach (var t in trips)
        {
            var plate = plateOf.GetValueOrDefault(t.VehicleId);
            if (t.Freight > 0 && !billed.Contains(t.TripId))
                all.Add(new StmtLine(t.Date, "Freight", t.TripNumber,
                    t.Dest is null ? "نولون نقلة" : $"نولون نقلة — {t.Dest}",
                    0, t.Freight, 0, t.BookingNumber, plate, t.Driver,
                    BookingRef: t.BookingRef, TripId: t.TripId, OperationId: t.OperationId));
        }
        foreach (var c in custodies)
        {
            if (c.Net == 0) continue;
            var isFreight = c.AllocationType == "Freight";
            all.Add(new StmtLine(c.CustodyDate,
                isFreight ? "CustodyFreight" : "CustodyRoad",
                c.CustodyNumber,
                (isFreight ? "سلفة نولون (من عهدة السائق)" : "مصاريف طريق (من عهدة السائق)") + $" — رحلة {c.TripNumber}",
                c.Net > 0 ? c.Net : 0, c.Net < 0 ? -c.Net : 0, 0,
                c.BookingNumber, plateOf.GetValueOrDefault(c.VehicleId), c.Driver,
                BookingRef: c.BookingRef, TripId: c.TripId, OperationId: c.OperationId));
        }
        foreach (var a in opsAdvances)
            if (a.Amount > 0)
                all.Add(new StmtLine(a.ExpenseDate, "OpsAdvance", a.ExpenseNumber,
                    $"سلفة نولون (من عهدة تشغيل) — رحلة {a.TripNumber}",
                    a.Amount, 0, 0, a.BookingNumber,
                    plateOf.GetValueOrDefault(a.VehicleId), a.Driver,
                    BookingRef: a.BookingRef, TripId: a.TripId, OperationId: a.OperationId));
        foreach (var e in expenses)
            all.Add(new StmtLine(e.ExpenseDate, "VehicleExpense", e.ExpenseNumber,
                e.Description, e.Amount, 0, 0, null,
                plateOf.GetValueOrDefault(e.VehicleId), e.Driver));
        foreach (var pay in payments)
            all.Add(new StmtLine(pay.TransactionDate, "FreightPayment",
                pay.ReferenceNumber ?? "—", pay.Description ?? "دفعة نولون",
                pay.Amount, 0, 0, null,
                pay.VehicleId is null ? null : plateOf.GetValueOrDefault(pay.VehicleId.Value), null));

        all = all.OrderBy(l => l.Date).ToList();
        var opening = all.Where(l => l.Date < start).Sum(l => l.Credit - l.Debit);
        var lines = all.Where(l => l.Date >= start).ToList();
        var bal = opening;
        for (var i = 0; i < lines.Count; i++)
        {
            bal += lines[i].Credit - lines[i].Debit;
            lines[i] = lines[i] with { Balance = bal };
        }

        return new FreightSection(vehicles.Count, opening, lines,
            lines.Sum(l => l.Debit), lines.Sum(l => l.Credit), bal);
    }

    /* تصدير كشف الطرف إكسيل — نفس بيانات العرض والفترة، أرقام حقيقية */
    private IActionResult StatementExcel(PartyStmt s, bool supplierMode, DateTime? from, DateTime? to)
    {
        var title = supplierMode ? "كشف حساب المورد" : "كشف حساب العميل";
        var partyLabel = supplierMode ? "المورد" : "العميل";
        var closingLabel = s.Closing == 0 ? "الرصيد الختامي — لا رصيد مستحق"
            : supplierMode
                ? (s.Closing > 0 ? "الرصيد الختامي المستحق للمورد" : "الرصيد الختامي المستحق على المورد")
                : (s.Closing > 0 ? "الرصيد الختامي المستحق على العميل" : "الرصيد الختامي المستحق للعميل");

        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet(title);
        ws.RightToLeft = true;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
        ws.PageSetup.FitToPages(1, 0);

        ws.Cell(1, 1).Value = title;
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 15;
        ws.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#0A1B3B");
        ws.Cell(2, 1).Value = $"{partyLabel}: {s.Name} · الكود: {s.Code}";
        ws.Cell(2, 1).Style.Font.Bold = true;
        ws.Cell(3, 1).Value =
            $"الفترة: من {(from?.ToString("yyyy-MM-dd") ?? "البداية")} إلى {(to?.ToString("yyyy-MM-dd") ?? "اليوم")}" +
            $" · تاريخ التصدير: {DateTime.Today:yyyy-MM-dd}";

        var heads = new[] { "التاريخ", "المستند", "البيان", "مدين", "دائن", "الرصيد الجاري" };
        for (var i = 0; i < heads.Length; i++)
        {
            var hc = ws.Cell(5, i + 1);
            hc.Value = heads[i];
            hc.Style.Font.Bold = true;
            hc.Style.Font.FontColor = XLColor.White;
            hc.Style.Fill.BackgroundColor = XLColor.FromHtml("#0B56DF");
            hc.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            hc.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        }
        ws.SheetView.FreezeRows(5);

        string KindAr(string k) => k switch
        {
            "Invoice" => supplierMode ? "فاتورة مورد" : "فاتورة مبيعات",
            "CreditNote" => "إشعار دائن",
            "Payment" => supplierMode ? "سند صرف" : "سند قبض",
            "SettlementDiscount" => "خصم تسوية",
            "OpeningBalance" => "رصيد افتتاحي",
            "Freight" => "نولون نقلة",
            "CustodyFreight" => "سلفة نولون",
            "CustodyRoad" => "مصاريف طريق",
            "OpsAdvance" => "عهدة تشغيل",
            "VehicleExpense" => "مصروف سيارة",
            "FreightPayment" => "دفعة نولون",
            _ => "حركة مالية"
        };

        var r = 6;
        /* سطر الرصيد المرحل */
        if (from is not null) { ws.Cell(r, 1).Value = from.Value.Date; ws.Cell(r, 1).Style.NumberFormat.Format = "yyyy-mm-dd"; }
        ws.Cell(r, 2).Value = "رصيد مرحل";
        ws.Cell(r, 3).Value = "الرصيد المرحل من قبل الفترة";
        var openDebit = supplierMode ? (s.Opening < 0 ? -s.Opening : 0) : (s.Opening > 0 ? s.Opening : 0);
        var openCredit = supplierMode ? (s.Opening > 0 ? s.Opening : 0) : (s.Opening < 0 ? -s.Opening : 0);
        if (openDebit != 0) ws.Cell(r, 4).Value = openDebit;
        if (openCredit != 0) ws.Cell(r, 5).Value = openCredit;
        ws.Cell(r, 6).Value = s.Opening;
        for (var i = 1; i <= 6; i++)
        {
            ws.Cell(r, i).Style.Font.Bold = true;
            ws.Cell(r, i).Style.Fill.BackgroundColor = XLColor.FromHtml("#FFF8EE");
        }
        r++;

        foreach (var l in s.Lines)
        {
            ws.Cell(r, 1).Value = l.Date.Date;
            ws.Cell(r, 1).Style.NumberFormat.Format = "yyyy-mm-dd";
            ws.Cell(r, 2).Value = l.Kind == "OpeningBalance" ? KindAr(l.Kind) : $"{KindAr(l.Kind)} {l.Ref}";
            ws.Cell(r, 3).Value = l.Kind == "OpeningBalance"
                ? $"رصيد سابق كما في {l.Date:yyyy-MM-dd}"
                : string.Join(" · ", new[] { l.Description,
                        string.IsNullOrWhiteSpace(l.SubRef) ? null : $"حجز {l.SubRef}",
                        string.IsNullOrWhiteSpace(l.BookingRef) || l.BookingRef == l.SubRef ? null : $"مرجع الحجز {l.BookingRef}" }
                    .Where(x => !string.IsNullOrWhiteSpace(x))) is var desc && desc.Length > 0 ? desc : "—";
            if (l.Debit != 0) ws.Cell(r, 4).Value = l.Debit;
            if (l.Credit != 0) ws.Cell(r, 5).Value = l.Credit;
            ws.Cell(r, 6).Value = l.Balance;
            r++;
        }

        ws.Cell(r, 3).Value = "إجمالي المدة";
        ws.Cell(r, 4).Value = s.TotalDebit;
        ws.Cell(r, 5).Value = s.TotalCredit;
        ws.Cell(r, 6).Value = s.Closing;
        for (var i = 1; i <= 6; i++)
        {
            ws.Cell(r, i).Style.Font.Bold = true;
            ws.Cell(r, i).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF3FB");
            ws.Cell(r, i).Style.Border.TopBorder = XLBorderStyleValues.Medium;
        }
        r++;

        ws.Cell(r, 3).Value = closingLabel;
        ws.Cell(r, 6).Value = Math.Abs(s.Closing);
        for (var i = 1; i <= 6; i++)
        {
            ws.Cell(r, i).Style.Font.Bold = true;
            ws.Cell(r, i).Style.Font.FontColor = XLColor.White;
            ws.Cell(r, i).Style.Fill.BackgroundColor = XLColor.FromHtml("#0A1B3B");
        }
        ws.Cell(r, 6).Style.Font.FontColor = XLColor.FromHtml("#FFC98A");
        r++;

        /* قسم نولون سيارات المورد + الختامي الكلي */
        if (s.Freight is not null)
        {
            var f = s.Freight;
            r++;
            ws.Cell(r, 1).Value = $"نولون سيارات المورد ({f.VehicleCount} سيارة) — غير المفوتر";
            ws.Cell(r, 1).Style.Font.Bold = true;
            ws.Cell(r, 1).Style.Font.FontSize = 13;
            ws.Cell(r, 1).Style.Font.FontColor = XLColor.FromHtml("#0A1B3B");
            r++;
            for (var i = 0; i < heads.Length; i++)
            {
                var hc = ws.Cell(r, i + 1);
                hc.Value = heads[i];
                hc.Style.Font.Bold = true;
                hc.Style.Font.FontColor = XLColor.White;
                hc.Style.Fill.BackgroundColor = XLColor.FromHtml("#0B56DF");
                hc.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                hc.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            }
            r++;
            if (from is not null) { ws.Cell(r, 1).Value = from.Value.Date; ws.Cell(r, 1).Style.NumberFormat.Format = "yyyy-mm-dd"; }
            ws.Cell(r, 2).Value = "رصيد مرحل";
            ws.Cell(r, 3).Value = "صافي النولون المرحل من قبل الفترة";
            if (f.Opening < 0) ws.Cell(r, 4).Value = -f.Opening;
            if (f.Opening > 0) ws.Cell(r, 5).Value = f.Opening;
            ws.Cell(r, 6).Value = f.Opening;
            for (var i = 1; i <= 6; i++)
            {
                ws.Cell(r, i).Style.Font.Bold = true;
                ws.Cell(r, i).Style.Fill.BackgroundColor = XLColor.FromHtml("#FFF8EE");
            }
            r++;
            foreach (var l in f.Lines)
            {
                ws.Cell(r, 1).Value = l.Date.Date;
                ws.Cell(r, 1).Style.NumberFormat.Format = "yyyy-mm-dd";
                ws.Cell(r, 2).Value = $"{KindAr(l.Kind)} {l.Ref}";
                var desc = string.Join(" · ", new[] { l.Plate, l.Driver,
                    l.SubRef is null ? null : $"حجز {l.SubRef}", l.Description }
                    .Where(x => !string.IsNullOrWhiteSpace(x)));
                ws.Cell(r, 3).Value = string.IsNullOrWhiteSpace(desc) ? "—" : desc;
                if (l.Debit != 0) ws.Cell(r, 4).Value = l.Debit;
                if (l.Credit != 0) ws.Cell(r, 5).Value = l.Credit;
                ws.Cell(r, 6).Value = l.Balance;
                r++;
            }
            ws.Cell(r, 3).Value = "صافي نولون السيارات";
            ws.Cell(r, 4).Value = f.TotalDebit;
            ws.Cell(r, 5).Value = f.TotalCredit;
            ws.Cell(r, 6).Value = f.Closing;
            for (var i = 1; i <= 6; i++)
            {
                ws.Cell(r, i).Style.Font.Bold = true;
                ws.Cell(r, i).Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF3FB");
                ws.Cell(r, i).Style.Border.TopBorder = XLBorderStyleValues.Medium;
            }
            r += 2;
            var grand = s.GrandClosing ?? s.Closing;
            ws.Cell(r, 3).Value = grand == 0 ? "الرصيد الختامي الكلي — لا رصيد مستحق"
                : grand > 0 ? "الرصيد الختامي الكلي المستحق للمورد"
                            : "الرصيد الختامي الكلي المستحق على المورد";
            ws.Cell(r, 6).Value = Math.Abs(grand);
            for (var i = 1; i <= 6; i++)
            {
                ws.Cell(r, i).Style.Font.Bold = true;
                ws.Cell(r, i).Style.Font.FontSize = 12;
                ws.Cell(r, i).Style.Font.FontColor = XLColor.White;
                ws.Cell(r, i).Style.Fill.BackgroundColor = XLColor.FromHtml("#0A1B3B");
            }
            ws.Cell(r, 6).Style.Font.FontColor = XLColor.FromHtml("#FFC98A");
        }

        ws.Range(6, 4, r, 6).Style.NumberFormat.Format = "#,##0.00";
        ws.Column(1).Width = 13;
        ws.Column(2).Width = 24;
        ws.Column(3).Width = 44;
        ws.Column(4).Width = 16;
        ws.Column(5).Width = 16;
        ws.Column(6).Width = 17;

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"statement-{s.Code}-{DateTime.Today:yyyyMMdd}.xlsx");
    }

    // ═══════════════ إدارة الخزائن — المرحلة 2 ═══════════════

    /// <summary>إضافة خزينة (درج موظف أو خزينة فرعية).</summary>
    [HttpPost("boxes")]
    [Authorize(Policy = "PERM:TREASURY.MANAGE")]
    public async Task<IActionResult> CreateBox([FromBody] BoxUpsert req, CancellationToken ct)
    {
        if (req is null) return BadRequest(new { message = "البيانات مش كاملة" });
        var code = B(req.Code)?.ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code)) return BadRequest(new { message = "كود الخزينة مطلوب" });
        if (string.IsNullOrWhiteSpace(B(req.NameAr))) return BadRequest(new { message = "اسم الخزينة مطلوب" });
        if (req.OpeningBalance < 0) return BadRequest(new { message = "الرصيد الافتتاحي ماينفعش يكون سالب" });

        var branchId = await ResolveBranchIdAsync(ct);
        if (branchId is null) return BadRequest(new { message = "مافيش فرع معرّف في النظام" });

        if (await _db.CashBoxes.AnyAsync(b => !b.IsDeleted && b.BranchId == branchId.Value && b.Code == code, ct))
            return BadRequest(new { message = "في خزينة تانية بنفس الكود" });

        if (req.ResponsibleEmployeeId is not null &&
            !await _db.Employees.AnyAsync(e => e.EmployeeId == req.ResponsibleEmployeeId && !e.IsDeleted, ct))
            return BadRequest(new { message = "الموظف المسؤول مش موجود" });

        var box = new CashBox
        {
            BranchId              = branchId.Value,
            Code                  = code!,
            NameAr                = B(req.NameAr)!,
            NameEn                = B(req.NameEn),
            CurrencyCode          = "EGP",
            BoxKind               = req.BoxKind == "Entity" ? "Entity" : "Cash",
            OpeningBalance        = req.OpeningBalance,
            CurrentBalance        = req.OpeningBalance,
            ResponsibleEmployeeId = req.ResponsibleEmployeeId,
            Status                = "Open",
            IsActive              = true,
            CreatedBy             = CurrentUserId()
        };
        _db.CashBoxes.Add(box);
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(FastCom.Server.Services.AuditActions.Create, "CashBox",
            box.CashBoxId.ToString(), description: $"إنشاء خزينة {box.NameAr}", ct: ct);

        return Ok(new { id = box.CashBoxId, message = $"اتضافت خزينة {box.NameAr}" });
    }

    /// <summary>تعديل خزينة — الكود مايتغيرش.</summary>
    [HttpPut("boxes/{id:int}")]
    [Authorize(Policy = "PERM:TREASURY.MANAGE")]
    public async Task<IActionResult> UpdateBox(int id, [FromBody] BoxUpsert req, CancellationToken ct)
    {
        if (req is null) return BadRequest(new { message = "البيانات مش كاملة" });
        var box = await _db.CashBoxes.FirstOrDefaultAsync(b => b.CashBoxId == id && !b.IsDeleted, ct);
        if (box is null) return NotFound(new { message = "الخزينة مش موجودة" });
        if (string.IsNullOrWhiteSpace(B(req.NameAr))) return BadRequest(new { message = "اسم الخزينة مطلوب" });

        if (req.ResponsibleEmployeeId is not null &&
            !await _db.Employees.AnyAsync(e => e.EmployeeId == req.ResponsibleEmployeeId && !e.IsDeleted, ct))
            return BadRequest(new { message = "الموظف المسؤول مش موجود" });

        box.NameAr                = B(req.NameAr)!;
        box.NameEn                = B(req.NameEn);
        box.ResponsibleEmployeeId = req.ResponsibleEmployeeId;
        if (req.BoxKind is "Cash" or "Entity") box.BoxKind = req.BoxKind;

        /* 🔴 #48-7: إيقاف/تفعيل — الرئيسية ماتتوقفش (كل الحركات الأوتوماتيك بتقع عليها) */
        if (req.IsActive is not null && req.IsActive.Value != box.IsActive)
        {
            var mainCodeU = await _settings.GetStringAsync(SettingKeys.TreasuryDefaultBox,
                                                           SettingDefaults.TreasuryDefaultBox, ct);
            if (box.Code == mainCodeU && req.IsActive.Value == false)
                return BadRequest(new { message = "الخزينة الرئيسية لا يمكن إيقافها — كل الحركات الأوتوماتيكية بتسقط عليها" });
            /* 🔴 #70 — خزينة مقفولة ماتتفعّلش من التعديل — الطريق الصح «إعادة فتح» برصيد افتتاحي */
            if (box.Status == "Closed")
                return BadRequest(new { message = "الخزينة مقفولة — التفعيل يتم من «إعادة فتح» برصيد افتتاحي" });
            box.IsActive = req.IsActive.Value;
        }
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(FastCom.Server.Services.AuditActions.Update, "CashBox",
            box.CashBoxId.ToString(), description: $"تعديل خزينة {box.NameAr}", ct: ct);

        return Ok(new { message = "اتعدّلت الخزينة" });
    }

    /// <summary>
    /// تسوية خزينة: الرصيد يتحوّل كامل للخزينة الرئيسية وبعدين تتقفل.
    /// <para>الخزينة الرئيسية نفسها ماتتسوّاش.</para>
    /// </summary>
    [HttpPost("boxes/{id:int}/settle")]
    [Authorize(Policy = "PERM:TREASURY.MANAGE")]
    public async Task<IActionResult> SettleBox(int id, CancellationToken ct)
    {
        var box = await _db.CashBoxes.FirstOrDefaultAsync(b => b.CashBoxId == id && !b.IsDeleted, ct);
        if (box is null) return NotFound(new { message = "الخزينة مش موجودة" });
        if (box.Status == "Closed") return BadRequest(new { message = "الخزينة مقفولة أصلًا" });

        var mainCode = await _settings.GetStringAsync(SettingKeys.TreasuryDefaultBox,
                                                      SettingDefaults.TreasuryDefaultBox, ct);
        if (box.Code == mainCode)
            return BadRequest(new { message = "دي الخزينة الرئيسية — ماتتسوّاش ولا تتقفل" });

        var main = await _db.CashBoxes.FirstOrDefaultAsync(
            b => !b.IsDeleted && b.Status == "Open" && b.Code == mainCode, ct);
        if (main is null)
            return BadRequest(new { message = $"الخزينة الرئيسية ({mainCode}) مش موجودة أو مقفولة" });

        var branchId = await ResolveBranchIdAsync(ct);
        if (branchId is null) return BadRequest(new { message = "مافيش فرع معرّف في النظام" });

        var uid  = CurrentUserId();
        var when = DateTime.Now;
        var amt  = box.CurrentBalance;

        /* 🔴 #48-4: صندوق بعجز — الرئيسية تغطيه قبل الإقفال */
        if (amt < 0 && main.CurrentBalance < -amt)
            return BadRequest(new { message = $"عجز «{box.NameAr}» {(-amt):N2} أكبر من رصيد الرئيسية ({main.CurrentBalance:N2}) — مش هتقدر تغطيه" });

        await _db.Database.BeginTransactionAsync(ct);
        try
        {
            /* لو فيها رصيد — يتحوّل كامل للرئيسية (حركتين مربوطين).
               لو عجز (سالب) — الرئيسية تغطيه بحركة عكسية.
               لو صفر — تتقفل على طول من غير حركات. */
            if (amt != 0)
            {
                var abs    = Math.Abs(amt);
                var outBox = amt > 0 ? box : main;
                var inBox  = amt > 0 ? main : box;
                var group  = Guid.NewGuid();
                var desc   = $"تسوية خزينة {box.NameAr}";
                _db.CashTransactions.AddRange(
                    new CashTransaction
                    {
                        BranchId = branchId.Value, CashBoxId = outBox.CashBoxId, TransactionDate = when,
                        TransactionType = "TransferOut", Amount = abs,
                        TransferGroupId = group, CounterpartCashBoxId = inBox.CashBoxId,
                        ReferenceNumber = $"BOXSETTLE-OUT:{box.Code}:{when:yyyyMMddHHmmss}",
                        Description = desc, Status = "Posted", CreatedBy = uid
                    },
                    new CashTransaction
                    {
                        BranchId = branchId.Value, CashBoxId = inBox.CashBoxId, TransactionDate = when,
                        TransactionType = "TransferIn", Amount = abs,
                        TransferGroupId = group, CounterpartCashBoxId = outBox.CashBoxId,
                        ReferenceNumber = $"BOXSETTLE-IN:{box.Code}:{when:yyyyMMddHHmmss}",
                        Description = desc, Status = "Posted", CreatedBy = uid
                    });
            }

            box.Status   = "Closed";
            box.IsActive = false;
            await _db.SaveChangesAsync(ct);

            await _db.Database.CommitTransactionAsync(ct);
        }
        catch (Exception)
        {
            try { await _db.Database.RollbackTransactionAsync(ct); } catch { /* تجاهل */ }
            throw;
        }

        await _audit.LogAsync(FastCom.Server.Services.AuditActions.Close, "CashBox",
            box.CashBoxId.ToString(), description: $"تسوية وإقفال خزينة {box.NameAr}", ct: ct);

        return Ok(new
        {
            message = amt > 0
                ? $"اتحوّل {amt:N2} من {box.NameAr} للرئيسية — واتقفلت"
                : amt < 0
                ? $"الرئيسية غطّت عجز {(-amt):N2} في {box.NameAr} — واتقفلت"
                : $"اتقفلت خزينة {box.NameAr} (كانت فاضية)"
        });
    }

    /// <summary>إعادة فتح خزينة مقفولة — برصيد افتتاحي جديد.</summary>
    [HttpPost("boxes/{id:int}/reopen")]
    [Authorize(Policy = "PERM:TREASURY.MANAGE")]
    public async Task<IActionResult> ReopenBox(int id, [FromBody] ReopenRequest? req, CancellationToken ct)
    {
        var box = await _db.CashBoxes.FirstOrDefaultAsync(b => b.CashBoxId == id && !b.IsDeleted, ct);
        if (box is null) return NotFound(new { message = "الخزينة غير موجودة" });
        if (box.Status != "Closed") return BadRequest(new { message = "الخزينة مفتوحة أصلًا" });

        var opening = req?.OpeningBalance ?? 0m;
        if (opening < 0) return BadRequest(new { message = "الرصيد الافتتاحي ماينفعش يكون سالب" });

        /* 🔴 الرصيد = الافتتاحي + صافي الحركات — نفس معادلة
           `trg_CashTransactions_BalanceSync` بالظبط. */
        var net = await _db.CashTransactions.AsNoTracking()
            .Where(t => t.CashBoxId == id && t.Status == "Posted" && !t.IsDeleted)
            .Select(t => t.TransactionType == "Receipt" || t.TransactionType == "TransferIn"
                ? t.Amount : -t.Amount)
            .SumAsync(ct);

        /* 🔴 #70 — تاريخ الخزينة القديم (ومنه حركة التسوية BOXSETTLE) لسه محسوب في net،
           والـ trigger بيحسب دايمًا OpeningBalance + net. فعشان الرصيد يبدأ بالرقم
           الجديد بالظبط: الافتتاحي يتسجّل = (الجديد − net) — فيطلع الرصيد = الجديد
           دلوقتي، وأي حركة جديدة تتجمع فوقه صح. (بدل ما كان الرصيد = جديد − افتتاحي قديم.) */
        box.OpeningBalance = opening - net;
        box.CurrentBalance = opening;
        box.Status         = "Open";
        box.IsActive       = true;
        await _db.SaveChangesAsync(ct);

        await _audit.LogAsync(FastCom.Server.Services.AuditActions.Reopen, "CashBox",
            box.CashBoxId.ToString(), description: $"إعادة فتح خزينة {box.NameAr}", ct: ct);

        return Ok(new { message = $"اتفتحت خزينة {box.NameAr} تاني — الرصيد {box.CurrentBalance:N2}" });
    }
}
