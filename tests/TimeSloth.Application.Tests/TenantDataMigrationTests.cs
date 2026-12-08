using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using TimeSloth.Persistence;
using TimeSloth.Persistence.Tenancy;

namespace TimeSloth.Application.Tests;

// ADR-0039. Every tenant table is FORCE ROW LEVEL SECURITY and a migration runs as
// the owner, which on a managed instance is not a superuser: a plain UPDATE of
// tenant rows matches nothing and reports no error. Dev cannot show it (there the
// owner is `postgres`, which bypasses RLS), and these tests run on no database at
// all — so the rule is enforced statically, the way EndpointAuthorizationTests
// enforces the write annotations: every migration's SQL is read, and a write to a
// tenant table must go through SqlForEachTenant.
public partial class TenantDataMigrationTests
{
    // Written before ADR-0039. Each ran on a database without tenant rows (a dev
    // reset or the first deploy, which started empty), so the silent no-op cost
    // nothing; they are recorded here rather than rewritten, because an applied
    // migration is history. A NEW entry here is the bug this test exists to catch.
    private static readonly HashSet<string> WrittenBeforeAdr0039 =
    [
        "20260518172714_AddAllocations",
        "20260624151148_AddOrgConfiguration",
        "20260921185830_ReduceAnchoringToImplicitReferent",
        "20261019074118_ReclassifyProjectTypeAsRunGrowTransform"
    ];

    [GeneratedRegex(@"\b(?:UPDATE|INSERT\s+INTO|DELETE\s+FROM)\s+(?:ONLY\s+)?(?:public\.)?""?(\w+)""?",
        RegexOptions.IgnoreCase)]
    private static partial Regex WriteTarget();

    // Npgsql builds the relational model (snake_case table names) without opening a
    // connection, and the migrations are only instantiated, never applied.
    private static TimeSlothDbContext DesignTimeContext() =>
        new(new DbContextOptionsBuilder<TimeSlothDbContext>()
            .UseNpgsql("Host=unused;Database=unused")
            .UseSnakeCaseNamingConvention()
            .Options);

    private static HashSet<string> TenantTables(TimeSlothDbContext db) =>
        db.Model.GetEntityTypes()
            .Where(e => e.FindProperty("TenantId") is not null)
            .Select(e => e.GetTableName())
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<(string Migration, MigrationOperation Operation)> AllOperations(TimeSlothDbContext db)
    {
        var assembly = db.GetService<IMigrationsAssembly>();
        foreach (var (id, type) in assembly.Migrations)
        {
            var migration = assembly.CreateMigration(type, db.Database.ProviderName!);
            foreach (var operation in migration.UpOperations.Concat(migration.DownOperations))
                yield return (id, operation);
        }
    }

    /// <summary>The tenant tables an operation writes rows into, and whether it does so through the helper.</summary>
    private static IEnumerable<(string Table, bool ThroughHelper)> TenantWrites(MigrationOperation operation, HashSet<string> tenantTables)
    {
        switch (operation)
        {
            case SqlOperation sql:
            {
                var throughHelper = sql.Sql.Contains(TenantDataMigration.Marker, StringComparison.Ordinal);
                foreach (Match match in WriteTarget().Matches(sql.Sql))
                    if (tenantTables.Contains(match.Groups[1].Value))
                        yield return (match.Groups[1].Value, throughHelper);
                break;
            }
            // InsertData/UpdateData/DeleteData cannot set the tenant at all.
            case InsertDataOperation insert when tenantTables.Contains(insert.Table):
                yield return (insert.Table, false);
                break;
            case UpdateDataOperation update when tenantTables.Contains(update.Table):
                yield return (update.Table, false);
                break;
            case DeleteDataOperation delete when tenantTables.Contains(delete.Table):
                yield return (delete.Table, false);
                break;
        }
    }

    [Fact]
    public void EveryMigrationThatWritesTenantRows_GoesThroughSqlForEachTenant()
    {
        using var db = DesignTimeContext();
        var tenantTables = TenantTables(db);

        var offenders = AllOperations(db)
            .Where(o => !WrittenBeforeAdr0039.Contains(o.Migration))
            .SelectMany(o => TenantWrites(o.Operation, tenantTables)
                .Where(w => !w.ThroughHelper)
                .Select(w => $"{o.Migration}: writes {w.Table} without SqlForEachTenant"))
            .ToList();

        offenders.Should().BeEmpty(
            "under FORCE ROW LEVEL SECURITY a migration that writes tenant rows without setting the tenant " +
            "touches 0 rows and reports no error (ADR-0039); use migrationBuilder.SqlForEachTenant(...)");
    }

    [Fact]
    public void TheAuditIsNotVacuous()
    {
        using var db = DesignTimeContext();
        var tenantTables = TenantTables(db);

        // The model knows the tenant tables, including the authorization store…
        tenantTables.Should().Contain(["memberships", "allocations", "project_nodes", "demands"]);

        // …the migrations are actually read…
        AllOperations(db).Select(o => o.Migration).Distinct().Should().HaveCountGreaterThan(20);

        // …and the detector recognises the known pre-ADR writes, so silence above
        // means "none", not "could not see them".
        AllOperations(db)
            .Where(o => o.Migration == "20261019074118_ReclassifyProjectTypeAsRunGrowTransform")
            .SelectMany(o => TenantWrites(o.Operation, tenantTables))
            .Should().Contain(("project_nodes", false));

        // Every exemption names a migration that really writes tenant rows the old
        // way: an entry that does not is either stale or a door left open.
        var exempted = AllOperations(db)
            .Where(o => WrittenBeforeAdr0039.Contains(o.Migration))
            .Where(o => TenantWrites(o.Operation, tenantTables).Any(w => !w.ThroughHelper))
            .Select(o => o.Migration)
            .ToHashSet();
        exempted.Should().BeEquivalentTo(WrittenBeforeAdr0039);
    }

    [Fact]
    public void TheHelperRunsTheStatementOncePerRegisteredTenant_InsideItsScope()
    {
        var sql = TenantDataMigration.ForEachTenantSql("UPDATE memberships SET role = 'Viewer' WHERE role = 'Guest';");

        sql.Should().StartWith(TenantDataMigration.Marker);
        sql.Should().Contain("FOR _tenant IN SELECT id FROM control_plane.tenants");
        sql.Should().Contain("set_config('app.tenant_id', _tenant::text, true)");
        sql.Should().Contain("UPDATE memberships SET role = 'Viewer' WHERE role = 'Guest';");
        // The scope is cleared afterwards, not left on the last tenant.
        sql.Should().Contain("set_config('app.tenant_id', '', true)");

        // And the audit recognises it as going through the helper.
        TenantWrites(new SqlOperation { Sql = sql }, ["memberships"])
            .Should().Equal(("memberships", true));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("SELECT set_config('app.tenant_id', 'x', true); UPDATE roles SET name = name;")]
    [InlineData("UPDATE roles SET name = '$tenant_migration$';")]
    public void TheHelperRefusesStatementsThatWouldBreakItsScope(string dml)
    {
        var act = () => TenantDataMigration.ForEachTenantSql(dml);
        act.Should().Throw<ArgumentException>();
    }
}
