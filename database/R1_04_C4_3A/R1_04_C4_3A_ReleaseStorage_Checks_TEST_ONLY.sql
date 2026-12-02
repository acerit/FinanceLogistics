SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;
SET NOCOUNT ON;
SET LOCK_TIMEOUT 10000;
IF DB_NAME() <> N'FinanceLogistics_Dev_M1_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0) <> 1
    THROW 51000, 'M1 TEST LocalDB only.', 1;
IF @@TRANCOUNT <> 0 THROW 51001, 'Fresh session required.', 1;
IF EXISTS (SELECT 1 FROM ops.ProcessingJob WHERE Status IN ('QUEUED','RUNNING'))
    THROW 51002, 'Stop writers and drain jobs first.', 1;
SET XACT_ABORT OFF;
IF OBJECT_ID('ingest.PoReleaseReview','U') IS NULL OR OBJECT_ID('ingest.PoSiteRelease','U') IS NULL OR OBJECT_ID('ingest.LogisticsHandoffBinding','U') IS NULL
    THROW 51200, 'Release schema missing.', 1;
IF EXISTS(SELECT 1 FROM ingest.PoReleaseReview) OR EXISTS(SELECT 1 FROM ingest.PoSiteRelease) OR EXISTS(SELECT 1 FROM ingest.LogisticsHandoffBinding)
    THROW 51201, 'Tests require empty newly migrated release storage.', 1;
IF (SELECT COUNT(*) FROM sys.triggers WHERE name IN ('TR_PoReleaseReview_AppendOnly','TR_PoSiteRelease_AppendOnly','TR_LogisticsHandoffBinding_AppendOnly') AND is_disabled=0 AND is_instead_of_trigger=1)<>3
    THROW 51202, 'Append-only triggers missing.', 1;
IF (SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id IN (OBJECT_ID('ingest.PoReleaseReview'),OBJECT_ID('ingest.PoSiteRelease'),OBJECT_ID('ingest.LogisticsHandoffBinding')) AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0 AND update_referential_action=0)<>10
    THROW 51203, 'Release FK count/state invalid.', 1;
IF (SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id IN (OBJECT_ID('ingest.PoReleaseReview'),OBJECT_ID('ingest.PoSiteRelease'),OBJECT_ID('ingest.LogisticsHandoffBinding')) AND is_disabled=0 AND is_not_trusted=0)<>9
    THROW 51212, 'Release CHECK count/state invalid.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('ingest.SubmissionRequirement') AND name='UQ_Requirement_ReleaseContext' AND is_unique=1 AND is_disabled=0)
    THROW 51213, 'Requirement context key missing.', 1;
PRINT 'PASS: release schema empty and trusted foreign keys and triggers';
DECLARE @Actor bigint=(SELECT MIN(UserId) FROM sec.AppUser WHERE IsActive=1);
DECLARE @PoTemplate bigint=(SELECT MIN(TemplateVersionId) FROM cfg.TemplateVersion WHERE SourceCode='PO_UPDATED' AND Status='APPROVED');
DECLARE @NkTemplate bigint=(SELECT MIN(TemplateVersionId) FROM cfg.TemplateVersion WHERE SourceCode='NK_1000' AND Status='APPROVED');
DECLARE @CssTemplate bigint=(SELECT MIN(TemplateVersionId) FROM cfg.TemplateVersion WHERE SourceCode='NK_6000' AND Status='APPROVED');
IF @Actor IS NULL OR @PoTemplate IS NULL OR @NkTemplate IS NULL OR @CssTemplate IS NULL THROW 51204, 'Fixture catalog unavailable.', 1;
DECLARE @Month date='2099-12-01';
WHILE EXISTS(SELECT 1 FROM cfg.ReportingPeriod WHERE StartDate IN (@Month,DATEADD(month,-1,@Month)))
    SET @Month=DATEADD(month,-2,@Month);
