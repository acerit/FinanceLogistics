using System.IO.Compression;
using System.Text;
using System.Xml;

namespace FinanceLogistics.Api.Assets;

// A single-sheet XLSX. Each new template has its exact headers in row 1;
// Excel users enter business values starting at row 2. No source data embedded.
internal static class HeaderRowOneXlsx
{
    private static void Put(ZipArchive zip,string name,Action<XmlWriter> content)
    {
        var entry=zip.CreateEntry(name,CompressionLevel.Optimal);
        using var stream=entry.Open();
        using var writer=XmlWriter.Create(stream,new XmlWriterSettings {Encoding=new UTF8Encoding(false),CloseOutput=false});
        writer.WriteStartDocument();content(writer);writer.WriteEndDocument();
    }
    private static string Label(int col) {var s="";for(var n=col;n>0;n=(n-1)/26)s=(char)('A'+(n-1)%26)+s;return s;}
    internal static byte[] Build(string sheet,IEnumerable<(int Column,string Header)> headerColumns)
    {
        var fields=headerColumns.OrderBy(x=>x.Column).ToArray();
        if(fields.Length==0||fields.Length>100||fields.Select((f,i)=>f.Column==i+1).Any(ok=>!ok))
            throw new InvalidOperationException("Template column mapping must be contiguous.");
        const string m="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string r="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string pr="http://schemas.openxmlformats.org/package/2006/relationships";
        const string ct="http://schemas.openxmlformats.org/package/2006/content-types";
        using var ms=new MemoryStream();
        using(var zip=new ZipArchive(ms,ZipArchiveMode.Create,true))
        {
            Put(zip,"[Content_Types].xml",w=>{
                w.WriteStartElement("Types",ct);
                w.WriteStartElement("Default",ct);w.WriteAttributeString("Extension","rels");w.WriteAttributeString("ContentType","application/vnd.openxmlformats-package.relationships+xml");w.WriteEndElement();
                w.WriteStartElement("Default",ct);w.WriteAttributeString("Extension","xml");w.WriteAttributeString("ContentType","application/xml");w.WriteEndElement();
                w.WriteStartElement("Override",ct);w.WriteAttributeString("PartName","/xl/workbook.xml");w.WriteAttributeString("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");w.WriteEndElement();
                w.WriteStartElement("Override",ct);w.WriteAttributeString("PartName","/xl/worksheets/sheet1.xml");w.WriteAttributeString("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");w.WriteEndElement();
                w.WriteEndElement();});
            Put(zip,"_rels/.rels",w=>{
                w.WriteStartElement("Relationships",pr);
                w.WriteStartElement("Relationship",pr);w.WriteAttributeString("Id","rId1");w.WriteAttributeString("Type",r+"/officeDocument");w.WriteAttributeString("Target","/xl/workbook.xml");w.WriteEndElement();w.WriteEndElement();});
            Put(zip,"xl/workbook.xml",w=>{
                w.WriteStartElement("workbook",m);w.WriteAttributeString("xmlns","r",null,r);
                w.WriteStartElement("sheets",m);w.WriteStartElement("sheet",m);
                w.WriteAttributeString("name",sheet);w.WriteAttributeString("sheetId","1");w.WriteAttributeString("r","id",r,"rId1");
                w.WriteEndElement();w.WriteEndElement();w.WriteEndElement();});
            Put(zip,"xl/_rels/workbook.xml.rels",w=>{
                w.WriteStartElement("Relationships",pr);w.WriteStartElement("Relationship",pr);w.WriteAttributeString("Id","rId1");
                w.WriteAttributeString("Type",r+"/worksheet");w.WriteAttributeString("Target","/xl/worksheets/sheet1.xml");
                w.WriteEndElement();w.WriteEndElement();});
            Put(zip,"xl/worksheets/sheet1.xml",w=>{
                w.WriteStartElement("worksheet",m);w.WriteStartElement("sheetData",m);
                w.WriteStartElement("row",m);w.WriteAttributeString("r","1");
                foreach(var field in fields)
                {
                    w.WriteStartElement("c",m);w.WriteAttributeString("r",Label(field.Column)+"1");w.WriteAttributeString("t","inlineStr");
                    w.WriteStartElement("is",m);w.WriteStartElement("t",m);
                    w.WriteAttributeString("xml","space","http://www.w3.org/XML/1998/namespace","preserve");
                    w.WriteString(field.Header);
                    w.WriteEndElement();w.WriteEndElement();w.WriteEndElement();
                }
                w.WriteEndElement();w.WriteEndElement();w.WriteEndElement();});
        }
        return ms.ToArray();
    }
}

