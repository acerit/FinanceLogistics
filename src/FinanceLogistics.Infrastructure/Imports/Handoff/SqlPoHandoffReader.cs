using System.Data;
using System.Globalization;
using System.Text.Json;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Domain.Imports;
using Microsoft.Data.SqlClient;

namespace FinanceLogistics.Infrastructure.Imports.Handoff;

public sealed record PoHandoffBatchFacts(int PeriodId, DateOnly Start, DateOnly EndExclusive,
    string PeriodStatus, long? RequirementId, long? ActiveBatchId, long? MatchedBatchId,
    string BatchStatus, string Kind, string IngestionMode, int TotalRows, int ErrorCount,
    int PersistedErrors, bool HasCommitTimestamp, string TemplateStatus, string TemplateDefinition,
    string FrozenOptions, string RequirementPolicy);

// Internal snapshot of the full PO batch, not an authorized or business-approved handoff.
// Do not serialize this to Logistics clients. The caller must establish site authorization,
// approved import eligibility and version reconciliation before publishing a workbook.
public sealed record PoHandoffReadSnapshot(int PeriodId, long RequirementId, long SourceBatchId,
    DateOnly Start, IReadOnlyList<PoUpdateLine> Rows);

public static class PoHandoffReadPolicy
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static PoImportFault Conflict(string code) => new(409, code, "PO handoff source is not eligible: " + code);

    public static void Validate(PoHandoffBatchFacts f)
    {
        if (f.PeriodId <= 0 || f.Start.Day != 1 || f.Start == new DateOnly(9999,12,1) || f.EndExclusive != f.Start.AddMonths(1))
            throw Conflict("HANDOFF_PERIOD_INVALID");
        if (f.PeriodStatus != "OPEN") throw Conflict("HANDOFF_PERIOD_NOT_OPEN");
        if (f.RequirementId is null || f.ActiveBatchId is null) throw Conflict("HANDOFF_PO_NOT_CONFIRMED");
        if (f.MatchedBatchId != f.ActiveBatchId || f.BatchStatus != "COMMITTED" || f.Kind != "DATA" ||
            f.IngestionMode != "SNAPSHOT" || !f.HasCommitTimestamp || f.ErrorCount != 0 || f.PersistedErrors != 0)
            throw Conflict("HANDOFF_PO_BATCH_INVALID");
        ValidateMonthly(f);
    }

    // Shared monthly profile/policy contract; caller must first validate batch lifecycle and context.
    internal static void ValidateMonthly(PoHandoffBatchFacts f)
    {
        try
        {
            using var options = JsonDocument.Parse(f.FrozenOptions);
            var root = options.RootElement;
            if (root.GetProperty("profile").GetString() != PoProfile.FinanceProductLineCode)
                throw Conflict("HANDOFF_PO_PROFILE_REQUIRED");
            if (f.TemplateStatus != "APPROVED" || PoProfile.ProfileCode(f.TemplateDefinition) != PoProfile.FinanceProductLineCode ||
                PoProfile.ProfileCode(root.GetProperty("templateDefinition").GetRawText()) != PoProfile.FinanceProductLineCode)
                throw Conflict("HANDOFF_PO_TEMPLATE_INVALID");
            if (root.GetProperty("periodMode").GetString() != PoProfile.SelectedMonth ||
                root.GetProperty("startDate").GetString() != f.Start.ToString("yyyy-MM-dd", Inv) ||
                root.GetProperty("endDateExclusive").GetString() != f.EndExclusive.ToString("yyyy-MM-dd", Inv) ||
                PoProfile.PeriodMode(PoProfile.FinanceProductLineCode, f.RequirementPolicy) != PoProfile.SelectedMonth)
                throw Conflict("HANDOFF_PO_POLICY_INVALID");
            var max = root.GetProperty("maxRows").GetInt32();
            var currentLimits = PoProfile.Limits(f.RequirementPolicy);
            if (max < 1 || max > PoProfile.MaxRows || f.TotalRows < 1 || f.TotalRows > max || f.TotalRows > currentLimits.Rows)
                throw Conflict("HANDOFF_PO_ROW_COUNT_INVALID");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException ||
            e is PoImportFault fault && !fault.Code.StartsWith("HANDOFF_",StringComparison.Ordinal))
        { throw Conflict("HANDOFF_PO_POLICY_INVALID"); }
    }

    public static void ValidateRows(PoHandoffBatchFacts f, IReadOnlyList<PoUpdateLine> rows)
    {
        if (rows.Count != f.TotalRows) throw Conflict("HANDOFF_PO_TYPED_COUNT_MISMATCH");
        foreach (var row in rows)
        {
            if (row.BatchId != f.ActiveBatchId || row.SourceCode != "PO_UPDATED" || row.TransactionDate is not DateOnly day ||
                day < f.Start || day >= f.EndExclusive) throw Conflict("HANDOFF_PO_ROW_OUTSIDE_BATCH_OR_MONTH");
            if (!string.Equals(row.SourceCodeText,"AGBS",StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(row.SourceCodeText,"CSS",StringComparison.OrdinalIgnoreCase))
                throw Conflict("HANDOFF_PO_UNKNOWN_SITE");
        }
    }

    // SQL CONVERT(varchar(60), decimal) provides exact fixed-point digits. TryParse alone can round.
    // Compare the canonical SQL representation with the resulting C# decimal before using the value.
    public static decimal? ExactDecimal(string? sqlText)
    {
        if (sqlText is null) return null;
        var canonical = sqlText.Contains('.') ? sqlText.TrimEnd('0').TrimEnd('.') : sqlText;
        if (canonical == "-0") canonical = "0";
        if (!decimal.TryParse(sqlText, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, Inv, out var value) ||
            value.ToString("0.############################", Inv) != canonical)
            throw Conflict("HANDOFF_PO_DECIMAL_NOT_EXACT");
        return value;
    }
}

