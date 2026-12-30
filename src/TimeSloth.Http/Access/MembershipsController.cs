using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using TimeSloth.Http.Auth;
using TimeSloth.Services.Access;

namespace TimeSloth.Http.Access;

/// <summary>
/// Who may act in this tenant (ADR-0030).
/// </summary>
/// <remarks>
/// Owner-only, from the moment it exists. The rest of the endpoint surface is
/// mapped to policies in a later step, but this one cannot wait for it: an
/// unguarded write endpoint over the authorization store is a
/// privilege-escalation path — any authenticated caller could grant themselves
/// Owner — so it ships guarded or not at all.
/// </remarks>
[Route("api/memberships")]
[ApiController]
[RequireOwner]
public sealed class MembershipsController(IMembershipService service) : ControllerFoundation
{
    [HttpGet]
    [ProducesResponseType<MembershipListDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAllAsync(CancellationToken ct) =>
        FromResult(await service.GetAllAsync(ct));

    [HttpPost]
    [ProducesResponseType<MembershipReadDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> InviteAsync([FromBody] InviteMembershipDto dto, CancellationToken ct) =>
        FromCreateResult(await service.InviteAsync(dto, ct), m => m.Id);

    /// <summary>Changes the access level and the linked person, together.</summary>
    [HttpPut("{id}")]
    [ProducesResponseType<MembershipReadDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateAsync(
        Guid id,
        [FromBody] UpdateMembershipDto dto,
        CancellationToken ct) =>
        FromResult(await service.UpdateAsync(id, dto, ct));

    /// <summary>Has the invitation mailed again, with a new link.</summary>
    [HttpPost("{id}/resend-invite")]
    [ProducesResponseType<MembershipReadDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ResendInviteAsync(Guid id, CancellationToken ct) =>
        FromResult(await service.ResendInviteAsync(id, ct));

    /// <summary>Corrects the address of a pending invite, and mails the new one.</summary>
    [HttpPut("{id}/email")]
    [ProducesResponseType<MembershipReadDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CorrectAddressAsync(
        Guid id,
        [FromBody] CorrectInviteAddressDto dto,
        CancellationToken ct) =>
        FromResult(await service.CorrectAddressAsync(id, dto, ct));

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RevokeAsync(Guid id, CancellationToken ct) =>
        FromResult(await service.RevokeAsync(id, ct));
}
