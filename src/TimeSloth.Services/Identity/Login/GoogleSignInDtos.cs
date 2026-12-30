using FluentValidation;

namespace TimeSloth.Services.Identity.Login;

/// <summary>Which ways in the page should offer besides the password.</summary>
public sealed record SignInOptionsDto
{
    /// <summary>Whether a Google provider is configured. Its id stays on the server.</summary>
    public required bool Google { get; init; }
}

public sealed record StartGoogleSignInRequestDto
{
    public required string AuthRequestId { get; init; }

    /// <summary>Set when it starts from an invitation: then only the invited address will do.</summary>
    public string? InvitationToken { get; init; }
}

public sealed record GoogleSignInStartDto
{
    /// <summary>Google's consent page. A document navigation, like the callback URL.</summary>
    public required string AuthUrl { get; init; }
}

/// <summary>What the identity provider appended to our return address.</summary>
public sealed record CompleteGoogleSignInRequestDto
{
    public required string AuthRequestId { get; init; }
    public required string IntentId { get; init; }
    public required string IntentToken { get; init; }
}

/// <summary>The password that proves the existing account is the caller's too.</summary>
public sealed record LinkGoogleRequestDto
{
    public required string AuthRequestId { get; init; }
    public required string Password { get; init; }
}

/// <summary>
/// A Google sign-in in progress, carried in an encrypted http-only cookie.
/// </summary>
/// <remarks>
/// Written when the browser leaves for Google, so that only the browser that left
/// can come back: without it, a link carrying somebody else's finished intent would
/// be accepted from anyone. The rest is filled in only when the page must ask for a
/// password before linking.
/// </remarks>
public sealed record PendingGoogleSignIn
{
    public required string AuthRequestId { get; init; }
    public GoogleLinkCandidate? Link { get; init; }

    /// <summary>The address of the invitation it started from, if it did.</summary>
    public string? InvitedAddress { get; init; }
}

/// <summary>A Google identity Zitadel has verified, and the one existing account it may be linked to.</summary>
public sealed record GoogleLinkCandidate
{
    public required string IntentId { get; init; }
    public required string IntentToken { get; init; }
    public required string UserId { get; init; }
}

public sealed class StartGoogleSignInRequestDtoValidator : AbstractValidator<StartGoogleSignInRequestDto>
{
    public StartGoogleSignInRequestDtoValidator()
    {
        RuleFor(x => x.AuthRequestId).NotEmpty().MaximumLength(200);
        RuleFor(x => x.InvitationToken).MaximumLength(100);
    }
}

public sealed class CompleteGoogleSignInRequestDtoValidator : AbstractValidator<CompleteGoogleSignInRequestDto>
{
    public CompleteGoogleSignInRequestDtoValidator()
    {
        RuleFor(x => x.AuthRequestId).NotEmpty().MaximumLength(200);
        // A path segment of a call made with the login client's token.
        RuleFor(x => x.IntentId).NotEmpty().MaximumLength(200).Matches("^[A-Za-z0-9_-]+$");
        RuleFor(x => x.IntentToken).NotEmpty().MaximumLength(1000);
    }
}

public sealed class LinkGoogleRequestDtoValidator : AbstractValidator<LinkGoogleRequestDto>
{
    public LinkGoogleRequestDtoValidator()
    {
        RuleFor(x => x.AuthRequestId).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Password).NotEmpty().MaximumLength(200);
    }
}
