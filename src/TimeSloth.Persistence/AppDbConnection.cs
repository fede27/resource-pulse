using Microsoft.Extensions.Configuration;
using Npgsql;

namespace TimeSloth.Persistence;

/// <summary>
/// The two sets of credentials this system connects with. A deployed host holds
/// only <see cref="Application"/>; <see cref="Owner"/> is null there.
/// </summary>
public sealed record DatabaseConnections(string? Owner, string? Application);

/// <summary>
/// The one place that answers "which credentials does this process connect with".
/// </summary>
/// <remarks>
/// <para>
/// A Postgres superuser bypasses row-level security unconditionally, and
/// <c>FORCE ROW LEVEL SECURITY</c> does not constrain one either — so a process
/// that writes tenant data as the owner reads and writes across every tenant
/// while the policies look perfectly configured (ADR-0029). Both the API and the
/// signal worker therefore run on a dedicated <c>NOSUPERUSER NOBYPASSRLS</c>
/// role; DDL stays on the owner.
/// </para>
/// <para>
/// Two shapes, one per environment. Under Aspire (Development) the owner connection
/// string is provided and the application one is derived from it — the dev
/// bootstrap needs both. A deployed host (<see cref="ResolveForHost"/>) is
/// configured with the application role <b>alone</b>, from discrete <c>Db:*</c>
/// settings, and refuses to start if the owner credentials reach it: the request
/// path never opens them, and a credential that can run
/// <c>ALTER TABLE … DISABLE ROW LEVEL SECURITY</c> has no business in its
/// environment. <c>TimeSloth.Ops</c> is the only deployed process that holds the
/// owner, and it builds the endpoint through the same <see cref="Endpoint"/>.
/// </para>
/// <para>
/// This lives in Persistence, and not in either host, because both hosts need it
/// and it had drifted into two copies — a duplication with a real trap inside it
/// (see the <c>Database</c> assignment below). Two independently-maintained
/// answers to "which credentials constrain us?" is not a formatting problem.
/// </para>
/// </remarks>
public static class AppDbConnection
{
    /// <summary>The Aspire resource both hosts open.</summary>
    public const string ResourceName = "timesloth-db";

    /// <summary>Pool ceiling of a deployed host when <c>Db:MaxPoolSize</c> is not set.</summary>
    /// <remarks>
    /// Npgsql's own default is 100, which alone exceeds what a small managed instance
    /// offers — and the instance is shared with Zitadel and the other process.
    /// </remarks>
    public const int DefaultHostPoolSize = 20;

    /// <summary>
    /// The connections of a long-running host (the API, the signal worker).
    /// </summary>
    /// <remarks>
    /// With <c>Db:Host</c> set: the application role alone, built from
    /// <c>Db:Host/Port/Database/SslMode/RootCertificate[Pem]/MaxPoolSize</c> and
    /// <c>Tenancy:AppDbRole/AppDbPassword</c>. Without it: Development falls back to
    /// Aspire's owner connection (<see cref="Resolve"/>); anywhere else it refuses.
    /// </remarks>
    public static DatabaseConnections ResolveForHost(IConfiguration configuration, bool isDevelopment, string applicationName)
    {
        if (string.IsNullOrWhiteSpace(configuration["Db:Host"]))
        {
            if (isDevelopment) return Resolve(configuration, isDevelopment);

            throw new InvalidOperationException(
                "Outside Development this process connects with the application role alone: set Db:Host, " +
                "Db:Port, Db:Database, Db:SslMode (and Db:RootCertificate or Db:RootCertificatePem), " +
                "Tenancy:AppDbRole and Tenancy:AppDbPassword.");
        }

        // The owner credentials must not reach a host, not even unused: refuse rather
        // than ignore, so a deployment that sets them is corrected instead of shipped.
        if (!string.IsNullOrWhiteSpace(configuration.GetConnectionString(ResourceName))
            || !string.IsNullOrWhiteSpace(configuration["Db:OwnerUser"])
            || !string.IsNullOrWhiteSpace(configuration["Db:OwnerPassword"]))
            throw new InvalidOperationException(
                $"This process is configured with the application role (Db:Host) and must not also receive " +
                $"the owner credentials (ConnectionStrings:{ResourceName}, Db:OwnerUser, Db:OwnerPassword). " +
                "Only TimeSloth.Ops connects as the owner.");

        var application = Endpoint(configuration);
        application.Username = Required(configuration, "Tenancy:AppDbRole");
        application.Password = Required(configuration, "Tenancy:AppDbPassword");
        application.ApplicationName = applicationName;
        application.MaxPoolSize = Int(configuration, "Db:MaxPoolSize", DefaultHostPoolSize);

        return new DatabaseConnections(Owner: null, application.ConnectionString);
    }