// Read-only review copy of a native XLSX; never persist it as an uploaded original.
public static class HighlightedReviewWorkbook
{
    private const string Mime = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private static readonly System.Xml.Linq.XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly System.Xml.Linq.XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly System.Xml.Linq.XNamespace P = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly System.Xml.Linq.XNamespace C = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static FinanceLogistics.Application.Imports.PoImportFault Fault(string code,string text)=>new(409,code,text);
    private const long MaxExpanded=50L*1024*1024;
    public sealed record ReviewRow(int Row,string Sheet,IReadOnlyList<FinanceLogistics.Application.Imports.PoCellDto> Cells);
    public sealed record Mark(string Sheet,int Row,int Column,bool Error);
    private static string Norm(string? s)=>System.Text.RegularExpressions.Regex.Replace((s??"").Normalize().Trim(),@"\s+"," ").ToUpperInvariant();
    private static (int Col,int Row)? Coord(string? address)
    {
        var m=System.Text.RegularExpressions.Regex.Match(address??"",@"^([A-Z]{1,3})([1-9][0-9]{0,6})$");
        if(!m.Success||!int.TryParse(m.Groups[2].Value,out var row)||row>1048576)return null;
        int col=0;foreach(char ch in m.Groups[1].Value)col=col*26+ch-'A'+1;
        return col<=16384?(col,row):null;
    }
    private static string Address(int c,int row){string a="";for(;c>0;c=(c-1)/26)a=(char)('A'+(c-1)%26)+a;return a+row.ToString(System.Globalization.CultureInfo.InvariantCulture);}
    private static async Task<List<T>> All<T>(Func<int,Task<FinanceLogistics.Application.Imports.PoPage<T>>> read,int limit,CancellationToken ct)
    {
        var list=new List<T>();int? total=null,size=null;
        for(int n=1;;n++)
        {
            ct.ThrowIfCancellationRequested();var p=await read(n);
            if(p.Page!=n||p.Total<0||p.Total>limit||p.PageSize<=0||total is not null&&p.Total!=total||size is not null&&p.PageSize!=size||p.Items.Count!=Math.Min(p.PageSize,Math.Max(0,p.Total-list.Count)))
                throw Fault("REVIEW_LIST_CHANGED","Review data is incomplete or exceeds the safe export limit. Refresh History.");
            total=p.Total;size=p.PageSize;list.AddRange(p.Items);if(list.Count==total)return list;
        }
    }
    public static async Task<byte[]> CreateAsync<T>(Func<Task<FinanceLogistics.Application.Imports.PoBatchDto>> batch,
        Func<Task<FinanceLogistics.Application.Imports.PoOriginal>> original,
        Func<int,Task<FinanceLogistics.Application.Imports.PoPage<FinanceLogistics.Application.Imports.PoIssueDto>>> issues,
        Func<int,Task<FinanceLogistics.Application.Imports.PoPage<T>>> rows,Func<T,ReviewRow> rowMap,bool po,CancellationToken ct)
    {
        var b=await batch();
        if(b.Status is not ("READY" or "INVALID" or "COMMITTED")||b.JobStatus is "QUEUED" or "RUNNING")throw Fault("REVIEW_NOT_READY","Wait until validation finishes.");
        if(!Path.GetExtension(b.OriginalName).Equals(".xlsx",StringComparison.OrdinalIgnoreCase))throw Fault("REVIEW_XLSX_REQUIRED","Highlighted review requires a native XLSX workbook.");
        var all=await All(issues,100000,ct);
        if(all.Count(i=>i.Severity=="ERROR")!=b.ErrorCount||all.Count(i=>i.Severity=="WARNING")!=b.WarningCount)throw Fault("REVIEW_LIST_CHANGED","Validation counts changed. Refresh History.");
        var marks=new List<Mark>();
        // Read rows only when needed for semantic field lookup or PO completeness checks.
        var raw=await All(rows,30000,ct);var byRow=raw.Select(rowMap).ToDictionary(x=>(x.Sheet,x.Row));
        foreach(var i in all)
        {
            if(i.Severity is not ("ERROR" or "WARNING")||i.RecordNumber is not int row||string.IsNullOrEmpty(i.SheetName))continue;
            var match=System.Text.RegularExpressions.Regex.Match(i.Message??"",@"^([A-Z]{1,3}[1-9][0-9]{0,6}):\s");
            var coord=match.Success?Coord(match.Groups[1].Value):null;
            if(coord is { } pos && pos.Row==row){marks.Add(new(i.SheetName,row,pos.Col,i.Severity=="ERROR"));continue;}
            // No guessed location for a row or workbook-level issue.
            if(!string.IsNullOrWhiteSpace(i.ColumnName)&&byRow.TryGetValue((i.SheetName,row),out var rr))
            {
                var matches=rr.Cells.Where(c=>Norm(c.Header)==Norm(i.ColumnName)).ToArray();
                if(matches.Length==1&&matches[0].Ordinal is >=1 and <=16384)marks.Add(new(i.SheetName,row,matches[0].Ordinal,i.Severity=="ERROR"));
            }
        }
        if(po)
        {
            var headers=new HashSet<string>(StringComparer.Ordinal){"RECEIPT NUM","INVOICE NO.","PO CURRENCY","PO CURR","INVOICE AMOUNT","PURCHASE FUNCTIONAL AMOUNT","INVOICE FUNCTIONAL AMOUNT"};
            foreach(var rr in byRow.Values)foreach(var c in rr.Cells)
                if(headers.Contains(Norm(c.Header))&&string.IsNullOrWhiteSpace(c.Text))marks.Add(new(rr.Sheet,rr.Row,c.Ordinal,false));
        }
        var file=await original();await using var input=file.Content;
        if(!input.CanSeek||input.Length>10*1024*1024||input.Length<4||file.Sha256 is not {Length:32})throw Fault("REVIEW_ORIGINAL_INVALID","Original file cannot be verified.");
        input.Position=0;using var copy=new MemoryStream();await input.CopyToAsync(copy,ct);var bytes=copy.ToArray();
        if(!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Security.Cryptography.SHA256.HashData(bytes),file.Sha256))throw Fault("REVIEW_HASH_MISMATCH","Stored original does not match its upload checksum. Contact IT.");
        var after=await batch();if(after.Status!=b.Status||after.ErrorCount!=b.ErrorCount||after.WarningCount!=b.WarningCount||after.TotalRows!=b.TotalRows||after.JobStatus!=b.JobStatus)throw Fault("REVIEW_LIST_CHANGED","Validation changed during export. Refresh History.");
        try{return Paint(bytes,marks,ct);}
        catch(Exception e) when(e is InvalidDataException or System.Xml.XmlException or FormatException or OverflowException or ArgumentException or InvalidOperationException)
        {throw Fault("REVIEW_WORKBOOK_UNSUPPORTED","Cannot create a safe highlighted copy of this workbook. Use the original and Issues; contact IT if needed.");}
    }
    private static System.Xml.Linq.XDocument Read(ZipArchive zip,string path)
    {
        using var stream=(zip.GetEntry(path)??throw new InvalidDataException("Missing part")).Open();
        using var reader=XmlReader.Create(stream,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=MaxExpanded});
        return System.Xml.Linq.XDocument.Load(reader,System.Xml.Linq.LoadOptions.PreserveWhitespace);
    }
    private static string Part(string? target)
    {
        if(string.IsNullOrWhiteSpace(target)||target.IndexOfAny(['\\',':','?','#','%'])>=0)throw new InvalidDataException();
        var parts=new List<string>();foreach(var p in (target.StartsWith('/')?target[1..]:"xl/"+target).Split('/'))
        {if(p is "" or ".")continue;if(p==".."){if(parts.Count==0)throw new InvalidDataException();parts.RemoveAt(parts.Count-1);}else parts.Add(p);}
        var path=string.Join('/',parts);if(!path.StartsWith("xl/",StringComparison.Ordinal))throw new InvalidDataException();return path;
    }
    // Exposed for deterministic offline tests. No input cell values or formulas are changed.
    public static byte[] Paint(byte[] bytes,IEnumerable<Mark> marks,CancellationToken ct=default)
    {
        using var input=new MemoryStream(bytes,false);using var zip=new ZipArchive(input,ZipArchiveMode.Read);
        if(zip.Entries.Count>2000||zip.Entries.Sum(e=>e.Length)>MaxExpanded||zip.Entries.Select(e=>e.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=zip.Entries.Count||
           zip.Entries.Any(e=>e.FullName.StartsWith("_xmlsignatures/",StringComparison.OrdinalIgnoreCase)||e.FullName.Contains("vbaProject",StringComparison.OrdinalIgnoreCase)))throw new InvalidDataException();
        var book=Read(zip,"xl/workbook.xml");var links=Read(zip,"xl/_rels/workbook.xml.rels");var types=Read(zip,"[Content_Types].xml");
        if(types.Root?.Elements(C+"Override").Count(e=>(string?)e.Attribute("PartName")=="/xl/workbook.xml"&&(string?)e.Attribute("ContentType")==Mime+".main+xml")!=1)throw new InvalidDataException();
        var rels=links.Root??throw new InvalidDataException();
        var sheetPaths=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var sh in book.Root?.Element(S+"sheets")?.Elements(S+"sheet")??[])
        {
            var name=(string?)sh.Attribute("name")??throw new InvalidDataException();var id=(string?)sh.Attribute(R+"id")??throw new InvalidDataException();
            var rel=rels.Elements(P+"Relationship").SingleOrDefault(e=>(string?)e.Attribute("Id")==id)??throw new InvalidDataException();
            if((string?)rel.Attribute("Type")!=R.NamespaceName+"/worksheet"||(string?)rel.Attribute("TargetMode")=="External")continue;
            if(!sheetPaths.TryAdd(name,Part((string?)rel.Attribute("Target"))))throw new InvalidDataException();
        }
        if(sheetPaths.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=sheetPaths.Count)throw new InvalidDataException();
        var groups=marks.Where(m=>m.Row is >=1 and <=1048576&&m.Column is >=1 and <=16384).GroupBy(m=>m.Sheet).ToArray();
        if(groups.Any(g=>!sheetPaths.ContainsKey(g.Key)))throw new InvalidDataException("Unknown issue sheet");
        if(groups.Length==0)return bytes; // Only unlocated row/workbook issues: leave original unchanged.
        var edited=new Dictionary<string,System.Xml.Linq.XDocument>(StringComparer.Ordinal);
        var styleRel=rels.Elements(P+"Relationship").Where(e=>(string?)e.Attribute("Type")==R.NamespaceName+"/styles").ToArray();
        if(styleRel.Length>1||styleRel.Any(e=>(string?)e.Attribute("TargetMode")=="External"))throw new InvalidDataException();
        string stylesPath;System.Xml.Linq.XDocument styles;
        if(styleRel.Length==0)
        {
            stylesPath="xl/styles.xml";if(zip.GetEntry(stylesPath)!=null)throw new InvalidDataException();
            var id="rIdFinLogReview";if(rels.Elements(P+"Relationship").Any(e=>(string?)e.Attribute("Id")==id))throw new InvalidDataException();
            rels.Add(new System.Xml.Linq.XElement(P+"Relationship",new System.Xml.Linq.XAttribute("Id",id),new System.Xml.Linq.XAttribute("Type",R.NamespaceName+"/styles"),new System.Xml.Linq.XAttribute("Target","styles.xml")));
            types.Root!.Add(new System.Xml.Linq.XElement(C+"Override",new System.Xml.Linq.XAttribute("PartName","/xl/styles.xml"),new System.Xml.Linq.XAttribute("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml")));
            styles=System.Xml.Linq.XDocument.Parse($"<styleSheet xmlns='{S}'><fonts count='1'><font><sz val='11'/><name val='Calibri'/></font></fonts><fills count='2'><fill><patternFill patternType='none'/></fill><fill><patternFill patternType='gray125'/></fill></fills><borders count='1'><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count='1'><xf numFmtId='0' fontId='0' fillId='0' borderId='0'/></cellStyleXfs><cellXfs count='1'><xf numFmtId='0' fontId='0' fillId='0' borderId='0' xfId='0'/></cellXfs><cellStyles count='1'><cellStyle name='Normal' xfId='0' builtinId='0'/></cellStyles></styleSheet>");
            edited["xl/_rels/workbook.xml.rels"]=links;edited["[Content_Types].xml"]=types;
        }
        else{stylesPath=Part((string?)styleRel[0].Attribute("Target"));styles=Read(zip,stylesPath);}
        var fills=styles.Root?.Element(S+"fills")??throw new InvalidDataException();var xfs=styles.Root?.Element(S+"cellXfs")??throw new InvalidDataException();
        var originals=xfs.Elements(S+"xf").ToArray();if(originals.Length==0||originals.Length>60000)throw new InvalidDataException();
        int AddFill(string rgb){int id=fills.Elements(S+"fill").Count();fills.Add(System.Xml.Linq.XElement.Parse($"<fill xmlns='{S}'><patternFill patternType='solid'><fgColor rgb='{rgb}'/><bgColor indexed='64'/></patternFill></fill>"));fills.SetAttributeValue("count",id+1);return id;}
        int red=AddFill("FFFCE8E6"),yellow=AddFill("FFFFF2CC");var styleCache=new Dictionary<(int,bool),int>();
        int Style(int old,bool error)
        {
            if(old<0||old>=originals.Length)throw new InvalidDataException();if(styleCache.TryGetValue((old,error),out int index))return index;
            index=xfs.Elements(S+"xf").Count();if(index>=64000)throw new InvalidDataException();var clone=new System.Xml.Linq.XElement(originals[old]);clone.SetAttributeValue("fillId",error?red:yellow);clone.SetAttributeValue("applyFill","1");xfs.Add(clone);xfs.SetAttributeValue("count",index+1);styleCache.Add((old,error),index);return index;
        }
        foreach(var group in groups)
        {
            ct.ThrowIfCancellationRequested();string path=sheetPaths[group.Key];var doc=Read(zip,path);var data=doc.Root?.Element(S+"sheetData")??throw new InvalidDataException();
            var rowIndex=data.Elements(S+"row").ToDictionary(e=>(int?)e.Attribute("r")??throw new InvalidDataException());
            // For merged regions color the displayed top-left cell; never move the underlying value.
            var merges=new List<(int Left,int Top,int Right,int Bottom)>();
            foreach(var merge in doc.Root?.Element(S+"mergeCells")?.Elements(S+"mergeCell")??[])
            {
                var ends=((string?)merge.Attribute("ref")??"").Split(':');if(ends.Length!=2||Coord(ends[0]) is not { } a||Coord(ends[1]) is not { } z||a.Col>z.Col||a.Row>z.Row)throw new InvalidDataException();
                merges.Add((a.Col,a.Row,z.Col,z.Row));if(merges.Count>120000)throw new InvalidDataException();
            }
            // Bound merge lookup work; avoid quadratic scans on very large workbooks.
            var byMergeRow=new Dictionary<int,List<(int Left,int Top,int Right,int Bottom)>>();long expanded=0;
            foreach(var m in merges)for(int row=m.Top;row<=m.Bottom;row++)
            {if(++expanded>500000)throw new InvalidDataException();if(!byMergeRow.TryGetValue(row,out var list))byMergeRow[row]=list=new();list.Add(m);}
            var selected=new Dictionary<(int Row,int Col),bool>();
            foreach(var mark in group)
            {
                var key=(Row:mark.Row,Col:mark.Column);
                if(byMergeRow.TryGetValue(mark.Row,out var list))
                {var found=list.Where(m=>m.Left<=mark.Column&&m.Right>=mark.Column).ToArray();if(found.Length>1)throw new InvalidDataException();if(found.Length==1)key=(found[0].Top,found[0].Left);}
                selected[key]=mark.Error||selected.GetValueOrDefault(key);
            }
            foreach(var byRow in selected.GroupBy(k=>k.Key.Row))
            {
                ct.ThrowIfCancellationRequested();int rn=byRow.Key;
                if(!rowIndex.TryGetValue(rn,out var row))throw new InvalidDataException("Issue row missing");
                var cells=row.Elements(S+"c").ToDictionary(e=>Coord((string?)e.Attribute("r")) is { } c&&c.Row==rn?c.Col:throw new InvalidDataException());
                foreach(var item in byRow.OrderBy(k=>k.Key.Col))
                {
                    int col=item.Key.Col;
                    if(!cells.TryGetValue(col,out var cell))
                    {
                        cell=new System.Xml.Linq.XElement(S+"c",new System.Xml.Linq.XAttribute("r",Address(col,rn)));
                        var next=cells.Where(k=>k.Key>col).OrderBy(k=>k.Key).Select(k=>k.Value).FirstOrDefault();
                        if(next!=null)next.AddBeforeSelf(cell);else if(row.Elements(S+"c").LastOrDefault() is { } last)last.AddAfterSelf(cell);else row.AddFirst(cell);
                        cells.Add(col,cell);
                        // dimension is optional; remove stale cached bounds after materializing a blank.
                        doc.Root?.Element(S+"dimension")?.Remove();
                    }
                    var existing=(int?)cell.Attribute("s")??(int?)row.Attribute("s")??0;
                    cell.SetAttributeValue("s",Style(existing,item.Value));
                }
            }
            edited[path]=doc;
        }
        edited[stylesPath]=styles;
        using var output=new MemoryStream();using(var dest=new ZipArchive(output,ZipArchiveMode.Create,true))
        {
            foreach(var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();using var target=dest.CreateEntry(entry.FullName,CompressionLevel.Optimal).Open();
                if(edited.Remove(entry.FullName,out var xml))xml.Save(target,System.Xml.Linq.SaveOptions.DisableFormatting);else{using var source=entry.Open();source.CopyTo(target);}
            }
            foreach(var pair in edited){using var target=dest.CreateEntry(pair.Key,CompressionLevel.Optimal).Open();pair.Value.Save(target,System.Xml.Linq.SaveOptions.DisableFormatting);}
        }
        return output.ToArray();
    }
}
