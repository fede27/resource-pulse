using Microsoft.EntityFrameworkCore;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain.Tenancy;
using TimeSloth.Persistence.ControlPlane;
using TimeSloth.Services.Outbox;

namespace TimeSloth.SignalWorker;

public sealed record OutboxOptions(TimeSpan Interval, TimeSpan InitialDelay);

/// <summary>
/// Acts on the domain events waiting in the outbox of every active tenant (ADR-0041).
/// A suspended tenant's wait: its invitations leave when it is reactivated.
/// </summary>
/// <remarks>
/// Here and not in the API for the reason the sweep is: one process, however many API
/// replicas. It is also private, so the mail credentials stay out of the public one.
/// </remarks>
public sealed class OutboxWorker(
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    OutboxOptions options,
    ILogger<OutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(options.InitialDelay, clock, stoppingToken);
            while (true)
            {
                await ProcessAllTenantsAsync(stoppingToken);
                await Task.Delay(options.Interval, clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task ProcessAllTenantsAsync(CancellationToken ct)
    {
        List<Guid> tenants;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            tenants = await scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>().Tenants
                .Where(t => t.Status == TenantStatus.Active)
                .Select(t => t.Id)
                .ToListAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "The outbox could not be read; trying again in {Interval}.", options.Interval);
            return;
        }

        foreach (var tenant in tenants)
        {
            try
            {
                // Before the DI scope: the session interceptor publishes the tenant to
                // the RLS policies when the connection opens.
                using var _ = TenantScope.For(tenant);
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<OutboxProcessor>().ProcessDueAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "The outbox of tenant {TenantId} could not be processed.", tenant);
            }
        }
    }
}
