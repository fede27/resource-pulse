using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TimeSloth.Common.Auth;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain.Access;
using TimeSloth.Domain.Tenancy;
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
//   register-tenant  --tenant <code> --name <name>
//   invite-owner     --tenant <code> --email <email>
//   seed-demo        --tenant <code>
//   smoke            --tenant <code> [--expect-demo-data true]
//
// Tenants, day to day (deploy/tenants/tenant.ps1). A change stops with exit code 3
// after saying what it would do, until --yes is given:
//
//   list-tenants
//   members          [--tenant <code>]
//   create-tenant    --tenant <code> --name <name> [--owner-email <email>] [--max-members <n>]   (owner)
//   set-limit        --tenant <code> --max-members <n>                       (owner)
//   suspend-tenant   --tenant <code>                                         (owner)
//   reactivate-tenant --tenant <code>                                        (owner)
//   invite           --tenant <code> --email <email> --role <role>
//   resend-invite    --email <email>
//   set-role         --email <email> --role <role>
//   revoke           --email <email>
//   move-member      --email <email> --to <code> --role <role>
//
//   provision-identity --issuer <https origin> --app-origin <https origin> --out-dir <dir>
//                    Zitadel only, no database: project, SPA + API applications,
//                    login client and its token (deploy/zitadel/provision-identity.ps1).
//
// Settings come from the environment (deploy/db/first-deploy.ps1 sets them):
// Db__Host, Db__Port, Db__Database, Db__OwnerUser, Db__OwnerPassword, Db__SslMode,
// Db__RootCertificate, Tenancy__AppDbRole, Tenancy__AppDbPassword; and for
// provision-identity Zitadel__ProvisionerToken, the first instance's machine-user PAT.

var command = args.FirstOrDefault();
if (command is null or "help" or "--help")
{
    Console.WriteLine("Usage: TimeSloth.Ops <preflight|grant|migrate|verify|register-tenant|invite-owner|seed-demo|smoke|provision-identity|list-tenants|members|create-tenant|set-limit|suspend-tenant|reactivate-tenant|invite|resend-invite|set-role|revoke|move-member> [--option value]...");
    return 2;
}

// The only command that never opens the database, and so must not demand its settings.
var needsDatabase = command != "provision-identity";

// The commands about people run on the application role alone.
var needsOwner = command is not ("list-tenants" or "members" or "invite" or "resend-invite" or "set-role" or "revoke" or "move-member");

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
// A failed write is thrown as well, and reported once by whoever catches it.
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Update", LogLevel.None);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.None);

OpsConnections connections = null!;
if (needsDatabase)
{
    try
    {
        connections = needsOwner
            ? OpsConnections.From(builder.Configuration)
            : OpsConnections.ApplicationOnly(builder.Configuration);
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 2;
    }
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
// The lambda runs when a context is first resolved, i.e. only by commands that
// built the connections above.
builder.Services.AddDbContext<TimeSlothDbContext>(o => o.UseNpgsql(connections.Application));

using var host = builder.Build();
var configuration = host.Services.GetRequiredService<IConfiguration>();

string Option(string name) =>
    configuration[name] is { Length: > 0 } value
        ? value
        : throw new UsageException($"{command} requires --{name}.");

string? Optional(string name) => configuration[name] is { Length: > 0 } value ? value : null;

AppRole Role() =>
    Enum.TryParse<AppRole>(Option("role"), ignoreCase: true, out var role) && Enum.IsDefined(role)
        ? role
        : throw new UsageException($"--role must be one of {string.Join(", ", Enum.GetNames<AppRole>())}.");

int MaxMembers() =>
    int.TryParse(Option("max-members"), out var max)
        ? max
        : throw new UsageException("--max-members must be a whole number.");

TenantAdministration Tenants() => new(host.Services, connections, configuration.GetValue("yes", false));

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
            return await TenantCommands.RegisterTenantAsync(connections, Option("tenant"), Option("name"));
        case "provision-identity":
            return await IdentityCommands.ProvisionAsync(
                configuration["Zitadel:ProvisionerToken"] is { Length: > 0 } provisionerToken
                    ? provisionerToken
                    : throw new UsageException("provision-identity requires the environment variable Zitadel__ProvisionerToken."),
                Option("issuer"),
                Option("app-origin"),
                Option("out-dir"),
                configuration.GetValue("allow-http", false));
        case "invite-owner":
            return await TenantCommands.InviteOwnerAsync(host.Services, connections, Option("tenant"), Option("email"));
        case "seed-demo":
            return await TenantCommands.SeedDemoAsync(host.Services, connections, Option("tenant"));
        case "smoke":
        {
            var report = new Report();
            var tenantId = await TenantCommands.FindTenantAsync(connections, Option("tenant"), report);
            return tenantId is null
                ? report.ExitCode
                : await DatabaseCommands.SmokeAsync(connections, tenantId.Value, configuration.GetValue("expect-demo-data", false));
        }
        case "list-tenants":
            return await Tenants().ListAsync();
        case "members":
            return await Tenants().MembersAsync(Optional("tenant"));
        case "create-tenant":
            return await Tenants().CreateAsync(Option("tenant"), Option("name"), Optional("owner-email"),
                Optional("max-members") is null ? Tenant.DefaultMaxMembers : MaxMembers());
        case "set-limit":
            return await Tenants().SetLimitAsync(Option("tenant"), MaxMembers());
        case "suspend-tenant":
            return await Tenants().SetStatusAsync(Option("tenant"), TenantStatus.Suspended);
        case "reactivate-tenant":
            return await Tenants().SetStatusAsync(Option("tenant"), TenantStatus.Active);
        case "invite":
            return await Tenants().InviteAsync(Option("tenant"), Option("email"), Role());
        case "resend-invite":
            return await Tenants().ResendInviteAsync(Option("email"));
        case "set-role":
            return await Tenants().SetRoleAsync(Option("email"), Role());
        case "revoke":
            return await Tenants().RevokeAsync(Option("email"));
        case "move-member":
            return await Tenants().MoveAsync(Option("email"), Option("to"), Role());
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
