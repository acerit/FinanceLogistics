# FinanceLogistics — Project Master Context

Project: **Mitigate Tax and Customs Risk**  
Baseline date: **2026-12-17** (Vietnam)  
Purpose: compact handoff for developers and future ChatGPT chats. This document is not a substitute for the current source code, database metadata, approved business specifications or deployment evidence.

Status vocabulary: **CONFIRMED** = user-confirmed or supplied evidence; **DECIDED** = agreed business/technical direction, implementation not necessarily tested; **PROPOSED** = not yet approved; **PENDING** = outstanding; **UNKNOWN** = insufficient evidence. Historical decisions must not override newer verified evidence.

## 1. Business purpose and scope

- Reduce tax/customs risk by integrating Finance and Logistics data, controlling monthly submissions, improving accuracy and traceability, and reconciling PO, receipt, invoice, payment and customs information.
- DECIDED: 16 recurring inputs (7 Finance + 9 Logistics); Product Line Master is reference data. Verify actual catalog codes in the current repository/database.
- Finance: PO_IMPORT (formerly PO_UPDATED), PO_EXPORT, AP_REPORT, SUPPLIER_PAYMENT_REGISTER, PAYMENT_VND, PAYMENT_USD, RECEIPT_APPLICATION.
- Logistics 1000: NK_1000, XK_1000, OTHER_IMPORT_1000, OTHER_EXPORT_1000, PIN_TEST_1000. Logistics 6000: NK_6000, XK_6000, OTHER_IMPORT_6000, OTHER_EXPORT_6000.
- Planned outputs: PO_IMPORT Report / PO_RECEIPT (first priority), PIN_TEST, OTHER-XUẤT, OTHER-NHẬP, Xuất khẩu SITE 1000, Xuất khẩu SITE 6000. Confirm actual names and codes before implementation.
- Historical schedule: 111 MD baseline; development target 2027-02-17 and release target 2027-03-30. Current re-estimate not verified.

## 2. Repository and runtime baseline

| Item | Last known value / evidence |
|---|---|
| Active DEV repository | `D:\Acer_Project\FinanceLogistics_M1_01_DEV` (CONFIRMED) |
| Branch | `feature/m1-01-coverage` (CONFIRMED at last user check) |
| Last observed DEV commit | `503e9e70a8c133afa0d4c628704608c843dbf457` (working tree clean at that check; refresh before work) |
| Old repository — do not use as development baseline | `D:\Acer_Project\FinanceLogistics_DEV`, `feature/react-frontend` |
| Application stack | ASP.NET Core / .NET 10, React, SQL Server, background Worker; confirm current dependencies in source |
| DEV protocol | HTTPS (CONFIRMED) |
| DEV SQL | Historical config: `(localdb)\MSSQLLocalDB`, `FinanceLogistics_Dev_M1_Portal_Test`; verify active configuration |
| UAT server | `VNSGNWAPP1`, Windows Server 2019 / IIS 10 |
| UAT protocol | HTTP for temporary internal testing (CONFIRMED); exact live binding and URL UNKNOWN; 8089 was intended for initial UAT |
| UAT database | `VNSGNWAPP1\SQLSERVER` / `FinanceLogistics_UAT` (CONFIRMED via SSMS) |
| SQL runtime identities | `finlog_uat_api`, `finlog_uat_worker`; historical local Shared Memory connection checks PASS 2/2 |
| Server deployed version | User reports stable; exact deployed commit/artifact hash UNKNOWN |
| IIS site/app pool, Worker, storage, private config | Verify read-only effective settings before deployment; do not infer from old runbooks |
| File handling | Downloads on C: for patch/test files; DEV source/storage on D: |

## 3. Identity and permissions

- Current direction: LDAP, future SAML SSO. Actual active UAT authentication configuration still needs verification. Never submit real AD passwords to HTTP UAT; use an approved HTTPS/authentication route for real-user login and sensitive data.
- Register existing Windows identities with `whoami`, `whoami /upn`, `whoami /user` as onboarding inputs; corroborate identity and approval from trusted internal sources. No AD account or SQL login per end user.
- Verified UAT schema: `sec.AppUser` (unique WindowsSid, Upn, DisplayName, IsActive; no separate Email), `sec.DirectoryAccount` (unique DirectoryKey + SAM), `sec.LoginAlias`, `sec.UserRole`, `sec.UserSite`, `sec.IdentityAudit`, `sec.AuthSession`, `sec.ExternalIdentity`, `sec.SamlLoginRequest`, `sec.SamlReplayProof`, `sec.LocalTestCredential`.
- Roles SYSTEM_ADMIN, FINANCE, LOGISTICS and active sites 1000/6000 verified. Existing active admin verified, UserId 1, DirectoryKey CORPORATE. Additional admin/user onboarding outcome not yet confirmed.
- Existing `database/003_provision_user_TEMPLATE.sql` supports all three roles; it uses `@GrantedBySid` for an existing authorized admin, and creates site rows only for LOGISTICS. Use reviewed preview/checks and transaction for provisioning. Do not change auth schema or create local test credentials to bypass real authentication.
- DECIDED: IT Admin full application permissions subject to audit and environment feature restrictions; Finance business scope both sites; Logistics strictly isolated by site at backend, downloads, data and metadata. Verify actual authorization implementation.
- Future SAML should link verified external identities to existing UserId, retaining business history; migration implementation not yet verified.

## 4. Business workflow and controls

