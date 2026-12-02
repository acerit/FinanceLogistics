/* FinanceLogistics R1.04.C4.3.A.01 - metadata/data integrity preflight only.
   Baseline: 6ef6febbfb477b170024e1093b5c2cbde87bd3e1.
   Run against the M1 TEST LocalDB while API/Worker are idle.
   No persistent changes, no raw transaction values, no user records, no secrets.
   The COMPLETED marker is NOT approval of a migration. */
SET NOCOUNT ON;
SET LOCK_TIMEOUT 10000;
SET DEADLOCK_PRIORITY LOW;
SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
IF DB_NAME() <> N'FinanceLogistics_Dev_M1_Test'
    THROW 51000, 'WRONG_DATABASE: select FinanceLogistics_Dev_M1_Test', 1;
IF ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0) <> 1
    THROW 51001, 'WRONG_INSTANCE: expected LocalDB', 1;
IF @@TRANCOUNT <> 0
    THROW 51002, 'EXISTING_TRANSACTION: use a fresh query session', 1;
IF ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','VIEW DEFINITION'),0) <> 1
    THROW 51003, 'VIEW_DEFINITION_REQUIRED: metadata visibility is incomplete', 1;

DECLARE @Objects nvarchar(2000)=N'|cfg.ReportingPeriod|cfg.Site|cfg.SourceType|cfg.SourceScope|cfg.ScopeSite|cfg.TemplateVersion|cfg.SubmissionRule|ingest.SubmissionRequirement|ingest.ImportBatch|ingest.StoredFile|ingest.RawRow|ingest.ImportIssue|src.PoUpdateLine|src.LogisticsNkLine|sec.AppUser|ops.AuditEvent|ops.ProcessingJob|';
IF EXISTS (
    SELECT 1 FROM STRING_SPLIT(@Objects,N'|') AS n
    WHERE n.value <> N'' AND OBJECT_ID(n.value,N'U') IS NULL
)
    THROW 51004, 'REQUIRED_TABLE_MISSING', 1;

PRINT '01 CONTEXT';
SELECT DB_NAME() AS DatabaseName, CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) AS ServerName,
       CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion')) AS ProductVersion,
       d.compatibility_level, d.collation_name, d.recovery_model_desc,
       d.is_read_committed_snapshot_on, d.snapshot_isolation_state_desc, d.state_desc,
       SYSUTCDATETIME() AS CapturedAtUtc
FROM sys.databases AS d WHERE d.database_id=DB_ID();

PRINT '02 COLUMN CONTRACTS';
SELECT SCHEMA_NAME(t.schema_id)+N'.'+t.name AS TableName, c.column_id, c.name AS ColumnName,
       TYPE_NAME(c.user_type_id) AS DataType, c.max_length, c.precision, c.scale,
       c.is_nullable, c.is_identity, c.is_computed, c.collation_name,
       dc.definition AS DefaultDefinition
FROM sys.tables AS t
JOIN sys.columns AS c ON c.object_id=t.object_id
LEFT JOIN sys.default_constraints AS dc ON dc.object_id=c.default_object_id
WHERE CHARINDEX(N'|'+SCHEMA_NAME(t.schema_id)+N'.'+t.name+N'|',@Objects)>0
ORDER BY TableName,c.column_id;

PRINT '03 INDEXES AND KEY COLUMNS';
SELECT SCHEMA_NAME(t.schema_id)+N'.'+t.name AS TableName, i.name AS IndexName,
       i.type_desc, i.is_primary_key, i.is_unique, i.is_unique_constraint, i.is_disabled,
       i.has_filter, i.filter_definition, ic.key_ordinal, ic.index_column_id,
       ic.is_included_column, ic.is_descending_key, c.name AS ColumnName
FROM sys.tables AS t JOIN sys.indexes AS i ON i.object_id=t.object_id
JOIN sys.index_columns AS ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
JOIN sys.columns AS c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
WHERE CHARINDEX(N'|'+SCHEMA_NAME(t.schema_id)+N'.'+t.name+N'|',@Objects)>0 AND i.index_id>0
ORDER BY TableName,IndexName,ic.index_column_id;

