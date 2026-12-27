using System.Text;
using System.Text.Json;
using TimeSloth.Zitadel;

namespace TimeSloth.Ops;

/// <summary>
/// The identity side of a deployment: what TimeSloth needs inside a Zitadel
/// instance that already exists and is already served on its own domain.
/// </summary>
/// <remarks>
/// <para>
/// Same <see cref="ZitadelManagementClient"/> as the dev bootstrap, so the project,
/// the two applications and the login client are the same objects in dev and in
/// production — only the URIs differ. What the instance-wide console owns (SMTP, the
/// Google provider, login policy) is deliberately left alone; the Google provider is
/// only looked up, to publish its id.
/// </para>
/// <para>
/// Touches no database: the tenant is re-pointed at the organization by
/// <c>relink-tenant</c>, on the owner connection, as a separate step.
/// </para>
/// </remarks>
public static class IdentityCommands
{
    public const string ProjectName = "timesloth";
    public const string SpaApplicationName = "timesloth-spa";
    public const string ApiApplicationName = "timesloth-api";
    public const string LoginClientUserName = "login-client";

    public const string LoginClientTokenFile = "login-client-token.txt";

    public static async Task<int> ProvisionAsync(
        string provisionerToken,
        string issuer,
        string appOrigin,
        string outDir,
        bool allowHttp)
    {
        Report.Section("Identity");
        var report = new Report();

        var issuerUri = Origin(issuer, "--issuer", allowHttp, report);
        var appUri = Origin(appOrigin, "--app-origin", allowHttp, report);
        if (issuerUri is null || appUri is null) return report.ExitCode;

        Directory.CreateDirectory(outDir);
        var tokenPath = Path.Combine(outDir, LoginClientTokenFile);

        using var http = new HttpClient { BaseAddress = issuerUri, Timeout = TimeSpan.FromSeconds(60) };
        var zitadel = new ZitadelManagementClient(http, provisionerToken);

        var (organizationId, organizationName) = await zitadel.GetOrganizationAsync(CancellationToken.None);
        report.Ok($"Organization '{organizationName}' ({organizationId})");

        var projectId = await zitadel.EnsureProjectAsync(ProjectName, CancellationToken.None);
        report.Ok($"Project '{ProjectName}' ({projectId})");

        // One origin: the SPA, its callbacks and our login page all live on it, and
        // the API answers under /api on the same host. The login base is the ORIGIN:
        // Zitadel appends /login itself (ADR-0031).
        var origin = appUri.GetLeftPart(UriPartial.Authority);
        var redirectUri = $"{origin}/auth/callback";
        var silentRenewUri = $"{origin}/auth/silent-renew";
        var postLogoutUri = $"{origin}/";

        var spaClientId = await zitadel.EnsureSpaApplicationAsync(
            projectId,
            SpaApplicationName,
            [redirectUri, silentRenewUri],
            [postLogoutUri],
            loginBaseUri: origin,
            devMode: allowHttp,
            CancellationToken.None);
        report.Ok($"SPA application '{SpaApplicationName}' ({spaClientId}), login page on {origin}");

        var apiClientId = await zitadel.EnsureApiApplicationAsync(projectId, ApiApplicationName, CancellationToken.None);
        report.Ok($"API application '{ApiApplicationName}' ({apiClientId})");

        // The login client's token is readable only at creation. Reuse the one on
        // file while it still authenticates; mint (and overwrite the file) only when
        // it does not. Every mint leaves the previous token valid until it expires,
        // so minting on every run would accumulate live credentials.
        var previousToken = File.Exists(tokenPath) ? (await File.ReadAllTextAsync(tokenPath)).Trim() : null;
        var token = await zitadel.EnsureLoginClientAsync(LoginClientUserName, previousToken, CancellationToken.None);
        if (token == previousToken)
        {
            report.Ok($"Login client '{LoginClientUserName}': the token on file still works (unchanged)");
        }
        else
        {
            await File.WriteAllTextAsync(tokenPath, token);
            report.Ok($"Login client '{LoginClientUserName}': NEW token written to {tokenPath}");
            report.Warn("Store it as the API's secret Zitadel__LoginClientToken, then delete the file. " +
                        "It can finalise a sign-in for any user: never in the browser, a log or the repository.");
        }

        // Found, never created: the provider and its client secret are the console's.
        var google = await zitadel.FindIdentityProviderAsync(
            ZitadelManagementClient.GoogleProviderName, CancellationToken.None);
        if (google is null)
        {
            report.Warn("No instance-level identity provider named 'Google': the login page will have no Google button.");
        }
        else
        {
            report.Ok($"Google provider ({google.Id}): active {YesNo(google.IsActive)}, " +
                      $"creation {YesNo(google.IsCreationAllowed)}, auto-creation {YesNo(google.IsAutoCreation)}, " +
                      $"linking {YesNo(google.IsLinkingAllowed)}, auto-linking {google.AutoLinking}");
            if (!google.IsActive)
                report.Warn("The Google provider is not active: activate it on the console.");
            if (!google.IsCreationAllowed || !google.IsAutoCreation)
                report.Warn("Creation is off: only people whose account is already linked to Google, or who link it " +
                            "with their password, can sign in with it.");
        }

        var identity = new
        {
            Issuer = issuerUri.GetLeftPart(UriPartial.Authority),
            OrganizationId = organizationId,
            OrganizationName = organizationName,
            ProjectId = projectId,
            SpaClientId = spaClientId,
            ApiClientId = apiClientId,
            AppOrigin = origin,
            GoogleIdpId = google?.Id
        };

        await File.WriteAllTextAsync(
            Path.Combine(outDir, "identity.json"),
            JsonSerializer.Serialize(identity, new JsonSerializerOptions { WriteIndented = true }));

        // The API reads these at startup; the token is the only secret and is not here.
        var apiEnv = new StringBuilder()
            .AppendLine("# Generated by TimeSloth.Ops provision-identity. No secrets: the login")
            .AppendLine($"# client token is the separate secret Zitadel__LoginClientToken ({LoginClientTokenFile}).")
            .AppendLine("Auth__Provider=Zitadel")
            .AppendLine($"Zitadel__Issuer={identity.Issuer}")
            .AppendLine($"Zitadel__ProjectId={projectId}")
            .AppendLine($"Zitadel__ApiClientId={apiClientId}")
            .AppendLine($"Zitadel__SpaClientId={spaClientId}")
            .AppendLine($"Login__AppOrigin={origin}")
            // Not a secret: Google's client secret never leaves Zitadel.
            .AppendLine(google is null ? "# Zitadel__GoogleIdpId: no provider named 'Google'" : $"Zitadel__GoogleIdpId={google.Id}")
            .ToString();
        await File.WriteAllTextAsync(Path.Combine(outDir, "api.env"), apiEnv);

        // Vite inlines these at build time; none of them is a secret (a public
        // client has none). Same keys the dev bootstrap writes to .env.local.
        var spaEnv = new StringBuilder()
            .AppendLine("# Generated by TimeSloth.Ops provision-identity. Build-time, not secret.")
            .AppendLine($"VITE_OIDC_AUTHORITY={identity.Issuer}")
            .AppendLine($"VITE_OIDC_CLIENT_ID={spaClientId}")
            .AppendLine($"VITE_OIDC_REDIRECT_URI={redirectUri}")
            .AppendLine($"VITE_OIDC_SILENT_REDIRECT_URI={silentRenewUri}")
            .AppendLine($"VITE_OIDC_POST_LOGOUT_REDIRECT_URI={postLogoutUri}")
            .AppendLine($"VITE_OIDC_PROJECT_SCOPE=urn:zitadel:iam:org:project:id:{projectId}:aud")
            .ToString();
        await File.WriteAllTextAsync(Path.Combine(outDir, "spa.env"), spaEnv);

        report.Ok($"identity.json, api.env and spa.env written to {outDir}");
        report.Info($"Next: relink-tenant --to-org {organizationId}");

        return report.ExitCode;
    }

    private static string YesNo(bool value) => value ? "yes" : "no";

    /// <summary>
    /// An absolute origin, HTTPS unless the rehearsal allows HTTP. Anything else is a
    /// usage error reported as a failure, before Zitadel is touched.
    /// </summary>
    private static Uri? Origin(string value, string option, bool allowHttp, Report report)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(allowHttp && uri.Scheme == Uri.UriSchemeHttp))
            || uri.AbsolutePath != "/" || uri.Query.Length > 0)
        {
            report.Fail($"{option} must be an origin like https://host (no path){(allowHttp ? "" : ", over HTTPS")}: '{value}'.");
            return null;
        }

        return uri;
    }
}
