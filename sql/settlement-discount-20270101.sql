-- =====================================================================
-- خصم التسوية عند توزيع التحصيل على فاتورة العميل — 2027-01-01
-- مثال: فاتورة 10,500، محصَّل 10,000، خصم تسوية 500، فيُقفل المتبقي.
--
-- الغرض:
--   1) عمودا خصم التسوية وسببه على توزيع التحصيل PaymentAllocations.
--   2) تحديث مشغّل مزامنة الفاتورة ليحسب PaidAmount = المحصَّل + الخصم،
--      فيصبح المتبقي صفرًا وتخرج الفاتورة من أعمار الديون، بينما الخزينة
--      لا تستلم إلا المحصَّل فعليًا.
--   3) صلاحية مستقلة PAYMENT.SETTLEMENT_DISCOUNT تُمنح لمدير النظام فقط.
--   4) إعدادا سقف الخصم: 5% من قيمة الفاتورة أو 1,000 جنيه، أيهما أقل.
--
-- إضافي فقط وقابل لإعادة التشغيل (idempotent): لا حذف ولا تعديل بيانات قائمة.
-- يجب تشغيله قبل نشر الكود أو إعادة تشغيل التطبيق؛ فالكود الجديد يقرأ
-- العمودين، وبدونهما تتعطل شاشات التحصيل وكشف العميل والتقارير المالية.
-- التراجع: إيقاف منح الصلاحية يمنع خصومات جديدة، والخصومات المسجلة تبقى
-- ظاهرة في كشف العميل؛ لا تحذف العمودين بعد وجود خصومات مسجلة.
-- =====================================================================

SET NOCOUNT ON;
GO

-- 1) العمودان ---------------------------------------------------------
IF COL_LENGTH(N'dbo.PaymentAllocations', N'SettlementDiscountAmount') IS NULL
BEGIN
    ALTER TABLE dbo.PaymentAllocations
        ADD SettlementDiscountAmount decimal(19,4) NOT NULL
            CONSTRAINT DF_PaymentAlloc_SettlementDiscount DEFAULT (0);
END;
GO

IF COL_LENGTH(N'dbo.PaymentAllocations', N'SettlementDiscountReason') IS NULL
BEGIN
    ALTER TABLE dbo.PaymentAllocations
        ADD SettlementDiscountReason nvarchar(500) NULL;
END;
GO

-- 2) قيود سلامة: الخصم لا يكون سالبًا، وسببه إلزامي عند وجوده --------
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints
               WHERE name = N'CK_PaymentAlloc_SettlementDiscount'
                 AND parent_object_id = OBJECT_ID(N'dbo.PaymentAllocations'))
BEGIN
    ALTER TABLE dbo.PaymentAllocations
        ADD CONSTRAINT CK_PaymentAlloc_SettlementDiscount
            CHECK (SettlementDiscountAmount >= 0);
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.check_constraints
               WHERE name = N'CK_PaymentAlloc_SettlementReason'
                 AND parent_object_id = OBJECT_ID(N'dbo.PaymentAllocations'))
BEGIN
    ALTER TABLE dbo.PaymentAllocations
        ADD CONSTRAINT CK_PaymentAlloc_SettlementReason
            CHECK (SettlementDiscountAmount = 0
                   OR (SettlementDiscountReason IS NOT NULL
                       AND LEN(LTRIM(RTRIM(SettlementDiscountReason))) > 0));
END;
GO

-- 3) المشغّل: PaidAmount هو المسوّى كله (محصَّل + خصم تسوية) ---------
CREATE OR ALTER TRIGGER dbo.trg_PaymentAllocations_InvoiceSync
ON dbo.PaymentAllocations
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    ;WITH AffectedInvoices AS (
        SELECT InvoiceId FROM inserted
        UNION
        SELECT InvoiceId FROM deleted
    )
    UPDATE i SET
        PaidAmount = ISNULL(p.Paid, 0),
        PaymentStatus = CASE
            WHEN i.Status = N'Cancelled' THEN i.PaymentStatus
            WHEN ISNULL(p.Paid,0) = 0 THEN N'Unpaid'
            WHEN i.GrandTotal > 0 AND ISNULL(p.Paid,0) > i.GrandTotal THEN N'Overpaid'
            WHEN i.GrandTotal > 0 AND ISNULL(p.Paid,0) >= i.GrandTotal THEN N'Paid'
            ELSE N'PartiallyPaid' END,
        UpdatedAt = SYSUTCDATETIME()
    FROM dbo.Invoices i
    INNER JOIN AffectedInvoices a ON a.InvoiceId = i.InvoiceId
    OUTER APPLY (
        SELECT SUM(pa.AllocatedAmount + pa.SettlementDiscountAmount) AS Paid
        FROM dbo.PaymentAllocations pa
        INNER JOIN dbo.Payments py ON py.PaymentId = pa.PaymentId
        WHERE pa.InvoiceId = i.InvoiceId AND py.Status = N'Posted' AND py.IsDeleted = 0
    ) p;
