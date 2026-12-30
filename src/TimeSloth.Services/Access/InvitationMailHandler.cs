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
/// <param name="InvitedBy">
/// Empty when it was made by an operator (<c>TimeSloth.Ops</c>): the organization invites, then.
/// Never null: to a template, a null is a value the model lacks.
/// </param>
/// <param name="InviteUrl">
/// Personal: whoever holds it can create the account of the invited address while it
/// lasts (ADR-0042). It is in this mail and nowhere else.
/// </param>
/// <param name="AppUrl">For the footer of the layout.</param>
public sealed record InvitationMailModel(
    string Organization, string Email, string Role, string InvitedBy, string InviteUrl, DateTime ExpiresOn, string AppUrl)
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
    InvitationMailOptions options,
    TimeProvider clock) : IDomainEventHandler
{
    /// <summary>
    /// The SPA's welcome page. The token is in the fragment, which a browser sends to no
    /// server and so ends up in no log.
    /// </summary>
    private const string WelcomePath = "login/invite#";

    public Type EventType => typeof(MembershipInvited);

    public async Task<bool> HandleAsync(IDomainEvent e, CancellationToken ct)
    {
        var invited = (MembershipInvited)e;
        var membership = await db.Memberships.FirstOrDefaultAsync(m => m.Id == invited.MembershipId, ct);

        // Revoked in the meantime, or already in.
        if (membership is not { IsPending: true }) return false;
        // Asked for again while this one was waiting: a second mail would only kill the
        // link of the other.
        if (await db.HasNewerThanAsync(invited, ct)) return false;

        var organization = await controlPlane.Tenants
            .Where(t => t.Id == tenant.TenantId)
            .Select(t => t.Name)
            .SingleAsync(ct);
        var invitedBy = membership.GrantedByUserSub is { } granter
            ? await db.Memberships.Where(m => m.UserSub == granter).Select(m => m.DisplayName).FirstOrDefaultAsync(ct)
            : null;

        var token = InviteToken.Create();
        var expiresAt = clock.GetUtcNow().UtcDateTime + InviteToken.Lifetime;

        var model = new InvitationMailModel(
            organization, membership.Email, membership.Role.ToString(), invitedBy ?? string.Empty,
            new Uri(options.AppOrigin, WelcomePath + token).ToString(), expiresAt, options.AppOrigin.ToString());
        await sender.SendAsync(
            await templates.RenderAsync(InvitationMailModel.Template, options.Language, membership.Email, model), ct);

        // After the mail has left, so that one that fails does not take the previous
        // link away with it.
        membership.IssueInviteToken(InviteToken.Hash(token), expiresAt);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Revoked, or corrected to another address, while the mail was leaving. Its
            // link must not work, and does not: the hash was never saved.
            db.Entry(membership).State = EntityState.Detached;
        }

        return true;
    }
}
