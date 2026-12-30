using FluentValidation;

namespace TimeSloth.Services.Access;

public sealed class InviteMembershipDtoValidator : AbstractValidator<InviteMembershipDto>
{
    public InviteMembershipDtoValidator()
    {
        RuleFor(x => x.Email).NotEmpty().MaximumLength(256).EmailAddress();
        RuleFor(x => x.Role).IsInEnum();
    }
}

public sealed class UpdateMembershipDtoValidator : AbstractValidator<UpdateMembershipDto>
{
    public UpdateMembershipDtoValidator()
    {
        RuleFor(x => x.Role).IsInEnum();
    }
}

public sealed class CorrectInviteAddressDtoValidator : AbstractValidator<CorrectInviteAddressDto>
{
    public CorrectInviteAddressDtoValidator()
    {
        RuleFor(x => x.Email).NotEmpty().MaximumLength(256).EmailAddress();
    }
}
