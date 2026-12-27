using FluentValidation;

namespace TimeSloth.Services.Identity.Login;

/// <summary>Credentials submitted by our own login page (ADR-0031).</summary>
public sealed record LoginRequestDto
{
    /// <summary>The Zitadel authorization request this sign-in belongs to.</summary>
    public required string AuthRequestId { get; init; }

    /// <summary>Email or username. Zitadel resolves it; we never parse it.</summary>
    public required string LoginName { get; init; }

    public required string Password { get; init; }
}

/// <summary>The second step, when the password was correct but must be replaced.</summary>
public sealed record ChangePasswordRequestDto
{
    public required string AuthRequestId { get; init; }

    public required string NewPassword { get; init; }
}

/// <summary>"I forgot my password". Answered the same way whatever the name resolves to.</summary>
public sealed record ForgotPasswordRequestDto
{
    public required string LoginName { get; init; }
}

/// <summary>The reset link's two parameters, plus the password they authorise.</summary>
public sealed record ResetPasswordRequestDto
{
    public required string UserId { get; init; }

    public required string Code { get; init; }

    public required string NewPassword { get; init; }
}

public sealed class LoginRequestDtoValidator : AbstractValidator<LoginRequestDto>
{
    public LoginRequestDtoValidator()
    {
        RuleFor(x => x.AuthRequestId).NotEmpty().MaximumLength(200);
        RuleFor(x => x.LoginName).NotEmpty().MaximumLength(200);
        // Only the bounds Zitadel itself imposes. Complexity is the instance's
        // password policy to judge, and duplicating it here would drift.
        RuleFor(x => x.Password).NotEmpty().MaximumLength(200);
    }
}

public sealed class ChangePasswordRequestDtoValidator : AbstractValidator<ChangePasswordRequestDto>
{
    public ChangePasswordRequestDtoValidator()
    {
        RuleFor(x => x.AuthRequestId).NotEmpty().MaximumLength(200);
        RuleFor(x => x.NewPassword).NotEmpty().MaximumLength(200);
    }
}

public sealed class ForgotPasswordRequestDtoValidator : AbstractValidator<ForgotPasswordRequestDto>
{
    public ForgotPasswordRequestDtoValidator()
    {
        RuleFor(x => x.LoginName).NotEmpty().MaximumLength(200);
    }
}

public sealed class ResetPasswordRequestDtoValidator : AbstractValidator<ResetPasswordRequestDto>
{
    public ResetPasswordRequestDtoValidator()
    {
        // It becomes a path segment of a call made with the login client's token.
        // Escaping leaves "." and ".." alone, so the shape is checked instead.
        RuleFor(x => x.UserId).NotEmpty().MaximumLength(200).Matches("^[A-Za-z0-9_-]+$");
        RuleFor(x => x.Code).NotEmpty().MaximumLength(200);
        RuleFor(x => x.NewPassword).NotEmpty().MaximumLength(200);
    }
}
