using Microsoft.Extensions.Configuration;
using Npgsql;
using TimeSloth.Persistence;

namespace TimeSloth.Application.Tests;

// The rule that makes row-level security real: the request path and the sweep
// connect as a NOSUPERUSER role, never as the owner Aspire hands us. It used to
// be two copies, one per host, with no test on either.
public class AppDbConnectionTests
{
    private static IConfiguration Config(string? owner, string? role, string? password = "s3cret")
    {
        var values = new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{AppDbConnection.ResourceName}"] = owner,
            ["Tenancy:AppDbRole"] = role,
            ["Tenancy:AppDbPassword"] = password
        };
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public void TheApplicationConnectionSwapsTheCredentialsAndKeepsTheOwnerIntact()
    {
        var owner = "Host=db;Port=5432;Database=timesloth;Username=postgres;Password=owner-pw";

        var connections = AppDbConnection.Resolve(Config(owner, "timesloth_app"), isDevelopment: false);

        connections.Owner.Should().Be(owner);
        var app = new NpgsqlConnectionStringBuilder(connections.Application);
        app.Username.Should().Be("timesloth_app");
        app.Password.Should().Be("s3cret");
        app.Database.Should().Be("timesloth");
        app.Host.Should().Be("db");
    }

    [Fact]
    public void AnOwnerStringWithNoDatabasePinsItToTheOwnerUsername()
    {
        // The trap this method exists for. Aspire's connection string carries no
        // Database=, and Npgsql defaults it to the USERNAME — so swapping the
        // username without pinning first silently retargets a database named
        // after the application role, which does not exist.
        var owner = "Host=db;Username=postgres;Password=owner-pw";

        var connections = AppDbConnection.Resolve(Config(owner, "timesloth_app"), isDevelopment: false);

        new NpgsqlConnectionStringBuilder(connections.Application).Database.Should().Be("postgres");
    }

    [Fact]
    public void DevelopmentMayRunWithoutTheRole()
    {
        // The init script may not have created it yet. A null application
        // connection means "open the owner", which the callers do by leaving
        // Aspire's default in place.
        var owner = "Host=db;Database=timesloth;Username=postgres";

        var connections = AppDbConnection.Resolve(Config(owner, role: null), isDevelopment: true);

        connections.Owner.Should().Be(owner);
        connections.Application.Should().BeNull();
    }

    [Theory]
    [InlineData("Host=db;Username=postgres", null)]
    [InlineData(null, "timesloth_app")]
    [InlineData(null, null)]
    public void OutsideDevelopmentAMissingRoleRefusesToStart(string? owner, string? role)
    {
        // Starting unconstrained is worse than not starting: every tenant policy
        // would be inert and nothing would say so.
        var act = () => AppDbConnection.Resolve(Config(owner, role), isDevelopment: false);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Tenancy:AppDbRole is required*");
    }

    // ── A deployed host: the application role alone ─────────────────────────────

    private static IConfiguration HostConfig(params (string Key, string? Value)[] extra)
    {
        var values = new Dictionary<string, string?>
        {
            ["Db:Host"] = "db.example",
            ["Db:Port"] = "6543",
            ["Db:Database"] = "timesloth",
            ["Db:SslMode"] = "Require",
            ["Tenancy:AppDbRole"] = "timesloth_app",
            ["Tenancy:AppDbPassword"] = "app;pw=with'quotes"
        };
        foreach (var (key, value) in extra) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADeployedHostHoldsTheApplicationRoleAndNoOwner(bool isDevelopment)
    {
        var connections = AppDbConnection.ResolveForHost(HostConfig(), isDevelopment, "timesloth-api");

        connections.Owner.Should().BeNull();
        var app = new NpgsqlConnectionStringBuilder(connections.Application);
        app.Host.Should().Be("db.example");
        app.Port.Should().Be(6543);
        app.Database.Should().Be("timesloth");
        app.Username.Should().Be("timesloth_app");
        // Discrete settings, so a password with ; = ' cannot break the string.
        app.Password.Should().Be("app;pw=with'quotes");
        app.SslMode.Should().Be(SslMode.Require);
        app.ApplicationName.Should().Be("timesloth-api");
        // Never Npgsql's 100: the instance is shared with Zitadel and the other process.
        app.MaxPoolSize.Should().Be(AppDbConnection.DefaultHostPoolSize);
    }

    [Theory]
    [InlineData("ConnectionStrings:timesloth-db", "Host=db;Username=timesloth_owner;Password=x")]
    [InlineData("Db:OwnerUser", "timesloth_owner")]
    [InlineData("Db:OwnerPassword", "x")]
    public void ADeployedHostRefusesTheOwnerCredentials(string key, string value)
    {
        // Not ignored: refused, so the deployment that set them gets corrected.
        var act = () => AppDbConnection.ResolveForHost(HostConfig((key, value)), isDevelopment: false, "timesloth-api");

        act.Should().Throw<InvalidOperationException>().WithMessage("*must not also receive the owner credentials*");
    }

    [Fact]
    public void OutsideDevelopmentAHostWithoutDbHostRefusesToStart()
    {
        // In particular, it does not fall back to deriving the application role
        // from an owner connection string, which is the Aspire (dev) shape.
        var owner = "Host=db;Database=timesloth;Username=timesloth_owner;Password=x";

        var act = () => AppDbConnection.ResolveForHost(Config(owner, "timesloth_app"), isDevelopment: false, "timesloth-api");

        act.Should().Throw<InvalidOperationException>().WithMessage("*application role alone*");
    }

    [Fact]
    public void InDevelopmentAHostWithoutDbHostKeepsTheAspireShape()
    {
        var owner = "Host=db;Database=timesloth;Username=postgres;Password=x";

        var connections = AppDbConnection.ResolveForHost(Config(owner, "timesloth_app"), isDevelopment: true, "timesloth-api");

        connections.Owner.Should().Be(owner);
        new NpgsqlConnectionStringBuilder(connections.Application).Username.Should().Be("timesloth_app");
    }

    [Fact]
    public void ACertificateGivenAsPemIsWrittenToAFileNpgsqlCanRead()
    {
        // A Serverless Container mounts no files; the CA arrives as a variable.
        const string pem = "-----BEGIN CERTIFICATE-----\\nMIIB\\n-----END CERTIFICATE-----";

        var endpoint = AppDbConnection.Endpoint(HostConfig(("Db:RootCertificatePem", pem)));

        File.ReadAllText(endpoint.RootCertificate!).Should().Be(pem.Replace("\\n", "\n"));
    }

    [Fact]
    public void APathAndAPemTogetherAreRefused()
    {
        var act = () => AppDbConnection.Endpoint(HostConfig(
            ("Db:RootCertificate", "/ca.pem"), ("Db:RootCertificatePem", "-----BEGIN CERTIFICATE-----")));

        act.Should().Throw<InvalidOperationException>();
    }
}
