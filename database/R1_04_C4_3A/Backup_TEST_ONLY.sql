SET NOCOUNT ON;
SET LOCK_TIMEOUT 10000;
IF DB_NAME() <> N'FinanceLogistics_Dev_M1_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0) <> 1
    THROW 51000, 'M1 TEST LocalDB only.', 1;
IF @@TRANCOUNT <> 0 THROW 51001, 'Fresh session required.', 1;
IF EXISTS (SELECT 1 FROM ops.ProcessingJob WHERE Status IN ('QUEUED','RUNNING'))
    THROW 51002, 'Stop writers and drain jobs first.', 1;
DECLARE @path nvarchar(4000)=N'$(BackupPath)';
BACKUP DATABASE [FinanceLogistics_Dev_M1_Test] TO DISK=@path WITH COPY_ONLY, CHECKSUM, INIT;
RESTORE VERIFYONLY FROM DISK=@path WITH CHECKSUM;
SELECT 'R1_04_C4_3A_BACKUP_VERIFYONLY_PASS';