DECLARE @Case int=0,@Passed int=1,@Now datetime2(3)=SYSUTCDATETIME();
DECLARE @P int,@OtherP int,@Req bigint,@NkReq bigint,@CssReq bigint,@OtherReq bigint,@File bigint,@Po bigint,@Po2 bigint,@Nk bigint,@Css bigint,@OtherNk bigint,@Review bigint,@Review2 bigint,@Rel bigint,@CssRel bigint,@Rel2 bigint;
DECLARE @Hash varbinary(32)=HASHBYTES('SHA2_256','SYNTHETIC-A'),@Hash2 varbinary(32)=HASHBYTES('SHA2_256','SYNTHETIC-B'),@Rv binary(8)=0x0000000000000001;
-- Case 0: relational tests. Cases 1-6: independent trigger tests, since THROW may doom transaction.
WHILE @Case<=6
BEGIN
BEGIN TRY
    BEGIN TRAN;
    INSERT cfg.ReportingPeriod(PeriodCode,StartDate,EndDateExclusive) VALUES(CONVERT(char(7),@Month,126),@Month,DATEADD(month,1,@Month)); SET @P=CONVERT(int,SCOPE_IDENTITY());
    INSERT cfg.ReportingPeriod(PeriodCode,StartDate,EndDateExclusive) VALUES(CONVERT(char(7),DATEADD(month,-1,@Month),126),DATEADD(month,-1,@Month),@Month); SET @OtherP=CONVERT(int,SCOPE_IDENTITY());
    INSERT ingest.SubmissionRequirement(PeriodId,SourceCode,ScopeCode,PolicySnapshotJson) VALUES(@P,'PO_UPDATED','FINANCE_SHARED',N'{}'); SET @Req=SCOPE_IDENTITY();
    INSERT ingest.SubmissionRequirement(PeriodId,SourceCode,ScopeCode,PolicySnapshotJson) VALUES(@P,'NK_1000','SITE_1000',N'{}'); SET @NkReq=SCOPE_IDENTITY();
    INSERT ingest.SubmissionRequirement(PeriodId,SourceCode,ScopeCode,PolicySnapshotJson) VALUES(@P,'NK_6000','SITE_6000',N'{}'); SET @CssReq=SCOPE_IDENTITY();
    INSERT ingest.SubmissionRequirement(PeriodId,SourceCode,ScopeCode,PolicySnapshotJson) VALUES(@OtherP,'NK_1000','SITE_1000',N'{}'); SET @OtherReq=SCOPE_IDENTITY();
    INSERT ingest.StoredFile(StorageKey,OriginalName,MediaType,SizeBytes,Sha256,Purpose,CreatedByUserId) VALUES(CONCAT('SCHEMA_TEST_',NEWID()),N'SYNTHETIC.xlsx','application/octet-stream',0,@Hash,'INPUT',@Actor); SET @File=SCOPE_IDENTITY();
    INSERT ingest.ImportBatch(RequirementId,SourceCode,TemplateVersionId,FileId,VersionNo,Kind,Status,IngestionMode,ParsingOptionsJson,TotalRows,UploadedByUserId,CommittedByUserId,CommittedAtUtc)
    VALUES(@Req,'PO_UPDATED',@PoTemplate,@File,1,'DATA','COMMITTED','SNAPSHOT',N'{}',2,@Actor,@Actor,@Now); SET @Po=SCOPE_IDENTITY();
    INSERT ingest.ImportBatch(RequirementId,SourceCode,TemplateVersionId,FileId,VersionNo,Kind,Status,IngestionMode,ParsingOptionsJson,TotalRows,UploadedByUserId,CommittedByUserId,CommittedAtUtc)
    VALUES(@Req,'PO_UPDATED',@PoTemplate,@File,2,'DATA','COMMITTED','SNAPSHOT',N'{}',2,@Actor,@Actor,@Now); SET @Po2=SCOPE_IDENTITY();
    INSERT ingest.ImportBatch(RequirementId,SourceCode,TemplateVersionId,FileId,VersionNo,Kind,Status,IngestionMode,ParsingOptionsJson,TotalRows,UploadedByUserId,CommittedByUserId,CommittedAtUtc)
    VALUES(@NkReq,'NK_1000',@NkTemplate,@File,1,'DATA','COMMITTED','SNAPSHOT',N'{}',1,@Actor,@Actor,@Now); SET @Nk=SCOPE_IDENTITY();
    INSERT ingest.ImportBatch(RequirementId,SourceCode,TemplateVersionId,FileId,VersionNo,Kind,Status,IngestionMode,ParsingOptionsJson,TotalRows,UploadedByUserId,CommittedByUserId,CommittedAtUtc)
    VALUES(@CssReq,'NK_6000',@CssTemplate,@File,1,'DATA','COMMITTED','SNAPSHOT',N'{}',1,@Actor,@Actor,@Now); SET @Css=SCOPE_IDENTITY();
    INSERT ingest.ImportBatch(RequirementId,SourceCode,TemplateVersionId,FileId,VersionNo,Kind,Status,IngestionMode,ParsingOptionsJson,TotalRows,UploadedByUserId,CommittedByUserId,CommittedAtUtc)
    VALUES(@OtherReq,'NK_1000',@NkTemplate,@File,1,'DATA','COMMITTED','SNAPSHOT',N'{}',1,@Actor,@Actor,@Now); SET @OtherNk=SCOPE_IDENTITY();
    INSERT ingest.PoReleaseReview(RequirementId,PeriodId,SourceCode,ScopeCode,CandidateBatchId,PreviousActiveBatchId,ActorUserId,RequirementVersion,CandidateVersion,ActionCode,PeriodAndCompleteness,ControlTotals,WarningsAndRelease,WarningCount,WarningsAccepted,RevisionReason,ReviewSnapshotJson,ControlTotalsJson,ReviewedAtUtc)
    VALUES(@Req,@P,'PO_UPDATED','FINANCE_SHARED',@Po,NULL,@Actor,@Rv,@Rv,'FIRST_RELEASE',1,1,1,0,0,NULL,N'{}',N'{}',@Now); SET @Review=SCOPE_IDENTITY();
    INSERT ingest.PoSiteRelease(ReviewId,PeriodId,SourceBatchId,ActionCode,SiteCode,SiteVersion,PreviousReleaseId,PreviousSiteVersion,ProfileCode,FingerprintVersion,ContentFingerprint,[RowCount],ReleasedAtUtc)
    VALUES(@Review,@P,@Po,'FIRST_RELEASE',N'1000',1,NULL,NULL,'NK_1000_HEADER1_44_V7','FINLOG-PO-HANDOFF-CONTENT-V1',@Hash,1,@Now); SET @Rel=SCOPE_IDENTITY();
    INSERT ingest.PoSiteRelease(ReviewId,PeriodId,SourceBatchId,ActionCode,SiteCode,SiteVersion,PreviousReleaseId,PreviousSiteVersion,ProfileCode,FingerprintVersion,ContentFingerprint,[RowCount],ReleasedAtUtc)
    VALUES(@Review,@P,@Po,'FIRST_RELEASE',N'6000',1,NULL,NULL,'NK_6000_HEADER1_31_V5','FINLOG-PO-HANDOFF-CONTENT-V1',@Hash2,1,@Now); SET @CssRel=SCOPE_IDENTITY();
    INSERT ingest.PoReleaseReview(RequirementId,PeriodId,SourceCode,ScopeCode,CandidateBatchId,PreviousActiveBatchId,ActorUserId,RequirementVersion,CandidateVersion,ActionCode,PeriodAndCompleteness,ControlTotals,WarningsAndRelease,WarningCount,WarningsAccepted,RevisionReason,ReviewSnapshotJson,ControlTotalsJson,ReviewedAtUtc)
    VALUES(@Req,@P,'PO_UPDATED','FINANCE_SHARED',@Po2,@Po,@Actor,@Rv,@Rv,'REVISION',1,1,1,0,0,N'Synthetic correction',N'{}',N'{}',@Now); SET @Review2=SCOPE_IDENTITY();
    INSERT ingest.PoSiteRelease(ReviewId,PeriodId,SourceBatchId,ActionCode,SiteCode,SiteVersion,PreviousReleaseId,PreviousSiteVersion,ProfileCode,FingerprintVersion,ContentFingerprint,[RowCount],ReleasedAtUtc)
    VALUES(@Review2,@P,@Po2,'REVISION',N'1000',2,@Rel,1,'NK_1000_HEADER1_44_V7','FINLOG-PO-HANDOFF-CONTENT-V1',@Hash2,1,@Now); SET @Rel2=SCOPE_IDENTITY();
    INSERT ingest.LogisticsHandoffBinding(LogisticsBatchId,RequirementId,PeriodId,SourceCode,ScopeCode,SiteCode,ReleaseId,ReconciledFingerprint,[RowCount],ReconciledAtUtc)
    VALUES(@Nk,@NkReq,@P,'NK_1000','SITE_1000',N'1000',@Rel,@Hash,1,@Now);
    IF @Case=0
    BEGIN
        IF (SELECT MAX(SiteVersion) FROM ingest.PoSiteRelease WHERE PeriodId=@P AND SiteCode=N'1000')<>2 OR
           (SELECT MAX(SiteVersion) FROM ingest.PoSiteRelease WHERE PeriodId=@P AND SiteCode=N'6000')<>1
           THROW 51205,'Site versions incorrect.',1;
        PRINT 'PASS: independent site versions and historical binding'; SET @Passed+=1;
        DECLARE @Po3 bigint;
        INSERT ingest.ImportBatch(RequirementId,SourceCode,TemplateVersionId,FileId,VersionNo,Kind,Status,IngestionMode,ParsingOptionsJson,TotalRows,UploadedByUserId,CommittedByUserId,CommittedAtUtc)
        VALUES(@Req,'PO_UPDATED',@PoTemplate,@File,3,'DATA','COMMITTED','SNAPSHOT',N'{}',2,@Actor,@Actor,@Now); SET @Po3=SCOPE_IDENTITY();
        BEGIN TRY INSERT ingest.PoReleaseReview(RequirementId,PeriodId,SourceCode,ScopeCode,CandidateBatchId,PreviousActiveBatchId,ActorUserId,RequirementVersion,CandidateVersion,ActionCode,PeriodAndCompleteness,ControlTotals,WarningsAndRelease,WarningCount,WarningsAccepted,RevisionReason,ReviewSnapshotJson,ControlTotalsJson,ReviewedAtUtc) VALUES(@Req,@P,'PO_UPDATED','FINANCE_SHARED',@Po3,@Po,@Actor,@Rv,@Rv,'REVISION',0,1,1,0,0,N'Correction',N'{}',N'{}',@Now); THROW 51206, 'Expected rejection missing: missing review acknowledgement',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('CK_PoReleaseReview_Ack',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: missing review acknowledgement'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.PoReleaseReview(RequirementId,PeriodId,SourceCode,ScopeCode,CandidateBatchId,PreviousActiveBatchId,ActorUserId,RequirementVersion,CandidateVersion,ActionCode,PeriodAndCompleteness,ControlTotals,WarningsAndRelease,WarningCount,WarningsAccepted,RevisionReason,ReviewSnapshotJson,ControlTotalsJson,ReviewedAtUtc) VALUES(@Req,@P,'PO_UPDATED','FINANCE_SHARED',@Po3,@Po,@Actor,@Rv,@Rv,'REVISION',1,1,1,0,0,NULL,N'{}',N'{}',@Now); THROW 51206, 'Expected rejection missing: missing revision reason',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('CK_PoReleaseReview_Action',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: missing revision reason'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.PoReleaseReview(RequirementId,PeriodId,SourceCode,ScopeCode,CandidateBatchId,PreviousActiveBatchId,ActorUserId,RequirementVersion,CandidateVersion,ActionCode,PeriodAndCompleteness,ControlTotals,WarningsAndRelease,WarningCount,WarningsAccepted,RevisionReason,ReviewSnapshotJson,ControlTotalsJson,ReviewedAtUtc) VALUES(@Req,@P,'PO_UPDATED','FINANCE_SHARED',@Po3,@Po,@Actor,@Rv,@Rv,'REVISION',1,1,1,0,0,N'Correction',N'broken',N'{}',@Now); THROW 51206, 'Expected rejection missing: invalid review JSON',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('CK_PoReleaseReview_Json',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: invalid review JSON'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.PoReleaseReview(RequirementId,PeriodId,SourceCode,ScopeCode,CandidateBatchId,PreviousActiveBatchId,ActorUserId,RequirementVersion,CandidateVersion,ActionCode,PeriodAndCompleteness,ControlTotals,WarningsAndRelease,WarningCount,WarningsAccepted,RevisionReason,ReviewSnapshotJson,ControlTotalsJson,ReviewedAtUtc) VALUES(@Req,@P,'PO_UPDATED','FINANCE_SHARED',@Css,@Po,@Actor,@Rv,@Rv,'REVISION',1,1,1,0,0,N'Correction',N'{}',N'{}',@Now); THROW 51206, 'Expected rejection missing: candidate from another requirement',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('FK_PoReleaseReview_Candidate',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: candidate from another requirement'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.PoReleaseReview(RequirementId,PeriodId,SourceCode,ScopeCode,CandidateBatchId,PreviousActiveBatchId,ActorUserId,RequirementVersion,CandidateVersion,ActionCode,PeriodAndCompleteness,ControlTotals,WarningsAndRelease,WarningCount,WarningsAccepted,RevisionReason,ReviewSnapshotJson,ControlTotalsJson,ReviewedAtUtc) VALUES(@Req,@OtherP,'PO_UPDATED','FINANCE_SHARED',@Po3,@Po,@Actor,@Rv,@Rv,'REVISION',1,1,1,0,0,N'Correction',N'{}',N'{}',@Now); THROW 51206, 'Expected rejection missing: review wrong period',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('FK_PoReleaseReview_Requirement',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: review wrong period'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.PoReleaseReview(RequirementId,PeriodId,SourceCode,ScopeCode,CandidateBatchId,PreviousActiveBatchId,ActorUserId,RequirementVersion,CandidateVersion,ActionCode,PeriodAndCompleteness,ControlTotals,WarningsAndRelease,WarningCount,WarningsAccepted,RevisionReason,ReviewSnapshotJson,ControlTotalsJson,ReviewedAtUtc) VALUES(@Req,@P,'PO_UPDATED','FINANCE_SHARED',@Po3,@Po,-1,@Rv,@Rv,'REVISION',1,1,1,0,0,N'Correction',N'{}',N'{}',@Now); THROW 51206, 'Expected rejection missing: missing review actor',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('FK_PoReleaseReview_Actor',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: missing review actor'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.PoReleaseReview(RequirementId,PeriodId,SourceCode,ScopeCode,CandidateBatchId,PreviousActiveBatchId,ActorUserId,RequirementVersion,CandidateVersion,ActionCode,PeriodAndCompleteness,ControlTotals,WarningsAndRelease,WarningCount,WarningsAccepted,RevisionReason,ReviewSnapshotJson,ControlTotalsJson,ReviewedAtUtc) VALUES(@Req,@P,'PO_UPDATED','FINANCE_SHARED',@Po3,@Po,@Actor,@Rv,@Rv,'REVISION',1,1,1,1,0,N'Correction',N'{}',N'{}',@Now); THROW 51206, 'Expected rejection missing: unaccepted warnings',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('CK_PoReleaseReview_Ack',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: unaccepted warnings'; SET @Passed+=1; END CATCH;
        INSERT ingest.PoReleaseReview(RequirementId,PeriodId,SourceCode,ScopeCode,CandidateBatchId,PreviousActiveBatchId,ActorUserId,RequirementVersion,CandidateVersion,ActionCode,PeriodAndCompleteness,ControlTotals,WarningsAndRelease,WarningCount,WarningsAccepted,RevisionReason,ReviewSnapshotJson,ControlTotalsJson,ReviewedAtUtc) VALUES(@Req,@P,'PO_UPDATED','FINANCE_SHARED',@Po3,@Po,@Actor,@Rv,@Rv,'REVISION',1,1,1,0,0,N'Correction',N'{}',N'{}',@Now); DECLARE @Review3 bigint=SCOPE_IDENTITY();
        BEGIN TRY INSERT ingest.PoSiteRelease(ReviewId,PeriodId,SourceBatchId,ActionCode,SiteCode,SiteVersion,PreviousReleaseId,PreviousSiteVersion,ProfileCode,FingerprintVersion,ContentFingerprint,[RowCount],ReleasedAtUtc) VALUES(@Review3,@P,@Po3,'REVISION',N'1000',2,@Rel,1,'NK_1000_HEADER1_44_V7','FINLOG-PO-HANDOFF-CONTENT-V1',@Hash,1,@Now); THROW 51206, 'Expected rejection missing: duplicate site version',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('UQ_PoSiteRelease_Version',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: duplicate site version'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.PoSiteRelease(ReviewId,PeriodId,SourceBatchId,ActionCode,SiteCode,SiteVersion,PreviousReleaseId,PreviousSiteVersion,ProfileCode,FingerprintVersion,ContentFingerprint,[RowCount],ReleasedAtUtc) VALUES(@Review3,@P,@Po2,'REVISION',N'1000',3,@Rel2,2,'NK_1000_HEADER1_44_V7','FINLOG-PO-HANDOFF-CONTENT-V1',@Hash,1,@Now); THROW 51206, 'Expected rejection missing: wrong release source batch',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('FK_PoSiteRelease_Review',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: wrong release source batch'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.PoSiteRelease(ReviewId,PeriodId,SourceBatchId,ActionCode,SiteCode,SiteVersion,PreviousReleaseId,PreviousSiteVersion,ProfileCode,FingerprintVersion,ContentFingerprint,[RowCount],ReleasedAtUtc) VALUES(@Review3,@P,@Po3,'REVISION',N'6000',2,@Rel,1,'NK_6000_HEADER1_31_V5','FINLOG-PO-HANDOFF-CONTENT-V1',@Hash,1,@Now); THROW 51206, 'Expected rejection missing: cross-site previous release',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('FK_PoSiteRelease_Previous',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: cross-site previous release'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.PoSiteRelease(ReviewId,PeriodId,SourceBatchId,ActionCode,SiteCode,SiteVersion,PreviousReleaseId,PreviousSiteVersion,ProfileCode,FingerprintVersion,ContentFingerprint,[RowCount],ReleasedAtUtc) VALUES(@Review3,@P,@Po3,'REVISION',N'6000',2,@CssRel,1,'NK_1000_HEADER1_44_V7','FINLOG-PO-HANDOFF-CONTENT-V1',@Hash,1,@Now); THROW 51206, 'Expected rejection missing: wrong site profile',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('CK_PoSiteRelease_Profile',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: wrong site profile'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.PoSiteRelease(ReviewId,PeriodId,SourceBatchId,ActionCode,SiteCode,SiteVersion,PreviousReleaseId,PreviousSiteVersion,ProfileCode,FingerprintVersion,ContentFingerprint,[RowCount],ReleasedAtUtc) VALUES(@Review3,@P,@Po3,'REVISION',N'6000',2,@CssRel,1,'NK_6000_HEADER1_31_V5','FINLOG-PO-HANDOFF-CONTENT-V1',0x01,1,@Now); THROW 51206, 'Expected rejection missing: short fingerprint',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('CK_PoSiteRelease_Fingerprint',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: short fingerprint'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.LogisticsHandoffBinding(LogisticsBatchId,RequirementId,PeriodId,SourceCode,ScopeCode,SiteCode,ReleaseId,ReconciledFingerprint,[RowCount],ReconciledAtUtc) VALUES(@Css,@CssReq,@P,'NK_6000','SITE_6000',N'6000',@Rel,@Hash,1,@Now); THROW 51206, 'Expected rejection missing: cross-site binding',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('FK_LogisticsHandoffBinding_Release',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: cross-site binding'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.LogisticsHandoffBinding(LogisticsBatchId,RequirementId,PeriodId,SourceCode,ScopeCode,SiteCode,ReleaseId,ReconciledFingerprint,[RowCount],ReconciledAtUtc) VALUES(@OtherNk,@OtherReq,@OtherP,'NK_1000','SITE_1000',N'1000',@Rel,@Hash,1,@Now); THROW 51206, 'Expected rejection missing: cross-period binding',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('FK_LogisticsHandoffBinding_Release',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: cross-period binding'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.LogisticsHandoffBinding(LogisticsBatchId,RequirementId,PeriodId,SourceCode,ScopeCode,SiteCode,ReleaseId,ReconciledFingerprint,[RowCount],ReconciledAtUtc) VALUES(@Css,@CssReq,@P,'NK_6000','SITE_6000',N'6000',@CssRel,@Hash,1,@Now); THROW 51206, 'Expected rejection missing: wrong fingerprint binding',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('FK_LogisticsHandoffBinding_Release',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: wrong fingerprint binding'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.LogisticsHandoffBinding(LogisticsBatchId,RequirementId,PeriodId,SourceCode,ScopeCode,SiteCode,ReleaseId,ReconciledFingerprint,[RowCount],ReconciledAtUtc) VALUES(@Css,@CssReq,@P,'NK_6000','SITE_6000',N'6000',@CssRel,@Hash2,2,@Now); THROW 51206, 'Expected rejection missing: wrong row count binding',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('FK_LogisticsHandoffBinding_Release',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: wrong row count binding'; SET @Passed+=1; END CATCH;
        BEGIN TRY INSERT ingest.LogisticsHandoffBinding(LogisticsBatchId,RequirementId,PeriodId,SourceCode,ScopeCode,SiteCode,ReleaseId,ReconciledFingerprint,[RowCount],ReconciledAtUtc) VALUES(@OtherNk,@CssReq,@P,'NK_6000','SITE_6000',N'6000',@CssRel,@Hash2,1,@Now); THROW 51206, 'Expected rejection missing: wrong batch requirement binding',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('FK_LogisticsHandoffBinding_Batch',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: wrong batch requirement binding'; SET @Passed+=1; END CATCH;
        BEGIN TRY DELETE ingest.ImportBatch WHERE BatchId=@Po3; THROW 51206, 'Expected rejection missing: source batch referenced cannot delete',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER() NOT IN (547,2601,2627) OR CHARINDEX('FK_PoReleaseReview_Candidate',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: source batch referenced cannot delete'; SET @Passed+=1; END CATCH;
        INSERT ingest.PoSiteRelease(ReviewId,PeriodId,SourceBatchId,ActionCode,SiteCode,SiteVersion,PreviousReleaseId,PreviousSiteVersion,ProfileCode,FingerprintVersion,ContentFingerprint,[RowCount],ReleasedAtUtc) VALUES(@Review3,@P,@Po3,'REVISION',N'6000',2,@CssRel,1,'NK_6000_HEADER1_31_V5','FINLOG-PO-HANDOFF-CONTENT-V1',@Hash,0,@Now); DECLARE @EmptyRel bigint=SCOPE_IDENTITY();
        IF NOT EXISTS(SELECT 1 FROM ingest.PoSiteRelease WHERE ReleaseId=@EmptyRel AND [RowCount]=0) THROW 51207,'Empty site state not stored.',1;
        PRINT 'PASS: zero-row site release can be recorded'; SET @Passed+=1;
        BEGIN TRY INSERT ingest.LogisticsHandoffBinding(LogisticsBatchId,RequirementId,PeriodId,SourceCode,ScopeCode,SiteCode,ReleaseId,ReconciledFingerprint,[RowCount],ReconciledAtUtc) VALUES(@Css,@CssReq,@P,'NK_6000','SITE_6000',N'6000',@EmptyRel,@Hash,0,@Now); THROW 51206,'Empty binding accepted.',1; END TRY
        BEGIN CATCH IF ERROR_NUMBER()<>547 OR CHARINDEX('CK_LogisticsHandoffBinding_Content',ERROR_MESSAGE())=0 OR XACT_STATE()<>1 THROW; PRINT 'PASS: zero-row release cannot complete binding'; SET @Passed+=1; END CATCH;
        ROLLBACK;
    END
    ELSE
    BEGIN
        BEGIN TRY
            IF @Case=1 UPDATE ingest.PoReleaseReview SET ControlTotals=0 WHERE ReviewId=@Review;
            IF @Case=2 DELETE ingest.PoReleaseReview WHERE ReviewId=@Review;
            IF @Case=3 UPDATE ingest.PoSiteRelease SET [RowCount]=0 WHERE ReleaseId=@Rel;
            IF @Case=4 DELETE ingest.PoSiteRelease WHERE ReleaseId=@Rel;
            IF @Case=5 UPDATE ingest.LogisticsHandoffBinding SET ReleaseId=@Rel2 WHERE LogisticsBatchId=@Nk;
            IF @Case=6 DELETE ingest.LogisticsHandoffBinding WHERE LogisticsBatchId=@Nk;
            THROW 51208,'Append-only mutation was accepted.',1;
        END TRY
        BEGIN CATCH
            IF ERROR_NUMBER()<>CASE WHEN @Case<=2 THEN 51101 WHEN @Case<=4 THEN 51102 ELSE 51103 END THROW;
            IF XACT_STATE()<>0 ROLLBACK;
            PRINT CONCAT('PASS: append-only mutation blocked case ',@Case); SET @Passed+=1;
        END CATCH;
    END;
    IF @@TRANCOUNT<>0 THROW 51209,'Unexpected open test transaction.',1;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
SET @Case+=1;
END;
IF EXISTS(SELECT 1 FROM ingest.PoReleaseReview) OR EXISTS(SELECT 1 FROM ingest.PoSiteRelease) OR EXISTS(SELECT 1 FROM ingest.LogisticsHandoffBinding)
    THROW 51210,'Fixture rows were not rolled back.',1;
PRINT 'PASS: no persisted release fixtures'; SET @Passed+=1;
IF @Passed<>29 THROW 51211,'Unexpected check count.',1;
PRINT CONCAT('Completed ',@Passed,' release storage schema checks.');
SELECT 'R1_04_C4_3A_SCHEMA_CHECKS_29_OF_29_PASS';