END;
GO

-- 4) الصلاحية المستقلة — لمدير النظام فقط، ويمنحها هو لمن يشاء ------
IF NOT EXISTS (SELECT 1 FROM dbo.AppPermissions
               WHERE PermissionCode = N'PAYMENT.SETTLEMENT_DISCOUNT')
BEGIN
    DECLARE @maxSort int = ISNULL(
        (SELECT MAX(SortOrder) FROM dbo.AppPermissions WHERE ModuleCode = N'PAYMENT'), 1403);
    INSERT INTO dbo.AppPermissions
        (PermissionCode, NameAr, NameEn, ModuleCode, ActionCode, SortOrder)
    VALUES
        (N'PAYMENT.SETTLEMENT_DISCOUNT', N'خصم تسوية عند التحصيل',
         N'Settlement Discount at Collection', N'PAYMENT', N'SETTLEMENT_DISCOUNT',
         @maxSort + 1);
END;
GO

DECLARE @permId int = (SELECT PermissionId FROM dbo.AppPermissions
                       WHERE PermissionCode = N'PAYMENT.SETTLEMENT_DISCOUNT');
IF @permId IS NOT NULL
BEGIN
    INSERT INTO dbo.AppRolePermissions (RoleId, PermissionId)
    SELECT r.Id, @permId
    FROM dbo.AspNetRoles r
    WHERE r.RoleCode = N'ADMIN'
      AND NOT EXISTS (SELECT 1 FROM dbo.AppRolePermissions arp
                      WHERE arp.RoleId = r.Id AND arp.PermissionId = @permId);
END;
GO

-- 5) إعدادا السقف — يُعدَّلان من شاشة الإعدادات بعد ذلك ----------------
--    السقف = الأقل من النسبة من قيمة الفاتورة والمبلغ، وتراكمي على الفاتورة.
--    صفر أو أقل في أحدهما يلغي ذلك الحد وحده.
IF NOT EXISTS (SELECT 1 FROM dbo.SystemSettings
               WHERE SettingKey = N'PAYMENT.SETTLEMENT_DISCOUNT_MAX_PERCENT')
BEGIN
    INSERT INTO dbo.SystemSettings (SettingKey, SettingValue, ValueType, Description, IsSystem)
    VALUES (N'PAYMENT.SETTLEMENT_DISCOUNT_MAX_PERCENT', N'5', N'Decimal',
            N'سقف خصم التسوية عند التحصيل: نسبة مئوية من قيمة الفاتورة', 0);
END;
GO

IF NOT EXISTS (SELECT 1 FROM dbo.SystemSettings
               WHERE SettingKey = N'PAYMENT.SETTLEMENT_DISCOUNT_MAX_AMOUNT')
BEGIN
    INSERT INTO dbo.SystemSettings (SettingKey, SettingValue, ValueType, Description, IsSystem)
    VALUES (N'PAYMENT.SETTLEMENT_DISCOUNT_MAX_AMOUNT', N'1000', N'Decimal',
            N'سقف خصم التسوية عند التحصيل: مبلغ أقصى بالجنيه للفاتورة الواحدة', 0);
END;
GO

-- تحقق سريع بعد التشغيل
SELECT PermissionId, PermissionCode, NameAr
FROM dbo.AppPermissions
WHERE PermissionCode = N'PAYMENT.SETTLEMENT_DISCOUNT';

SELECT SettingKey, SettingValue
FROM dbo.SystemSettings
WHERE SettingKey LIKE N'PAYMENT.SETTLEMENT_DISCOUNT%';
GO
