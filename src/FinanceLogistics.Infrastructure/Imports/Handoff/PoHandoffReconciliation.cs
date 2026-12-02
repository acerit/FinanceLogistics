using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FinanceLogistics.Domain.Imports;
using FinanceLogistics.Infrastructure.LogisticsNk;

namespace FinanceLogistics.Infrastructure.Imports.Handoff;

// Internal, immutable normalized content. Not a release token, approval, or API DTO.
public sealed class PoSiteContent
{
    internal PoSiteContent(long periodId, DateOnly start, string site, string profile, string fingerprint, string[] sortedKeys)
    {
        PeriodId = periodId; Start = start; SiteCode = site; Profile = profile;
        Fingerprint = fingerprint; Keys = Array.AsReadOnly(sortedKeys);
    }
    public long PeriodId { get; }
    public DateOnly Start { get; }
    public string SiteCode { get; }
    public string Profile { get; }
    public string Fingerprint { get; }
    public int RowCount => Keys.Count;
    internal IReadOnlyList<string> Keys { get; }
}

public sealed record PoSiteDifference(int MatchedRows, int MissingRows, int ExtraRows)
{
    public bool Equal => MissingRows == 0 && ExtraRows == 0;
}

// Pure comparison only. Caller must authorize and validate the PO batch, freeze release identity,
// and perform the final stale check in the same transaction as confirmation.
public static class PoHandoffReconciliation
{
    public const string FingerprintVersion = "FINLOG-PO-HANDOFF-CONTENT-V1";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] Names = PoProfile.PropertiesFor(PoProfile.FinanceProductLineCode);
    private static readonly System.Reflection.PropertyInfo[] Fields = Names.Select(n =>
        typeof(PoUpdateLine).GetProperty(n) ?? throw new InvalidOperationException("Missing PO field: " + n)).ToArray();

    public static IReadOnlyList<PoSiteContent> FromFinance(long periodId, DateOnly start, long batchId,
        IReadOnlyList<PoUpdateLine> rows, CancellationToken ct = default)
    {
        CheckContext(periodId, start);
        ArgumentNullException.ThrowIfNull(rows);
        if (batchId <= 0 || rows.Count < 1 || rows.Count > PoProfile.MaxRows)
            throw new InvalidDataException("Invalid PO batch or row count.");
        var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal) { ["1000"] = [], ["6000"] = [] };
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row is null || row.BatchId != batchId || row.SourceCode != "PO_UPDATED")
                throw new InvalidDataException("Invalid PO row identity.");
            CheckMonth(row.TransactionDate, start);
            var site = SiteOf(row.SourceCodeText);
            groups[site].Add(RowKey(Fields.Select(f => f.GetValue(row)).ToArray()));
        }
        return Array.AsReadOnly(new[] { Build(periodId, start, "1000", groups["1000"], ct), Build(periodId, start, "6000", groups["6000"], ct) });
    }

    // Call only for the current NK profiles and the actual parsed workbook, not raw cell strings.
    // A zero-row partition on the Finance side is a valid comparison state, NOT a completed submission.
    public static PoSiteContent FromLogistics(long periodId, DateOnly start, string sourceCode,
        string profileCode, ParsedNkFile parsed, CancellationToken ct = default)
    {
        CheckContext(periodId, start);
        ArgumentNullException.ThrowIfNull(parsed);
        var site = sourceCode switch { "NK_1000" => "1000", "NK_6000" => "6000", _ => throw new InvalidDataException("Unsupported NK source.") };
        if (profileCode != Profile(site) || parsed.Errors != 0 || parsed.Rows.Count < 1 || parsed.Rows.Count > PoProfile.MaxRows)
            throw new InvalidDataException("Invalid NK profile or parsed rows.");
        var profile = NkSourceProfiles.Get(sourceCode, profileCode);
        if (!profile.Fields.OrderBy(f => f.Column).Take(18).Select(f => f.Property).SequenceEqual(Names, StringComparer.Ordinal))
            throw new InvalidOperationException("PO/NK reconciliation layout mismatch.");
        var keys = new List<string>(parsed.Rows.Count);
        foreach (var row in parsed.Rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row.Kind != "DATA" || row.Line is null) throw new InvalidDataException("NK row is not normalized.");
            var values = Names.Select(n => row.Line.TryGetValue(n, out var v) ? v : throw new InvalidDataException("Missing Finance field.")).ToArray();
            if (SiteOf(values[0] as string) != site) throw new InvalidDataException("NK row belongs to another site.");
            CheckMonth(values[2] is DateOnly d ? d : null, start);
            keys.Add(RowKey(values));
        }
        return Build(periodId, start, site, keys, ct);
    }

    // Exact multiset comparison (not only a SHA equality check). Reordering is allowed,
    // multiplicity is preserved. Do not infer which missing/extra pair represents a modified row.
    public static PoSiteDifference Compare(PoSiteContent expected, PoSiteContent actual, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(expected); ArgumentNullException.ThrowIfNull(actual);
        if (expected.PeriodId != actual.PeriodId || expected.Start != actual.Start ||
            expected.SiteCode != actual.SiteCode || expected.Profile != actual.Profile)
            throw new InvalidDataException("Handoff comparison context differs.");
        ct.ThrowIfCancellationRequested();
        int i = 0, j = 0, matched = 0, missing = 0, extra = 0;
        while (i < expected.RowCount && j < actual.RowCount)
        {
            ct.ThrowIfCancellationRequested();
            var order = StringComparer.Ordinal.Compare(expected.Keys[i], actual.Keys[j]);
            if (order == 0) { matched++; i++; j++; }
            else if (order < 0) { missing++; i++; }
            else { extra++; j++; }
        }
        return new(matched, missing + expected.RowCount - i, extra + actual.RowCount - j);
    }

    private static string RowKey(object?[] values)
    {
        if (Names.Length != 18 || values.Length != Fields.Length) throw new InvalidOperationException("Unexpected PO contract.");
        var key = new StringBuilder();
        for (var i = 0; i < values.Length; i++)
        {
            var v = values[i];
            if (v is null) { key.Append("-1:"); continue; }
            var type = Nullable.GetUnderlyingType(Fields[i].PropertyType) ?? Fields[i].PropertyType;
            if (v.GetType() != type) throw new InvalidDataException("Unexpected Finance field type.");
            var canonical = v switch
            {
                string s => ExactText(s),
                DateOnly d => d.ToString("yyyy-MM-dd", Inv),
                decimal n => n == 0m ? "0" : n.ToString("0.############################", Inv),
                _ => throw new InvalidDataException("Unsupported Finance value.")
            };
            key.Append(canonical.Length.ToString(Inv)).Append(':').Append(canonical);
        }
        // Fixed typed positions and explicit UTF-16 lengths; -1 distinguishes null from empty.
        // No dependency on JSON escaping or runtime culture.
        return key.ToString();
    }
    private static string ExactText(string s)
    {
        // Reject ill-formed UTF-16 instead of accepting an encoder replacement character.
        try { _ = Utf8.GetByteCount(s); }
        catch (EncoderFallbackException) { throw new InvalidDataException("Invalid Finance text encoding."); }
        return s;
    }
    private static PoSiteContent Build(long periodId, DateOnly start, string site, List<string> keys, CancellationToken ct)
    {
        keys.Sort(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Append(string value)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = Utf8.GetBytes(value);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length); hash.AppendData(bytes);
        }
        var profile = Profile(site);
        Append(FingerprintVersion); Append(PoProfile.FinanceProductLineCode);
        Append(periodId.ToString(Inv)); Append(start.ToString("yyyy-MM-dd", Inv)); Append(site); Append(profile);
        foreach (var name in Names) Append(name);
        Append(keys.Count.ToString(Inv));
        foreach (var key in keys) Append(key);
        return new(periodId, start, site, profile, Convert.ToHexString(hash.GetHashAndReset()), keys.ToArray());
    }
    private static string Profile(string site) => site == "1000" ? NkSourceProfiles.R1Site1000Code : NkSourceProfiles.R1Site6000Code;
    private static string SiteOf(string? value) => string.Equals(value, "AGBS", StringComparison.OrdinalIgnoreCase) ? "1000" :
        string.Equals(value, "CSS", StringComparison.OrdinalIgnoreCase) ? "6000" : throw new InvalidDataException("Unknown Finance source.");
    private static void CheckContext(long periodId, DateOnly start)
    {
        if (periodId <= 0 || start.Day != 1 || start == new DateOnly(9999, 12, 1)) throw new InvalidDataException("Invalid handoff month.");
    }
    private static void CheckMonth(DateOnly? date, DateOnly start)
    {
        if (date is not DateOnly day || day < start || day >= start.AddMonths(1)) throw new InvalidDataException("Finance date outside reporting month.");
    }
}
