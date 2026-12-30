using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TimeSloth.Domain.Access;
using TimeSloth.Domain.Allocations;
using TimeSloth.Domain.Calendars;
using TimeSloth.Domain.Projects;
using TimeSloth.Domain.Resources;
using TimeSloth.Domain.Demands;
using TimeSloth.Domain.Roles;
using TimeSloth.Domain.Skills;
using TimeSloth.Domain.Tags;
using TimeSloth.Domain.Teams;
using TimeSloth.Persistence;

namespace TimeSloth.Seeding;

// Baseline demo seeder: idempotent by-name checks ensure a re-run leaves the DB
// stable. Seeds a default Mon–Fri 9–18 calendar (only if none exists), then
// skills, tags, roles, 2 teams, 10 resources (5 per team), 5 projects with
// varied commitment/status, and a spread of demands and coverage (covered +
// uncovered, Tentative + Hard, overlapping + cross-project) so the plan-command API
// (POST /api/plan/commands) has realistic data to exercise out of the box.
//
// Who may sign in is NOT part of the dataset: the caller passes the grants
// (DemoSeedOptions), because the Development identities and a deployed tenant's
// first owner have nothing in common. The caller also supplies the tenant
// (TenantScope) and the audit identity (its ICurrentUserAccessor).
public static class DemoSeeder
{

    private static readonly string[] SkillNames =
    [
        "C#", "TypeScript", "React", "PostgreSQL", "Docker",
        "Kubernetes", "UX Design", "Project Management", "DevOps", "Testing"
    ];

    private static readonly string[] TagNames =
    [
        "senior", "junior", "remote", "onsite", "frontend",
        "backend", "fullstack", "mobile", "lead", "contractor"
    ];

    private static readonly string[] RoleNames =
    [
        "Sviluppatore", "Designer", "Project Manager", "QA Engineer",
        "Data Analyst", "DevOps Engineer", "Team Lead", "Product Owner"
    ];

    private const string TeamAlpha = "Team Alpha";
    private const string TeamBeta = "Team Beta";

    // name, team, roleName, primary skill (all best-effort wiring for test data).
    private static readonly (string Name, string Team, string Role, string Skill)[] People =
    [
        ("Mario Rossi",    TeamAlpha, "Team Lead",        "C#"),
        ("Luigi Bianchi",  TeamAlpha, "Sviluppatore",     "C#"),
        ("Giulia Verdi",   TeamAlpha, "Sviluppatore",     "TypeScript"),
        ("Marco Neri",     TeamAlpha, "QA Engineer",      "Testing"),
        ("Sara Gialli",    TeamAlpha, "Designer",         "UX Design"),
        ("Anna Blu",       TeamBeta,  "Project Manager",  "Project Management"),
        ("Paolo Viola",    TeamBeta,  "Sviluppatore",     "React"),
        ("Elena Rosa",     TeamBeta,  "DevOps Engineer",  "DevOps"),
        ("Davide Grigi",   TeamBeta,  "Data Analyst",     "PostgreSQL"),
        ("Chiara Arancio", TeamBeta,  "Sviluppatore",     "Docker"),
    ];

    // name, code, type, commitment, start? (Active vs Draft)
    private static readonly (string Name, string Code, ProjectType Type, CommitmentLevel Commitment, bool Start)[] Projects =
    [
        ("Apollo",          "APL", ProjectType.Grow,        CommitmentLevel.Committed,   true),
        ("Borealis",        "BOR", ProjectType.Run,         CommitmentLevel.Planned,     false),
        ("Cosmos",          "CSM", ProjectType.Transform,   CommitmentLevel.Critical,    true),
        ("Delta Migration", "DLT", ProjectType.Run,         CommitmentLevel.Committed,   false),
        ("Echo R&D",        "ECO", ProjectType.Transform,   CommitmentLevel.Exploratory, false),
    ];

