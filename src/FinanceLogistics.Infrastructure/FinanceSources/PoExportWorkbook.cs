using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace FinanceLogistics.Infrastructure.FinanceSources;

public sealed record ExportSiteWorkbook(string SiteCode,int RowCount,byte[]? Content);

// Separate Export contract: literal cells, no formulas, hidden sheets, copied workbook metadata or other-site rows.
// Column values are normalized SQL text; preserve decimal precision and leading zeros.
public static class PoExportWorkbook
{
    public static string[] Headers => FinanceSourceProfiles.PoExport.Headers.Concat(new[] {
        "Chứng từ vận đơn (AWB/BL)","Hợp đồng\nContract","Ngày hợp đồng\nContract date",
        "Tờ khai\ndeclaration No.","Ngày tờ khai\nDeclaration date","Tỷ giá tờ khai\nDeclaration exchange rate"
    }).ToArray();
    public static string FileName(string site,string period) => $"EXPORT_{site}_{period}.xlsx";

    public static IReadOnlyList<ExportSiteWorkbook> Generate(DateOnly start,IReadOnlyList<string?[]> rows,CancellationToken ct=default)
    {
        if(start.Day!=1||rows.Count==0||rows.Count>FinanceSourceProfiles.MaxRows)throw new InvalidDataException("Invalid Export month or row count.");
        var end=start.AddMonths(1);
        var groups=new Dictionary<string,List<string?[]>>(StringComparer.Ordinal){{"1000",[]},{"6000",[]}};
        foreach(var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if(row.Length!=22||FinanceSourceProfiles.ResolvePoExportSite(row[2]) is not string site||
               !DateOnly.TryParseExact(row[6],"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day)||day<start||day>=end)
                throw new InvalidDataException("Export row context differs.");
            groups[site].Add(row);
        }
        return groups.Select(g=>new ExportSiteWorkbook(g.Key,g.Value.Count,g.Value.Count==0?null:Write(g.Key,g.Value,ct))).ToArray();
    }

    private static byte[] Write(string site,List<string?[]> rows,CancellationToken ct)
    {
        XNamespace m="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace r="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace pr="http://schemas.openxmlformats.org/package/2006/relationships";
        static string Label(int col){var s="";for(;col>0;col=(col-1)/26)s=(char)('A'+(col-1)%26)+s;return s;}
        XElement Cell(int col,int row,string value)=>new(m+"c",new XAttribute("r",Label(col)+row.ToString(CultureInfo.InvariantCulture)),new XAttribute("t","inlineStr"),
            new XElement(m+"is",new XElement(m+"t",new XAttribute(XNamespace.Xml+"space","preserve"),value)));
        var data=new XElement(m+"sheetData",new XElement(m+"row",new XAttribute("r",1),Headers.Select((h,i)=>Cell(i+1,1,h))));
        for(var i=0;i<rows.Count;i++)
        {
            ct.ThrowIfCancellationRequested();
            var row=new XElement(m+"row",new XAttribute("r",i+2));
            for(var j=0;j<22;j++)if(rows[i][j] is string value)row.Add(Cell(j+1,i+2,value));
            data.Add(row); // W:AB intentionally blank.
        }
        using var ms=new MemoryStream();
        using(var zip=new ZipArchive(ms,ZipArchiveMode.Create,true))
        {
            void Add(string path,string xml){using var w=new StreamWriter(zip.CreateEntry(path,CompressionLevel.Optimal).Open(),new UTF8Encoding(false));w.Write(xml);}
            string Rel(string type,string target)=>new XElement(pr+"Relationships",new XElement(pr+"Relationship",new XAttribute("Id","rId1"),new XAttribute("Type",r.NamespaceName+"/"+type),new XAttribute("Target",target))).ToString(SaveOptions.DisableFormatting);
            Add("[Content_Types].xml","<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
            Add("_rels/.rels",Rel("officeDocument","xl/workbook.xml"));
            Add("xl/workbook.xml",new XElement(m+"workbook",new XElement(m+"sheets",new XElement(m+"sheet",new XAttribute("name","EXPORT_"+site),new XAttribute("sheetId",1),new XAttribute(r+"id","rId1")))).ToString(SaveOptions.DisableFormatting));
            Add("xl/_rels/workbook.xml.rels",Rel("worksheet","worksheets/sheet1.xml"));
            Add("xl/worksheets/sheet1.xml",new XElement(m+"worksheet",data).ToString(SaveOptions.DisableFormatting));
        }
        if(ms.Length>FinanceSourceProfiles.MaxBytes)throw new InvalidDataException("Export workbook exceeds size limit.");
        return ms.ToArray();
    }
}
