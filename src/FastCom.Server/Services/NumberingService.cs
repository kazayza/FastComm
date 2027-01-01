using System.Data;
using FastCom.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace FastCom.Server.Services;

/// <summary>ترقيم مركزي من usp_GetNextNumber — BOOKING/OPERATION/TRIP/... </summary>
public interface INumberingService
{
    Task<string> NextAsync(string documentType, CancellationToken ct = default);
}

/// <summary>فشل ترقيم برسالة عربية صريحة تصل للمستخدم كما هي (400 لا 500).</summary>
public class NumberingException : InvalidOperationException
{
    public NumberingException(string message, Exception? inner = null) : base(message, inner) { }
}

public class NumberingService : INumberingService
{
    private readonly FastComDbContext _db;

    public NumberingService(FastComDbContext db) => _db = db;

    public async Task<string> NextAsync(string documentType, CancellationToken ct = default)
    {
        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

        try
        {
            return await IssueWithFloorAsync(conn, documentType, ct);
        }
        catch (SqlException ex) when (ex.Number == 50002)
        {
            /* 🔴 أول السنة: سلسلة السنة الحالية غير موجودة بعد.
               ننشئها تلقائيًا من تعريف أحدث سنة سابقة (نفس البادئة والطول
               وفترة التصفير؛ المستمرة تحمل عدّادها كما هو والسّنوية تبدأ من الصفر) ثم نعيد المحاولة —
               لكل أنواع المستندات، فلا يتوقف الإنشاء كل أول يناير. */
            if (!await EnsureCurrentYearSeriesAsync(conn, documentType, ct))
                throw new NumberingException(
                    $"سلسلة الترقيم غير معرّفة لنوع ({documentType}) لسنة {DateTime.UtcNow.Year}، " +
                    "ولا توجد سلسلة من سنة سابقة للنسخ منها. عرّفها من شاشة «الترقيم» أولًا.", ex);

            try
            {
                return await IssueWithFloorAsync(conn, documentType, ct);
            }
            catch (SqlException retryEx) when (retryEx.Number is 50001 or 50002)
            {
                throw new NumberingException(
                    retryEx.Number == 50001
                        ? $"تعذّر الحصول على قفل الترقيم لنوع ({documentType}). حاول مرة أخرى."
                        : $"سلسلة الترقيم غير معرّفة لنوع ({documentType}) لسنة {DateTime.UtcNow.Year}. " +
                          "عرّفها من شاشة «الترقيم» أولًا.",
                    retryEx);
            }
        }
        catch (SqlException ex) when (ex.Number == 50001)
        {
            throw new NumberingException(
                $"تعذّر الحصول على قفل الترقيم لنوع ({documentType}). حاول مرة أخرى.", ex);
        }
    }

