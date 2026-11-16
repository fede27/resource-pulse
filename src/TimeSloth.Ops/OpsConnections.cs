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
    public required string Owner { get; init; }
    public required string Application { get; init; }
    public required string OwnerRole { get; init; }
    public required string AppRole { get; init; }

    public static OpsConnections From(IConfiguration configuration)
    {
        var owner = new NpgsqlConnectionStringBuilder
        {
            Host = Required(configuration, "Db:Host"),
            Port = configuration.GetValue("Db:Port", 5432),
            Database = Required(configuration, "Db:Database"),
            Username = Required(configuration, "Db:OwnerUser"),
            Password = Required(configuration, "Db:OwnerPassword"),
            SslMode = Enum.Parse<SslMode>(configuration["Db:SslMode"] ?? nameof(SslMode.VerifyFull), ignoreCase: true),
            RootCertificate = NullIfEmpty(configuration["Db:RootCertificate"]),
            ApplicationName = "timesloth-ops",
            Timeout = 15,
            CommandTimeout = 300,
            // A small instance has a small connection budget; Ops is one short-lived
            // process and never needs more than a handful.
            MaxPoolSize = 5
        }.ConnectionString;

        var withOwner = new ConfigurationBuilder()
            .AddConfiguration(configuration)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"ConnectionStrings:{AppDbConnection.ResourceName}"] = owner
            })
            .Build();

        var resolved = AppDbConnection.Resolve(withOwner, isDevelopment: false);

        return new OpsConnections
        {
            Owner = owner,
            Application = resolved.Application!,
            OwnerRole = Identifier(Required(configuration, "Db:OwnerUser")),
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