    public static async Task SeedAsync(IServiceProvider services, DemoSeedOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TimeSlothDbContext>();

        await EnsureMembershipsAsync(db, options.Memberships, logger);

        var calendarId = await EnsureDefaultCalendarAsync(db);
        await EnsureSkillsAsync(db);
        await EnsureTagsAsync(db);
        await EnsureRolesAsync(db);
        await EnsureTeamsAsync(db);
        await EnsureResourcesAsync(db, calendarId);
        await EnsureLinkedUserAsync(db, options.LinkedUserSub);
        await EnsureProjectsAsync(db);
        await EnsureAllocationsAsync(db);

        logger.LogInformation("Demo seeding complete (calendar={CalendarId}).", calendarId);
    }

    /// <summary>
    /// Writes only the grants, without the dataset — a deployed tenant needs its
    /// first owner whether or not it gets demo data, or nobody can ever sign in to it.
    /// </summary>
    public static async Task SeedMembershipsAsync(
        IServiceProvider services,
        IReadOnlyList<MembershipGrant> grants,
        ILogger logger)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TimeSlothDbContext>();

        await EnsureMembershipsAsync(db, grants, logger);
    }

    /// <summary>
    /// Writes the grants the caller decided on (ADR-0030). Idempotent by email:
    /// an existing membership is never touched, so a re-run cannot demote,
    /// re-invite or unclaim anybody.
    /// </summary>
    /// <remarks>
    /// Access is fail-close — an authenticated user with no membership is refused —
    /// so somebody has to be the first owner, and that grant is written here rather
    /// than typed into the database by hand. A grant with a subject is created
    /// already claimed (FakeAuth, whose subject is configuration); one without is a
    /// <i>pending</i> invite keyed by email, which the access resolver claims at
    /// the holder's first sign-in, because a real identity provider mints the
    /// subject only then.
    /// </remarks>
    private static async Task EnsureMembershipsAsync(
        TimeSlothDbContext db,
        IReadOnlyList<MembershipGrant> grants,
        ILogger logger)
    {
        var granted = new List<string>();

        foreach (var grant in grants)
        {
            if (await db.Memberships.AnyAsync(m => m.Email == grant.Email)) continue;

            var membership = Membership.Invite(grant.Email, grant.Role, "seeder");
            if (grant.ClaimedBySub is not null)
                membership.ClaimBy(grant.ClaimedBySub, grant.DisplayName ?? grant.Email);
            db.Memberships.Add(membership);
            granted.Add($"{grant.Email} ({grant.Role}{(grant.ClaimedBySub is null ? ", pending" : string.Empty)})");
        }

        if (granted.Count == 0) return;

        await db.SaveChangesAsync();
        logger.LogInformation("Seeded membership(s): {Grants}.", string.Join(", ", granted));
    }

    private static async Task<Guid> EnsureDefaultCalendarAsync(TimeSlothDbContext db)
    {
        var existing = await db.BusinessCalendars
            .Where(c => c.IsDefault)
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync();

        if (existing is not null) return existing.Value;

        var calendar = BusinessCalendar.Create("Default Calendar", isDefault: true);
        var validFrom = new DateOnly(2025, 1, 1);
        foreach (var day in new[]
        {
            DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
            DayOfWeek.Thursday, DayOfWeek.Friday
        })
        {
            calendar.AddWorkWindow(WorkWindow.Create(
                day,
                new TimeOnly(9, 0),
                new TimeOnly(18, 0),
                validFrom,
                validTo: null));
        }

        db.BusinessCalendars.Add(calendar);
        await db.SaveChangesAsync();
        return calendar.Id;
    }

    private static async Task EnsureSkillsAsync(TimeSlothDbContext db)
    {
        var existing = await db.Skills.Select(s => s.Name).ToListAsync();
        var existingSet = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);

        var toAdd = SkillNames
            .Where(n => !existingSet.Contains(n))
            .Select(n => Skill.Create(n))
            .ToList();

        if (toAdd.Count == 0) return;
        db.Skills.AddRange(toAdd);
        await db.SaveChangesAsync();
    }

    private static async Task EnsureTagsAsync(TimeSlothDbContext db)
    {
        var existing = await db.Tags.Select(t => t.Name).ToListAsync();
        var existingSet = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);

        var toAdd = TagNames
            .Where(n => !existingSet.Contains(n))
            .Select(n => Tag.Create(n))
            .ToList();

        if (toAdd.Count == 0) return;
        db.Tags.AddRange(toAdd);
        await db.SaveChangesAsync();
    }

    private static async Task EnsureRolesAsync(TimeSlothDbContext db)
    {
        var existing = await db.Roles.Select(r => r.Name).ToListAsync();
        var existingSet = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);

        var toAdd = RoleNames
            .Where(n => !existingSet.Contains(n))
            .Select(n => Role.Create(n))
            .ToList();

        if (toAdd.Count == 0) return;
        db.Roles.AddRange(toAdd);
        await db.SaveChangesAsync();
    }

    private static async Task EnsureTeamsAsync(TimeSlothDbContext db)
    {
        var existing = await db.Teams.Select(t => t.Name).ToListAsync();
        var existingSet = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);

        var toAdd = new[] { TeamAlpha, TeamBeta }
            .Where(n => !existingSet.Contains(n))
            .Select(Team.Create)
            .ToList();

        if (toAdd.Count == 0) return;
        db.Teams.AddRange(toAdd);
        await db.SaveChangesAsync();
    }

    private static async Task EnsureResourcesAsync(TimeSlothDbContext db, Guid calendarId)
    {
        var teamByName = await db.Teams.ToDictionaryAsync(t => t.Name, t => t.Id);
        var roleByName = await db.Roles.ToDictionaryAsync(r => r.Name, r => r.Id);
        var skillByName = await db.Skills.ToDictionaryAsync(s => s.Name, s => s.Id);

        foreach (var (name, team, roleName, skillName) in People)
        {
            var resource = await db.Resources.FirstOrDefaultAsync(r => r.Name == name);
            var isNew = resource is null;
            resource ??= Resource.Create(name, calendarId);

            // Idempotent wiring: assign team/role only when missing, so a re-run
            // upgrades previously-seeded bare resources without churn.
            if (resource.TeamId is null && teamByName.TryGetValue(team, out var teamId))
                resource.AssignToTeam(teamId);
            if (resource.RoleId is null && roleByName.TryGetValue(roleName, out var roleId))
                resource.AssignToRole(roleId);

            if (isNew)
            {
                if (skillByName.TryGetValue(skillName, out var skillId))
                    resource.AddSkill(skillId, SkillLevel.Proficient);
                db.Resources.Add(resource);
            }
        }

        await db.SaveChangesAsync();
    }

    /// <summary>
    /// One person can stand for the signed-in user, so that "my projects" and the
    /// gestures that need a linked person (skill approval) have one. A link somebody
    /// has already chosen is left alone.
    /// </summary>
    private static async Task EnsureLinkedUserAsync(TimeSlothDbContext db, string? linkedUserSub)
    {
        if (linkedUserSub is null) return;

        var membership = await db.Memberships.FirstOrDefaultAsync(m => m.UserSub == linkedUserSub);
        if (membership is not { ResourceId: null }) return;

        var person = await db.Resources.Where(r => r.Name == "Mario Rossi").Select(r => (Guid?)r.Id).FirstOrDefaultAsync();
        if (person is null || await db.Memberships.AnyAsync(m => m.ResourceId == person)) return;

        membership.LinkToResource(person);
        await db.SaveChangesAsync();
    }

    private static async Task EnsureProjectsAsync(TimeSlothDbContext db)
    {
        var existing = await db.ProjectNodes
            .Where(p => p.ParentId == null)
            .Select(p => p.Name)
            .ToListAsync();
        var existingSet = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);

        foreach (var (name, code, type, commitment, start) in Projects)
        {
            if (existingSet.Contains(name)) continue;

            var root = ProjectNode.CreateRoot(name, code, type, commitment, leadResourceId: null);
            if (start) root.Start(); // Draft -> Active
            db.ProjectNodes.Add(root);
        }

        await db.SaveChangesAsync();
    }

    // Allocations have no natural key; only seed when the table is empty so a
    // re-run never duplicates them.
    private static async Task EnsureAllocationsAsync(TimeSlothDbContext db)
    {
        if (await db.Allocations.AnyAsync()) return;

        var resources = await db.Resources.ToDictionaryAsync(r => r.Name, r => r.Id);
        var resourceRole = await db.Resources
            .Where(r => r.RoleId != null)
            .ToDictionaryAsync(r => r.Name, r => r.RoleId!.Value);
        var projects = await db.ProjectNodes
            .Where(p => p.ParentId == null)
            .ToDictionaryAsync(p => p.Name, p => p.Id);
        var anyRoleId = await db.Roles.Select(r => (Guid?)r.Id).FirstOrDefaultAsync();

        var demands = new List<Demand>();
        var toAdd = new List<Allocation>();

        // Coverage model (Phase 5.1, ADR-0025): every assignment covers a demand.
        // A demand carries the role; here we seed it from the covered person's role
        // (Declared, best-effort target). Deallocation would leave the demand.
        void Assign(string person, string project, DateOnly start, DateOnly end, decimal percent,
            AllocationStatus status = AllocationStatus.Tentative)
        {
            if (!resources.TryGetValue(person, out var rid) || !projects.TryGetValue(project, out var pid))
                return;
            var roleId = resourceRole.TryGetValue(person, out var rr) ? rr : anyRoleId;
            if (roleId is null) return;

            var demand = Demand.Create(pid, roleId.Value, requiredHours: null, DemandProvenance.Declared);
            demands.Add(demand);
            toAdd.Add(Allocation.CreateCoverage(demand.Id, pid, rid, start, end, percent, notes: null, status: status));
        }

        // Uncovered demand (the old "placeholder"): a targeted Demand with NO
        // coverage on it — the native "to be staffed" state (revision §8).
        void OpenDemand(string project, TimeSpan requiredHours,
            DemandProvenance provenance = DemandProvenance.Declared)
        {
            if (anyRoleId is Guid roleId && projects.TryGetValue(project, out var pid))
                demands.Add(Demand.Create(pid, roleId, requiredHours, provenance));
        }

        var jul = new DateOnly(2026, 7, 1);
        var aug = new DateOnly(2026, 8, 1);
        var sep = new DateOnly(2026, 9, 1);
        DateOnly End(DateOnly from, int days) => from.AddDays(days);

        // Apollo (Committed, Active): a full team, some Hard, an overlapping top-up.
        Assign("Mario Rossi",   "Apollo", jul, End(jul, 60), 50m, AllocationStatus.Hard);
        Assign("Luigi Bianchi", "Apollo", jul, End(jul, 45), 80m, AllocationStatus.Hard);
        Assign("Giulia Verdi",  "Apollo", aug, End(aug, 30), 60m);
        // Overlapping top-up on the same (resource, project) — rate% sums (ADR-0014).
        Assign("Luigi Bianchi", "Apollo", End(jul, 20), End(jul, 35), 30m);

        // Borealis (Planned, Draft): tentative only.
        Assign("Anna Blu",     "Borealis", jul, End(jul, 90), 25m);
        Assign("Paolo Viola",  "Borealis", aug, End(aug, 40), 50m);

        // Cosmos (Critical, Active): heavy commitment + a cross-project overload.
        Assign("Elena Rosa",   "Cosmos", jul, End(jul, 75), 70m, AllocationStatus.Hard);
        Assign("Davide Grigi", "Cosmos", aug, End(aug, 50), 100m, AllocationStatus.Hard);
        // Giulia is also on Apollo in Aug — cross-project overallocation (permitted, I5).
        Assign("Giulia Verdi", "Cosmos", aug, End(aug, 20), 60m);

        // Delta Migration (Committed, Draft): a mix + an uncovered demand.
        Assign("Chiara Arancio", "Delta Migration", sep, End(sep, 30), 40m);
        OpenDemand("Delta Migration", TimeSpan.FromHours(240));

        // Echo R&D (Exploratory, Draft): a coverage + an uncovered demand.
        Assign("Sara Gialli", "Echo R&D", jul, End(jul, 25), 30m);
        OpenDemand("Echo R&D", TimeSpan.FromHours(160));

        if (demands.Count == 0) return;
        db.Demands.AddRange(demands);
        db.Allocations.AddRange(toAdd);
        await db.SaveChangesAsync();
    }
}
