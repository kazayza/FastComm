namespace FastCom.Client.Services;

/// <summary>أسماء الكيانات بالعربية — مصدر واحد لسجل المراجعة ونشاط اللوحة.</summary>
public static class EntityNames
{
    public static string Ar(string? e) => (e ?? "").Trim() switch
    {
        "Custody" or "DriverCustody" => "عهدة",
        "CustodyFundRequest" => "طلب تمويل عهدة",
        "Operation" => "عملية",
        "Booking" => "حجز",
        "BookingContainer" => "حاوية حجز",
        "Trip" => "رحلة",
        "TripType" => "نوع رحلة",
        "TripStatus" => "حالة رحلة",
        "TripStop" => "توقف رحلة",
        "Expense" => "مصروف",
        "Invoice" => "فاتورة عميل",
        "SupplierInvoice" => "فاتورة مورد",
        "SupplierPayment" => "مدفوعة مورد",
        "Payment" => "تحصيل",
        "PaymentAllocation" => "توزيع تحصيل",
        "CashBox" => "خزينة",
        "CashTransaction" => "حركة خزينة",
        "AuditLog" => "سجل المراجعة",
        "User" or "ApplicationUser" => "مستخدم",
        "Role" or "ApplicationRole" => "دور",
        "Customer" => "عميل",
        "Supplier" => "مورد",
        "Driver" => "سائق",
        "Vehicle" => "سيارة",
        "Trailer" => "مقطورة",
        "Employee" => "موظف",
        "ReceiptType" => "نوع إيصال",
        "ExpenseType" => "نوع مصروف",
        "Service" => "خدمة",
        "Port" => "ميناء",
        "Destination" => "وجهة",
        "ContainerType" => "نوع حاوية",
        "Container" => "حاوية",
        "PaymentMethod" => "طريقة دفع",
        "PaymentTerm" => "شرط دفع",
        "PriceList" => "قائمة أسعار",
        "ShippingAgent" => "وكيل ملاحي",
        "Document" => "مستند",
        "Notification" => "إشعار",
        "CompanyProfile" => "بيانات الشركة",
        "OperationRevenueItem" => "بند إيراد عملية",
        "OperationExpenseItem" => "بند مصروف عملية",
        "Maintenance" => "صيانة",
        "NumberSequence" => "سلسلة ترقيم",
        "" => "سجل",
        _ => "سجل"
    };

    /// <summary>رقم كيان صالح للعرض؟ القيم الحدّية والسالبة تُخفى.</summary>
    public static bool ShowId(string? id)
        => !string.IsNullOrWhiteSpace(id)
           && !(long.TryParse(id.Trim(), out var n) && n <= 0);
}
