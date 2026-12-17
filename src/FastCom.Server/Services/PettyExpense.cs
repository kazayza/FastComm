using System.Linq.Expressions;
using FastCom.Domain.Entities;

namespace FastCom.Server.Services;

/// <summary>
/// المصروفات النثرية — نموذج المالك (2026-12-17): تُصرف من العهدة
/// كالمصروفات الإدارية، بلا علاقة بعملية ولا رحلة ولا سيارة، فلا تُطالب
/// بربط عند تسوية العهدة ولا تظهر في كشف حساب السيارة ولا قسم نولون
/// سيارات المورد. الإعفاء للنثرية وحدها؛ ما عداها على قواعده كما هو.
///
/// <para>
/// التصنيف من نوع المصروف نفسه في البيانات الأساسية: اسم عربي يحمل
/// «نثر» (نثرية/نثريات) أو كود يحمل PETTY. لا علم مستقل في قاعدة
/// البيانات، فهذا هو التعريف الوحيد المعتمد في كل المواضع.
/// </para>
/// </summary>
public static class PettyExpense
{
    public static bool IsPetty(ExpenseType type) =>
        type.NameAr.Contains("نثر") ||
        type.Code.Contains("PETTY", StringComparison.OrdinalIgnoreCase);

    /// <summary>شرط EF: المصروف ليس نثريًا — للاستثناء من الكشوف وحراس الربط.</summary>
    public static readonly Expression<Func<Expense, bool>> NotPetty =
        e => !e.ExpenseType.NameAr.Contains("نثر") &&
             !e.ExpenseType.Code.Contains("PETTY");
}