PRINT '04 FOREIGN KEY CONTRACTS (INCLUDING INBOUND)';
SELECT fk.name AS ForeignKeyName,
       OBJECT_SCHEMA_NAME(fk.parent_object_id)+N'.'+OBJECT_NAME(fk.parent_object_id) AS ParentTable,
       pc.name AS ParentColumn,
       OBJECT_SCHEMA_NAME(fk.referenced_object_id)+N'.'+OBJECT_NAME(fk.referenced_object_id) AS ReferencedTable,
       rc.name AS ReferencedColumn, fkc.constraint_column_id,
       fk.is_disabled, fk.is_not_trusted, fk.delete_referential_action_desc, fk.update_referential_action_desc
FROM sys.foreign_keys AS fk
JOIN sys.foreign_key_columns AS fkc ON fkc.constraint_object_id=fk.object_id
JOIN sys.columns AS pc ON pc.object_id=fkc.parent_object_id AND pc.column_id=fkc.parent_column_id
JOIN sys.columns AS rc ON rc.object_id=fkc.referenced_object_id AND rc.column_id=fkc.referenced_column_id
WHERE CHARINDEX(N'|'+OBJECT_SCHEMA_NAME(fk.parent_object_id)+N'.'+OBJECT_NAME(fk.parent_object_id)+N'|',@Objects)>0
   OR CHARINDEX(N'|'+OBJECT_SCHEMA_NAME(fk.referenced_object_id)+N'.'+OBJECT_NAME(fk.referenced_object_id)+N'|',@Objects)>0
ORDER BY ParentTable,ForeignKeyName,fkc.constraint_column_id;

PRINT '05 CHECK CONSTRAINTS AND TRIGGERS';
SELECT OBJECT_SCHEMA_NAME(cc.parent_object_id)+N'.'+OBJECT_NAME(cc.parent_object_id) AS TableName,
       cc.name AS ConstraintName, cc.definition, cc.is_disabled, cc.is_not_trusted
FROM sys.check_constraints AS cc
WHERE CHARINDEX(N'|'+OBJECT_SCHEMA_NAME(cc.parent_object_id)+N'.'+OBJECT_NAME(cc.parent_object_id)+N'|',@Objects)>0
ORDER BY TableName,ConstraintName;
SELECT OBJECT_SCHEMA_NAME(tr.parent_id)+N'.'+OBJECT_NAME(tr.parent_id) AS TableName,
       tr.name AS TriggerName, tr.is_disabled, tr.is_instead_of_trigger
FROM sys.triggers AS tr WHERE tr.parent_class=1
AND CHARINDEX(N'|'+OBJECT_SCHEMA_NAME(tr.parent_id)+N'.'+OBJECT_NAME(tr.parent_id)+N'|',@Objects)>0
ORDER BY TableName,TriggerName;

PRINT '06 EXISTING RELEASE OBJECTS (COLLISION CHECK)';
SELECT SCHEMA_NAME(t.schema_id) AS SchemaName,t.name AS TableName
FROM sys.tables AS t
WHERE t.name LIKE N'%Handoff%' OR t.name LIKE N'%Release%' OR t.name LIKE N'%Reconciliat%'
ORDER BY SchemaName,TableName;

PRINT '07 SOURCE / SCOPE / SITE CATALOG';
SELECT s.SourceCode,s.OwnerRoleCode,s.IsActive AS SourceActive,sc.ScopeCode,ss.SiteCode,si.IsActive AS SiteActive
FROM cfg.SourceType AS s
LEFT JOIN cfg.SourceScope AS sc ON sc.SourceCode=s.SourceCode
LEFT JOIN cfg.ScopeSite AS ss ON ss.ScopeCode=sc.ScopeCode
LEFT JOIN cfg.Site AS si ON si.SiteCode=ss.SiteCode
WHERE s.SourceCode IN ('PO_UPDATED','NK_1000','NK_6000')
ORDER BY s.SourceCode,sc.ScopeCode,ss.SiteCode;
SELECT t.SourceCode,t.TemplateVersionId,t.VersionNo,t.Status,
       JSON_VALUE(CASE WHEN ISJSON(t.DefinitionJson)=1 THEN t.DefinitionJson ELSE N'{}' END,'$.profile') AS ProfileCode
FROM cfg.TemplateVersion AS t WHERE t.SourceCode IN ('PO_UPDATED','NK_1000','NK_6000')
ORDER BY t.SourceCode,t.VersionNo;

