using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using FinanceLogistics.Domain.Imports;
using FinanceLogistics.Infrastructure.LogisticsNk;

namespace FinanceLogistics.Infrastructure.Imports.Handoff;

public sealed record PoHandoffFile(string SiteCode, string Profile, string FileName, int RowCount, byte[]? Content);
public sealed record PoHandoffResult(long PeriodId, long SourceBatchId, DateOnly PeriodStart, IReadOnlyList<PoHandoffFile> Sites);

// Pure generator: the caller must authorize access, select the active committed PO batch,
// and explicitly determine the eligible rows. This class does not establish eligibility,
// active status or permissions and does not write to SQL/storage.
public static class PoHandoffGenerator
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static PoHandoffResult Generate(long periodId, long sourceBatchId, DateOnly start,
        IReadOnlyList<PoUpdateLine> eligibleRows, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(eligibleRows);
        if (periodId <= 0 || sourceBatchId <= 0 || start.Day != 1 || start == new DateOnly(9999,12,1))
            throw new InvalidDataException("Invalid handoff identity or reporting month.");
        if (eligibleRows.Count == 0 || eligibleRows.Count > PoProfile.MaxRows)
            throw new InvalidDataException("Handoff requires a nonempty bounded eligible row set.");
        var end = start.AddMonths(1);
        var properties = PoProfile.PropertiesFor(PoProfile.FinanceProductLineCode)
            .Select(name => typeof(PoUpdateLine).GetProperty(name) ?? throw new InvalidOperationException("PO field missing: " + name)).ToArray();
        var groups = new Dictionary<string,List<object?[]>>(StringComparer.Ordinal) { ["1000"] = [], ["6000"] = [] };
        foreach (var row in eligibleRows)
        {
            ct.ThrowIfCancellationRequested();
            if (row is null || row.BatchId != sourceBatchId || row.SourceCode != "PO_UPDATED" ||
                row.TransactionDate is not DateOnly day || day < start || day >= end)
                throw new InvalidDataException("PO row does not belong to the selected batch and month.");
            var site = row.SourceCodeText switch
            {
                string value when value.Equals("AGBS", StringComparison.OrdinalIgnoreCase) => "1000",
                string value when value.Equals("CSS", StringComparison.OrdinalIgnoreCase) => "6000",
                _ => throw new InvalidDataException("Unknown PO Source; classification required.")
            };
            groups[site].Add(properties.Select(p => p.GetValue(row)).ToArray());
        }
        var files = new List<PoHandoffFile>();
        foreach (var site in new[] { "1000", "6000" })
        {
            var p = NkSourceProfiles.Get("NK_" + site, site == "1000" ? NkSourceProfiles.R1Site1000Code : NkSourceProfiles.R1Site6000Code);
            var fields = p.Fields.OrderBy(f => f.Column).ToArray();
            if (p.HeaderRows.Length != 1 || p.Width != (site == "1000" ? 44 : 31) ||
                !fields.Take(18).Select(f => f.Property).SequenceEqual(properties.Select(x => x.Name)))
                throw new InvalidOperationException("PO/NK handoff layout mismatch.");
            var rows = groups[site];
            var name = $"Import_{site}_{start.ToString("yyyy-MM", Inv)}.xlsx";
            if (rows.Count == 0) { files.Add(new(site,p.Code,name,0,null)); continue; }
            var bytes = Write(p, rows, ct);
            if (bytes.LongLength > NkSourceProfiles.MaxBytes) throw new InvalidDataException("Handoff workbook exceeds NK byte limit.");
            // Fail closed if a typed value cannot survive the actual NK parser contract.
            // All financial values are written as literal text (not Excel doubles or formulas).
            using var input = new MemoryStream(bytes, writable:false);
            var parsed = new NkFileParser().Parse(input,name,p.SourceCode,
                new NkParsePolicy("SELECTED_MONTH",start,end,true,NkSourceProfiles.MaxRows,site=="1000"?"WARNING":null),ct,p.Code);
            if (parsed.Errors != 0 || parsed.Rows.Count != rows.Count)
                throw new InvalidDataException("Handoff failed NK parser roundtrip.");
            for (var i=0;i<rows.Count;i++)
            {
                var line=parsed.Rows[i].Line ?? throw new InvalidDataException("Handoff row was not normalized.");
                for (var j=0;j<properties.Length;j++)
                    if (!line.TryGetValue(properties[j].Name,out var actual) || !Equals(actual,rows[i][j]))
                        throw new InvalidDataException($"Handoff value changed at row {i+2}, field {properties[j].Name}.");
            }
            files.Add(new(site,p.Code,name,rows.Count,bytes));
        }
        return new(periodId,sourceBatchId,start,files.AsReadOnly());
    }

    private static byte[] Write(NkSourceProfile profile, List<object?[]> rows, CancellationToken ct)
    {
        XNamespace m="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace r="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace pr="http://schemas.openxmlformats.org/package/2006/relationships";
        static string Label(int col) {var s="";for(;col>0;col=(col-1)/26)s=(char)('A'+(col-1)%26)+s;return s;}
        XElement Cell(int column,int row,string value) => new(m+"c",new XAttribute("r",Label(column)+row.ToString(Inv)),new XAttribute("t","inlineStr"),
            new XElement(m+"is",new XElement(m+"t",new XAttribute(XNamespace.Xml+"space","preserve"),value)));
        static string Format(object value) => value switch
        {
            string s => s,
            DateOnly d => d.ToString("yyyy-MM-dd",Inv),
            decimal n => n.ToString("0.############################",Inv),
            _ => throw new InvalidDataException("Unsupported PO value type.")
        };
        var sheetData=new XElement(m+"sheetData",new XElement(m+"row",new XAttribute("r",1),
            profile.HeaderRows[0].Select((h,i)=>Cell(i+1,1,h))));
        for(var i=0;i<rows.Count;i++)
        {
            ct.ThrowIfCancellationRequested();
            var row=new XElement(m+"row",new XAttribute("r",i+2));
            for(var j=0;j<rows[i].Length;j++) if(rows[i][j] is object value) row.Add(Cell(j+1,i+2,Format(value)));
            sheetData.Add(row); // Logistics cells are intentionally absent/blank.
        }
        using var ms=new MemoryStream();
        using(var zip=new ZipArchive(ms,ZipArchiveMode.Create,true))
        {
            void Add(string path,string xml) {using var w=new StreamWriter(zip.CreateEntry(path).Open(),new UTF8Encoding(false));w.Write(xml);}
            Add("[Content_Types].xml","<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
            string Rel(string type,string target)=>new XElement(pr+"Relationships",new XElement(pr+"Relationship",new XAttribute("Id","rId1"),new XAttribute("Type",r.NamespaceName+"/"+type),new XAttribute("Target",target))).ToString(SaveOptions.DisableFormatting);
            Add("_rels/.rels",Rel("officeDocument","xl/workbook.xml"));
            Add("xl/workbook.xml",new XElement(m+"workbook",new XElement(m+"sheets",new XElement(m+"sheet",new XAttribute("name",profile.Sheet),new XAttribute("sheetId",1),new XAttribute(r+"id","rId1")))).ToString(SaveOptions.DisableFormatting));
            Add("xl/_rels/workbook.xml.rels",Rel("worksheet","worksheets/sheet1.xml"));
            Add("xl/worksheets/sheet1.xml",new XElement(m+"worksheet",sheetData).ToString(SaveOptions.DisableFormatting));
        }
        return ms.ToArray();
    }
}
