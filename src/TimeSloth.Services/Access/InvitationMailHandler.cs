using Microsoft.EntityFrameworkCore;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain.Events;
using TimeSloth.Mail;
using TimeSloth.Persistence;
using TimeSloth.Persistence.ControlPlane;
using TimeSloth.Services.Outbox;

namespace TimeSloth.Services.Access;

/// <summary>Where the invitation leads and the language it is written in.</summary>
public sealed record InvitationMailOptions(Uri AppOrigin, string Language);

/// <summary>What the templates of the invitation (<c>TimeSloth.Mail/Templates/invitation</c>) may read.</summary>
/// <remarks>
/// <b>No secret and no token</b>: the link is the application's address, and what opens
/// the door is signing in with the invited, verified address (ADR-0030). Forwarding the
/// mail therefore gives nobody anything.
/// </remarks>
public sealed record InvitationMailModel(string Organization, string Email, string Role, string AppUrl)
{
    public const string Template = "invitation";
}

/// <summary>Mails the invitation of whoever was invited, from the application or from <c>TimeSloth.Ops</c>.</summary>
public sealed class InvitationMailHandler(
    TimeSlothDbContext db,
    ControlPlaneDbContext controlPlane,
    ITenantContext tenant,
    MailTemplates templates,
    IMailSender sender,
    InvitationMailOptions options) : IDomainEventHandler
{
    public Type EventType => typeof(MembershipInvited);

    public async Task<bool> HandleAsync(IDomainEvent e, CancellationToken ct)
    {
        var id = ((MembershipInvited)e).MembershipId;
        var membership = await db.Memberships.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct);

        // Revoked in the meantime, or already in.
        if (membership is not { IsPending: true }) return false;

        var organization = await controlPlane.Tenants
            .Where(t => t.Id == tenant.TenantId)
            .Select(t => t.Name)
            .SingleAsync(ct);

        var model = new InvitationMailModel(
            organization, membership.Email, membership.Role.ToString(), options.AppOrigin.ToString());
        await sender.SendAsync(
            await templates.RenderAsync(InvitationMailModel.Template, options.Language, membership.Email, model), ct);
        return true;
    }
}
