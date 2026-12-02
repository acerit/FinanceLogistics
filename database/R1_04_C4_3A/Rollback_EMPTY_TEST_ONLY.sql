SET NOCOUNT ON;
SET LOCK_TIMEOUT 10000;
IF DB_NAME() <> N'FinanceLogistics_Dev_M1_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0) <> 1
    THROW 51000, 'M1 TEST LocalDB only.', 1;
IF @@TRANCOUNT <> 0 THROW 51001, 'Fresh session required.', 1;
IF EXISTS (SELECT 1 FROM ops.ProcessingJob WHERE Status IN ('QUEUED','RUNNING'))
    THROW 51002, 'Stop writers and drain jobs first.', 1;
SET XACT_ABORT ON;
BEGIN TRY
BEGIN TRAN;
IF EXISTS(SELECT 1 FROM ingest.LogisticsHandoffBinding WITH(TABLOCKX,HOLDLOCK)) OR EXISTS(SELECT 1 FROM ingest.PoSiteRelease WITH(TABLOCKX,HOLDLOCK)) OR EXISTS(SELECT 1 FROM ingest.PoReleaseReview WITH(TABLOCKX,HOLDLOCK))
    THROW 51020, 'Rollback refused: release history exists.', 1;
DROP TABLE ingest.LogisticsHandoffBinding;
DROP TABLE ingest.PoSiteRelease;
DROP TABLE ingest.PoReleaseReview;
ALTER TABLE ingest.SubmissionRequirement DROP CONSTRAINT UQ_Requirement_ReleaseContext;
COMMIT;
END TRY
BEGIN CATCH
IF XACT_STATE()<>0 ROLLBACK;
THROW;
END CATCH;
SELECT 'R1_04_C4_3A_EMPTY_SCHEMA_ROLLBACK_PASS';
