using FinanceLogistics.Application.Periods;
using FinanceLogistics.Infrastructure.Imports;
using FinanceLogistics.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FinanceLogistics.Infrastructure.Periods;

public static class PoPeriodRegistration
{
    public static IServiceCollection AddPoPeriodQueries(this IServiceCollection services, string connectionString, ServerUatGuard? serverUat = null)
    {
        services.AddDbContext<ImportDbContext>(options => {
            options.UseSqlServer(connectionString, sql => sql.UseCompatibilityLevel(140));
            if (serverUat is not null) options.AddInterceptors(new ServerUatConnectionInterceptor(serverUat));
        });
        services.AddScoped<IPoPeriodReader, SqlPoPeriodReader>();
        return services;
    }
}