public sealed class SqlPoHandoffReader(PoDatabase database)
{
    // SELECT only. Serializable keeps the requirement pointer and rows consistent during the read.
    // SourceBatchId identifies the snapshot; it can become stale after the transaction ends.
    public async Task<PoHandoffReadSnapshot> ReadAsync(int periodId, CancellationToken ct = default)
    {
        await using var c = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using var meta = c.Command("""
            SELECT p.PeriodId,p.StartDate,p.EndDateExclusive,p.Status AS PeriodStatus,
                   r.RequirementId,r.ActiveBatchId,r.PolicySnapshotJson,
                   b.BatchId AS MatchedBatchId,b.Status AS BatchStatus,b.Kind,b.IngestionMode,
                   b.TotalRows,b.ErrorCount,b.CommittedAtUtc,b.ParsingOptionsJson,
                   t.Status AS TemplateStatus,t.DefinitionJson,
                   (SELECT COUNT(*) FROM ingest.ImportIssue i WHERE i.BatchId=b.BatchId AND i.Severity='ERROR') AS PersistedErrors
            FROM cfg.ReportingPeriod p
            LEFT JOIN ingest.SubmissionRequirement r ON r.PeriodId=p.PeriodId AND r.SourceCode='PO_UPDATED' AND r.ScopeCode='FINANCE_SHARED'
            LEFT JOIN ingest.ImportBatch b ON b.BatchId=r.ActiveBatchId AND b.RequirementId=r.RequirementId AND b.SourceCode='PO_UPDATED'
            LEFT JOIN cfg.TemplateVersion t ON t.TemplateVersionId=b.TemplateVersionId AND t.SourceCode='PO_UPDATED'
            WHERE p.PeriodId=@period;
            """, tx, ("@period",periodId));
        var m=(await meta.RowsAsync(ct)).SingleOrDefault() ?? throw new PoImportFault(404,"HANDOFF_PERIOD_NOT_FOUND","Reporting period not found.");
        var f=new PoHandoffBatchFacts(periodId,DateOnly.FromDateTime(m.Date("StartDate")),DateOnly.FromDateTime(m.Date("EndDateExclusive")),m.Text("PeriodStatus"),
            m["RequirementId"] as long?,m["ActiveBatchId"] as long?,m["MatchedBatchId"] as long?,m.Text("BatchStatus"),m.Text("Kind"),m.Text("IngestionMode"),
            m.Int("TotalRows"),m.Int("ErrorCount"),m.Int("PersistedErrors"),m["CommittedAtUtc"] is DateTime,m.Text("TemplateStatus"),m.Text("DefinitionJson"),m.Text("ParsingOptionsJson"),m.Text("PolicySnapshotJson"));
        PoHandoffReadPolicy.Validate(f);
        var rows = await ReadRowsAsync(c,tx,f.ActiveBatchId!.Value,ct);
        PoHandoffReadPolicy.ValidateRows(f,rows);
        await tx.CommitAsync(ct);
        return new(periodId,f.RequirementId!.Value,f.ActiveBatchId!.Value,f.Start,rows);
    }

