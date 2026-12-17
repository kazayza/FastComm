-- ═══════════════════════════════════════════════════════════════════
-- الرصيد الافتتاحي (السابق) للموردين + صلاحية كشف حساب المورد
-- يُشغَّل مرة واحدة على قاعدة البيانات قبل تطبيق الباتش.
-- آمن لإعادة التشغيل (Idempotent): لا يفعل شيئًا إن وُجدت الأعمدة/الصلاحية.
--
-- دلالة الإشارة: OpeningBalance موجب = مستحق للمورد (له عندنا)،
--                وسالب = دفعة مقدمة (عليه لنا).
-- OpeningBalanceDate = تاريخ سريان الرصيد («الرصيد كما في تاريخ»).
-- ═══════════════════════════════════════════════════════════════════

IF COL_LENGTH('dbo.Suppliers', 'OpeningBalance') IS NULL
BEGIN
    ALTER TABLE dbo.Suppliers
        ADD OpeningBalance decimal(18,2) NOT NULL
            CONSTRAINT DF_Suppliers_OpeningBalance DEFAULT 0;
END
GO

IF COL_LENGTH('dbo.Suppliers', 'OpeningBalanceDate') IS NULL
BEGIN
    ALTER TABLE dbo.Suppliers
        ADD OpeningBalanceDate date NULL;
END
GO

-- صلاحية كشف حساب المورد — مرآة CUSTOMER.STATEMENT
IF NOT EXISTS (SELECT 1 FROM AppPermissions WHERE PermissionCode = N'SUPPLIER.STATEMENT')
BEGIN
    DECLARE @maxSort int = ISNULL((SELECT MAX(SortOrder) FROM AppPermissions WHERE ModuleCode = N'SUPPLIER'), 303);
    INSERT INTO AppPermissions (PermissionCode, NameAr, NameEn, ModuleCode, ActionCode, SortOrder)
    VALUES (N'SUPPLIER.STATEMENT', N'كشف حساب المورد', N'Supplier Statement', N'SUPPLIER', N'STATEMENT', @maxSort + 1);
END;
GO

DECLARE @permId int = (SELECT PermissionId FROM AppPermissions WHERE PermissionCode = N'SUPPLIER.STATEMENT');
IF @permId IS NOT NULL
BEGIN
    -- نفس أدوار كشف حساب العميل: الإدارة والمالية والمحاسب والعرض
    INSERT INTO AppRolePermissions (RoleId, PermissionId)
    SELECT r.Id, @permId
    FROM AspNetRoles r
    WHERE r.RoleCode IN (N'ADMIN', N'GM', N'FINMGR', N'ACCT', N'VIEWER')
      AND NOT EXISTS (SELECT 1 FROM AppRolePermissions arp WHERE arp.RoleId = r.Id AND arp.PermissionId = @permId);
END;
GO

SELECT PermissionId, PermissionCode, NameAr FROM AppPermissions WHERE PermissionCode = N'SUPPLIER.STATEMENT';
