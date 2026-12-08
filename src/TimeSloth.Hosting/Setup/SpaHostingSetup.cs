using Microsoft.Net.Http.Headers;

namespace TimeSloth.Hosting.Setup;

/// <summary>
/// Serves the built SPA from <c>wwwroot</c>, on the same origin as the API — when
/// there is one to serve.
/// </summary>
/// <remarks>
/// <para>
/// One origin (<c>https://app.timesloth.it</c>) carries the SPA, its callbacks, our
/// login page and the API under <c>/api</c>: the SPA calls <c>/api</c> relatively and
/// there is no CORS to configure. The deployment image copies the Vite build into
/// <c>wwwroot</c>; in Development there is no <c>wwwroot</c>, Vite serves the SPA and
/// proxies <c>/api</c>, and nothing here is registered.
/// </para>
/// <para>
/// <b>The shell is anonymous, and that is not a second anonymous API surface.</b>
/// The static files and <c>index.html</c> are the same bytes for every caller and
/// carry no data; the client reads everything through <c>/api</c>, where the
/// fallback policy applies. An unknown <c>/api</c> path is a 404 — never the SPA
/// shell with a 200, which a client would parse as a response.
/// </para>
/// </remarks>
public static class SpaHostingSetup
{
    private const string IndexFile = "index.html";

    public static void UseTimeSlothSpa(this WebApplication app)
    {
        var index = app.Environment.WebRootFileProvider.GetFileInfo(IndexFile);
        if (!index.Exists || index.PhysicalPath is null) return;

        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = context =>
            {
                // Vite fingerprints everything under /assets: a new build is a new
                // name, so those can be cached for good. Anything else (the favicon,
                // public files) is revalidated.
                context.Context.Response.Headers[HeaderNames.CacheControl] =
                    context.Context.Request.Path.StartsWithSegments("/assets")
                        ? "public, max-age=31536000, immutable"
                        : "no-cache";
            }
        });

        var indexPath = index.PhysicalPath;

        // `nonfile` leaves paths with an extension to the static files above, so a
        // missing asset is a 404 rather than HTML served as JavaScript.
        app.MapFallback("{*path:nonfile}", (HttpContext context) =>
            {
                if (context.Request.Path.StartsWithSegments("/api"))
                    return Results.Problem(statusCode: StatusCodes.Status404NotFound);

                // The shell must never be cached: it names the fingerprinted assets
                // of the build it came from.
                context.Response.Headers[HeaderNames.CacheControl] = "no-cache";
                return Results.File(indexPath, "text/html; charset=utf-8");
            })
            .AllowAnonymous()
            .ExcludeFromDescription();
    }
}
