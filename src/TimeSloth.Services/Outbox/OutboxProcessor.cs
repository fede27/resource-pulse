using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TimeSloth.Persistence;
using TimeSloth.Persistence.Outbox;

namespace TimeSloth.Services.Outbox;

/// <summary>
/// Hands the due outbox messages of the CURRENT tenant to their handlers (ADR-0041).
/// The caller opens the tenant's scope.
/// </summary>
public sealed class OutboxProcessor(
    TimeSlothDbContext db,
    IEnumerable<IDomainEventHandler> handlers,
    TimeProvider clock,
    ILogger<OutboxProcessor> logger)
{
    private const int BatchSize = 20;

    public async Task ProcessDueAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var due = await db.OutboxMessages
            .Where(m => m.Status == OutboxStatus.Pending && m.NextAttemptAt <= now)
            .OrderBy(m => m.OccurredAt)
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var message in due)
        {
            ct.ThrowIfCancellationRequested();
            await ProcessAsync(message, ct);
        }
    }

    private async Task ProcessAsync(OutboxMessage message, CancellationToken ct)
    {
        message.Start(clock.GetUtcNow().UtcDateTime);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another process took it: two run side by side while a deploy rolls over.
            db.Entry(message).State = EntityState.Detached;
            return;
        }

        try
        {
            var e = OutboxEvents.Read(message);
            var handler = handlers.SingleOrDefault(h => h.EventType == e.GetType())
                ?? throw new InvalidOperationException($"No handler for '{message.Type}'.");

            var handled = await handler.HandleAsync(e, ct);
            message.Complete(clock.GetUtcNow().UtcDateTime, skipped: !handled);
            logger.LogInformation("Outbox message {MessageId} ({Type}): {Status}.", message.Id, message.Type, message.Status);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            message.Fail(clock.GetUtcNow().UtcDateTime, ex.Message);
            logger.Log(message.Status == OutboxStatus.Failed ? LogLevel.Error : LogLevel.Warning, ex,
                "Outbox message {MessageId} ({Type}) failed at attempt {Attempt}; now {Status}.",
                message.Id, message.Type, message.Attempts, message.Status);
        }

        // Not cancellable: what was done must be recorded, or it is done twice.
        await db.SaveChangesAsync(CancellationToken.None);
    }
}
