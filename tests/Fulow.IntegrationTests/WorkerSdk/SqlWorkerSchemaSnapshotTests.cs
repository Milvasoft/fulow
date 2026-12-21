using Dapper;
using FluentAssertions;
using Npgsql;
using SqlWorker.Options;
using SqlWorker.Schema;
using Testcontainers.PostgreSql;

namespace Fulow.IntegrationTests.WorkerSdk;

/// <summary>
/// The SQL worker's schema snapshot reads a real PostgreSQL catalog, gives the same fingerprint for an unchanged database,
/// and reports what a migration changed.
/// </summary>
[Trait("Worker SDK Integration Tests", "SqlWorker schema snapshots on a real PostgreSQL.")]
public class SqlWorkerSchemaSnapshotTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _db = new PostgreSqlBuilder("postgres:16-alpine").WithCleanUp(true).Build();

    public async Task InitializeAsync()
    {
        await _db.StartAsync();

        await using var connection = new NpgsqlConnection(_db.GetConnectionString());
        await connection.ExecuteAsync("""
            CREATE SCHEMA sales;
            CREATE TABLE sales.customers (id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY, name varchar(100) NOT NULL, email text UNIQUE);
            CREATE TABLE sales.orders (
                id bigserial PRIMARY KEY,
                customer_id int NOT NULL REFERENCES sales.customers(id) ON DELETE CASCADE,
                total numeric(10,2) NOT NULL DEFAULT 0 CHECK (total >= 0),
                note varchar(200),
                created_at timestamptz NOT NULL DEFAULT now());
            CREATE INDEX ix_orders_customer ON sales.orders (customer_id, created_at DESC) INCLUDE (total) WHERE total > 0;
            CREATE VIEW sales.big_orders AS SELECT id, total FROM sales.orders WHERE total > 100;
            CREATE SEQUENCE sales.invoice_no START 1000 INCREMENT 10;
            CREATE FUNCTION sales.add(a int, b int) RETURNS int LANGUAGE sql AS 'SELECT a + b';
            CREATE FUNCTION sales.touch() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN NEW.created_at := now(); RETURN NEW; END $$;
            CREATE TRIGGER trg_touch BEFORE INSERT OR UPDATE ON sales.orders FOR EACH ROW EXECUTE FUNCTION sales.touch();
            ANALYZE;
            """);
    }

    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    private async Task<SchemaReadResult> SnapshotAsync(bool statistics = false)
    {
        await using var connection = new NpgsqlConnection(_db.GetConnectionString());
        await connection.OpenAsync();

        return await SchemaReader.ReadAsync(SqlProviderType.PostgreSql, SchemaReader.QueryOn(connection, 30),
                                            new SchemaReadOptions { IncludeStatistics = statistics, Filter = SchemaFilter.Create(["sales"], null, null, null) },
                                            CancellationToken.None);
    }

    [Fact]
    public async Task Snapshot_ShouldReadTheCatalog_AndStayEqualWhileNothingChanges()
    {
        var first = await SnapshotAsync(statistics: true);
        var second = await SnapshotAsync();

        first.Warnings.Should().BeEmpty();
        SchemaNormalizer.Fingerprint(second.Snapshot).Should().Be(SchemaNormalizer.Fingerprint(first.Snapshot));
        SchemaDiff.Compare(first.Snapshot, second.Snapshot).Changed.Should().BeFalse();

        var schema = first.Snapshot.Schemas.Should().ContainSingle().Subject;
        schema.Name.Should().Be("sales");

        var orders = schema.Tables.Single(t => t.Name == "orders");
        orders.Columns.Select(c => c.Name).Should().Equal("id", "customer_id", "total", "note", "created_at");
        orders.Columns[0].Default.Should().StartWith("nextval(");
        orders.Columns[2].Should().BeEquivalentTo(new { Type = "numeric(10,2)", Nullable = false, Default = "0" });
        orders.Columns[3].Type.Should().Be("character varying(200)");
        orders.PrimaryKey.Columns.Should().Equal("id");
        orders.ForeignKeys.Single().Should().BeEquivalentTo(new { ReferencedTable = "sales.customers", OnDelete = "CASCADE", OnUpdate = "NO ACTION" });
        orders.CheckConstraints.Single().Definition.Should().Contain("total >= ");
        orders.Indexes.Single().Should().BeEquivalentTo(new { Name = "ix_orders_customer", Type = "btree", Unique = false });
        orders.Indexes.Single().Columns.Should().Equal("customer_id", "created_at DESC");
        orders.Indexes.Single().Include.Should().Equal("total");
        orders.Indexes.Single().Filter.Should().Contain("total > ");
        orders.Triggers.Single().Should().BeEquivalentTo(new { Name = "trg_touch", Timing = "BEFORE EACH ROW", Enabled = true });
        orders.Triggers.Single().Events.Should().Equal("INSERT", "UPDATE");

        var customers = schema.Tables.Single(t => t.Name == "customers");
        customers.Columns[0].Identity.Should().Be("always");
        customers.UniqueConstraints.Single().Columns.Should().Equal("email");

        schema.Views.Single().DefinitionHash.Should().NotBeNull();
        schema.Routines.Select(r => r.Name).Should().Equal("add(integer, integer)", "touch()");
        schema.Routines[0].Should().BeEquivalentTo(new { Kind = "function", Signature = "(a integer, b integer)", Returns = "integer" });
        schema.Sequences.Select(s => s.Name).Should().Equal("invoice_no", "orders_id_seq");

        first.Statistics.Should().Contain(s => s.Table == "orders" && s.SizeBytes > 0);
    }

    [Fact]
    public async Task Snapshot_ShouldReportWhatAMigrationChanged()
    {
        var before = await SnapshotAsync();

        await using (var connection = new NpgsqlConnection(_db.GetConnectionString()))
        {
            await connection.ExecuteAsync("""
                ALTER TABLE sales.orders DROP COLUMN note;
                ALTER TABLE sales.customers ALTER COLUMN name TYPE varchar(50);
                ALTER TABLE sales.customers ADD COLUMN phone text;
                ALTER TABLE sales.orders ALTER COLUMN total DROP DEFAULT;
                CREATE INDEX ix_orders_created ON sales.orders (created_at);
                CREATE OR REPLACE VIEW sales.big_orders AS SELECT id, total FROM sales.orders WHERE total > 500;
                ALTER TABLE sales.orders DISABLE TRIGGER trg_touch;
                DROP FUNCTION sales.add(int, int);
                CREATE TABLE sales.refunds (id int PRIMARY KEY, order_id bigint NOT NULL REFERENCES sales.orders(id));
                """);
        }

        var after = await SnapshotAsync();
        var diff = SchemaDiff.Compare(before.Snapshot, after.Snapshot);

        diff.Changed.Should().BeTrue();
        diff.Changes.Select(c => (c.Kind, c.Object, c.Change, c.Breaking == true)).Should().BeEquivalentTo(
        [
            ("column", "sales.orders.note", "removed", true),
            ("column", "sales.customers.name", "changed", true),
            ("function", "sales.add(integer, integer)", "removed", true),
            ("column", "sales.customers.phone", "added", false),
            ("column", "sales.orders.total", "changed", false),
            ("index", "sales.orders.ix_orders_created", "added", false),
            ("view", "sales.big_orders", "changed", false),
            ("trigger", "sales.orders.trg_touch", "changed", false),
            ("table", "sales.refunds", "added", false),
        ]);
        diff.Summary.Breaking.Should().Be(3);
        diff.Changes.Single(c => c.Object == "sales.customers.name").Details.Single().Should().BeEquivalentTo(new SchemaChangeDetail { Property = "type", Before = "character varying(100)", After = "character varying(50)" });
        diff.Changes.Single(c => c.Object == "sales.orders.trg_touch").Details.Single().Should().BeEquivalentTo(new SchemaChangeDetail { Property = "enabled", Before = true, After = false });
        diff.Changes.Take(3).Should().OnlyContain(c => c.Breaking == true);
    }
}
