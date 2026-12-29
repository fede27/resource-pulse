using Microsoft.EntityFrameworkCore.Infrastructure;
using TimeSloth.Common.Auth;
using TimeSloth.Common.Tenancy;
using TimeSloth.Domain;
using TimeSloth.Mail;
using TimeSloth.Persistence;
using TimeSloth.Persistence.ControlPlane;
using TimeSloth.Persistence.Tenancy;
using TimeSloth.Services.Access;
using TimeSloth.Services.Allocations;
using TimeSloth.Services.Capacity;
using TimeSloth.Services.Configuration;
using TimeSloth.Services.Load;
using TimeSloth.Services.Outbox;
using TimeSloth.Services.Signals;
using TimeSloth.SignalWorker;

// The triage detector's home (ADR-0032 §9). A dedicated process rather than a
// BackgroundService in the API: N API replicas would mean N concurrent sweeps of
// the same tenant, and the defence would be a distributed lock — more machinery
// than the process it saves.
var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddSingleton(TimeProvider.System);

// No requests here, so no HttpContext and no token: the tenant comes ONLY from an
// explicit TenantScope, and the author of what the sweep writes is a machine.
builder.Services.AddSingleton<ITenantContext, AmbientTenantContext>();
builder.Services.AddSingleton<ICurrentUserAccessor, SystemUserAccessor>();

// Same interceptors as the API — the sweep writes tenant data, so the stamp and
// the session publication are not optional here.
builder.Services.AddSingleton<AuditInterceptor>();
builder.Services.AddSingleton<TenantStampInterceptor>();
builder.Services.AddSingleton<TenantSessionInterceptor>();
builder.Services.AddSingleton<IDbContextOptionsConfiguration<TimeSlothDbContext>,
    TimeSlothDbContextOptionsConfiguration>();

// ── The application role, for the same reason as in the API ──────────────────
// A Postgres superuser bypasses RLS unconditionally, so a sweep running as the
// owner would read and write across every tenant while the policies looked
// perfectly configured. This process writes; it must be constrained. The
// derivation is shared with the API (AppDbConnection, in Persistence): it used to
// be a second copy here, which is one copy too many for a rule this load-bearing.
// Deployed, it holds the application role alone — never the owner (ResolveForHost refuses it).
var connections = AppDbConnection.ResolveForHost(
    builder.Configuration, builder.Environment.IsDevelopment(), "timesloth-worker");

builder.AddNpgsqlDbContext<TimeSlothDbContext>(AppDbConnection.ResourceName, settings =>
{
    if (connections.Application is not null) settings.ConnectionString = connections.Application;
});

builder.AddNpgsqlDbContext<ControlPlaneDbContext>(
    AppDbConnection.ResourceName,
    settings =>
    {
        if (connections.Application is not null) settings.ConnectionString = connections.Application;
    },
    ControlPlaneDbContext.ConfigureOptions);

builder.Services.AddScoped(typeof(IRepository<,>), typeof(Repository<,>));

// Exactly the detector's dependency graph — nothing else from the API surface.
// It composes the same batch read models the boards use (ADR-0028).
builder.Services.AddScoped<ICapacityQueryService, LiveCapacityQueryService>();
builder.Services.AddScoped<ILoadQueryService, LiveLoadQueryService>();
builder.Services.AddScoped<IAllocationService, AllocationService>();
builder.Services.AddScoped<ILoadBandConfigurationService, LoadBandConfigurationService>();
builder.Services.AddScoped<ITimeFenceConfigurationService, TimeFenceConfigurationService>();
builder.Services.AddScoped<ICommitmentPolicyService, CommitmentPolicyService>();
builder.Services.AddScoped<ISignalPolicyService, SignalPolicyService>();
builder.Services.AddScoped<ISignalDetectionService, SignalDetectionService>();

builder.Services.AddSingleton(new SweepOptions(
    TimeSpan.FromHours(builder.Configuration.GetValue("Signals:SweepIntervalHours", 24)),
    TimeSpan.FromSeconds(builder.Configuration.GetValue("Signals:InitialDelaySeconds", 20))));

builder.Services.AddHostedService<SignalSweepWorker>();

// ── The outbox: domain events that somebody acts on (ADR-0041) ───────────────
// Today only invitations. Without mail settings the events wait in the table and
// leave once it is configured: failing them one by one would lose them instead.
var mail = builder.Configuration.GetSection(SmtpSettings.SectionName).Get<SmtpSettings>() ?? new SmtpSettings();
if (mail.IsConfigured)
{
    mail.Validate();
    if (!Uri.TryCreate(builder.Configuration["Login:AppOrigin"], UriKind.Absolute, out var appOrigin)
        || (appOrigin.Scheme != Uri.UriSchemeHttps && !mail.AllowPlaintext))
        throw new InvalidOperationException("Login:AppOrigin must be the https origin of the application: invitations link to it.");
    var language = builder.Configuration["Mail:Language"] ?? "it";
    var templates = new MailTemplates();
    if (!templates.Exists(InvitationMailModel.Template, language))
        throw new InvalidOperationException($"Mail:Language is '{language}', but no invitation is written in it.");

    builder.Services.AddSingleton(mail);
    builder.Services.AddSingleton(templates);
    builder.Services.AddSingleton<IMailSender, SmtpMailSender>();
    builder.Services.AddSingleton(new InvitationMailOptions(appOrigin, language));
    builder.Services.AddScoped<IDomainEventHandler, InvitationMailHandler>();
    builder.Services.AddScoped<OutboxProcessor>();
    builder.Services.AddSingleton(new OutboxOptions(
        TimeSpan.FromSeconds(builder.Configuration.GetValue("Outbox:IntervalSeconds", 15)),
        TimeSpan.FromSeconds(builder.Configuration.GetValue("Signals:InitialDelaySeconds", 20))));
    builder.Services.AddHostedService<OutboxWorker>();
}

// Deployed as a Serverless Container, which needs a port to answer (ProbeListener).
if (int.TryParse(builder.Configuration["PORT"], out var probePort))
    builder.Services.AddHostedService(sp =>
        new ProbeListener(sp.GetRequiredService<ILogger<ProbeListener>>(), probePort));

var host = builder.Build();
if (!mail.IsConfigured)
    host.Services.GetRequiredService<ILogger<OutboxWorker>>().LogWarning(
        "Mail:Host is not set: invitations are not mailed. They wait in the outbox until it is.");
host.Run();