PRINT '08 PERIOD / REQUIREMENT / ACTIVE BATCH INVENTORY';
SELECT p.PeriodId,p.PeriodCode,p.StartDate,p.EndDateExclusive,p.Status AS PeriodStatus,p.DataRevision,
       r.RequirementId,r.SourceCode,r.ScopeCode,r.ActiveBatchId,b.RequirementId AS BatchRequirementId,
       b.SourceCode AS BatchSourceCode,b.VersionNo,b.Kind,b.Status AS BatchStatus,b.IngestionMode,
       b.TotalRows,b.ErrorCount,b.WarningCount,b.CommittedAtUtc,b.TemplateVersionId,
       JSON_VALUE(CASE WHEN ISJSON(b.ParsingOptionsJson)=1 THEN b.ParsingOptionsJson ELSE N'{}' END,'$.profile') AS FrozenProfile,
       JSON_VALUE(CASE WHEN ISJSON(r.PolicySnapshotJson)=1 THEN r.PolicySnapshotJson ELSE N'{}' END,'$.requiredProfile') AS RequiredProfile,
       CASE WHEN r.SourceCode='PO_UPDATED' THEN pc.TypedRows
            WHEN r.SourceCode IN ('NK_1000','NK_6000') THEN nc.TypedRows END AS TypedRows,
       ie.PersistedErrors
FROM cfg.ReportingPeriod AS p
LEFT JOIN ingest.SubmissionRequirement AS r ON r.PeriodId=p.PeriodId AND r.SourceCode IN ('PO_UPDATED','NK_1000','NK_6000')
LEFT JOIN ingest.ImportBatch AS b ON b.BatchId=r.ActiveBatchId
OUTER APPLY (SELECT COUNT_BIG(*) AS TypedRows FROM src.PoUpdateLine AS l WHERE l.BatchId=b.BatchId) AS pc
OUTER APPLY (SELECT COUNT_BIG(*) AS TypedRows FROM src.LogisticsNkLine AS l WHERE l.BatchId=b.BatchId AND l.SourceCode=r.SourceCode) AS nc
OUTER APPLY (SELECT COUNT_BIG(*) AS PersistedErrors FROM ingest.ImportIssue AS e WHERE e.BatchId=b.BatchId AND e.Severity='ERROR') AS ie
ORDER BY p.StartDate,r.SourceCode,r.ScopeCode;

PRINT '09 HISTORICAL PO COVERAGE BY SITE (COUNTS ONLY)';
SELECT p.PeriodCode,r.ActiveBatchId,
       CASE WHEN UPPER(l.SourceCodeText)='AGBS' THEN '1000'
            WHEN UPPER(l.SourceCodeText)='CSS' THEN '6000' ELSE 'UNCLASSIFIED' END AS SiteGroup,
       COUNT_BIG(*) AS TypedRows,
       SUM(CONVERT(bigint,CASE WHEN l.TransactionDate IS NULL THEN 1 ELSE 0 END)) AS MissingDate,
       SUM(CONVERT(bigint,CASE WHEN l.TransactionDate<p.StartDate OR l.TransactionDate>=p.EndDateExclusive THEN 1 ELSE 0 END)) AS OutsideMonth
FROM cfg.ReportingPeriod AS p JOIN ingest.SubmissionRequirement AS r ON r.PeriodId=p.PeriodId
JOIN src.PoUpdateLine AS l ON l.BatchId=r.ActiveBatchId
WHERE r.SourceCode='PO_UPDATED' AND r.ScopeCode='FINANCE_SHARED'
GROUP BY p.PeriodCode,r.ActiveBatchId,
         CASE WHEN UPPER(l.SourceCodeText)='AGBS' THEN '1000'
              WHEN UPPER(l.SourceCodeText)='CSS' THEN '6000' ELSE 'UNCLASSIFIED' END
ORDER BY p.PeriodCode,SiteGroup;

PRINT '10 BATCH / JOB STATE COUNTS';
SELECT SourceCode,Status,Kind,COUNT_BIG(*) AS BatchCount
FROM ingest.ImportBatch WHERE SourceCode IN ('PO_UPDATED','NK_1000','NK_6000')
GROUP BY SourceCode,Status,Kind ORDER BY SourceCode,Status,Kind;
SELECT j.Status,COUNT_BIG(*) AS JobCount
FROM ops.ProcessingJob AS j GROUP BY j.Status ORDER BY j.Status;
SELECT COUNT_BIG(*) AS AuditEventCount FROM ops.AuditEvent;

SELECT 'R1_04_C4_3A_PREFLIGHT_COMPLETED' AS Result;
