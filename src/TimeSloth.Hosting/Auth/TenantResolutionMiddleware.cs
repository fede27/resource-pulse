using TimeSloth.Common.Tenancy;
using TimeSloth.Services.Tenancy;

namespace TimeSloth.Hosting.Auth;

/// <summary>
/// Turns a validated principal into a tenant context (ADR-0040).
/// </summary>
/// <remarks>
/// <para>
/// The tenant comes <b>only</b> from the caller's own membership, found by the
/// identity the token proves. Nothing here reads a header, a route value or the
/// request host — those are attacker-controlled and would make tenant selection a
/// client decision.
/// </para>
/// <para>
/// <b>A caller with no membership is not rejected here.</b> The request goes on with
/// no tenant, because <c>GET /api/me</c> must be able to answer "you have no access".
/// Every other endpoint refuses it through the fallback policy, and row-level security
/// shows an unresolved tenant no rows at all.
/// </para>
/// <para>
/// A suspended or archived tenant <b>is</b> rejected here, with 403 and not 401: the
/// identity is fine, and authenticating again would not change the outcome.
/// </para>
/// </remarks>
public sealed class TenantResolutionMiddleware(RequestDelegate next, ILogger<TenantResolutionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context, ITenantResolver resolver)
    {
        // Anonymous endpoints (health checks, swagger) never reach a tenant-scoped
        // store; letting them through unresolved keeps the query filter and the
        // RLS policies as the backstop.
        if (context.User.Identity?.IsAuthenticated != true)
        {
            await next(context);
            return;
        }

        var resolution = await resolver.ResolveAsync(context.RequestAborted);

        if (resolution.Outcome == TenantResolutionOutcome.TenantNotActive)
        {
            logger.LogWarning(
                "The caller's tenant is not active; rejecting request to {Path}.", context.Request.Path);

            // A distinct `type` so the client can tell this apart from the other
            // 403 it will meet — "you lack the role" (see AuthProblems).
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/problem+json";
            await context.Response.WriteAsJsonAsync(
                AuthProblems.Create(
                    AuthProblems.TenantNotResolved,
                    "Tenant not active",
                    "The tenant this account belongs to is not active."));
            return;
        }

        if (resolution.IsResolved)
            HttpContextTenantContext.Set(context, resolution.TenantId);

        await next(context);
    }
}

public static class TenantResolutionMiddlewareExtensions
{
    /// <summary>
    /// Must be registered AFTER <c>UseAuthentication</c> — it reads the validated
    /// principal — and BEFORE anything that touches the tenant-scoped store.
    /// </summary>
    public static IApplicationBuilder UseTenantResolution(this IApplicationBuilder app) =>
        app.UseMiddleware<TenantResolutionMiddleware>();
}
