using System.Security.Cryptography;
using System.Text.Json;
using FinanceLogistics.Infrastructure.Imports.Handoff;
using FinanceLogistics.Infrastructure.LogisticsNk;
using Microsoft.AspNetCore.DataProtection;

namespace FinanceLogistics.Api.Services;

// Long-lived workbook identity, separate purpose from the short-lived Finance review.
// Not a bearer authorization grant. Future upload must authenticate the actor and compare
// all claims with the current release and actual content under the period lock.
public sealed class PoWorkbookReleaseToken(IDataProtectionProvider provider)
{
    private readonly IDataProtector protector=provider.CreateProtector("FinanceLogistics.PO.WorkbookRelease.TEST.V1");
    private static InvalidDataException Invalid()=>new("Invalid Finance release token. Download the current workbook again.");
    private static void Validate(PoReleaseIdentity x)
    {
        if(x.ReleaseId<=0||x.PeriodId<=0||x.Start.Day!=1||x.Start==new DateOnly(9999,12,1)||x.Version<=0||x.RowCount is <1 or >10000||
            x.SiteCode is not ("1000" or "6000")||x.Profile!=(x.SiteCode=="1000"?NkSourceProfiles.R1Site1000Code:NkSourceProfiles.R1Site6000Code)||
            x.FingerprintVersion!=PoHandoffReconciliation.FingerprintVersion||x.Fingerprint is not {Length:64}||!x.Fingerprint.All(c=>c is >= '0' and <= '9' or >= 'A' and <= 'F'))throw Invalid();
    }
    public string Issue(PoReleaseIdentity identity){Validate(identity);return protector.Protect(JsonSerializer.Serialize(identity));}
    public PoReleaseIdentity Read(string token,int periodId,string site)
    {
        if(string.IsNullOrWhiteSpace(token)||token.Length>8192)throw Invalid();
        try
        {
            var x=JsonSerializer.Deserialize<PoReleaseIdentity>(protector.Unprotect(token))??throw Invalid();
            Validate(x);if(x.PeriodId!=periodId||x.SiteCode!=site)throw Invalid();return x;
        }
        catch(Exception e)when(e is CryptographicException or JsonException or ArgumentException or FormatException){throw Invalid();}
    }
}
