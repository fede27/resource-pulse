using FluentValidation;
using TimeSloth.Domain.Access;

namespace TimeSloth.Services.Identity.Login;

/// <summary>
/// The link of an invitation (ADR-0042). In a body and never in an address, or it would
/// end up in the logs of everything between the browser and us.
/// </summary>
public sealed record OpenInvitationRequestDto
{
    public required string Token { get; init; }
}

/// <summary>What the welcome page says. Shown only to somebody who read the mail.</summary>
public sealed record InvitationDto
{
    public required string Organization { get; init; }
    public required string Email { get; init; }
    public required AppRole Role { get; init; }

    /// <summary>This address already signs in here, so there is no password to choose.</summary>
    public required bool HasAccount { get; init; }
}

/// <summary>
/// Creates the account of the invited address. The address is not among the fields: it
/// is the invite's, whatever the caller says.
/// </summary>
public sealed record AcceptInvitationRequestDto
{
    public required string Token { get; init; }
    public required string AuthRequestId { get; init; }
    public required string GivenName { get; init; }
    public required string FamilyName { get; init; }
    public required string Password { get; init; }
}

public sealed class OpenInvitationRequestDtoValidator : AbstractValidator<OpenInvitationRequestDto>
{
    public OpenInvitationRequestDtoValidator()
    {
        RuleFor(x => x.Token).NotEmpty().MaximumLength(100);
    }
}

public sealed class AcceptInvitationRequestDtoValidator : AbstractValidator<AcceptInvitationRequestDto>
{
    public AcceptInvitationRequestDtoValidator()
    {
        RuleFor(x => x.Token).NotEmpty().MaximumLength(100);
        RuleFor(x => x.AuthRequestId).NotEmpty().MaximumLength(200);
        RuleFor(x => x.GivenName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.FamilyName).NotEmpty().MaximumLength(200);
        // Only the bounds: the rules are the identity provider's to judge.
        RuleFor(x => x.Password).NotEmpty().MaximumLength(200);
    }
}
