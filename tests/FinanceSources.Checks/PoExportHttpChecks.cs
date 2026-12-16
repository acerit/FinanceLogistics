using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FinanceLogistics.Application.FinanceSources;
using FinanceLogistics.Application.Imports;
using FinanceLogistics.Application.Periods;
using FinanceLogistics.Infrastructure.FinanceSources;
using Microsoft.Data.SqlClient;

// Explicit opt-in DEV integration test. Real API + running Worker + LocalDB, not a mocked check.
// Writes only PO_EXPORT test batches through authenticated HTTP; retains their history.
// Never read credentials from command-line arguments or print cell values, passwords or tokens.
internal static partial class PoExportHttpChecks
{
    private const string Route = "/api/finance/PO_EXPORT";
    private const string Connection = @"Server=(localdb)\MSSQLLocalDB;Database=FinanceLogistics_Dev_M1_Portal_Test;Integrated Security=True;Encrypt=False;Connect Timeout=10;";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("FAILED: " + label);
        Console.WriteLine("PASS: " + label);
    }
    private sealed record ConfirmResponse(string BatchId, string RequirementId, bool AlreadyCurrent);
    private sealed record TestUser(string UserId, string[] Roles, string[] Sites);
    private sealed record LoginResponse(string Token, string TokenType, TestUser User);
    private sealed record CsrfResponse(string RequestToken, string HeaderName);
    private sealed record SourceAccess(string SourceCode, string ScopeCode);
    private sealed class HttpFault(int status, string code, string correlation) : Exception($"HTTP {status} {code} CorrelationId={correlation}")
    { public int Status { get; } = status; public string Code { get; } = code; }

    private static HttpClient Client() => new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = true })
    { BaseAddress = new Uri("https://localhost:7245"), Timeout = TimeSpan.FromSeconds(60) };

    private static async Task Ensure(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        string code = "HTTP_ERROR";
        // Error messages may contain source values; only emit a bounded technical code.
        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var value = body.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
            if (value is { Length: > 0 and <= 80 } && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_')) code = value;
        }
        catch (JsonException) { }
        var correlation = response.Headers.TryGetValues("X-Correlation-Id", out var h) ? h.FirstOrDefault() : null;
        throw new HttpFault((int)response.StatusCode, code, Guid.TryParse(correlation, out var g) ? g.ToString("N") : "-");
    }
    private static async Task<T> Body<T>(HttpResponseMessage response)
    {
        await Ensure(response);
        var result = await response.Content.ReadFromJsonAsync<T>(Json);
        if (result is null) throw new InvalidOperationException("Empty API response.");
        return result;
    }
    private static async Task<T> Get<T>(HttpClient client, string path)
    { using var response = await client.GetAsync(path); return await Body<T>(response); }
    private static async Task<byte[]> Download(HttpClient client, string path)
    { using var response = await client.GetAsync(path); await Ensure(response); return await response.Content.ReadAsByteArrayAsync(); }
    private static async Task Fault(int status, string? code, Func<Task> action, string label)
    {
        try { await action(); }
        catch (HttpFault e) when (e.Status == status && (code is null || e.Code == code)) { Check(true, label); return; }
        throw new InvalidOperationException("Expected denial: " + label);
    }
    private static string ReadPassword()
    {
        if (Console.IsInputRedirected) throw new InvalidOperationException("Use an interactive DEV terminal.");
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Escape) throw new OperationCanceledException();
            if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; }
            else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }
        Console.WriteLine();
        return text.ToString();
    }
    private static async Task<TestUser> SignIn(HttpClient client, string label)
    {
        Console.Write($"{label} DEV username: ");
        var username = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(username)) throw new InvalidOperationException("DEV username required.");
        Console.Write("DEV password (not echoed): ");
        var password = ReadPassword();
        var csrf = await Get<CsrfResponse>(client, "/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new { username, password }) };
        request.Headers.Add(csrf.HeaderName, csrf.RequestToken);
        using var response = await client.SendAsync(request);
        var login = await Body<LoginResponse>(response);
        if (login.TokenType != "Bearer" || string.IsNullOrWhiteSpace(login.Token)) throw new InvalidOperationException("Invalid session.");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        return login.User;
    }
    private static async Task SignOut(HttpClient client)
    {
        if (client.DefaultRequestHeaders.Authorization is null) return;
        try
        {
            var csrf = await Get<CsrfResponse>(client, "/api/auth/csrf");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
            request.Headers.Add(csrf.HeaderName, csrf.RequestToken);
            using var response = await client.SendAsync(request);
            await Ensure(response);
        }
        catch { Console.WriteLine("DEV session cleanup not confirmed; it expires under existing session policy."); }
        finally { client.DefaultRequestHeaders.Authorization = null; }
    }
    private static void Template(byte[] bytes, FinanceSourceProfile profile)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes));
        XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XDocument Read(string name) { using var input = zip.GetEntry(name)!.Open(); return XDocument.Load(input); }
        Check(Read("xl/workbook.xml").Descendants(s + "sheet").Select(e => (string?)e.Attribute("name")).SequenceEqual(new[] { "EXPORT" }), "API template has only EXPORT worksheet");
        var rows = Read("xl/worksheets/sheet1.xml").Descendants(s + "row").ToArray();
        Check(rows.Length == 1 && (string?)rows[0].Attribute("r") == "1" && rows[0].Elements(s + "c").Select(c => c.Descendants(s + "t").Single().Value).SequenceEqual(profile.Headers), "API template exact 22 headers, no embedded data");
    }
    private static byte[] Synthetic(FinanceSourceProfile profile, bool wrongMonth = false, bool wrongHeader = false)
    {
        var rows = Fixture.Rows(profile);
        rows[2][3] = new("ABCV0001-DEV"); rows[3][3] = new("ABCX0002-DEV");
        foreach (var r in new[] { 2, 3 }) { rows[r][7] = new("12/01/2026"); rows[r][8] = new("10/02/2026"); }
        rows[2][18] = new("-"); rows[2][22] = new("0", "b"); rows[3][22] = new("1", "b");
        if (wrongMonth) rows[2][7] = new("01/02/2026");
        if (wrongHeader) rows[1][3] = new("WRONG HEADER");
        using var workbook = Fixture.Write(profile, rows);
        return workbook.ToArray();
    }
    private static string? Format(object? value) => value switch
    {
        null => null,
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        decimal n => n.ToString("0.##################", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
    };
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2 || !OperatingSystem.IsWindows() || !File.Exists(args[1]) || !args[1].EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
        { Console.WriteLine("Usage on DEV: --po-export-http <original January sample.xlsx>"); return 2; }
        using var finance = Client(); using var site1000 = Client(); using var site6000 = Client();
        try
        {
            var profile = FinanceSourceProfiles.PoExport;
            var month = new FinanceParsePolicy("SELECTED_MONTH", new(2026,1,1), new(2026,2,1), false);
            if (new FileInfo(args[1]).Length > FinanceSourceProfiles.MaxBytes) throw new InvalidOperationException("Sample exceeds configured limit.");
            var sample = await File.ReadAllBytesAsync(args[1]);
            ParsedFinanceFile Parse(byte[] b) { using var s = new MemoryStream(b); return new FinanceFileParser().Parse(s, "sample.xlsx", profile.SourceCode, month); }
            var expectedSample = Parse(sample);
            Check(expectedSample.Errors == 0 && expectedSample.DataRows == 1 && expectedSample.Rows.Count(r => r.Line is not null) == 1, "January sample local parser precheck");
            var synthetic = Synthetic(profile); var expectedSynthetic = Parse(synthetic);
            Check(expectedSynthetic.Errors == 0 && expectedSynthetic.DataRows == 2 && expectedSynthetic.Warnings > 0, "two-site synthetic fixture with warning");
            await using var sql = new SqlConnection(Connection); await sql.OpenAsync();
            async Task<long> Scalar(string query, params (string Name, object Value)[] parameters)
            {
                await using var cmd = sql.CreateCommand(); cmd.CommandText = query; cmd.CommandTimeout = 20;
                foreach (var (name,value) in parameters) cmd.Parameters.AddWithValue(name,value);
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            }
            async Task<string[]> OtherPointers()
            {
                await using var cmd = sql.CreateCommand();
                cmd.CommandText = "SELECT CONCAT(RequirementId,':',COALESCE(CONVERT(varchar(30),ActiveBatchId),'NULL')) FROM ingest.SubmissionRequirement WHERE SourceCode<>'PO_EXPORT' ORDER BY RequirementId;";
                await using var r = await cmd.ExecuteReaderAsync(); var results = new List<string>();
                while (await r.ReadAsync()) results.Add(r.GetString(0)); return results.ToArray();
            }
            Check(await Scalar("SELECT CASE WHEN DB_NAME()='FinanceLogistics_Dev_M1_Portal_Test' AND SERVERPROPERTY('IsLocalDB')=1 THEN 1 ELSE 0 END;") == 1, "exact DEV LocalDB");
            Check(await Scalar("SELECT COUNT(*) FROM ingest.ImportBatch WHERE SourceCode='PO_EXPORT';") == 0, "fresh B test history required; no automatic deletion or overwrite");
            Check(await Scalar("SELECT COUNT(*) FROM ops.ProcessingJob WHERE Status IN('QUEUED','RUNNING');") == 0, "existing processing queue idle");
            long rid = await Scalar("SELECT r.RequirementId FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId WHERE r.SourceCode='PO_EXPORT' AND r.ScopeCode='FINANCE_SHARED' AND p.PeriodCode='2026-01' AND p.Status='OPEN' AND r.ActiveBatchId IS NULL AND JSON_VALUE(r.PolicySnapshotJson,'$.purpose')='PORTAL_TEST_ONLY_NOT_BUSINESS_SIGNOFF';");
            long tid = await Scalar("SELECT TemplateVersionId FROM cfg.TemplateVersion WHERE SourceCode='PO_EXPORT' AND VersionNo=990001 AND Status='APPROVED';");
            Check(rid > 0 && tid > 0 && await Scalar("SELECT COUNT(*) FROM cfg.SourceType WHERE SourceCode='PO_EXPORT' AND IsActive=1;") == 1, "B seed active, January test requirement and template");
            var pointers = await OtherPointers();
            Task<long> Current() => Scalar("SELECT ISNULL(ActiveBatchId,0) FROM ingest.SubmissionRequirement WHERE RequirementId=@r;",("@r",rid));
            Task<long> Revision() => Scalar("SELECT p.DataRevision FROM cfg.ReportingPeriod p JOIN ingest.SubmissionRequirement r ON p.PeriodId=r.PeriodId WHERE r.RequirementId=@r;",("@r",rid));
            var initialRevision = await Revision();
            var actor = await SignIn(finance, "Finance or IT Admin");
            Check(actor.Roles.Any(r => r is "FINANCE" or "SYSTEM_ADMIN") && !actor.Roles.Contains("LOGISTICS"), "authorized Finance/IT Admin test actor");
            var sourceAccess = await Get<SourceAccess[]>(finance,"/api/me/source-access");
            Check(sourceAccess.Length == 16 && sourceAccess.Any(s => s.SourceCode == "PO_EXPORT" && s.ScopeCode == "FINANCE_SHARED"), "16 backend sources, Finance access");
            var periods = await Get<PoPeriodDto[]>(finance, Route + "/periods");
            var jan = periods.Single(p => p.PeriodCode == "2026-01");
            var requirement = (await Get<PoRequirementDto[]>(finance, Route + $"/periods/{jan.PeriodId}/requirements")).Single();
            var template = (await Get<PoTemplateDto[]>(finance,Route+"/templates")).Single(t=>t.VersionNo==990001);
            Check(requirement.RequirementId == rid.ToString() && requirement.ActiveBatchId is null && template.TemplateVersionId == tid.ToString() && template.Profile == profile.Code && template.Headers.SequenceEqual(profile.Headers), "API uses seeded DEV requirement and template");
            var readiness=await Get<JsonElement>(finance,$"/api/react-pilot/requirements/{rid}/readiness?sourceCode=PO_EXPORT&scopeCode=FINANCE_SHARED&templateVersionId={tid}");
            Check(readiness.GetProperty("uploadEnabled").GetBoolean(), "requirement readiness");
            Template(await Download(finance,Route+$"/templates/{tid}/file"),profile);
            // Verify both actual Logistics sessions before any upload. No credential reuse or permission bypass.
            foreach (var (client,site) in new[] {(site1000,"1000"),(site6000,"6000")})
            {
                var logistics = await SignIn(client,"Logistics site "+site);
                Check(logistics.Roles.SequenceEqual(new[]{"LOGISTICS"}) && logistics.Sites.SequenceEqual(new[]{site}), "correct Logistics role/site " + site);
                var allowed = await Get<SourceAccess[]>(client,"/api/me/source-access");
                Check(allowed.All(s=>s.SourceCode!="PO_EXPORT"),"PO_EXPORT absent from Logistics source access " + site);
                await Fault(403,null,async()=>{await Get<PoTemplateDto[]>(client,Route+"/templates");},"Logistics read denied " + site);
                // Use genuine requirement/template; authorization must reject before any batch is created.
                await Fault(403,null,async()=>{await Upload(client,synthetic,"denied.xlsx",Guid.NewGuid());},"Logistics upload denied " + site);
            }
            async Task<UploadPoResult> Upload(HttpClient client, byte[] data, string name, Guid key)
            {
                using var form = new MultipartFormDataContent();
                form.Add(new StringContent(tid.ToString(CultureInfo.InvariantCulture)), "TemplateVersionId");
                form.Add(new StringContent(key.ToString()), "ClientUploadId");
                var file = new ByteArrayContent(data); file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                form.Add(file,"File",name);
                using var response = await client.PostAsync(Route+$"/requirements/{rid}/uploads",form);
                return await Body<UploadPoResult>(response);
            }
            async Task<PoBatchDto> WaitBatch(string id)
            {
                for (var i=0;i<90;i++)
                {
                    var b = await Get<PoBatchDto>(finance,Route+$"/batches/{id}");
                    if (b.JobStatus=="FAILED") throw new InvalidOperationException("Worker failed; inspect JobErrorCode: "+b.JobErrorCode);
                    if (b.JobStatus=="SUCCEEDED" && (b.Status is "READY" or "INVALID")) return b;
                    await Task.Delay(2000);
                }
                throw new InvalidOperationException("Worker did not finish; inspect existing queue; do not rerun or change batch status.");
            }
            async Task<ConfirmResponse> Confirm(PoBatchDto b, bool warnings)
            {
                using var response=await finance.PostAsJsonAsync(Route+$"/batches/{b.BatchId}/confirm",new { expectedRequirementRowVersion=b.RequirementRowVersion, acceptWarnings=warnings });
                return await Body<ConfirmResponse>(response);
            }
            async Task CheckReady(PoBatchDto b, ParsedFinanceFile expected)
            {
                Check(b.Status=="READY" && b.ErrorCount==0 && b.TotalRows==expected.DataRows && b.WarningCount==expected.Warnings,"worker READY and warning count, batch "+b.BatchId);
                var page=await Get<PoPage<FinancePreviewRowDto>>(finance,Route+$"/batches/{b.BatchId}/rows");
                var expectedRows=expected.Rows.Where(r=>r.Line is not null).ToArray();
                Check(page.Total==expectedRows.Length && page.Items.Count==expectedRows.Length && page.Items.Zip(expectedRows).All(pair=>pair.First.SheetName=="EXPORT" && pair.First.RecordNumber==pair.Second.RecordNumber && pair.First.RawCells.SequenceEqual(pair.Second.Cells) && pair.First.NormalizedCells is { } n && n.SequenceEqual(profile.Fields.Select(f=>Format(pair.Second.Line![f.Property])))),"raw cells and all 22 typed fields roundtrip through SQL/API, batch "+b.BatchId);
                var issues=await Get<PoPage<PoIssueDto>>(finance,Route+$"/batches/{b.BatchId}/issues");
                Check(issues.Total==expected.Warnings && issues.Items.Count==expected.Warnings && issues.Items.All(i=>i.Severity=="WARNING"),"persisted warnings exposed in review");
                foreach(var issue in issues.Items) Console.WriteLine($"WARNING {issue.IssueCode} row={issue.RecordNumber} column={issue.ColumnName}");
                var id=long.Parse(b.BatchId,CultureInfo.InvariantCulture);
                Check(await Scalar("SELECT COUNT(*) FROM src.PoExportLine WHERE BatchId=@id;",("@id",id))==expectedRows.Length && await Scalar("SELECT COUNT(*) FROM ingest.RawRow WHERE BatchId=@id;",("@id",id))==expectedRows.Length,"typed/raw rows persisted once");
            }
            await Fault(400,"FILE_TYPE_UNSUPPORTED",async()=>{await Upload(finance,synthetic,"wrong.xlsm",Guid.NewGuid());},"non-XLSX rejected before queue");
            Check(await Scalar("SELECT COUNT(*) FROM ingest.ImportBatch WHERE SourceCode='PO_EXPORT';")==0,"denied uploads created no batch");
            var key=Guid.NewGuid();
            var concurrent=await Task.WhenAll(Upload(finance,synthetic,"M10302B_synthetic.xlsx",key),Upload(finance,synthetic,"M10302B_synthetic.xlsx",key));
            Check(concurrent[0].BatchId==concurrent[1].BatchId && concurrent.Count(x=>x.AlreadyReceived)==1,"concurrent upload idempotent");
            var a=await WaitBatch(concurrent[0].BatchId); await CheckReady(a,expectedSynthetic);
            Check(await Scalar("SELECT COUNT(*) FROM ops.ProcessingJob WHERE JobType='FINANCE_VALIDATE' AND IdempotencyKey=CONCAT('finance-validate:',@id);",("@id",long.Parse(a.BatchId)))==1,"one durable validation job");
            var b=await WaitBatch((await Upload(finance,sample,"M10302B_finance_sample.xlsx",Guid.NewGuid())).BatchId);
            await CheckReady(b,expectedSample);
            var originalBytes=await Download(finance,Route+$"/batches/{b.BatchId}/original");
            Check(SHA256.HashData(sample).SequenceEqual(SHA256.HashData(originalBytes)),"original uploaded bytes preserved");
            foreach (var (client,site) in new[] {(site1000,"1000"),(site6000,"6000")})
            {
                await Fault(403,null,async()=>{await Get<PoBatchDto>(client,Route+$"/batches/{a.BatchId}");},"Logistics batch read denied " + site);
                await Fault(403,null,async()=>{
                    using var denied=await client.PostAsJsonAsync(Route+$"/batches/{a.BatchId}/confirm",new { expectedRequirementRowVersion=a.RequirementRowVersion,acceptWarnings=true });
                    await Ensure(denied);
                },"Logistics confirm denied " + site);
                await SignOut(client);
            }
            Check(await Current()==0 && await Revision()==initialRevision,"validation does not activate batches");
            await Fault(409,"WARNINGS_NOT_ACCEPTED",async()=>{await Confirm(a,false);},"warning acknowledgement required");
            var confirmed=await Task.WhenAll(Confirm(a,true),Confirm(a,true));
            Check(confirmed.Count(c=>c.AlreadyCurrent)==1 && await Revision()==initialRevision+1 && await Current()==long.Parse(a.BatchId),"concurrent Confirm activates once and increments revision once");
            await Fault(409,"REQUIREMENT_CHANGED",async()=>{await Confirm(b,true);},"stale sample preview cannot confirm");
            b=await Get<PoBatchDto>(finance,Route+$"/batches/{b.BatchId}");
            await Confirm(b,true);
            Check(await Current()==long.Parse(b.BatchId) && await Revision()==initialRevision+2,"fresh sample confirmed and ActiveBatchId points to sample");
            await Fault(409,"BATCH_SUPERSEDED",async()=>{await Confirm(a,true);},"old committed batch cannot reactivate");
            foreach(var (bytes,issueCode) in new[]{(Synthetic(profile,wrongMonth:true),"WRONG_COVERAGE"),(Synthetic(profile,wrongHeader:true),"HEADER_MISMATCH")})
            {
                var bad=await WaitBatch((await Upload(finance,bytes,"M10302B_invalid.xlsx",Guid.NewGuid())).BatchId);
                Check(bad.Status=="INVALID" && bad.ErrorCount>0 && (await Get<PoPage<PoIssueDto>>(finance,Route+$"/batches/{bad.BatchId}/issues")).Items.Any(i=>i.IssueCode==issueCode),"invalid upload: "+issueCode);
                await Fault(409,"BATCH_NOT_READY",async()=>{await Confirm(bad,true);},"invalid batch cannot confirm");
            }
            var currentPointers=await OtherPointers();
            Check(await Current()==long.Parse(b.BatchId) && await Revision()==initialRevision+2 && pointers.SequenceEqual(currentPointers),"invalid files and PO_EXPORT confirmation leave other source pointers unchanged");
            Check(await Scalar("SELECT COUNT(*) FROM ops.AuditEvent WHERE ActionCode='FINANCE_CONFIRMED' AND EntityId IN(CONVERT(nvarchar(200),@a),CONVERT(nvarchar(200),@b));",("@a",long.Parse(a.BatchId)),("@b",long.Parse(b.BatchId)))==2,"exactly two confirm audit events");
            Console.WriteLine($"M10302B_HTTP_SQL_WORKER_PASS RequirementId={rid} TemplateVersionId={tid} ActiveBatchId={b.BatchId}");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e is HttpFault or InvalidOperationException ? e.Message : "Integration exception: "+e.GetType().Name);
            Console.Error.WriteLine("M10302B_HTTP_SQL_WORKER_FAIL; retain test history, do not reseed or reset statuses."); return 1;
        }
        finally { await SignOut(site1000); await SignOut(site6000); await SignOut(finance); }
    }
}
