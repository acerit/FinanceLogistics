using FinanceLogistics.Application.LogisticsNk;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using FinanceLogistics.Application.Imports;

using FinanceLogistics.Infrastructure.Imports;
namespace FinanceLogistics.Infrastructure.LogisticsNk;

public sealed partial class SqlNkImportService(PoDatabase database, LocalPoFileStorage files, NkSourceProfile definition, INkWorkbookVerifier? workbookVerifier = null) : INkSourceImportService
{
    private bool Supports(string json) => NkSourcePolicy.Supports(definition, json);
    internal const string RequirementSql = """
        SELECT r.*,p.Status AS PeriodStatus,p.StartDate,p.EndDateExclusive
        FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
        WHERE r.RequirementId=@id AND r.SourceCode=@source AND r.ScopeCode=@scope;
        """;
    internal async Task<Dictionary<string, object?>> RequirementAsync(SqlConnection c, long id, CancellationToken ct)
    {
        await using var cmd = c.Command(RequirementSql, null, ("@id", id), ("@source", definition.SourceCode), ("@scope", definition.ScopeCode));
        return (await cmd.RowsAsync(ct)).SingleOrDefault()
            ?? throw new PoImportFault(404, "NK_REQUIREMENT_NOT_FOUND", "Không có yêu cầu nộp nguồn nhập khẩu này.");
    }
    // All user mutations take locks in this order: period -> requirement -> existing batch.
    internal async Task<Dictionary<string, object?>> LockRequirementAsync(SqlConnection c, SqlTransaction tx,
        long id, int periodId, CancellationToken ct)
    {
        await using (var period = c.Command("SELECT PeriodId FROM cfg.ReportingPeriod WITH(UPDLOCK,HOLDLOCK) WHERE PeriodId=@period;",
            tx, ("@period", periodId)))
            await period.ExecuteScalarAsync(ct);
        await using var cmd = c.Command("""
            SELECT r.*,p.Status AS PeriodStatus,p.StartDate,p.EndDateExclusive
            FROM ingest.SubmissionRequirement r WITH(UPDLOCK,HOLDLOCK)
            JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
            WHERE r.RequirementId=@id AND r.PeriodId=@period
            AND r.SourceCode=@source AND r.ScopeCode=@scope;
            """, tx, ("@id", id), ("@period", periodId), ("@source", definition.SourceCode), ("@scope", definition.ScopeCode));
        return (await cmd.RowsAsync(ct)).SingleOrDefault()
            ?? throw new PoImportFault(409, "REQUIREMENT_CHANGED", "Yêu cầu nộp đã thay đổi; tải lại trang.");
    }

    public async Task<IReadOnlyList<PoTemplateDto>> TemplatesAsync(CancellationToken ct)
    {
        await using var c = await database.OpenAsync(ct);
        await using var cmd = c.Command("""
            SELECT TemplateVersionId,VersionNo,DefinitionJson FROM cfg.TemplateVersion
            WHERE SourceCode=@source AND Status='APPROVED' ORDER BY VersionNo DESC;
            """, null, ("@source", definition.SourceCode), ("@scope", definition.ScopeCode));
        return (await cmd.RowsAsync(ct)).Where(x => Supports(x.Text("DefinitionJson")))
            .Select(x => new PoTemplateDto(PoProfile.Id(x.Long("TemplateVersionId")), x.Int("VersionNo"),
                PoProfile.ProfileCode(x.Text("DefinitionJson")),
                NkSourcePolicy.TemplateProfile(definition.SourceCode, x.Text("DefinitionJson")).Headers)).ToArray();
    }

