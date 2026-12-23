using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using TimeSloth.Common.Auth;
using TimeSloth.Services.Access;

namespace TimeSloth.Hosting.Auth;

/// <summary>
/// The verified profile under FakeAuth: the claims the stub issues itself.
/// </summary>
/// <remarks>
/// Registered only when <c>Auth:Provider</c> is Fake, which only Development
/// accepts. FakeAuth's email is configuration the developer wrote, so there is
/// nothing to verify — exactly why this must never be the source behind a real
/// identity provider.
/// </remarks>
public sealed class FakeAuthVerifiedProfileSource(ICurrentUserAccessor currentUser) : IVerifiedProfileSource
{
    public Task<VerifiedProfile?> GetAsync(CancellationToken ct = default)
    {
        if (!currentUser.IsAuthenticated || string.IsNullOrWhiteSpace(currentUser.User.Email))
            return Task.FromResult<VerifiedProfile?>(null);

        var user = currentUser.User;
        return Task.FromResult<VerifiedProfile?>(
            new VerifiedProfile(user.Email, string.IsNullOrWhiteSpace(user.Name) ? null : user.Name));
    }
}

/// <summary>
/// The verified profile under Zitadel: the OIDC <c>userinfo</c> endpoint, called
/// with the caller's own access token.
/// </summary>
/// <remarks>
/// <para>
/// Zitadel's access token carries no <c>email</c>, <c>email_verified</c> or
/// <c>name</c> — not even as a JWT — so the request path cannot read them off the
/// principal. userinfo answers for the token's subject and the scopes the SPA
/// requested (<c>email</c>, <c>profile</c>).
/// </para>
/// <para>
/// The endpoint comes from the discovery document the JWT bearer handler already
/// fetched and caches for the signing keys: same issuer, no second configuration
/// key, no hand-written path. The bearer token is therefore only ever sent to the
/// issuer that minted it.
/// </para>
/// <para>
/// Called only when needed — an unclaimed subject on the access path, and
/// <c>GET /api/me</c> — and at most once per request. Any failure (no token, a
/// non-success answer, an unreadable body, <c>email_verified</c> not <c>true</c>)
/// yields null: the caller stays a non-member, which is the fail-close answer.
/// </para>
/// </remarks>
public sealed class ZitadelUserInfoProfileSource(
    IHttpContextAccessor httpContextAccessor,
    IHttpClientFactory httpClientFactory,
    IOptionsMonitor<JwtBearerOptions> jwtOptions,
    ILogger<ZitadelUserInfoProfileSource> logger) : IVerifiedProfileSource
{
    public const string HttpClientName = "zitadel-userinfo";

    private Task<VerifiedProfile?>? _profile;

    public Task<VerifiedProfile?> GetAsync(CancellationToken ct = default) =>
        _profile ??= FetchAsync(ct);

    private async Task<VerifiedProfile?> FetchAsync(CancellationToken ct)
    {
        var context = httpContextAccessor.HttpContext;
        if (context?.User.Identity?.IsAuthenticated != true)
            return null;

        if (!AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header)
            || !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(header.Parameter))
            return null;

        try
        {
            var options = jwtOptions.Get(AuthenticationSetup.ZitadelScheme);
            if (options.ConfigurationManager is null)
                return null;

            var discovery = await options.ConfigurationManager.GetConfigurationAsync(ct);
            if (string.IsNullOrWhiteSpace(discovery.UserInfoEndpoint))
            {
                logger.LogWarning("The identity provider's discovery document has no userinfo endpoint.");
                return null;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, discovery.UserInfoEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", header.Parameter);

            using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("userinfo answered {StatusCode}; the caller has no verified email.",
                    (int)response.StatusCode);
                return null;
            }

            await using var body = await response.Content.ReadAsStreamAsync(ct);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            return Read(json.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                                       or TaskCanceledException { CancellationToken.IsCancellationRequested: false })
        {
            logger.LogWarning(ex, "userinfo could not be read; the caller has no verified email.");
            return null;
        }
    }

    /// <summary>
    /// Only an address the provider marks verified counts. <c>email_verified</c> is
    /// a JSON boolean per OIDC Core; anything else — absent, false, a string — is
    /// "not verified".
    /// </summary>
    internal static VerifiedProfile? Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        if (!root.TryGetProperty("email_verified", out var verified) || verified.ValueKind != JsonValueKind.True)
            return null;

        if (!root.TryGetProperty("email", out var email) || email.ValueKind != JsonValueKind.String)
            return null;

        var address = email.GetString();
        if (string.IsNullOrWhiteSpace(address))
            return null;

        var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
            ? n.GetString()
            : null;

        return new VerifiedProfile(address.Trim(), string.IsNullOrWhiteSpace(name) ? null : name);
    }
}
