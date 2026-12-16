using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Xml.Linq;
using FinanceLogistics.Infrastructure.FinanceSources;
using FinanceLogistics.Infrastructure.LogisticsTrade;
using Microsoft.Data.SqlClient;

internal static partial class PoExportHttpChecks
{
    private static void CheckExportWorkbook(byte[] bytes,string site,IReadOnlyList<string?[]> expected)
    {
        using var zip=new ZipArchive(new MemoryStream(bytes));
        XNamespace m="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XDocument Read(string name){using var stream=zip.GetEntry(name)!.Open();return XDocument.Load(stream);}
        Check(zip.Entries.Count==5&&Read("xl/workbook.xml").Descendants(m+"sheet").Select(x=>(string?)x.Attribute("name")).SequenceEqual(new[]{"EXPORT_"+site}),"single visible site sheet, no copied parts "+site);
        var sheet=Read("xl/worksheets/sheet1.xml");var rows=sheet.Descendants(m+"row").ToArray();
        var headers=FinanceSourceProfiles.PoExport.Headers.Concat(new[]{"Chứng từ vận đơn (AWB/BL)","Hợp đồng\nContract","Ngày hợp đồng\nContract date","Tờ khai\ndeclaration No.","Ngày tờ khai\nDeclaration date","Tỷ giá tờ khai\nDeclaration exchange rate"}).ToArray();
        Check(rows.Length==expected.Count+1&&rows[0].Elements(m+"c").Select(c=>c.Descendants(m+"t").Single().Value).SequenceEqual(headers),"28 exact headers and site row count "+site);
        static string Label(int n){var s="";for(;n>0;n=(n-1)/26)s=(char)('A'+(n-1)%26)+s;return s;}
        for(var i=0;i<expected.Count;i++)
        {
            var cells=rows[i+1].Elements(m+"c").ToDictionary(c=>(string)c.Attribute("r")!,c=>c.Descendants(m+"t").Single().Value);
            for(var j=0;j<22;j++)if(cells.GetValueOrDefault(Label(j+1)+(i+2).ToString(CultureInfo.InvariantCulture))!=expected[i][j])throw new InvalidOperationException("Export value mismatch (no source values logged).");
            if(cells.Count!=expected[i].Count(x=>x is not null)||FinanceSourceProfiles.ResolvePoExportSite(expected[i][2])!=site)throw new InvalidOperationException("Unexpected Export cell or site.");
        }
        Check(!sheet.Descendants(m+"f").Any()&&sheet.Descendants(m+"c").All(c=>(string?)c.Attribute("t")=="inlineStr"),"literal values, W:AB blank and site isolation "+site);
    }
    public static int HandoffOffline()
    {
        try
        {
            string?[] A(string order){var row=new string?[22];row[0]="0001";row[2]=order;row[6]="2026-04-12";row[8]="=NOT_A_FORMULA";row[9]="0000000123";row[15]="12345678901234567890.123456789012345678";row[21]="TRUE";return row;}
            var a=A("ABCV001");var b=A("ABCX002");var files=PoExportWorkbook.Generate(new(2026,4,1),new[]{a,b,a});
            CheckExportWorkbook(files.Single(f=>f.SiteCode=="1000").Content!,"1000",new[]{a,a});
            CheckExportWorkbook(files.Single(f=>f.SiteCode=="6000").Content!,"6000",new[]{b});
            Check(PoExportWorkbook.Generate(new(2026,4,1),new[]{a}).Single(f=>f.SiteCode=="6000") is {RowCount:0,Content:null},"empty site has no workbook");
            void Reject(string?[] row){try{PoExportWorkbook.Generate(new(2026,4,1),new[]{row});}catch(InvalidDataException){return;}throw new InvalidOperationException("Expected invalid row rejection.");}
            Reject(A("ABC"));var wrong=A("ABCV003");wrong[6]="2026-05-01";Reject(wrong);Check(true,"invalid order and wrong month rejected");
            foreach(var site in new[]{"1000","6000"})
            {
                var original=A(site=="1000"?"ABCV001":"ABCX002");original[15]="123.450000000000000000";
                var released=PoExportWorkbook.Generate(new(2026,4,1),new[]{original}).Single(x=>x.SiteCode==site).Content!;
                var profile=TradeSourceProfiles.Get("XK_"+site,"XK_"+site+"_HEADER1_V7_CONTROLLED");
                var parser=new TradeFileParser();var policy=new TradeParsePolicy("SELECTED_MONTH",new(2026,4,1),new(2026,5,1),false);
                ParsedTradeFile Parse(byte[] bytes)=>parser.Parse(new MemoryStream(bytes),"return.xlsx",profile.SourceCode,policy,profileCode:profile.Code);
                Check(profile.Headers.SequenceEqual(PoExportWorkbook.Headers)&&profile.Fields.Skip(22).All(f=>f.Required),"V7 exact 28 columns, six required "+site);
                Check(Parse(released).Errors>=6,"unfilled released workbook rejected "+site);
                byte[] Fill(int skip=-1)
                {
                    using var ms=new MemoryStream();ms.Write(released);ms.Position=0;
                    using(var zip=new ZipArchive(ms,ZipArchiveMode.Update,true))
                    {
                        const string name="xl/worksheets/sheet1.xml";var entry=zip.GetEntry(name)!;XDocument sheet;
                        using(var stream=entry.Open())sheet=XDocument.Load(stream);
                        XNamespace m="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                        var row=sheet.Descendants(m+"row").Last();string[] addresses=["W2","X2","Y2","Z2","AA2","AB2"];string[] values=["AWB-DEV","CONTRACT-DEV","2026-04-12","DECL-DEV","2026-04-12","25000"];
                        for(var i=0;i<6;i++)if(i!=skip)row.Add(new XElement(m+"c",new XAttribute("r",addresses[i]),new XAttribute("t","inlineStr"),new XElement(m+"is",new XElement(m+"t",values[i]))));
                        entry.Delete();using var output=zip.CreateEntry(name).Open();sheet.Save(output);
                    }
                    return ms.ToArray();
                }
                var parsed=Parse(Fill());Check(parsed.Errors==0&&parsed.DataRows==1&&parsed.Rows.Single().Line is not null,"filled released workbook parses "+site);
                for(var i=0;i<6;i++)Check(Parse(Fill(i)).Errors>0,"missing Logistics field "+(i+1)+" rejected "+site);
            }
            Console.WriteLine("M10304_05_EXPORT_SUBMISSION_OFFLINE_PASS");
            Console.WriteLine("M10303_EXPORT_HANDOFF_OFFLINE_PASS");return 0;
        }
        catch(Exception e){Console.WriteLine("M10303_EXPORT_HANDOFF_OFFLINE_FAIL "+e.GetType().Name);return 2;}
    }
    public static async Task<int> HandoffHttpAsync(string[] args)
    {
        if(args.Length!=2||!OperatingSystem.IsWindows()||!DateOnly.TryParseExact(args[1]+"-01","yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
        {Console.WriteLine("DEV usage: --po-export-handoff-http yyyy-MM");return 2;}
        using var finance=Client();using var a=Client();using var b=Client();
        try
        {
            await using var sql=new SqlConnection(Connection);await sql.OpenAsync();
            async Task<long> Scalar(string query,params (string,object)[] values){await using var cmd=sql.CreateCommand();cmd.CommandText=query;foreach(var (key,value) in values)cmd.Parameters.AddWithValue(key,value);return Convert.ToInt64(await cmd.ExecuteScalarAsync());}
            Check(await Scalar("SELECT CASE WHEN DB_NAME()='FinanceLogistics_Dev_M1_Portal_Test' AND SERVERPROPERTY('IsLocalDB')=1 THEN 1 ELSE 0 END;")==1,"exact DEV LocalDB");
            var period=await Scalar("SELECT PeriodId FROM cfg.ReportingPeriod WHERE PeriodCode=@month AND Status='OPEN';",("@month",args[1]));
            var batch=await Scalar("SELECT r.ActiveBatchId FROM ingest.SubmissionRequirement r JOIN ingest.ImportBatch b ON b.BatchId=r.ActiveBatchId WHERE r.PeriodId=@p AND r.SourceCode='PO_EXPORT' AND r.ScopeCode='FINANCE_SHARED' AND b.Status='COMMITTED' AND b.ErrorCount=0;",("@p",period));
            Check(period>0&&batch>0,"selected period has confirmed active export batch");
            var rows=new List<string?[]>();
            await using(var cmd=sql.CreateCommand())
            {
                cmd.CommandText="""
                    SELECT SequenceReference,CustomerCode,OrderReference,CustomerName,Address,TaxNumber,CONVERT(char(10),CreatedDate,23),CONVERT(char(10),IssuedDate,23),InvoiceSeries,InvoiceNumber,InvoiceStatus,PaymentMethod,ProductDescription,UnitOfMeasure,
                    CONVERT(varchar(60),Quantity),CONVERT(varchar(60),UnitPrice),CONVERT(varchar(60),Amount),CONVERT(varchar(60),Discount),VatRate,CONVERT(varchar(60),VatAmount),CONVERT(varchar(60),TotalAmount),CASE NoCharge WHEN 1 THEN 'TRUE' WHEN 0 THEN 'FALSE' END
                    FROM src.PoExportLine WHERE BatchId=@batch ORDER BY RawRowId;
                    """;cmd.Parameters.AddWithValue("@batch",batch);
                await using var reader=await cmd.ExecuteReaderAsync();while(await reader.ReadAsync()){var row=new string?[22];for(var i=0;i<22;i++)row[i]=reader.IsDBNull(i)?null:reader.GetString(i);rows.Add(row);}
            }
            Check(rows.Count>0&&rows.All(r=>FinanceSourceProfiles.ResolvePoExportSite(r[2]) is "1000" or "6000"),"valid active rows classified");
            var basePath=Route+$"/periods/{period}/export-release";
            string SitePath(string site)=>$"/api/logistics/trade/XK_{site}/periods/{period}/export-handoff";
            var actor=await SignIn(finance,"Finance or IT Admin");Check(actor.Roles.Any(x=>x is "FINANCE" or "SYSTEM_ADMIN")&&!actor.Roles.Contains("LOGISTICS"),"authorized Finance release actor");
            foreach(var (client,site,other) in new[]{(a,"1000","6000"),(b,"6000","1000")})
            {
                var user=await SignIn(client,"Logistics site "+site);Check(user.Roles.SequenceEqual(new[]{"LOGISTICS"})&&user.Sites.SequenceEqual(new[]{site}),"correct Logistics role/site "+site);
                await Fault(403,null,async()=>{await Get<ExportReleaseStatus>(client,basePath);},"Finance release status denied "+site);
                await Fault(403,null,async()=>{using var response=await client.PostAsJsonAsync(basePath,new{expectedBatchId=batch.ToString(CultureInfo.InvariantCulture),reason=""});await Ensure(response);},"Finance release mutation denied "+site);
                await Fault(403,null,async()=>{await Get<ExportSiteStatus>(client,SitePath(other)+"/status");},"cross-site status denied "+site);
                await Fault(403,null,async()=>{await Download(client,SitePath(other));},"cross-site download denied "+site);
                var trade=$"/api/logistics/trade/XK_{site}";
                await Fault(409,"EXPORT_RELEASED_WORKBOOK_REQUIRED",async()=>{await Download(client,trade+"/templates/1/file");},"standalone Export template denied "+site);
                await Fault(409,"NK_RELEASED_WORKBOOK_REQUIRED",async()=>{await Download(client,$"/api/logistics/nk/NK_{site}/templates/1/file");},"standalone Import template denied "+site);
                await Fault(409,"EXPORT_SUBMISSION_LOCKED",async()=>{
                    using var form=new MultipartFormDataContent();form.Add(new StringContent("1"),"templateVersionId");form.Add(new StringContent(Guid.NewGuid().ToString()),"clientUploadId");
                    using var response=await client.PostAsync(trade+"/requirements/0/uploads",form);await Ensure(response);
                },"legacy Export upload locked "+site);
                await Fault(409,"EXPORT_SUBMISSION_LOCKED",async()=>{using var response=await client.PostAsJsonAsync(trade+"/batches/0/confirm",new{expectedRequirementRowVersion="AAAAAAAAAAA=",acceptWarnings=false});await Ensure(response);},"legacy Export confirm locked "+site);
                await Fault(409,"EXPORT_SUBMISSION_LOCKED",async()=>{using var response=await client.PostAsync(trade+"/batches/0/retry-validation",null);await Ensure(response);},"legacy Export retry locked "+site);
            }
            var unreleasedPeriod=await Scalar("""
                SELECT COALESCE(MIN(r.PeriodId),0) FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId
                WHERE r.SourceCode='PO_EXPORT' AND r.ScopeCode='FINANCE_SHARED' AND p.Status='OPEN' AND r.PeriodId<>@p
                AND NOT EXISTS(SELECT 1 FROM ingest.PoExportSiteRelease rel WHERE rel.PeriodId=r.PeriodId AND rel.BatchId=r.ActiveBatchId);
                """,("@p",period));
            Check(unreleasedPeriod>0,"separate open unreleased period available for negative tests");
            foreach(var (client,site) in new[]{(a,"1000"),(b,"6000")})
            {
                var lockedPath=$"/api/logistics/trade/XK_{site}/periods/{unreleasedPeriod}/export-handoff";
                Check((await Get<ExportSiteStatus>(client,lockedPath+"/status")).State=="NOT_RELEASED","unreleased period status "+site);
                await Fault(409,"EXPORT_NOT_RELEASED",async()=>{await Download(client,lockedPath);},"unreleased period download denied "+site);
            }
            var initial=await Get<ExportReleaseStatus>(finance,basePath);var expectedId=batch.ToString(CultureInfo.InvariantCulture);
            Check(initial.ActiveBatchId==expectedId&&(initial.State is "READY_TO_RELEASE" or "RELEASED"),"Finance release status matches active SQL batch");
            if(initial.State=="READY_TO_RELEASE")foreach(var (client,site) in new[]{(a,"1000"),(b,"6000")})
            {
                Check((await Get<ExportSiteStatus>(client,SitePath(site)+"/status")).State=="NOT_RELEASED","unreleased site status "+site);
                await Fault(409,"EXPORT_NOT_RELEASED",async()=>{await Download(client,SitePath(site));},"unreleased site download denied "+site);
            }
            await Fault(409,"EXPORT_ACTIVE_BATCH_CHANGED",async()=>{using var response=await finance.PostAsJsonAsync(basePath,new{expectedBatchId=(batch==1?2L:1L).ToString(CultureInfo.InvariantCulture),reason=""});await Ensure(response);},"stale batch release denied");
            var reason=initial.RequiresReason?"DEV M10303 integration release of confirmed replacement batch":null;
            async Task<ExportReleaseStatus> Release(){using var response=await finance.PostAsJsonAsync(basePath,new{expectedBatchId=expectedId,reason});return await Body<ExportReleaseStatus>(response);}
            var results=await Task.WhenAll(Release(),Release());
            int Count(string site)=>rows.Count(r=>FinanceSourceProfiles.ResolvePoExportSite(r[2])==site);
            Check(results.All(r=>r.State=="RELEASED"&&r.ActiveBatchId==expectedId&&r.Rows1000==Count("1000")&&r.Rows6000==Count("6000")),"concurrent release idempotent and counts conserved");
            foreach(var (client,site) in new[]{(a,"1000"),(b,"6000")})
            {
                var expected=rows.Where(r=>FinanceSourceProfiles.ResolvePoExportSite(r[2])==site).ToArray();var state=await Get<ExportSiteStatus>(client,SitePath(site)+"/status");
                if(expected.Length==0){Check(state.State=="NO_SITE_ROWS","empty site status "+site);await Fault(409,"EXPORT_NO_SITE_ROWS",async()=>{await Download(client,SitePath(site));},"empty site download denied "+site);continue;}
                Check(state.State=="RELEASED","released site status "+site);var first=await Download(client,SitePath(site));var second=await Download(client,SitePath(site));
                Check(SHA256.HashData(first).SequenceEqual(SHA256.HashData(second)),"immutable downloaded workbook "+site);CheckExportWorkbook(first,site,expected);
            }
            Check(await Scalar("SELECT COUNT(*) FROM ingest.PoExportSiteRelease WHERE BatchId=@batch;",("@batch",batch))==2,"exactly two durable site release records");
            Check(await Scalar("SELECT COUNT(*) FROM ops.AuditEvent WHERE ActionCode='PO_EXPORT_RELEASED' AND EntityId=@id;",("@id",expectedId))==1,"exactly one release audit event");
            Check(await Scalar("SELECT ActiveBatchId FROM ingest.SubmissionRequirement WHERE PeriodId=@p AND SourceCode='PO_EXPORT' AND ScopeCode='FINANCE_SHARED';",("@p",period))==batch,"active Finance pointer unchanged");
            Console.WriteLine($"M10303_EXPORT_HANDOFF_HTTP_SQL_PASS Period={args[1]} Batch={batch} Site1000={Count("1000")} Site6000={Count("6000")}");return 0;
        }
        catch(HttpFault e){Console.WriteLine(e.Message);Console.WriteLine("M10303_EXPORT_HANDOFF_HTTP_SQL_FAIL; preserve releases, refresh status before retry.");return 2;}
        catch(Exception e){Console.WriteLine("M10303_EXPORT_HANDOFF_HTTP_SQL_FAIL "+e.GetType().Name);return 2;}
        finally{await SignOut(finance);await SignOut(a);await SignOut(b);}
    }
}