    // Shared exact SQL decimal/typed-field mapping; caller owns validation and transaction.
    internal static async Task<IReadOnlyList<PoUpdateLine>> ReadRowsAsync(SqlConnection c, SqlTransaction tx, long batchId, CancellationToken ct)
    {
        await using var read=c.Command("""
            SELECT TOP (@limit) SourceLineId,BatchId,RawRowId,SourceCode,SourceCodeText,ReceiptNumber,TransactionDate,PoNumber,
                   CONVERT(varchar(60),ReceiptQuantity) AS ReceiptQuantity,CONVERT(varchar(60),PoUnitPrice) AS PoUnitPrice,
                   PoLineReference,PoCurrency,PoRateDate,CONVERT(varchar(60),PoRate) AS PoRate,
                   CONVERT(varchar(60),ReceiptRate) AS ReceiptRate,ReceiptRateDate,
                   CONVERT(varchar(60),PurchaseFunctionalAmount) AS PurchaseFunctionalAmount,InvoiceNumber,
                   CONVERT(varchar(60),InvoiceFunctionalAmount) AS InvoiceFunctionalAmount,CONVERT(varchar(60),InvoiceAmount) AS InvoiceAmount,
                   LineDescription,ProductLine
            FROM src.PoUpdateLine WHERE BatchId=@batch ORDER BY SourceLineId;
            """,tx,("@limit",PoProfile.MaxRows+1),("@batch",batchId));
        var data=await read.RowsAsync(ct);
        DateOnly? Date(Dictionary<string,object?> row,string key) => row[key] is DateTime d ? DateOnly.FromDateTime(d) : null;
        decimal? Number(Dictionary<string,object?> row,string key) => PoHandoffReadPolicy.ExactDecimal(row.Maybe(key));
        var rows=data.Select(r=>new PoUpdateLine {
            SourceLineId=r.Long("SourceLineId"),BatchId=r.Long("BatchId"),RawRowId=r.Long("RawRowId"),SourceCode=r.Text("SourceCode"),
            SourceCodeText=r.Maybe("SourceCodeText"),ReceiptNumber=r.Maybe("ReceiptNumber"),TransactionDate=Date(r,"TransactionDate"),PoNumber=r.Maybe("PoNumber"),
            ReceiptQuantity=Number(r,"ReceiptQuantity"),PoUnitPrice=Number(r,"PoUnitPrice"),PoLineReference=r.Maybe("PoLineReference"),PoCurrency=r.Maybe("PoCurrency"),
            PoRateDate=Date(r,"PoRateDate"),PoRate=Number(r,"PoRate"),ReceiptRate=Number(r,"ReceiptRate"),ReceiptRateDate=Date(r,"ReceiptRateDate"),
            PurchaseFunctionalAmount=Number(r,"PurchaseFunctionalAmount"),InvoiceNumber=r.Maybe("InvoiceNumber"),InvoiceFunctionalAmount=Number(r,"InvoiceFunctionalAmount"),
            InvoiceAmount=Number(r,"InvoiceAmount"),LineDescription=r.Maybe("LineDescription"),ProductLine=r.Maybe("ProductLine")
        }).ToList();
        return rows.AsReadOnly();
    }

}
