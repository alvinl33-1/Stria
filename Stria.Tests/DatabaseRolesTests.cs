using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Stria.Data;
using Stria.Domain;
using Stria.DTOs;
using Stria.Services;
using Stria.Tests.TestSupport;
using Testcontainers.PostgreSql;

namespace Stria.Tests;

/// <summary>
/// Integration tests for <c>infra/postgres/converge-roles.sql</c> across three start states:
/// AppOwnsTables, Fresh, and Rebuilt.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class DatabaseRolesTests
{
    public enum StartState
    {
        AppOwnsTables,
        Fresh,
        Rebuilt
    }

    private const string AdminUser = "postgres";
    private const string AdminPassword = "stria_admin_password";
    private const string AppRole = "id-stria-demo";
    private const string AppPassword = "stria_app_password";
    private const string MigrateRole = "id-stria-migrate-demo";
    private const string MigratePassword = "stria_migrate_password";
    private const string ContainerScriptPath = "/tmp/converge-roles.sql";

    private static PostgreSqlContainer? _container;
    private static bool _dockerAvailable;
    private static string? _dockerFailure;

    // Populated during ClassInit so SecondRun_ChangesNothing can compare run 1 vs run 2.
    private static readonly Dictionary<StartState, RoleSnapshot> AfterFirstRun = new();
    private static readonly Dictionary<StartState, RoleSnapshot> AfterSecondRun = new();

    private sealed record RoleSnapshot(List<string> Owners, List<string> Privileges);

    [ClassInitialize]
    public static async Task ClassInit(TestContext _)
    {
        _container = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase("postgres")
            .WithUsername(AdminUser)
            .WithPassword(AdminPassword)
            .Build();

        // Only container startup goes inside TryStart. Setup & script failures below MUST throw
        // so a broken converge-roles.sql fails the class instead of reporting "no Docker".
        _dockerAvailable = DockerRequirement.TryStart(() => _container.StartAsync(), out _dockerFailure);
        if (!_dockerAvailable)
            return;

        // Stria.Tests.csproj copies infra/postgres/converge-roles.sql to TestAssets/.
        var hostScriptPath = Path.Combine(AppContext.BaseDirectory, "TestAssets", "converge-roles.sql");
        await _container.CopyAsync(await File.ReadAllBytesAsync(hostScriptPath), ContainerScriptPath);

        // Create the two Entra-role stand-ins once at the cluster level.
        await ExecSqlAsync("postgres", AdminUser, AdminPassword, $"""
                                                                  CREATE ROLE "{AppRole}" WITH LOGIN PASSWORD '{AppPassword}';
                                                                  CREATE ROLE "{MigrateRole}" WITH LOGIN PASSWORD '{MigratePassword}';
                                                                  """);

        foreach (var state in Enum.GetValues<StartState>())
        {
            var dbName = DatabaseName(state);
            await ExecSqlAsync("postgres", AdminUser, AdminPassword, $"""CREATE DATABASE "{dbName}";""");
            await SetupStartStateAsync(state, dbName);

            var run1 = await RunConvergeAsync(dbName);
            Assert.AreEqual(0, run1.ExitCode, $"Run 1 failed for {state}: {run1.Stderr}");
            AfterFirstRun[state] = await CaptureSnapshotAsync(dbName);

            var run2 = await RunConvergeAsync(dbName);
            Assert.AreEqual(0, run2.ExitCode, $"Run 2 failed for {state}: {run2.Stderr}");
            AfterSecondRun[state] = await CaptureSnapshotAsync(dbName);
        }
    }

    [ClassCleanup]
    public static async Task ClassCleanup()
    {
        if (_container is not null)
            await _container.DisposeAsync();
    }

    [TestInitialize]
    public void TestInit()
    {
        if (!_dockerAvailable)
            DockerRequirement.SkipIfUnavailable(_dockerFailure);
    }

    [TestMethod]
    [DataRow(StartState.AppOwnsTables)]
    [DataRow(StartState.Fresh)]
    [DataRow(StartState.Rebuilt)]
    public void SecondRun_ChangesNothing(StartState state)
    {
        var first = AfterFirstRun[state];
        var second = AfterSecondRun[state];

        CollectionAssert.AreEqual(first.Owners, second.Owners);
        CollectionAssert.AreEqual(first.Privileges, second.Privileges);
    }

    [TestMethod]
    [DataRow(StartState.AppOwnsTables)]
    [DataRow(StartState.Fresh)]
    [DataRow(StartState.Rebuilt)]
    public void MigrateRole_OwnsAllObjects_AndAppRoleOwnsNone(StartState state)
    {
        var snapshot = AfterFirstRun[state];

        Assert.IsNotEmpty(snapshot.Owners);
        Assert.IsTrue(
            snapshot.Owners.All(o => o.EndsWith($"={MigrateRole}", StringComparison.Ordinal)),
            $"Expected every object in public to be owned by {MigrateRole}, got: {string.Join(", ", snapshot.Owners)}");
        Assert.IsTrue(
            snapshot.Owners.Contains($"r:ChaosExperiments={MigrateRole}"),
            "Expected ChaosExperiments to be owned by migrate role.");
        Assert.IsTrue(
            snapshot.Owners.Contains($"r:KillSwitchEvents={MigrateRole}"),
            "Expected KillSwitchEvents to be owned by migrate role.");
        Assert.IsTrue(
            snapshot.Owners.Contains($"r:__EFMigrationsHistory={MigrateRole}"),
            "Expected __EFMigrationsHistory to be owned by migrate role.");
        Assert.IsTrue(
            snapshot.Owners.Contains($"S:KillSwitchEvents_Id_seq={MigrateRole}"),
            "Expected KillSwitchEvents_Id_seq to be owned by migrate role.");
    }

    [TestMethod]
    [DataRow(StartState.AppOwnsTables)]
    [DataRow(StartState.Fresh)]
    [DataRow(StartState.Rebuilt)]
    public async Task AppRole_CanRunServerCodePaths(StartState state)
    {
        var dbName = DatabaseName(state);
        var dbFactory = CreateDbContextFactory(dbName, AppRole, AppPassword);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var actor = new Actor("role-test-operator", "Role Test Operator");

        var orchestrator = new DatabaseChaosOrchestrator(
            dbFactory,
            time,
            NullLogger<DatabaseChaosOrchestrator>.Instance);

        var retention = new ExperimentRetentionService(
            dbFactory,
            Options.Create(new ExperimentRetentionOptions
            {
                MaxAgeDays = 1,
                MaxClearedExperiments = 0
            }),
            time,
            NullLogger<ExperimentRetentionService>.Instance);

        // Inject + read (INSERT on ChaosExperiments, SELECT on KillSwitchEvents, shared advisory lock).
        await orchestrator.InjectFaultAsync(
            new FaultInjectionRequest("PaymentGateway", "Latency", LatencyMs: 250),
            actor);

        var active = await orchestrator.GetActiveFaultForServiceAsync("PaymentGateway");
        Assert.IsNotNull(active);
        Assert.AreEqual(250, active.LatencyMs);

        var allActive = await orchestrator.GetAllActiveFaultsAsync();
        Assert.HasCount(1, allActive);

        // Replace / clear (UPDATE on ChaosExperiments).
        await orchestrator.InjectFaultAsync(
            new FaultInjectionRequest("PaymentGateway", "None"),
            actor);
        Assert.IsNull(await orchestrator.GetActiveFaultForServiceAsync("PaymentGateway"));

        // Inject again, then engage & release kill switch (exclusive lock, UPDATE ChaosExperiments,
        // INSERT KillSwitchEvents using GENERATED ALWAYS AS IDENTITY without sequence grants).
        await orchestrator.InjectFaultAsync(
            new FaultInjectionRequest("PaymentGateway", "HttpFailure", StatusCode: 503),
            actor);

        var engaged = await orchestrator.EngageKillSwitchAsync("database role test engage", actor);
        Assert.IsTrue(engaged.Engaged);
        Assert.IsNull(await orchestrator.GetActiveFaultForServiceAsync("PaymentGateway"));

        var currentSwitch = await orchestrator.GetKillSwitchAsync();
        Assert.IsTrue(currentSwitch.Engaged);

        var released = await orchestrator.ReleaseKillSwitchAsync("database role test release", actor);
        Assert.IsFalse(released.Engaged);

        // Retention sweep (DELETE on ChaosExperiments).
        time.Advance(TimeSpan.FromDays(2));
        await retention.SweepAsync(CancellationToken.None);

        await using var verifyDb = await dbFactory.CreateDbContextAsync();
        var remaining = await verifyDb.ChaosExperiments.CountAsync();
        Assert.AreEqual(0, remaining);
    }

    public static IEnumerable<object[]> DeniedStatements()
    {
        string[] statements =
        [
            """UPDATE "KillSwitchEvents" SET "Reason" = 'tampered';""",
            """DELETE FROM "KillSwitchEvents";""",
            """TRUNCATE TABLE "KillSwitchEvents";""",
            """CREATE TABLE "EvilTable" (id integer);""",
            """ALTER TABLE "ChaosExperiments" ADD COLUMN "Evil" text;""",
            """DROP TABLE "ChaosExperiments";""",
            """SELECT count(*) FROM "__EFMigrationsHistory";""",
            """INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ('20990101000000_Fake', '10.0.0');"""
        ];

        foreach (var state in Enum.GetValues<StartState>())
        {
            foreach (var sql in statements)
            {
                yield return [state, sql];
            }
        }
    }

    [TestMethod]
    [DynamicData(nameof(DeniedStatements))]
    public async Task AppRole_DeniedStatement_ThrowsInsufficientPrivilege(StartState state, string sql)
    {
        var dbName = DatabaseName(state);

        await using var conn = new NpgsqlConnection(ConnectionString(dbName, AppRole, AppPassword));
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        try
        {
            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            var ex = await Assert.ThrowsExactlyAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.AreEqual(
                PostgresErrorCodes.InsufficientPrivilege,
                ex.SqlState,
                $"Expected 42501 for [{sql}] in {state}, got {ex.SqlState}: {ex.MessageText}");
        }
        finally
        {
            await tx.RollbackAsync();
        }
    }

    [TestMethod]
    [DataRow(StartState.AppOwnsTables)]
    [DataRow(StartState.Fresh)]
    [DataRow(StartState.Rebuilt)]
    public async Task MigrateRole_CanRunDdl_AndNewTablesReachServer(StartState state)
    {
        var dbName = DatabaseName(state);

        try
        {
            // Migrator can alter existing tables, write migration history, and create new tables.
            await ExecSqlAsync(dbName, MigrateRole, MigratePassword, """
                ALTER TABLE "ChaosExperiments" ADD COLUMN "TestColumn" text;
                ALTER TABLE "ChaosExperiments" DROP COLUMN "TestColumn";
                CREATE TABLE "FutureTable" (
                    "Id" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    "Note" text NOT NULL
                );
                INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
                VALUES ('20990101000000_Probe', '10.0.0');
                DELETE FROM "__EFMigrationsHistory"
                WHERE "MigrationId" = '20990101000000_Probe';
                """);

            // Server role immediately gets SELECT/INSERT/UPDATE/DELETE via ALTER DEFAULT PRIVILEGES.
            await using var appConn = new NpgsqlConnection(ConnectionString(dbName, AppRole, AppPassword));
            await appConn.OpenAsync();

            await using var insertCmd = new NpgsqlCommand(
                """INSERT INTO "FutureTable" ("Note") VALUES ('from-server') RETURNING "Id";""",
                appConn);
            var insertedId = Convert.ToInt32(await insertCmd.ExecuteScalarAsync());
            Assert.AreEqual(1, insertedId);

            await using var updateCmd = new NpgsqlCommand(
                """UPDATE "FutureTable" SET "Note" = 'updated' WHERE "Id" = 1;""",
                appConn);
            Assert.AreEqual(1, await updateCmd.ExecuteNonQueryAsync());

            await using var selectCmd = new NpgsqlCommand(
                """SELECT "Note" FROM "FutureTable" WHERE "Id" = 1;""",
                appConn);
            Assert.AreEqual("updated", (string?)await selectCmd.ExecuteScalarAsync());

            await using var deleteCmd = new NpgsqlCommand(
                """DELETE FROM "FutureTable" WHERE "Id" = 1;""",
                appConn);
            Assert.AreEqual(1, await deleteCmd.ExecuteNonQueryAsync());
        }
        finally
        {
            await ExecSqlAsync(dbName, MigrateRole, MigratePassword, """DROP TABLE IF EXISTS "FutureTable";""");
        }
    }

    [TestMethod]
    public async Task MissingVariable_ExitsWithCode3()
    {
        const string dbName = "stria_roles_missing_var";
        await ExecSqlAsync("postgres", AdminUser, AdminPassword, $"""CREATE DATABASE "{dbName}";""");

        var result = await _container!.ExecAsync([
            "psql",
            $"postgresql://{AdminUser}:{AdminPassword}@localhost:5432/{dbName}",
            "-v", $"app_role={AppRole}",
            "-f", ContainerScriptPath
        ]);

        Assert.AreEqual(
            3,
            result.ExitCode,
            $"Expected psql to exit 3 (ON_ERROR_STOP) when migrate_role is omitted. Stdout: {result.Stdout} Stderr: {result.Stderr}");
    }

    private static string DatabaseName(StartState state) =>
        $"stria_roles_{state.ToString().ToLowerInvariant()}";

    private static string ConnectionString(string dbName, string user, string password) =>
        new NpgsqlConnectionStringBuilder(_container!.GetConnectionString())
        {
            Database = dbName,
            Username = user,
            Password = password,
            Pooling = false
        }.ConnectionString;

    private static IDbContextFactory<StriaDbContext> CreateDbContextFactory(
        string dbName,
        string user,
        string password)
    {
        var options = new DbContextOptionsBuilder<StriaDbContext>()
            .UseNpgsql(ConnectionString(dbName, user, password))
            .Options;

        return new SimpleDbContextFactory(options);
    }

    private static async Task SetupStartStateAsync(StartState state, string dbName)
    {
        switch (state)
        {
            case StartState.AppOwnsTables:
                // Worst-case Azure baseline: PUBLIC and app_role both hold CREATE on public,
                // and EF Core created every table as app_role.
                await ExecSqlAsync(dbName, AdminUser, AdminPassword, $"""
                    GRANT CREATE ON SCHEMA public TO PUBLIC;
                    GRANT USAGE, CREATE ON SCHEMA public TO "{AppRole}";
                    """);
                await MigrateAsAsync(dbName, AppRole, AppPassword);
                break;

            case StartState.Fresh:
                await ExecSqlAsync(dbName, AdminUser, AdminPassword, $"""
                    GRANT CREATE ON SCHEMA public TO PUBLIC;
                    GRANT USAGE, CREATE ON SCHEMA public TO "{MigrateRole}";
                    """);
                await MigrateAsAsync(dbName, MigrateRole, MigratePassword);
                break;

            case StartState.Rebuilt:
                // Simulate an environment where converge-roles.sql already ran (so default privileges
                // exist for migrate_role), then tables were dropped and recreated by migrate_role.
                await ExecSqlAsync(dbName, AdminUser, AdminPassword, $"""
                    GRANT CREATE ON SCHEMA public TO PUBLIC;
                    GRANT USAGE, CREATE ON SCHEMA public TO "{MigrateRole}";
                    """);
                await MigrateAsAsync(dbName, MigrateRole, MigratePassword);

                var initial = await RunConvergeAsync(dbName);
                Assert.AreEqual(0, initial.ExitCode, $"Rebuilt pre-converge failed: {initial.Stderr}");

                await ExecSqlAsync(dbName, MigrateRole, MigratePassword, """
                    DROP TABLE "ChaosExperiments", "KillSwitchEvents", "__EFMigrationsHistory";
                    """);
                await MigrateAsAsync(dbName, MigrateRole, MigratePassword);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, null);
        }
    }

    private static async Task MigrateAsAsync(string dbName, string user, string password)
    {
        var factory = CreateDbContextFactory(dbName, user, password);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
    }

    private static Task<ExecResult> RunConvergeAsync(string dbName) =>
        _container!.ExecAsync([
            "psql",
            $"postgresql://{AdminUser}:{AdminPassword}@localhost:5432/{dbName}",
            "-v", $"app_role={AppRole}",
            "-v", $"migrate_role={MigrateRole}",
            "-f", ContainerScriptPath
        ]);

    private static async Task<RoleSnapshot> CaptureSnapshotAsync(string dbName)
    {
        var owners = new List<string>();
        var privileges = new List<string>();

        await using var conn = new NpgsqlConnection(ConnectionString(dbName, AdminUser, AdminPassword));
        await conn.OpenAsync();

        await using (var ownerCmd = new NpgsqlCommand("""
            SELECT c.relkind::text || ':' || c.relname || '=' || pg_get_userbyid(c.relowner)
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public'
            ORDER BY c.relkind, c.relname;
            """, conn))
        await using (var reader = await ownerCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                owners.Add(reader.GetString(0));
        }

        await using (var privCmd = new NpgsqlCommand("""
            SELECT 'schema:' || nspname || '=' || COALESCE(nspacl::text, '<null>')
            FROM pg_namespace
            WHERE nspname = 'public'
            UNION ALL
            SELECT c.relkind::text || ':' || c.relname || '=' || COALESCE(c.relacl::text, '<null>')
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public'
            UNION ALL
            SELECT 'defacl:' || pg_get_userbyid(d.defaclrole) || ':' || d.defaclobjtype::text || '=' || COALESCE(d.defaclacl::text, '<null>')
            FROM pg_default_acl d
            JOIN pg_namespace n ON n.oid = d.defaclnamespace
            WHERE n.nspname = 'public'
            ORDER BY 1;
            """, conn))
        await using (var reader = await privCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                privileges.Add(reader.GetString(0));
        }

        return new RoleSnapshot(owners, privileges);
    }

    private static async Task ExecSqlAsync(string dbName, string user, string password, string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionString(dbName, user, password));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class SimpleDbContextFactory(DbContextOptions<StriaDbContext> options)
        : IDbContextFactory<StriaDbContext>
    {
        public StriaDbContext CreateDbContext() => new(options);
    }
}