- Finance uploads/validates/reviews/releases PO_IMPORT and PO_EXPORT independently for each monthly period. Same minimal English UI: Total rows, Site 1000, Site 6000.
- PO_IMPORT partition: AGBS -> 1000, CSS -> 6000. PO_EXPORT historical rule: fourth character of Sales Order No. V -> 1000, otherwise -> 6000; invalid/missing/short values require explicit validation.
- Logistics downloads the released workbook for its own period/site, completes logistics fields, uploads/validates/reviews/confirms; Finance reviews/approves; IT generates final reports.
- Controlled PO revisions: reason required; previous release stays active until new release; only affected site invalidated; stale workbook blocked at confirm. No automatic merge without verified stable business key.
- Monthly deadline decisions: day 3 reminder, day 5 Finance deadline, five additional working days for all inputs; business calendar excludes weekends/holidays; escalation to Line 1. Lock/reopen via authorized ticket, explicit No Data Confirmation. Implementation/acceptance still to verify.
- PO release email summary: row counts and USD/VND amounts separately. Actual implementation status not confirmed.
- Historical date policies: Finance SELECTED_MONTH; NK Transaction Date; XK Created Date; OTHER_IMPORT Receipt Date; OTHER_EXPORT mandatory Invoice Date; PIN_TEST AS_OF_SNAPSHOT. Distinguish ingestion period from report matching period (e.g., payment may occur later).

## 5. Current development priority — PO_IMPORT REPORT

CONFIRMED: Server version is reported stable; source development continues in the active DEV repo. Full data-submission UAT, actual account provisioning results, and completeness of a specific report period are not confirmed.

PROPOSED architecture (await business/design approval): SQL-first report generation with a version-controlled stored procedure, reuse existing report infrastructure where suitable, ASP.NET Core API for authorization/parameters/data access, React for review/filter, and Excel export from the same reconciled result. Do not create new tables or a separate reporting platform before checking existing `rpt` schema and code.

PENDING before coding:
- Latest approved report template/column order, data types, formulas, matching keys, cardinality/grain, payment date window, currency/rounding, NULL/no-data and exception rules.
- Verify source tables, active batch/approval/version selection and existing report entities/procedures. Inspect `rpt.PoReceiptRow` and other historical report components if present; do not assume they exist in current DB.
- Decide report snapshot/reproducibility approach based on existing schema and business need. At minimum pin source batch/version for comparable preview and export, or explicitly label a live result as such.
- Reconcile row counts and amounts per currency/site; avoid one-to-many join multiplication and arbitrary match selection. Do not silently drop unmatched/ambiguous rows or coerce missing values into zero.
- Historical formulas/rules to re-confirm with the user: Original Amount = ReceiptQuantity * PoUnitPrice; VND Convert = BookingRate * OriginalAmount; PartNo = first 12 chars of LineDescription; preserve negative values and invoice leading zeros; BANK priority over OFFSET and first-payment tie-break; Vendor Country, EEC/COC payment dates, HSNL warnings, Product Line, VAT formatting, RMN pending. These are not a final report specification.
- Old report design mentioned 59 columns; final number/order is UNKNOWN until latest approved output is supplied.
- Proposed development order: report spec -> read-only SQL matching/reconciliation -> stored procedure and tests on DEV -> API -> React/Excel -> regression/UAT -> controlled deployment.

## 6. Deployment invariants

- DEV HTTPS and UAT HTTP differ by environment configuration; do not manually toggle source or disable security checks just to publish.
- Preserve dedicated IIS bindings, App Pool identity, Worker, private config, FileStorage and database records unless a reviewed release explicitly requires a change.
- Never restart shared IIS/SQL, alter shared TLS/trust settings or affect E-Leave/other systems without explicit impact assessment and approval. If isolation is uncertain, stop before change.
- Before release: record actual Git commit, clean status, build/test results, artifact hashes, target environment, required DB migration, backup/rollback, server config compatibility; verify deployed version and smoke tests. Schema rollback is separate from code rollback.
- Do not store passwords, connection-string secrets, keys, employee SID/UPN records, raw financial files or sensitive logs in this document or Git. Use approved internal storage and sanitized examples.

## 7. Current state and next handoff

| Work item | Status |
|---|---|
| DEV repository identity | CONFIRMED at last check |
| Server deployment | Stable per user; exact build and effective configuration UNKNOWN |
| Upload workflow | Developed/deployed per project history; complete source-by-source UAT PENDING verification |
| Additional admin and end-user provisioning | PENDING confirmation of execution and safe login tests |
| PO_IMPORT Report design | PROPOSED; waiting for user to approve approach and provide report mapping |
| PO_IMPORT Report implementation | PENDING assessment of existing code/schema and approved mapping |
| Project continuity | This initial handoff draft; user to review and store in active repository |

## 8. Maintenance rule (lightweight)

After each meaningful milestone or deployment, update only the relevant section and add a short dated entry below: commit, change, evidence/test, remaining issue, next action. Do not repeat the full chat. Before any new chat, give the latest file and relevant source/report specification; ask the assistant to distinguish evidence from assumptions and not repeat completed steps. If code or runtime evidence conflicts with this file, flag the conflict and verify the newer evidence before modifying the system.

### Change log
- 2026-12-17 — Initial draft from supplied project context. Active repo/commit, UAT SQL identity schema and existing admin verified from user output. Server stable per user; deployed commit, active auth, onboarding and complete UAT not independently verified. Report architecture remains proposed, pending approved report columns/formulas.
