using FinanceLogistics.Infrastructure.Imports.Handoff;
using FinanceLogistics.Infrastructure.LogisticsNk;
using Microsoft.AspNetCore.DataProtection;

namespace FinanceLogistics.Api.Services;

public sealed class NkApiWorkbookVerifier(IDataProtectionProvider provider) : INkWorkbookVerifier
{
    public PoReleaseIdentity Verify(string token,int periodId,string site)=>new PoWorkbookReleaseToken(provider).Read(token,periodId,site);
}
