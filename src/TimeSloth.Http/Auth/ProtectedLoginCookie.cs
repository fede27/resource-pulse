using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

namespace TimeSloth.Http.Auth;

/// <summary>
/// State carried between two steps of a sign-in, out of JavaScript's reach: an
/// <b>http-only, same-site, data-protected</b> cookie (ADR-0031).
/// </summary>
/// <remarks>
/// It is deliberately <b>short-lived and path-scoped</b> to <c>/api/auth</c>: the
/// only thing it may ever authorise is finishing the sign-in it came from.
/// </remarks>
public abstract class ProtectedLoginCookie<T>(IDataProtectionProvider provider, string name, string purpose)
    where T : class
{
    /// <summary>Long enough to choose a password or an account, short enough not to be a standing credential.</summary>
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly ITimeLimitedDataProtector _protector =
        provider.CreateProtector(purpose).ToTimeLimitedDataProtector();

    public void Write(HttpResponse response, T value) =>
        response.Cookies.Append(name, _protector.Protect(JsonSerializer.Serialize(value), Lifetime), new CookieOptions
        {
            HttpOnly = true,
            // The page and the API are same-origin (the dev server proxies /api),
            // so Strict costs nothing and removes the cross-site case entirely. It
            // survives the trip to Google: what reads it is our page's own fetch.
            SameSite = SameSiteMode.Strict,
            // Not pinned to true: development runs the whole stack over plain HTTP
            // (ADR-0029), and a Secure cookie would simply never be stored there.
            Secure = response.HttpContext.Request.IsHttps,
            Path = "/api/auth",
            MaxAge = Lifetime,
            IsEssential = true
        });

    /// <summary>The value, or <c>null</c> when absent, tampered with, or expired.</summary>
    public T? Read(HttpRequest request)
    {
        if (!request.Cookies.TryGetValue(name, out var payload) || string.IsNullOrEmpty(payload))
            return null;

        try
        {
            return JsonSerializer.Deserialize<T>(_protector.Unprotect(payload));
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException)
        {
            // An unreadable cookie is indistinguishable from no cookie: the caller
            // starts the sign-in again. Nothing here is worth a 500.
            return null;
        }
    }

    public void Clear(HttpResponse response) =>
        response.Cookies.Delete(name, new CookieOptions { Path = "/api/auth" });
}
