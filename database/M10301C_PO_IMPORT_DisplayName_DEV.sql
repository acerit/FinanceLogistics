-- M1.03.01C: DEV only. Display name change; technical SourceCode remains PO_UPDATED.
-- Idempotent. No historical rows, templates, constraints, triggers or release identities changed.
-- Open a fresh SSMS query connected to FinanceLogistics_Dev_M1_Portal_Test (LocalDB).
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF @@TRANCOUNT <> 0
    THROW 51000, 'OPEN_TRANSACTION_NOT_ALLOWED', 1;
IF DB_NAME() <> N'FinanceLogistics_Dev_M1_Portal_Test'
   OR ISNULL(CONVERT(int, SERVERPROPERTY('IsLocalDB')), 0) <> 1
    THROW 51000, 'LOCAL_DEV_DATABASE_REQUIRED', 1;
SET IMPLICIT_TRANSACTIONS OFF;
SET LOCK_TIMEOUT 10000;

BEGIN TRY
    BEGIN TRANSACTION;
    IF EXISTS (SELECT 1 FROM cfg.SourceType WITH (UPDLOCK, HOLDLOCK) WHERE SourceCode = 'PO_IMPORT')
        THROW 51000, 'UNEXPECTED_PHYSICAL_PO_IMPORT_SOURCE', 1;
    IF NOT EXISTS (SELECT 1 FROM cfg.SourceType WITH (UPDLOCK, HOLDLOCK)
        WHERE SourceCode = 'PO_UPDATED' AND OwnerRoleCode = 'FINANCE' AND IsActive = 1
          AND SourceName IN (N'PO_UPDATED', N'PO_IMPORT'))
        THROW 51000, 'UNEXPECTED_PO_SOURCE_CATALOG', 1;
    IF NOT EXISTS (SELECT 1 FROM cfg.SourceScope WHERE SourceCode = 'PO_UPDATED' AND ScopeCode = 'FINANCE_SHARED')
        THROW 51000, 'PO_SCOPE_NOT_FOUND', 1;

    UPDATE cfg.SourceType
    SET SourceName = N'PO_IMPORT'
    WHERE SourceCode = 'PO_UPDATED' AND SourceName = N'PO_UPDATED';
    DECLARE @ChangedRows int = @@ROWCOUNT;
    IF NOT EXISTS (SELECT 1 FROM cfg.SourceType WHERE SourceCode = 'PO_UPDATED' AND SourceName = N'PO_IMPORT')
        THROW 51000, 'PO_DISPLAY_NAME_NOT_SET', 1;
    COMMIT TRANSACTION;

    SELECT @ChangedRows AS ChangedCatalogRows, SourceCode, SourceName, OwnerRoleCode, IsActive
    FROM cfg.SourceType WHERE SourceCode = 'PO_UPDATED';
    PRINT 'M10301C_PO_IMPORT_DISPLAY_NAME_PASS';
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
