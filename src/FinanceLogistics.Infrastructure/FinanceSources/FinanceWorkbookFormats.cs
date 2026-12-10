using System.Globalization;
using System.Buffers.Binary;
using NPOI.POIFS.FileSystem;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Infrastructure.Imports;
using NPOI.HSSF.UserModel;
using NPOI.SS.UserModel;

namespace FinanceLogistics.Infrastructure.FinanceSources;

internal sealed class FinanceFormatException(string code,string message) : Exception(message)
{
    public string Code {get;}=code;
}

// Only original bytes are persisted. XLS is projected into a bounded in-memory worksheet;
// no Excel/COM, macros, formula evaluator, external link resolution or file conversion on disk.
internal static class FinanceWorkbookFormats
{
    private static readonly XNamespace S="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace R="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace P="http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace C="http://schemas.openxmlformats.org/package/2006/content-types";
    private const string Xlsx="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml";
    private const string Xlsm="application/vnd.ms-excel.sheet.macroEnabled.main+xml";
    private static FinanceFormatException Bad(string message)=>new("FILE_FORMAT_INVALID",message);
    public static bool IsCurrent(FinanceSourceProfile p)=>p.Code is "AP_ORACLE_XXAPR017_V1" or "PAYMENT_ORACLE_XXAPR015_V1" or "RA_ORACLE_XXARR019_V3_MONTHLY" or "EX_VND_WORKBOOK_V2" or "EX_USD_WORKBOOK_V2";
    public static string MediaType(string extension)=>extension switch {
        ".xlsx"=>"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".xlsm"=>"application/vnd.ms-excel.sheet.macroEnabled.12",
        ".xls"=>"application/vnd.ms-excel", ".csv"=>"text/csv",
        _=>throw new PoImportFault(400,"FILE_TYPE_UNSUPPORTED","Chỉ nhận XLSX, XLS, XLSM, CSV.")};
    private static byte[] Signature(Stream input)
    {
        if(!input.CanSeek||input.Length<1||input.Length>FinanceSourceProfiles.MaxBytes)throw Bad("File vượt giới hạn hoặc không đọc được.");
        input.Position=0;var head=new byte[(int)Math.Min(8,input.Length)];input.ReadExactly(head);input.Position=0;return head;
    }
    private static bool Ole(byte[] b)=>b.SequenceEqual(new byte[]{208,207,17,224,161,177,26,225});
    private static bool Zip(byte[] b)=>b.Length>=4&&b.Take(4).SequenceEqual(new byte[]{80,75,3,4});
    private static XDocument ReadXml(ZipArchiveEntry entry)
    {
        using var input=entry.Open();using var xml=XmlReader.Create(input,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=50L*1024*1024});return XDocument.Load(xml);
    }
    public static MemoryStream? PrepareExcel(Stream input,string extension,CancellationToken ct)
    {
        var h=Signature(input);
        if(extension is ".xlsx" or ".xlsm")
        {
            if(Ole(h))throw new FinanceFormatException("PROTECTED_OR_MISMATCHED_WORKBOOK","Workbook OLE/encrypted không phải Open XML nguyên bản. Dùng bản xuất được IT cho phép.");
            // Preserve existing XLSX signature diagnostic from legacy parser for non-OLE mismatch.
            if(!Zip(h)){if(extension==".xlsx")return null;throw Bad("XLSM phải là Open XML thực.");}
            using(var zip=new ZipArchive(input,ZipArchiveMode.Read,true))
            {
                if(zip.Entries.Count>2000||zip.Entries.Sum(x=>x.Length)>50L*1024*1024||zip.Entries.Select(x=>x.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=zip.Entries.Count)throw Bad("Giới hạn ZIP hoặc part trùng.");
                var entry=zip.GetEntry("[Content_Types].xml");
                // Older internal fixtures lack content-types; the existing restricted reader validates their worksheet structure.
                var types=entry is null?Array.Empty<string>():ReadXml(entry).Root?.Elements(C+"Override").Where(e=>(string?)e.Attribute("PartName")=="/xl/workbook.xml").Select(e=>(string?)e.Attribute("ContentType")??"").ToArray()??[];
                if(extension==".xlsm"&&(types.Length!=1||types[0]!=Xlsm))throw Bad("XLSM content type không khớp.");
                if(extension==".xlsx"&&(types.Any(t=>t!=Xlsx)||zip.Entries.Any(e=>e.FullName.Contains("vbaProject",StringComparison.OrdinalIgnoreCase))))throw Bad("XLSX không được chứa VBA hoặc content type XLSM.");
            }
            input.Position=0;return null;
        }
        if(extension!=".xls"||!Ole(h))throw Bad("Đuôi file không khớp định dạng XLS nhị phân.");
        // Bound the original bytes before passing untrusted BIFF to the library.
        using var copy=new MemoryStream();input.CopyTo(copy);copy.Position=0;
        try
        {
            var epoch=InspectBiff(copy,ct);copy.Position=0;
            using var book=new HSSFWorkbook(copy);
            if(book.NumberOfSheets!=1||book.IsSheetHidden(0)||book.IsSheetVeryHidden(0))throw Bad("XLS cần đúng một worksheet hiển thị.");
            var sheet=book.GetSheetAt(0);var rows=new List<XElement>();var count=0;long chars=0;
            if(sheet.LastRowNum>=30000)throw Bad("XLS vượt 30000 dòng vật lý.");
            for(int i=sheet.FirstRowNum;i<=sheet.LastRowNum;i++)
            {
                ct.ThrowIfCancellationRequested();var row=sheet.GetRow(i);if(row is null)continue;
                if(row.LastCellNum>100)throw Bad("XLS vượt 100 cột.");
                var cells=new List<XElement>();
                for(int j=Math.Max(0,(int)row.FirstCellNum);j<row.LastCellNum;j++)
                {
                    var cell=row.GetCell(j);if(cell is null||cell.CellType==CellType.Blank)continue;
                    var address=FinanceXlsxReader.Label(j+1)+(i+1).ToString(CultureInfo.InvariantCulture);
                    if(cell.CellType==CellType.Formula)throw new FinanceFormatException("XLS_FORMULA_UNSUPPORTED",$"{address}: XLS có công thức; nộp bản XLSX được phép để dùng policy công thức hiện hành.");
                    var type=cell.CellType;string value=type switch {CellType.String=>cell.StringCellValue,CellType.Numeric=>cell.NumericCellValue.ToString("R",CultureInfo.InvariantCulture),CellType.Boolean=>cell.BooleanCellValue?"1":"0",CellType.Error=>"#ERROR",_=>throw Bad("Kiểu ô XLS chưa hỗ trợ.")};
                    if(++count>1_000_000||(chars+=value.Length)>8_000_000||value.Length>32767)throw Bad("XLS vượt giới hạn ô/ký tự.");
                    cells.Add(Cell(address,value,type==CellType.String?"inlineStr":type==CellType.Numeric?"n":type==CellType.Boolean?"b":"e"));
                }
                rows.Add(new XElement(S+"row",new XAttribute("r",i+1),cells));
            }
            // Keep physical merges and epoch. Never flatten the Oracle layout.
            if(sheet.NumMergedRegions>10000)throw Bad("Quá nhiều merged cells.");
            var merges=Enumerable.Range(0,sheet.NumMergedRegions).Select(i=>sheet.GetMergedRegion(i).FormatAsString()).ToArray();
            return Workbook(sheet.SheetName,epoch,rows,merges);
        }
        catch(FinanceFormatException){throw;}
        catch(Exception e) when(e is not (OperationCanceledException or OutOfMemoryException or StackOverflowException) && (e is IOException or ArgumentException or InvalidOperationException or FormatException or IndexOutOfRangeException || e.GetType().Namespace?.StartsWith("NPOI",StringComparison.Ordinal)==true))
        {throw new FinanceFormatException("XLS_UNREADABLE_OR_PROTECTED","Không đọc được BIFF XLS. Có thể file mã hóa/DRM, HTML đổi đuôi hoặc không đúng định dạng; dùng bản xuất được IT cho phép.");}
    }
    // Validate BIFF8 globals before allowing the library to open the workbook.
    // In particular reject FILEPASS even if an Excel default password could decrypt it.
    private static bool InspectBiff(MemoryStream file,CancellationToken ct)
    {
        using var isolated=new MemoryStream(file.ToArray(),false);
        var fs=new POIFSFileSystem(isolated);
        try
        {
            if(fs.Root.HasEntry("EncryptedPackage")||fs.Root.HasEntry("EncryptionInfo")||!fs.Root.HasEntry("Workbook"))
                throw new FinanceFormatException("XLS_UNREADABLE_OR_PROTECTED","Không phải BIFF8 XLS không mã hóa; kiểm tra DRM hoặc định dạng Oracle.");
            using var data=fs.CreateDocumentInputStream("Workbook");
            var h=new byte[4];var first=true;var epoch=false;var sheetCount=0;var epochSeen=false;long bytes=0;
            while(true)
            {
                ct.ThrowIfCancellationRequested();data.ReadExactly(h);var id=BinaryPrimitives.ReadUInt16LittleEndian(h);var length=BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(2));
                if((bytes+=4+length)>FinanceSourceProfiles.MaxBytes)throw Bad("BIFF globals vượt giới hạn.");
                var body=new byte[length];data.ReadExactly(body);
                if(first){if(id!=0x0809||length<4||BinaryPrimitives.ReadUInt16LittleEndian(body)!=0x0600||BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(2))!=0x0005)throw Bad("Chỉ nhận BIFF8 Excel 97-2003.");first=false;}
                if(id==0x002F)throw new FinanceFormatException("XLS_UNREADABLE_OR_PROTECTED","XLS có FILEPASS; không giải mã.");
                if(id==0x0022){if(epochSeen||length!=2||BinaryPrimitives.ReadUInt16LittleEndian(body)>1)throw Bad("BIFF epoch không hợp lệ.");epochSeen=true;epoch=BinaryPrimitives.ReadUInt16LittleEndian(body)==1;}
                if(id==0x0085){if(length<6||body[4]!=0||body[5]!=0||++sheetCount!=1)throw Bad("Chỉ nhận một worksheet thường hiển thị; không nhận macro/chart sheet.");}
                if(id==0x000A){if(length!=0||sheetCount!=1)throw Bad("BIFF globals không hợp lệ.");return epoch;}
            }
        }
        finally
        {
            fs.Close();
        }
    }
    private static XElement Cell(string address,string value,string type)=>new(S+"c",new XAttribute("r",address),new XAttribute("t",type),type=="inlineStr"?new XElement(S+"is",new XElement(S+"t",new XAttribute(XNamespace.Xml+"space","preserve"),value)):new XElement(S+"v",value));
    private static MemoryStream Workbook(string sheet,bool epoch,IEnumerable<XElement> rows,string[] merges)
    {
        var stream=new MemoryStream();
        try{
            using(var zip=new ZipArchive(stream,ZipArchiveMode.Create,true))
            {
                void Write(string name,XElement x){using var e=zip.CreateEntry(name).Open();x.Save(e,SaveOptions.DisableFormatting);}
                Write("xl/workbook.xml",new XElement(S+"workbook",new XElement(S+"workbookPr",new XAttribute("date1904",epoch?"1":"0")),new XElement(S+"sheets",new XElement(S+"sheet",new XAttribute("name",sheet),new XAttribute(R+"id","rId1")))));
                Write("xl/_rels/workbook.xml.rels",new XElement(P+"Relationships",new XElement(P+"Relationship",new XAttribute("Id","rId1"),new XAttribute("Type",R.NamespaceName+"/worksheet"),new XAttribute("Target","worksheets/sheet1.xml"))));
                Write("xl/worksheets/sheet1.xml",new XElement(S+"worksheet",new XElement(S+"sheetData",rows),merges.Length==0?null:new XElement(S+"mergeCells",merges.Select(m=>new XElement(S+"mergeCell",new XAttribute("ref",m))))));
            }
            stream.Position=0;return stream;
        }catch{stream.Dispose();throw;}
    }
    // RFC-style UTF-8 comma separated records; logical record numbers include blank records.
    // Strict fixed physical width, preserve quoted commas/newlines and leading zero identifiers.
    private static IEnumerable<string[]> Csv(Stream input,int width,CancellationToken ct)
    {
        var h=Signature(input);if(Ole(h)||Zip(h))throw Bad("CSV không được là workbook nhị phân đổi đuôi.");
        using var reader=new StreamReader(input,new UTF8Encoding(false,true),false,8192,true);
        string text;try{text=reader.ReadToEnd();}catch(DecoderFallbackException){throw Bad("CSV phải là UTF-8 hợp lệ.");}if(text.StartsWith('\uFEFF'))text=text[1..];
        if(text.Length>8_000_000||text.Contains('\0'))throw Bad("CSV vượt giới hạn hoặc không phải UTF-8 text.");
        var field=new StringBuilder();var fields=new List<string>();bool quoted=false,closed=false;int records=0;
        void Add(){if(field.Length>32767||fields.Count>=width)throw Bad("CSV vượt giới hạn hoặc sai số cột.");fields.Add(field.ToString());field.Clear();closed=false;}
        string[] Record(){Add();if(++records>30000)throw Bad("CSV vượt giới hạn dòng.");if(fields.Count!=width)throw Bad("CSV cần đúng số cột vật lý ở mọi record.");var a=fields.ToArray();fields.Clear();return a;}
        for(int i=0;i<text.Length;i++)
        {
            if((i&4095)==0)ct.ThrowIfCancellationRequested();char ch=text[i];
            if(quoted){if(ch=='"'){if(i+1<text.Length&&text[i+1]=='"'){field.Append('"');i++;}else{quoted=false;closed=true;}}else field.Append(ch);continue;}
            if(ch==','){Add();continue;}
            if(ch is '\r' or '\n'){if(ch=='\r'&&i+1<text.Length&&text[i+1]=='\n')i++;yield return Record();continue;}
            if(closed)throw Bad("CSV có ký tự sau dấu ngoặc kép đóng.");
            if(ch=='"'){if(field.Length!=0)throw Bad("CSV sai quoting.");quoted=true;continue;}
            field.Append(ch);
        }
        if(quoted)throw Bad("CSV thiếu dấu ngoặc kép đóng.");
        if(field.Length>0||fields.Count>0||closed)yield return Record();
    }
    public static FinanceWorkbook ReadCsv(Stream input,FinanceSourceProfile p,CancellationToken ct)
    {
        var rows=new SortedDictionary<int,Dictionary<int,FinanceCell>>();int r=0;
        foreach(var line in Csv(input,p.Width,ct))
        {
            r++;var cells=new Dictionary<int,FinanceCell>();
            for(int i=0;i<line.Length;i++)
            {
                var value=line[i];if(value.Length==0)continue;
                var col=i+1;var f=p.Fields.SingleOrDefault(x=>x.Column==col);var type=r>1&&f?.Kind==FinanceFieldKind.Number?"n":"inlineStr";
                var header=f?.Header??$"Extra {FinanceXlsxReader.Label(col)}";
                cells[col]=new(new(col,header,value,type,FinanceXlsxReader.Label(col)+r,null,null,null,null,null),null,true,value,type);
            }
            rows.Add(r,cells);
        }
        return new(false,rows,"CSV");
    }
    public static MemoryStream PoCsv(Stream input,CancellationToken ct)
    {
        var rows=new List<XElement>();int r=0;
        foreach(var line in Csv(input,18,ct)){r++;rows.Add(new XElement(S+"row",new XAttribute("r",r),line.Select((v,i)=>Cell(FinanceXlsxReader.Label(i+1)+r,v,"inlineStr"))));}
        return Workbook("CSV",false,rows,[]);
    }
}
