using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Npgsql;
using TimeSloth.Persistence;

namespace TimeSloth.Ops;

/// <summary>
/// The two connections Ops opens, built from discrete settings.
/// </summary>
/// <remarks>
/// <para>
/// The owner connection is assembled with <see cref="NpgsqlConnectionStringBuilder"/>
/// from <c>Db:*</c> keys rather than accepted as one string, so a password holding
/// <c>;</c> or <c>=</c> cannot break it. The application connection is then derived
/// by <see cref="AppDbConnection.Resolve"/>, exactly as the API and the worker derive
/// theirs: "which credentials constrain us" keeps its one answer.
/// </para>
/// <para>
/// Resolve is called with <c>isDevelopment: false</c> unconditionally — Ops only ever
/// talks to a real database, and must refuse to run without the application role.
/// </para>
/// </remarks>
public sealed partial class OpsConnections
{
    private readonly string? _owner;
    private readonly string? _ownerRole;

    /// <summary>
    /// The owner connection. A command that only deals with people is not given it
    /// (least privilege, and one password less to type), so asking is then an error.
    /// </summary>
    public string Owner => _owner ?? throw OwnerNotGiven();
    public string OwnerRole => _ownerRole ?? throw OwnerNotGiven();
    public required string Application { get; init; }
    public required string AppRole { get; init; }

    private OpsConnections(string? owner, string? ownerRole) => (_owner, _ownerRole) = (owner, ownerRole);

    private static InvalidOperationException OwnerNotGiven() =>
        new("This command needs the owner credentials: Db:OwnerUser and Db:OwnerPassword.");

    /// <summary>The application role alone, as a deployed host connects.</summary>
    public static OpsConnections ApplicationOnly(IConfiguration configuration)
    {
        var application = AppDbConnection.Endpoint(configuration);
        application.Username = Required(configuration, "Tenancy:AppDbRole");
        application.Password = Required(configuration, "Tenancy:AppDbPassword");
        application.ApplicationName = "timesloth-ops";
        application.Timeout = 15;
        application.MaxPoolSize = 5;

        return new OpsConnections(owner: null, ownerRole: null)
        {
            Application = application.ConnectionString,
            AppRole = Identifier(Required(configuration, "Tenancy:AppDbRole"))
        };
    }

    public static OpsConnections From(IConfiguration configuration)
    {
        // Where the database is and how to trust it: the same answer the hosts get.
        var ownerBuilder = AppDbConnection.Endpoint(configuration);
        ownerBuilder.Username = Required(configuration, "Db:OwnerUser");
        ownerBuilder.Password = Required(configuration, "Db:OwnerPassword");
        ownerBuilder.ApplicationName = "timesloth-ops";
        ownerBuilder.Timeout = 15;
        ownerBuilder.CommandTimeout = 300;
        // A small instance has a small connection budget; Ops is one short-lived
        // process and never needs more than a handful.
        ownerBuilder.MaxPoolSize = 5;
        var owner = ownerBuilder.ConnectionString;

        var withOwner = new ConfigurationBuilder()
            .AddConfiguration(configuration)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"ConnectionStrings:{AppDbConnection.ResourceName}"] = owner
            })
            .Build();

        var resolved = AppDbConnection.Resolve(withOwner, isDevelopment: false);

        return new OpsConnections(owner, Identifier(Required(configuration, "Db:OwnerUser")))
        {
            Application = resolved.Application!,
            AppRole = Identifier(Required(configuration, "Tenancy:AppDbRole"))
        };
    }

    /// <summary>
    /// Role names are interpolated into GRANT statements, which take no parameters —
    /// so they are restricted to plain identifiers instead of being escaped.
    /// </summary>
    private static string Identifier(string name) =>
        PlainIdentifier().IsMatch(name)
            ? name
            : throw new InvalidOperationException($"'{name}' is not a plain role name ([a-z_][a-z0-9_]*).");

    private static string Required(IConfiguration configuration, string key) =>
        NullIfEmpty(configuration[key]) ?? throw new InvalidOperationException($"Missing setting {key}.");

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    [GeneratedRegex("^[a-z_][a-z0-9_]*$")]
    private static partial Regex PlainIdentifier();
}
