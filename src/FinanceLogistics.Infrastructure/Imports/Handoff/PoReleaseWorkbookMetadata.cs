using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using FinanceLogistics.Infrastructure.LogisticsNk;

namespace FinanceLogistics.Infrastructure.Imports.Handoff;

// OPC custom properties preserve the existing single-sheet NK layout. A property is
// limited to 200 ASCII characters to avoid Excel's custom-property string limit.
// Reading this envelope does NOT authenticate the token or authorize an upload.
public static class PoReleaseWorkbookMetadata
{
    private const string Part="docProps/custom.xml", Prefix="FinLogReleaseV1_";
    private const string Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/custom-properties";
    private const string Mime="application/vnd.openxmlformats-officedocument.custom-properties+xml";
    private const string Fmt="{D5CDD505-2E9C-101B-9397-08002B2CF9AE}";
    private static readonly XNamespace P="http://schemas.openxmlformats.org/officeDocument/2006/custom-properties";
    private static readonly XNamespace V="http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes";
    private static readonly XNamespace R="http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace T="http://schemas.openxmlformats.org/package/2006/content-types";
    private static InvalidDataException Invalid()=>new("Missing or invalid Finance release metadata. Download the current workbook again.");
    private static bool Token(string s)=>s.Length is >0 and <=8192 && s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_');
    private static string Name(int i)=>Prefix+i.ToString("D2",CultureInfo.InvariantCulture);
    private static void CheckZip(ZipArchive z)
    {
        if(z.Entries.Count>2000 || z.Entries.Sum(x=>x.Length)>50L*1024*1024 ||
            z.Entries.Select(x=>x.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=z.Entries.Count) throw Invalid();
    }
    private static XDocument Xml(ZipArchive z,string path)
    {
        var e=z.GetEntry(path)??throw Invalid();
        if(e.Length>256*1024)throw Invalid();
        using var s=e.Open();using var r=XmlReader.Create(s,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=256*1024});
        return XDocument.Load(r);
    }
    private static void Put(ZipArchive z,string path,XDocument doc)
    {
        z.GetEntry(path)?.Delete();
        using var w=new StreamWriter(z.CreateEntry(path).Open(),new UTF8Encoding(false));doc.Save(w,SaveOptions.DisableFormatting);
    }
    public static byte[] Attach(byte[] workbook,string token)
    {
        if(!Token(token)||workbook.LongLength>NkSourceProfiles.MaxBytes)throw Invalid();
        using var ms=new MemoryStream();ms.Write(workbook);ms.Position=0;
        using(var z=new ZipArchive(ms,ZipArchiveMode.Update,true))
        {
            CheckZip(z);
            var rel=Xml(z,"_rels/.rels");var types=Xml(z,"[Content_Types].xml");
            if(rel.Root?.Name!=R+"Relationships"||types.Root?.Name!=T+"Types"||z.GetEntry(Part)!=null ||
                rel.Root.Elements(R+"Relationship").Any(x=>(string?)x.Attribute("Type")==Type||(string?)x.Attribute("Id")=="rIdFinLogRelease")||
                types.Root.Elements(T+"Override").Any(x=>(string?)x.Attribute("PartName")=="/"+Part))throw Invalid();
            rel.Root.Add(new XElement(R+"Relationship",new XAttribute("Id","rIdFinLogRelease"),new XAttribute("Type",Type),new XAttribute("Target",Part)));
            types.Root.Add(new XElement(T+"Override",new XAttribute("PartName","/"+Part),new XAttribute("ContentType",Mime)));
            var props=new XElement(P+"Properties",new XAttribute(XNamespace.Xmlns+"vt",V.NamespaceName));
            for(int i=0;i*200<token.Length;i++)
                props.Add(new XElement(P+"property",new XAttribute("fmtid",Fmt),new XAttribute("pid",i+2),new XAttribute("name",Name(i)),
                    new XElement(V+"lpwstr",token.Substring(i*200,Math.Min(200,token.Length-i*200)))));
            Put(z,"_rels/.rels",rel);Put(z,"[Content_Types].xml",types);Put(z,Part,new XDocument(props));
        }
        var bytes=ms.ToArray();if(bytes.LongLength>NkSourceProfiles.MaxBytes)throw Invalid();
        if(Read(bytes)!=token)throw Invalid();return bytes;
    }
    public static string Read(byte[] workbook)
    {
        if(workbook.LongLength>NkSourceProfiles.MaxBytes)throw Invalid();
        try
        {
            using var ms=new MemoryStream(workbook,false);using var z=new ZipArchive(ms,ZipArchiveMode.Read);
            CheckZip(z);
            var rel=Xml(z,"_rels/.rels");var types=Xml(z,"[Content_Types].xml");var props=Xml(z,Part);
            if(rel.Root?.Name!=R+"Relationships"||types.Root?.Name!=T+"Types"||props.Root?.Name!=P+"Properties")throw Invalid();
            var links=rel.Root.Elements(R+"Relationship").Where(x=>(string?)x.Attribute("Type")==Type).ToArray();
            var overrides=types.Root.Elements(T+"Override").Where(x=>(string?)x.Attribute("PartName")=="/"+Part).ToArray();
            if(links.Length!=1||!new[]{Part,"/"+Part}.Contains((string?)links[0].Attribute("Target"),StringComparer.Ordinal)||
                (string?)links[0].Attribute("TargetMode") is not (null or "Internal")||overrides.Length!=1||(string?)overrides[0].Attribute("ContentType")!=Mime)throw Invalid();
            var properties=props.Root.Elements(P+"property").ToArray();
            var parts=properties.Where(x=>((string?)x.Attribute("name"))?.StartsWith(Prefix,StringComparison.OrdinalIgnoreCase)==true)
                .OrderBy(x=>(string?)x.Attribute("name"),StringComparer.Ordinal).ToArray();
            if(parts.Length is <1 or >41)throw Invalid();
            var text=new StringBuilder();
            for(var i=0;i<parts.Length;i++)
            {
                var p=parts[i];var values=p.Elements().ToArray();
                if((string?)p.Attribute("name")!=Name(i)||!string.Equals((string?)p.Attribute("fmtid"),Fmt,StringComparison.OrdinalIgnoreCase)||
                    values.Length!=1||values[0].Name!=V+"lpwstr"||values[0].HasElements||!Token(values[0].Value)||values[0].Value.Length>200||
                    (i<parts.Length-1&&values[0].Value.Length!=200))throw Invalid();
                text.Append(values[0].Value);
            }
            var token=text.ToString();if(!Token(token))throw Invalid();return token;
        }
        catch(XmlException){throw Invalid();}
    }
}