    /// <summary>
    /// إصدار برقم لا يصطدم بموجود: يُرفع عدّاد السلسلة أولًا إلى حدّ الأمان
    /// (أكبر لاحقة رقمية في الجدول المربوط، وللمستمرة عدّاد السنة السابقة أيضًا)،
    /// ثم يُصدر، فإن وُجد الرقم فعلًا أُعيدت المحاولة بعد رفع الحدّ — ولا يُسلَّم
    /// رقم مكرر صامتًا أبدًا، بل خطأ عربي صريح بعد خمس محاولات.
    /// </summary>
    private static async Task<string> IssueWithFloorAsync(
        System.Data.Common.DbConnection conn, string documentType, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await NumberingFloor.RaiseAsync(conn, documentType, (short)DateTime.UtcNow.Year, ct);
            var issued = await NextCoreAsync(conn, documentType, ct);
            if (!await NumberingFloor.ExistsAsync(conn, documentType, issued, ct))
                return issued;
        }
        throw new NumberingException(
            $"تعذّر إصدار رقم جديد لنوع ({documentType}) دون تكرار رقم موجود. " +
            "راجع سلسلة الترقيم من شاشة «الترقيم» وارفع عدّادها فوق آخر رقم مستخدم.");
    }

    private static async Task<string> NextCoreAsync(
        System.Data.Common.DbConnection conn, string documentType, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandType    = CommandType.StoredProcedure;
        cmd.CommandText    = "usp_GetNextNumber";
        cmd.CommandTimeout = 30;

        var pType = cmd.CreateParameter();
        pType.ParameterName = "@DocumentType";
        pType.Value = documentType;
        cmd.Parameters.Add(pType);

        var pBranch = cmd.CreateParameter();
        pBranch.ParameterName = "@BranchId";
        pBranch.Value = DBNull.Value;
        cmd.Parameters.Add(pBranch);

        var pOut = cmd.CreateParameter();
        pOut.ParameterName = "@NextNumber";
        pOut.Direction     = ParameterDirection.Output;
        pOut.Size          = 40;
        cmd.Parameters.Add(pOut);

        await cmd.ExecuteNonQueryAsync(ct);
        return (string)pOut.Value!;
    }

    /// <summary>
    /// إنشاء سلسلة السنة الحالية من أحدث سنة سابقة إن غابت.
    /// إدخال ذرّي واحد بشرط عدم الوجود + الفهرس الفريد: آمن عند التزامن
    /// وقابل للتكرار بلا أثر. يعيد false إن لم توجد سنة سابقة أصلًا.
    /// </summary>
    private static async Task<bool> EnsureCurrentYearSeriesAsync(
        System.Data.Common.DbConnection conn, string documentType, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 30;
        cmd.CommandText = @"
INSERT INTO NumberSequences
    (BranchId, DocumentType, Prefix, Year, CurrentNumber, NumberLength, ResetPeriod, UpdatedAt)
SELECT NULL, s.DocumentType, s.Prefix, @Year,
       CASE WHEN s.ResetPeriod = N'Never' THEN s.CurrentNumber ELSE 0 END,
       s.NumberLength, s.ResetPeriod, SYSUTCDATETIME()
  FROM NumberSequences s
 WHERE s.DocumentType = @DocumentType
   AND s.BranchId IS NULL
   AND s.Year = (SELECT MAX(Year) FROM NumberSequences
                  WHERE DocumentType = @DocumentType AND BranchId IS NULL AND Year < @Year)
   AND NOT EXISTS (SELECT 1 FROM NumberSequences
                    WHERE DocumentType = @DocumentType AND BranchId IS NULL AND Year = @Year)";

        var pType = cmd.CreateParameter();
        pType.ParameterName = "@DocumentType";
        pType.Value = documentType;
        cmd.Parameters.Add(pType);

        var pYear = cmd.CreateParameter();
        pYear.ParameterName = "@Year";
        pYear.Value = (short)DateTime.UtcNow.Year;
        cmd.Parameters.Add(pYear);

        try
        {
            var inserted = await cmd.ExecuteNonQueryAsync(ct);
            if (inserted > 0) return true;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            /* طلب متزامن أنشأ السلسلة قبلنا — هذا هو المطلوب نفسه. */
            return true;
        }

        /* لم يُدخل شيئًا: إما أن السلسلة ظهرت بتزامن، أو لا سنة سابقة. */
        using var check = conn.CreateCommand();
        check.CommandTimeout = 30;
        check.CommandText =
            "SELECT COUNT(*) FROM NumberSequences " +
            "WHERE DocumentType = @DocumentType AND BranchId IS NULL AND Year = @Year";
        var cType = check.CreateParameter();
        cType.ParameterName = "@DocumentType";
        cType.Value = documentType;
        check.Parameters.Add(cType);
        var cYear = check.CreateParameter();
        cYear.ParameterName = "@Year";
        cYear.Value = (short)DateTime.UtcNow.Year;
        check.Parameters.Add(cYear);

        return Convert.ToInt32(await check.ExecuteScalarAsync(ct)) > 0;
    }
}

/// <summary>
/// تصنيف السلاسل وحدّ الأمان.
/// 🔴 المستمرة (`ResetPeriod = Never`: عميل، مورد، سائق، موظف، عربة، مقطورة،
/// وكيل ملاحي) أكوادها تستمر عبر السنوات ولا تُصفَّر أبدًا؛ والسّنوية
/// (`Yearly`: حجز، عملية، رحلة، فاتورة…) تبدأ كل سنة من الصفر لأن السنة
/// داخل الرقم نفسه. حدّ الأمان = أكبر لاحقة رقمية موجودة فعلًا في الجدول
/// المربوط (للمستمرة عبر كل السنوات، وللسّنوية داخل سنتها فقط)، ويُرفع
/// العدّاد إليه إن كان دونه — فلا يصدر رقم مكرر ولو جُهّزت السلسلة بصفر.
/// الأنواع غير المربوطة بجدول (TREASURYTX/TRANSFER/CONTAINER/DOCUMENT/
/// CREDITNOTE/CASH_RECEIPT/CASH_PAYMENT) حدّها عدّاد السنة السابقة للمستمرة فقط.
/// </summary>
public static class NumberingFloor
{
    private static readonly Dictionary<string, (string Table, string Column)> Map =
        new(StringComparer.OrdinalIgnoreCase)
    {
        ["CUSTOMER"]         = ("Customers", "CustomerCode"),
        ["SUPPLIER"]         = ("Suppliers", "SupplierCode"),
        ["DRIVER"]           = ("Drivers", "DriverCode"),
        ["EMPLOYEE"]         = ("Employees", "EmployeeCode"),
        ["VEHICLE"]          = ("Vehicles", "VehicleCode"),
        ["TRAILER"]          = ("Trailers", "TrailerCode"),
        ["SHIPPING_AGENT"]   = ("ShippingAgents", "Code"),
        ["BOOKING"]          = ("Bookings", "BookingNumber"),
        ["OPERATION"]        = ("Operations", "OperationNumber"),
        ["TRIP"]             = ("Trips", "TripNumber"),
        ["CUSTODY"]          = ("DriverCustodies", "CustodyNumber"),
        ["EXPENSE"]          = ("Expenses", "ExpenseNumber"),
        ["INVOICE"]          = ("Invoices", "InvoiceNumber"),
        ["PAYMENT"]          = ("Payments", "PaymentNumber"),
        ["SUPPLIER_INVOICE"] = ("SupplierInvoices", "SupplierInvoiceNumber"),
        ["SUPPLIER_PAYMENT"] = ("SupplierPayments", "SupplierPaymentNumber"),
        ["MAINTENANCE"]      = ("VehicleMaintenances", "MaintenanceNumber"),
    };

