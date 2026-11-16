using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TimeSloth.Common.Auth;
using TimeSloth.Common.Tenancy;
using TimeSloth.Ops;
using TimeSloth.Persistence;
using TimeSloth.Persistence.Tenancy;

// Operations on a deployed database, one command per invocation, so a script can
// stop at the first one that fails:
//
//   preflight        read-only: version, TLS, roles, privileges, extensions, state
//   grant            the application role's DML privileges (before migrating)
//   migrate          control plane + domain, on the owner connection
//   verify           read-only: RLS on every tenant table, the role's privileges
//   register-tenant  --org-id <id> --name <name>
//   invite-owner     --org-id <id> --email <email>
//   seed-demo        --org-id <id>
//   smoke            --org-id <id> [--expect-demo-data true]
//
// Settings come from the environment (deploy/db/first-deploy.ps1 sets them):
// Db__Host, Db__Port, Db__Database, Db__OwnerUser, Db__OwnerPassword, Db__SslMode,
// Db__RootCertificate, Tenancy__AppDbRole, Tenancy__AppDbPassword.

var command = args.FirstOrDefault();
if (command is null or "help" or "--help")
{
    Console.WriteLine("Usage: TimeSloth.Ops <preflight|grant|migrate|verify|register-tenant|invite-owner|seed-demo|smoke> [--option value]...");
    return 2;
}

// The command name is positional; everything after it is --key value configuration.
var builder = Host.CreateApplicationBuilder(args.Skip(1).ToArray());

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
});
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("TimeSloth", LogLevel.Information);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Migrations", LogLevel.Information);
// The seeders' multi-collection loads warn about query splitting on every run; on a
// one-shot write of a fixed dataset that is noise, not a signal.
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Query", LogLevel.Error);

OpsConnections connections;
try
{
    connections = OpsConnections.From(builder.Configuration);
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

// Composition for the commands that write tenant data: the same interceptors as
// the API and the worker, on the application connection. The tenant comes only
// from an explicit TenantScope; the author is this process, named as such.
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ITenantContext, AmbientTenantContext>();
builder.Services.AddSingleton<ICurrentUserAccessor, OpsUserAccessor>();
builder.Services.AddSingleton<AuditInterceptor>();
builder.Services.AddSingleton<TenantStampInterceptor>();
builder.Services.AddSingleton<TenantSessionInterceptor>();
builder.Services.AddSingleton<IDbContextOptionsConfiguration<TimeSlothDbContext>,
    TimeSlothDbContextOptionsConfiguration>();
builder.Services.AddDbContext<TimeSlothDbContext>(o => o.UseNpgsql(connections.Application));

using var host = builder.Build();
var configuration = host.Services.GetRequiredService<IConfiguration>();

string Option(string name) =>
    configuration[name] is { Length: > 0 } value
        ? value
        : throw new UsageException($"{command} requires --{name}.");

try
{
    switch (command)
    {
        case "preflight":
            return await DatabaseCommands.PreflightAsync(connections, configuration.GetValue("allow-plaintext", false));
        case "grant":
            return await DatabaseCommands.GrantAsync(connections);
        case "migrate":
            return await DatabaseCommands.MigrateAsync(connections);
        case "verify":
            return await DatabaseCommands.VerifyAsync(connections);
        case "register-tenant":
            return await TenantCommands.RegisterTenantAsync(connections, Option("org-id"), Option("name"));
        case "invite-owner":
            return await TenantCommands.InviteOwnerAsync(host.Services, connections, Option("org-id"), Option("email"));
        case "seed-demo":
            return await TenantCommands.SeedDemoAsync(host.Services, connections, Option("org-id"));
        case "smoke":
        {
            var report = new Report();
            var tenantId = await TenantCommands.FindTenantAsync(connections, Option("org-id"), report);
            return tenantId is null
                ? report.ExitCode
                : await DatabaseCommands.SmokeAsync(connections, tenantId.Value, configuration.GetValue("expect-demo-data", false));
        }
        default:
            Console.Error.WriteLine($"Unknown command '{command}'.");
            return 2;
    }
}
catch (UsageException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"{command} failed: {ex}");
    return 1;
}

/// <summary>A missing or malformed option: exit 2, like any other usage error.</summary>
internal sealed class UsageException(string message) : Exception(message);
