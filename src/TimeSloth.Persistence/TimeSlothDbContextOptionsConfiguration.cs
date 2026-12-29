using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using TimeSloth.Persistence.Outbox;
using TimeSloth.Persistence.Tenancy;

namespace TimeSloth.Persistence;

public sealed class TimeSlothDbContextOptionsConfiguration(
    AuditInterceptor auditInterceptor,
    TenantStampInterceptor tenantStampInterceptor,
    TenantSessionInterceptor tenantSessionInterceptor)
    : IDbContextOptionsConfiguration<TimeSlothDbContext>
{
    private static readonly OutboxInterceptor Outbox = new();

    public void Configure(IServiceProvider serviceProvider, DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder
            .UseSnakeCaseNamingConvention()
            // The outbox first: the rows it adds are then stamped with the tenant.
            .AddInterceptors(Outbox, auditInterceptor, tenantStampInterceptor, tenantSessionInterceptor);
    }
}