    /// <summary>
    /// Where the database is and how to trust it, from <c>Db:*</c> — no credentials.
    /// Shared by the hosts and by <c>TimeSloth.Ops</c>, which adds the owner's.
    /// </summary>
    /// <remarks>
    /// <c>Db:RootCertificatePem</c> carries the certificate itself, for a platform that
    /// passes configuration as environment variables and mounts no files (a Serverless
    /// Container): it is written to a temporary file, because Npgsql takes a path. The
    /// certificate is public — it is the instance's CA, not a secret.
    /// </remarks>
    public static NpgsqlConnectionStringBuilder Endpoint(IConfiguration configuration)
    {
        var rootCertificate = NullIfEmpty(configuration["Db:RootCertificate"]);
        var rootCertificatePem = NullIfEmpty(configuration["Db:RootCertificatePem"]);
        if (rootCertificate is not null && rootCertificatePem is not null)
            throw new InvalidOperationException("Set Db:RootCertificate or Db:RootCertificatePem, not both.");

        if (rootCertificatePem is not null)
        {
            rootCertificate = Path.Combine(Path.GetTempPath(), "timesloth-db-ca.pem");
            File.WriteAllText(rootCertificate, rootCertificatePem.Replace("\\n", "\n"));
        }

        return new NpgsqlConnectionStringBuilder
        {
            Host = Required(configuration, "Db:Host"),
            Port = Int(configuration, "Db:Port", 5432),
            Database = Required(configuration, "Db:Database"),
            SslMode = Enum.Parse<SslMode>(configuration["Db:SslMode"] ?? nameof(SslMode.VerifyFull), ignoreCase: true),
            RootCertificate = rootCertificate
        };
    }

    /// <summary>
    /// The owner connection as given (Aspire, or Ops) and the application connection
    /// derived from it.
    /// </summary>
    public static DatabaseConnections Resolve(IConfiguration configuration, bool isDevelopment)
    {
        var ownerConnectionString = configuration.GetConnectionString(ResourceName);
        var appDbRole = configuration["Tenancy:AppDbRole"];
        var appDbPassword = configuration["Tenancy:AppDbPassword"];

        if (string.IsNullOrWhiteSpace(ownerConnectionString) || string.IsNullOrWhiteSpace(appDbRole))
        {
            // Development may run without the role (the init script may not have
            // created it yet); anywhere else, starting unconstrained is worse
            // than not starting.
            if (!isDevelopment)
                throw new InvalidOperationException(
                    "Tenancy:AppDbRole is required outside Development: without a non-superuser role " +
                    "the row-level-security policies do not constrain this process.");

            return new DatabaseConnections(ownerConnectionString, null);
        }

        var owner = new NpgsqlConnectionStringBuilder(ownerConnectionString);

        var applicationConnectionString = new NpgsqlConnectionStringBuilder(ownerConnectionString)
        {
            // Pin the database BEFORE swapping the user. Aspire's connection string
            // carries no Database=, and Npgsql then defaults it to the username — so
            // changing the username would silently retarget a database named after
            // the application role, which does not exist.
            Database = string.IsNullOrEmpty(owner.Database) ? owner.Username : owner.Database,
            Username = appDbRole,
            Password = appDbPassword
        }.ConnectionString;

        return new DatabaseConnections(ownerConnectionString, applicationConnectionString);
    }

    private static string Required(IConfiguration configuration, string key) =>
        NullIfEmpty(configuration[key]) ?? throw new InvalidOperationException($"Missing setting {key}.");

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static int Int(IConfiguration configuration, string key, int fallback) =>
        NullIfEmpty(configuration[key]) is not { } value ? fallback
        : int.TryParse(value, out var parsed) && parsed > 0 ? parsed
        : throw new InvalidOperationException($"Setting {key} must be a positive integer, not '{value}'.");
}
