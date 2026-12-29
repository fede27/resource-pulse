using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TimeSloth.Domain;

namespace TimeSloth.Persistence.Outbox;

/// <summary>
/// Turns the domain events somebody acts on into outbox rows, in the same save as the
/// change that raised them: both are committed, or neither (ADR-0041).
/// </summary>
/// <remarks>Runs before the tenant stamp, which then stamps these rows like any other.</remarks>
public sealed class OutboxInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private static void Collect(DbContext? context)
    {
        if (context is null) return;

        foreach (var source in context.ChangeTracker.Entries<IHasDomainEvents>().Select(e => e.Entity).ToList())
        {
            var messages = source.DomainEvents.Select(OutboxEvents.ToMessage).OfType<OutboxMessage>().ToList();
            if (messages.Count == 0) continue;

            context.AddRange(messages);
            // Or a second save of the same context would announce them again.
            source.ClearDomainEvents();
        }
    }
}
