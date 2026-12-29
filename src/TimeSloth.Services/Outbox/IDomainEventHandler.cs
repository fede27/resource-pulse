using TimeSloth.Domain.Events;

namespace TimeSloth.Services.Outbox;

/// <summary>
/// Acts on one kind of domain event, after the change that raised it was committed.
/// </summary>
/// <remarks>
/// It may be called again for the same event (a crash between acting and recording it),
/// and always later than the change: read the current state instead of trusting that the
/// event still holds.
/// </remarks>
public interface IDomainEventHandler
{
    Type EventType { get; }

    /// <summary>False when there was nothing left to do; an exception to be tried again later.</summary>
    Task<bool> HandleAsync(IDomainEvent e, CancellationToken ct);
}
