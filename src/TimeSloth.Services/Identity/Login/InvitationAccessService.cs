using TimeSloth.Common.Results;
using TimeSloth.Domain.Tenancy;
using TimeSloth.Persistence.Tenancy;
using TimeSloth.Services.Access;

namespace TimeSloth.Services.Identity.Login;

/// <summary>What somebody holding an invitation link may do before signing in (ADR-0042).</summary>
/// <remarks>
/// <b>It writes nothing in our database and enters no tenant.</b> It reads one invite and
/// creates, at most, the account of the invited address in the identity provider. The
/// invite is claimed where it always was: at sign-in, on the verified address (ADR-0030).
/// </remarks>
public interface IInvitationAccessService
{
    Task<ServiceResult<InvitationDto>> OpenAsync(string token, CancellationToken ct = default);

    /// <summary>The address a usable link was sent to.</summary>
    Task<ServiceResult<string>> GetInvitedAddressAsync(string token, CancellationToken ct = default);

    /// <summary>Creates the account with the chosen password, and signs it in.</summary>
    Task<ServiceResult<LoginOutcome>> AcceptAsync(AcceptInvitationRequestDto dto, CancellationToken ct = default);
}

/// <inheritdoc cref="IInvitationAccessService"/>
public sealed class InvitationAccessService(
    IMembershipLocator locator,
    IZitadelLoginService login,
    TimeProvider clock) : IInvitationAccessService
{
    public async Task<ServiceResult<InvitationDto>> OpenAsync(string token, CancellationToken ct = default)
    {
        var found = await FindUsableAsync(token, ct);
        if (found.IsFailure) return ServiceResult<InvitationDto>.Failure(found.Error!);

        var invitation = found.Value;
        return ServiceResult<InvitationDto>.Success(new InvitationDto
        {
            Organization = invitation.Organization,
            Email = invitation.Email,
            Role = invitation.Role,
            HasAccount = await login.HasAccountAsync(invitation.Email, ct)
        });
    }

    public async Task<ServiceResult<string>> GetInvitedAddressAsync(string token, CancellationToken ct = default)
    {
        var found = await FindUsableAsync(token, ct);
        return found.IsFailure
            ? ServiceResult<string>.Failure(found.Error!)
            : ServiceResult<string>.Success(found.Value.Email);
    }

    public async Task<ServiceResult<LoginOutcome>> AcceptAsync(AcceptInvitationRequestDto dto, CancellationToken ct = default)
    {
        var found = await FindUsableAsync(dto.Token, ct);
        if (found.IsFailure) return ServiceResult<LoginOutcome>.Failure(found.Error!);

        return await login.SignUpAsync(
            dto.AuthRequestId,
            new NewAccount(found.Value.Email, dto.GivenName.Trim(), dto.FamilyName.Trim(), dto.Password),
            ct);
    }

    private async Task<ServiceResult<InvitationLocation>> FindUsableAsync(string token, CancellationToken ct)
    {
        var found = await locator.FindInvitationAsync(InviteToken.Hash(token), ct);

        // Revoked, replaced by a newer mail or by a corrected address, invented, or of a
        // tenant nobody can enter: nothing tells them apart from here.
        if (found is not { TenantStatus: TenantStatus.Active })
            return Refused(ProblemCode.InvitationLinkInvalid, "The invitation link is not valid any more.", []);

        Dictionary<string, object?> args = new() { ["organization"] = found.Organization, ["email"] = found.Email };
        if (!found.IsPending)
            return Refused(ProblemCode.InvitationLinkUsed, "The invitation was already accepted.", args);
        if (found.ExpiresAt <= clock.GetUtcNow().UtcDateTime)
            return Refused(ProblemCode.InvitationLinkExpired, "The invitation link has expired.", args);

        return ServiceResult<InvitationLocation>.Success(found);
    }

    private static ServiceResult<InvitationLocation> Refused(
        ProblemCode code, string message, Dictionary<string, object?> args) =>
        ServiceResult<InvitationLocation>.Failure(ServiceError.Conflict(code, message, args));
}