    public static bool IsContinuous(string? resetPeriod) =>
        string.Equals(resetPeriod, "Never", StringComparison.OrdinalIgnoreCase);

    /// <summary>حدّ الأمان لسلسلة سنة بعينها (0 إن لا موجود).</summary>
    public static async Task<long> FloorAsync(
        System.Data.Common.DbConnection conn, string documentType, short year,
        CancellationToken ct = default)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 30;
        var mapped = Map.TryGetValue(documentType, out var m);
        /* اللاحقة الرقمية بعد آخر شرطة؛ المستمرة عبر كل السنوات، والسّنوية بسنتها. */
        var codeFloor = mapped
            ? $@"(SELECT ISNULL(MAX(TRY_CAST(RIGHT(t.[{m.Column}],
                        CHARINDEX(N'-', REVERSE(t.[{m.Column}])) - 1) AS bigint)), 0)
                   FROM [{m.Table}] t
                  WHERE t.[{m.Column}] LIKE @Like ESCAPE N'\'
                    AND CHARINDEX(N'-', REVERSE(t.[{m.Column}])) > 1)"
            : "CAST(0 AS bigint)";
        cmd.CommandText = $@"
SELECT CAST(CASE WHEN s.ResetPeriod = N'Never'
            THEN (SELECT ISNULL(MAX(p.CurrentNumber), 0) FROM NumberSequences p
                   WHERE p.DocumentType = s.DocumentType AND p.BranchId IS NULL AND p.Year < s.Year)
            ELSE 0 END AS bigint),
       s.Prefix, s.ResetPeriod, {codeFloor}
  FROM NumberSequences s
 WHERE s.DocumentType = @DocumentType AND s.BranchId IS NULL AND s.Year = @Year";
        AddParam(cmd, "@DocumentType", documentType);
        AddParam(cmd, "@Year", year);
        AddParam(cmd, "@Like", "%"); // يُستبدل بعد قراءة البادئة — انظر أدناه

        /* البادئة لازمة لنمط البحث، فتُقرأ أولًا ثم يُحسب الحدّ. */
        using var head = conn.CreateCommand();
        head.CommandTimeout = 30;
        head.CommandText =
            "SELECT Prefix, ResetPeriod FROM NumberSequences " +
            "WHERE DocumentType = @DocumentType AND BranchId IS NULL AND Year = @Year";
        AddParam(head, "@DocumentType", documentType);
        AddParam(head, "@Year", year);
        string prefix, reset;
        using (var r = await head.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) return 0;
            prefix = r.GetString(0); reset = r.GetString(1);
        }
        var like = EscapeLike(prefix) +
                   (IsContinuous(reset) ? "[0-9][0-9][0-9][0-9]-" : year + "-") + "%";
        cmd.Parameters["@Like"].Value = like;

        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return 0;
        /* Convert لا GetInt64: نوع العمود قد يعود int (صفر حرفي أو عمود
           int) فيفشل التحويل المباشر — Convert يقبل الاثنين. */
        var prev = Convert.ToInt64(reader.GetValue(0));
        var code = Convert.ToInt64(reader.GetValue(3));
        return Math.Max(prev, code);
    }

    /// <summary>رفع عدّاد سلسلة السنة إلى حدّ الأمان إن كان دونه. يعيد true إن رُفع.</summary>
    public static async Task<bool> RaiseAsync(
        System.Data.Common.DbConnection conn, string documentType, short year,
        CancellationToken ct = default)
    {
        var floor = await FloorAsync(conn, documentType, year, ct);
        if (floor <= 0) return false;
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 30;
        cmd.CommandText =
            "UPDATE NumberSequences SET CurrentNumber = @Floor, UpdatedAt = SYSUTCDATETIME() " +
            "WHERE DocumentType = @DocumentType AND BranchId IS NULL AND Year = @Year " +
            "AND CurrentNumber < @Floor";
        AddParam(cmd, "@Floor", floor);
        AddParam(cmd, "@DocumentType", documentType);
        AddParam(cmd, "@Year", year);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>هل الرقم الصادر موجود فعلًا في الجدول المربوط؟</summary>
    public static async Task<bool> ExistsAsync(
        System.Data.Common.DbConnection conn, string documentType, string number,
        CancellationToken ct = default)
    {
        if (!Map.TryGetValue(documentType, out var m)) return false;
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 30;
        cmd.CommandText = $"SELECT COUNT(*) FROM [{m.Table}] WHERE [{m.Column}] = @Number";
        AddParam(cmd, "@Number", number);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    private static string EscapeLike(string v) =>
        v.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_").Replace("[", @"\[");

    private static void AddParam(System.Data.Common.DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
