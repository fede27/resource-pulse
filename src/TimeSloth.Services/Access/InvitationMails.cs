using Microsoft.EntityFrameworkCore;
using TimeSloth.Domain.Events;
using TimeSloth.Persistence;
using TimeSloth.Persistence.Outbox;

namespace TimeSloth.Services.Access;

/// <summary>Where the last invitation mail of a pending membership stands.</summary>
public enum InvitationMailState
{
    Queued = 0,

    /// <summary>Our mail server took it. Not the same as delivered.</summary>
    Sent = 1,

    /// <summary>It did not leave, and it will be tried again without anybody asking.</summary>
    Retrying = 2,

    /// <summary>It did not leave and nobody tries again until it is asked for.</summary>
    Failed = 3
}

/// <summary>Reads the invitation mails off the outbox (ADR-0041), where they already are.</summary>
internal static class InvitationMails
{
    /// <summary>
    /// How many may be asked for in a day, per tenant. Seats do not limit them:
    /// correcting the address of a single invite over and over would mail anybody.
    /// </summary>
    public const int DailyLimit = 50;

    public static async Task<bool> IsOverDailyLimitAsync(this TimeSlothDbContext db, DateTime now, CancellationToken ct)
    {
        var since = now.AddDays(-1);
        return await db.OutboxMessages.CountAsync(
            m => m.Type == OutboxEvents.MembershipInvited && m.OccurredAt > since, ct) >= DailyLimit;
    }

    /// <summary>The state of the latest mail of each membership, among those asked for from <paramref name="since"/> on.</summary>
    public static async Task<Dictionary<Guid, InvitationMailState>> ReadStatesAsync(
        this TimeSlothDbContext db, DateTime since, CancellationToken ct)
    {
        var messages = await db.OutboxMessages.AsNoTracking()
            .Where(m => m.Type == OutboxEvents.MembershipInvited && m.OccurredAt >= since)
            .OrderBy(m => m.OccurredAt)
            .ToListAsync(ct);

        var states = new Dictionary<Guid, InvitationMailState>();
        foreach (var message in messages)
            // In order, so the last one written is the latest.
            if (StateOf(message) is { } state) states[MembershipOf(message)] = state;
        return states;
    }

    /// <summary>Whether another mail was asked for after this one, which is then not worth sending.</summary>
    public static async Task<bool> HasNewerThanAsync(this TimeSlothDbContext db, MembershipInvited e, CancellationToken ct)
    {
        var occurredAt = e.OccurredAt.UtcDateTime;
        var newer = await db.OutboxMessages.AsNoTracking()
            .Where(m => m.Type == OutboxEvents.MembershipInvited && m.OccurredAt > occurredAt)
            .ToListAsync(ct);
        return newer.Any(m => MembershipOf(m) == e.MembershipId);
    }

    private static Guid MembershipOf(OutboxMessage message) => ((MembershipInvited)OutboxEvents.Read(message)).MembershipId;

    private static InvitationMailState? StateOf(OutboxMessage message) => message.Status switch
    {
        OutboxStatus.Processed => InvitationMailState.Sent,
        OutboxStatus.Failed => InvitationMailState.Failed,
        OutboxStatus.Pending => message.LastError is null ? InvitationMailState.Queued : InvitationMailState.Retrying,
        _ => null
    };
}
