namespace TimeSloth.Persistence.Outbox;

public enum OutboxStatus
{
    /// <summary>Waiting for its turn, or for the next attempt.</summary>
    Pending,

    Processed,

    /// <summary>There was nothing left to do by the time it was read.</summary>
    Skipped,

    /// <summary>Every attempt failed: nobody tries again on their own.</summary>
    Failed
}

/// <summary>
/// A domain event somebody has to act on, saved in the transaction of the change that
/// raised it (ADR-0041). Tenant data, like the rows it speaks of.
/// </summary>
public sealed class OutboxMessage
{
    /// <summary>How long an attempt may take before another reader may try the same row.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    /// <summary>The wait after each failed attempt; when they are over, the message has failed.</summary>
    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(12)];

    private const int MaxErrorLength = 500;

    public Guid Id { get; private set; }
    public string Type { get; private set; } = string.Empty;
    public string Payload { get; private set; } = string.Empty;
    public DateTime OccurredAt { get; private set; }
    public OutboxStatus Status { get; private set; }

    /// <summary>Attempts started. Also the concurrency token: two readers cannot both start the same one.</summary>
    public int Attempts { get; private set; }
    public DateTime NextAttemptAt { get; private set; }
    public DateTime? CompletedAt { get; private set; }
    public string? LastError { get; private set; }

    private OutboxMessage() { }

    public static OutboxMessage Create(string type, string payload, DateTime occurredAt) => new()
    {
        Id = Guid.NewGuid(),
        Type = type,
        Payload = payload,
        OccurredAt = occurredAt,
        NextAttemptAt = occurredAt,
        Status = OutboxStatus.Pending
    };

    /// <summary>
    /// Takes the row for one attempt, to be saved BEFORE acting. A process that dies in
    /// the middle leaves it due again when the lease ends, so it is delivered at least once.
    /// </summary>
    public void Start(DateTime now)
    {
        Attempts++;
        NextAttemptAt = now + Lease;
    }

    public void Complete(DateTime now, bool skipped)
    {
        Status = skipped ? OutboxStatus.Skipped : OutboxStatus.Processed;
        CompletedAt = now;
        LastError = null;
    }

    public void Fail(DateTime now, string error)
    {
        LastError = error.Length <= MaxErrorLength ? error : error[..MaxErrorLength];
        if (Attempts <= Backoff.Length)
        {
            NextAttemptAt = now + Backoff[Attempts - 1];
            return;
        }

        Status = OutboxStatus.Failed;
        CompletedAt = now;
    }
}
