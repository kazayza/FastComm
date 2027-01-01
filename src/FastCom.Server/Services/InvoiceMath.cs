namespace FastCom.Server.Services;

/// <summary>
/// المصدر الواحد لحساب إجمالي الفاتورة ومتبقيها وحالة سدادها عند العرض.
/// الحالة المخزنة قد تتقادم (مشغّل قاعدة البيانات أو بيانات مرحّلة)،
/// فلا تُعرض كما هي إذا خالفت المبالغ الفعلية.
/// </summary>
public static class InvoiceMath
{
    /// <summary>الإجمالي شاملًا الضريبة — حتى لو كان الإجمالي المخزن قديمًا لا يشملها.</summary>
    public static decimal Total(decimal subTotal, decimal taxTotal, decimal grandTotal)
    {
        var withTax = subTotal + taxTotal;
        return grandTotal >= withTax ? grandTotal : withTax;
    }

    public static decimal Remaining(decimal subTotal, decimal taxTotal, decimal grandTotal, decimal paid)
        => Total(subTotal, taxTotal, grandTotal) - paid;

    /// <summary>حالة السداد مشتقة من المبالغ وحدها.</summary>
    public static string PaymentStatus(decimal subTotal, decimal taxTotal, decimal grandTotal, decimal paid)
    {
        var total = Total(subTotal, taxTotal, grandTotal);
        if (paid <= 0m) return "Unpaid";
        if (paid < total) return "PartiallyPaid";
        return paid > total ? "Overpaid" : "Paid";
    }
}
