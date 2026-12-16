using System.Net;
using FinanceLogistics.Infrastructure.Imports;

namespace FinanceLogistics.Api.Security;

internal static class ExportHandoffRuntime
{
    internal static bool Allows(IWebHostEnvironment? environment, IConfiguration? config, HttpContext context, bool submission = false)
    {
        if (environment is null || config is null || !config.GetValue<bool>("PoExportHandoff:Enabled") ||
            (submission && !config.GetValue<bool>("PoExportHandoff:SubmissionEnabled")) ||
            new[] { "Forwarded", "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto" }.Any(context.Request.Headers.ContainsKey)) return false;
        var request = context.Request;
        if (environment.IsDevelopment())
            return request.IsHttps && string.Equals(request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase) &&
                context.Connection.RemoteIpAddress is IPAddress ip && IPAddress.IsLoopback(ip) &&
                (request.Host.Port is 7243 or 7245) && request.Host.Port == context.Connection.LocalPort;
        return environment.IsEnvironment("UAT") && config.GetValue<bool>("ServerUat:Enabled") &&
            config.GetValue<bool>("ServerUat:WritesEnabled") &&
            (!config.GetValue<bool>("ServerUat:InternalHttpEnabled") || config.GetValue<bool>("ServerUat:InternalHttpBusinessEnabled")) &&
            ServerUatGuard.AllowsEndpoint(config.GetValue<bool>("ServerUat:InternalHttpEnabled"),
                config.GetValue<int>("ServerUat:InternalHttpPort", 80), request.IsHttps, request.Host.Host, request.Host.Port,
                config["ServerUat:HostName"] ?? "", ServerUatGuard.ValidateHttpsPort(config["ServerUat:HttpsPort"]));
    }
}
