-- ═══════════════════════════════════════════════════════════════════
-- #106 — الرصيد الافتتاحي (السابق) للعملاء
-- يُشغَّل مرة واحدة على قاعدة البيانات قبل تطبيق باتش #106.
-- آمن لإعادة التشغيل (Idempotent): لا يفعل شيئًا إن وُجدت الأعمدة.
--
-- دلالة الإشارة: OpeningBalance موجب = مدين (العميل عليه لنا)،
--                وسالب = دائن (للعميل رصيد عندنا).
-- OpeningBalanceDate = تاريخ سريان الرصيد («الرصيد كما في تاريخ»).
-- ═══════════════════════════════════════════════════════════════════

IF COL_LENGTH('dbo.Customers', 'OpeningBalance') IS NULL
BEGIN
    ALTER TABLE dbo.Customers
        ADD OpeningBalance decimal(18,2) NOT NULL
            CONSTRAINT DF_Customers_OpeningBalance DEFAULT 0;
END
GO

IF COL_LENGTH('dbo.Customers', 'OpeningBalanceDate') IS NULL
BEGIN
    ALTER TABLE dbo.Customers
        ADD OpeningBalanceDate date NULL;
END
GO