    public async Task<UploadPoResult> UploadAsync(UploadPoCommand command, Stream content, CancellationToken ct)
    {
        if (command.RequirementId <= 0 || command.TemplateVersionId <= 0 || command.ClientUploadId == Guid.Empty)
            throw new PoImportFault(400, "INVALID_UPLOAD", "Thiếu yêu cầu nộp, phiên bản mẫu hoặc mã lần gửi.");
        var originalName = Path.GetFileName(command.OriginalName.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(originalName) || originalName.Length > 260 || originalName.Any(char.IsControl))
            throw new PoImportFault(400, "INVALID_FILE_NAME", "Tên file không hợp lệ hoặc dài hơn 260 ký tự.");
        var extension = Path.GetExtension(originalName).ToLowerInvariant();
        if (extension != ".xlsx") throw new PoImportFault(400,"PROFILE_REQUIRES_XLSX","Hai mẫu NK chỉ nhận XLSX nguyên bản đã kiểm tra.");
        var media="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
        await using var c = await database.OpenAsync(ct);
        await NkControlledBinding.SetupAsync(c,ct);
        await NkSourceSql.RequireSourceAsync(c, null, command.ActorId, definition.SourceCode, ct);
        var initial = await RequirementAsync(c, command.RequirementId, ct);
        var limits = PoProfile.Limits(initial.Text("PolicySnapshotJson"));
        var stored = await files.SaveAsync(content, originalName, limits.Bytes, ct);
        var commitAttempted = false;
        try
        {
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var req = await LockRequirementAsync(c, tx, command.RequirementId, initial.Int("PeriodId"), ct);
            await NkSourceSql.RequireSourceAsync(c, tx, command.ActorId, definition.SourceCode, ct);
            await using var templateCmd = c.Command("""
                SELECT Status,DefinitionJson FROM cfg.TemplateVersion WITH(HOLDLOCK)
                WHERE TemplateVersionId=@template AND SourceCode=@source;
                """, tx, ("@template", command.TemplateVersionId), ("@source", definition.SourceCode), ("@scope", definition.ScopeCode));
            var template = (await templateCmd.RowsAsync(ct)).SingleOrDefault();
            if (template is null || !Supports(template.Text("DefinitionJson")))
                throw new PoImportFault(409, "TEMPLATE_UNSUPPORTED", "Mẫu chưa được bộ đọc nhập khẩu hiện tại hỗ trợ.");
            var selectedProfile = NkSourcePolicy.TemplateProfile(definition.SourceCode, template.Text("DefinitionJson"));
            var profile = selectedProfile.Code;
            if(!selectedProfile.IsR1Layout || workbookVerifier is null)
                throw new PoImportFault(409,"NK_HANDOFF_REQUIRED","Download the current Finance release workbook. Legacy uploads are not accepted.");
            await using var storedStream=await files.OpenReadAsync(stored.StorageKey,ct);
            var bytes=await NkControlledBinding.ReadBytesAsync(storedStream,ct);
            var verifiedRelease=NkControlledBinding.VerifyUpload(bytes,stored.Sha256,req.Int("PeriodId"),selectedProfile,workbookVerifier);
            // Close before idempotency cleanup (Windows does not delete an open file).
            await storedStream.DisposeAsync();
            var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(PoProfile.Serialize(new {
                hash = Convert.ToHexString(stored.Sha256), command.TemplateVersionId, command.ActorId,
                originalName, profile
            })));
            await using (var previous = c.Command("""
                SELECT BatchId,VersionNo,Status,UploadFingerprint FROM ingest.ImportBatch
                WHERE RequirementId=@id AND ClientUploadId=@client;
                """, tx, ("@id", command.RequirementId), ("@client", command.ClientUploadId)))
            {
                var match = (await previous.RowsAsync(ct)).SingleOrDefault();
                if (match is not null)
                {
                    if (match["UploadFingerprint"] is not byte[] old || !CryptographicOperations.FixedTimeEquals(old, fingerprint))
                        throw new PoImportFault(409, "UPLOAD_KEY_REUSED", "Mã lần gửi đã được dùng cho nội dung khác. Chọn lại file để tạo lần gửi mới.");
                    // An upload retry reports the existing batch; it never activates that batch.
                    await tx.RollbackAsync(ct);
                    files.DeleteUnusedCandidate(stored.StorageKey);
                    return new(PoProfile.Id(match.Long("BatchId")), match.Int("VersionNo"), match.Text("Status"), true);
                }
            }
            if (req.Text("PeriodStatus") != "OPEN")
                throw new PoImportFault(409, "PERIOD_NOT_OPEN", "Kỳ không còn mở để nộp file.");
            if (template.Text("Status") != "APPROVED")
                throw new PoImportFault(409, "TEMPLATE_NOT_APPROVED", "Mẫu chưa được duyệt hoặc đã ngừng dùng.");
            limits = PoProfile.Limits(req.Text("PolicySnapshotJson"));
            if (stored.SizeBytes > limits.Bytes) throw new PoImportFault(413, "FILE_TOO_LARGE", "Dung lượng vượt chính sách kỳ.");
            var policy = NkSourcePolicy.Resolve(req.Text("PolicySnapshotJson"), DateOnly.FromDateTime(req.Date("StartDate")), DateOnly.FromDateTime(req.Date("EndDateExclusive")), selectedProfile);
            await NkControlledBinding.RequireCurrentAsync(c,tx,verifiedRelease.Identity,req.Int("PeriodId"),selectedProfile,ct);
            var options = PoProfile.Serialize(new { verifiedRelease, profile, sourceCode=definition.SourceCode, scopeCode=definition.ScopeCode, coverageProperty=definition.CoverageProperty, dateTextCentury=2000, periodMode=policy.PeriodMode, maxRows=limits.Rows,
                startDate=policy.Start.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
                endDateExclusive=policy.EndExclusive.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
                allowCachedAmountFormulas=policy.AllowCachedAmountFormulas,
                formulaPolicy=selectedProfile.FormulaPolicy, cacheFreshnessVerified=false,
                eecBlankSeverity=policy.EecBlankSeverity,
                templateDefinition=JsonSerializer.Deserialize<JsonElement>(template.Text("DefinitionJson")) });
            await using var insert = c.Command("""
                INSERT ingest.StoredFile(StorageKey,OriginalName,MediaType,SizeBytes,Sha256,Purpose,CreatedByUserId)
                VALUES(@storage,@name,@media,@size,@hash,'INPUT',@actor);
                DECLARE @file bigint=CONVERT(bigint,SCOPE_IDENTITY());
                DECLARE @version int=(SELECT ISNULL(MAX(VersionNo),0)+1 FROM ingest.ImportBatch WHERE RequirementId=@requirement);
                INSERT ingest.ImportBatch(RequirementId,SourceCode,TemplateVersionId,FileId,VersionNo,Kind,Status,
                    IngestionMode,ParsingOptionsJson,UploadedByUserId,ClientUploadId,UploadFingerprint)
                VALUES(@requirement,@source,@template,@file,@version,'DATA','RECEIVED','SNAPSHOT',@options,@actor,@client,@fingerprint);
                DECLARE @batch bigint=CONVERT(bigint,SCOPE_IDENTITY());
                INSERT ops.ProcessingJob(JobType,IdempotencyKey,PayloadJson,Status,AvailableAtUtc)
                VALUES('NK_VALIDATE',CONCAT('nk-validate:',@batch),CONCAT('{"batchId":"',@batch,'"}'),'QUEUED',SYSUTCDATETIME());
                SELECT @batch AS BatchId,@version AS VersionNo;
                """, tx, ("@storage", stored.StorageKey), ("@name", originalName), ("@media", media),
                ("@size", stored.SizeBytes), ("@hash", stored.Sha256), ("@actor", command.ActorId),
                ("@requirement", command.RequirementId), ("@template", command.TemplateVersionId),
                ("@options", options), ("@client", command.ClientUploadId), ("@fingerprint", fingerprint), ("@source", definition.SourceCode), ("@scope", definition.ScopeCode));
            var added = (await insert.RowsAsync(ct)).Single();
            var id = added.Long("BatchId");
            await PoSql.AuditAsync(c, tx, command.ActorId, "NK_UPLOADED", id, command.CorrelationId, null,
                new { requirementId = PoProfile.Id(command.RequirementId), versionNo = added.Int("VersionNo"),
                    fileHash = Convert.ToHexString(stored.Sha256), late = req["DueAtUtc"] is DateTime due && DateTime.UtcNow > due }, ct);
            commitAttempted = true;
            await tx.CommitAsync(ct);
            return new(PoProfile.Id(id), added.Int("VersionNo"), "RECEIVED", false);
        }
        catch
        {
            // SQL commit may have succeeded despite a lost response: never delete its possible source.
            // The guide includes reconciliation of unreferenced files after storage/SQL failures.
            if (!commitAttempted) files.DeleteUnusedCandidate(stored.StorageKey);
            throw;
        }
    }
}
