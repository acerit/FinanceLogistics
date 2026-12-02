# R1.04.C4.3.A - Release Storage (M1 TEST only)

Baseline: 6ef6febbfb477b170024e1093b5c2cbde87bd3e1.
Validated with SQL Server 2019 LocalDB, compatibility 150, SQL_Latin1_General_CP1_CI_AS.

Use the seven SQL scripts only against FinanceLogistics_Dev_M1_Test, with API/Worker and other writers stopped. These scripts are not a production deployment migration.

Sequence on a fresh reviewed TEST baseline: preflight; DBCC; existing-data digest; COPY_ONLY CHECKSUM backup and VERIFYONLY; recheck preflight and digest; apply migration once; run schema checks with sqlcmd -E -b -x -w 65535 -y 0 -i; compare old-data digests and run DBCC. Backup_TEST_ONLY.sql is a template: resolve $(BackupPath) to a unique validated absolute path, escape SQL single quotes, then run the resolved copy with -x. Use the verified V2 runner for the original baseline, not after the schema has been applied. Keep all evidence and backups outside Git. Do not reapply on a migrated database. Rollback_EMPTY_TEST_ONLY.sql is an emergency review-only option with all three tables empty; no automatic restore.

Recovery: V1 backup argument issue fixed in V2; Msg 1934 during fixture INSERT fixed by adding the seven SET options at the top of the executed test. The test in this folder is that recovery test (line endings normalized to LF), not the initial failing version. DDL is unchanged. 29/29 schema checks passed, existing table content digest matched, and DBCC runner completed. Test fixtures were rolled back. Identity/rowversion counters can advance; digest does not cover those counters or file storage. Backup VERIFYONLY is not a restore rehearsal.

The three append-only tables and context constraints protect structural integrity. Trusted application authorization, actual typed content reconciliation, preview provenance, control totals, release version sequencing, atomic publication, stale Logistics confirmation/reporting guards, legacy bootstrap, and SQL permission enforcement still need integration and tests. Keep Handoff disabled. No historical release backfill was performed.
