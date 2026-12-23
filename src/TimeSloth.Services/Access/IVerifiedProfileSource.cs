namespace TimeSloth.Services.Access;

/// <summary>
/// The caller's email address as the identity provider vouches for it, plus the
/// display name it holds for them.
/// </summary>
/// <param name="Email">Verified by the identity provider — never merely asserted.</param>
public sealed record VerifiedProfile(string Email, string? Name);

/// <summary>
/// Where the caller's <b>verified</b> email comes from: the key that claims a
/// pending invite (ADR-0030).
/// </summary>
/// <remarks>
/// <para>
/// It is not the access token. Zitadel never puts <c>email</c> (nor
/// <c>email_verified</c>, nor <c>name</c>) in an access token, JWT or not — only
/// userinfo, introspection and the ID token carry them. Reading the email off the
/// token therefore worked under FakeAuth, which issues the claim itself, and made
/// every invite unclaimable on the first real deploy (2026-12-23).
/// </para>
/// <para>
/// <b>Verified, not just present</b>: an invite is a grant, and claiming it by an
/// address nobody proved to own would hand the role to whoever registers that
/// address first. A source that cannot vouch for the address returns null, and the
/// caller stays a non-member — fail-close.
/// </para>
/// <para>
/// Scoped and memoized per request: access resolution and <c>GET /api/me</c> ask in
/// the same request, and must not pay the round trip twice.
/// </para>
/// </remarks>
public interface IVerifiedProfileSource
{
    Task<VerifiedProfile?> GetAsync(CancellationToken ct = default);
}
