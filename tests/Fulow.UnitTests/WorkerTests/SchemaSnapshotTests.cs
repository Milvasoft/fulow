using FluentAssertions;
using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using Milvasoft.Fulow.Sdk.Worker.KeyValue;
using Moq;
using SqlWorker.Options;
using SqlWorker.Schema;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fulow.UnitTests.WorkerTests;

[Trait("SQL Worker", "Schema snapshots: canonical form, fingerprint, comparison, storage.")]
public class SchemaSnapshotTests
{
    #region Builders

    private static ColumnSchema Col(string name, string type, bool nullable = true, int position = 0, string @default = null, string identity = null)
        => new() { Name = name, Type = type, Nullable = nullable, Position = position, Default = @default, Identity = identity };

    private static TableSchema Orders() => new()
    {
        Name = "orders",
        Columns =
        [
            Col("id", "integer", false, 1, identity: "always"),
            Col("customer_id", "integer", false, 2),
            Col("total", "numeric(10,2)", false, 3, "0"),
            Col("note", "character varying(200)", true, 4),
        ],
        PrimaryKey = new KeySchema { Name = "orders_pkey", Columns = ["id"] },
        UniqueConstraints = [new KeySchema { Name = "orders_note_key", Columns = ["note"] }],
        CheckConstraints = [new CheckSchema { Name = "orders_total_check", Definition = "CHECK (total >= 0)" }],
        ForeignKeys = [new ForeignKeySchema { Name = "orders_customer_fk", Columns = ["customer_id"], ReferencedTable = "public.customers", ReferencedColumns = ["id"], OnDelete = "NO ACTION", OnUpdate = "NO ACTION" }],
        Indexes = [new IndexSchema { Name = "ix_orders_total", Columns = ["total"], Type = "btree" }],
        Triggers = [new TriggerSchema { Name = "trg_audit", Timing = "AFTER EACH ROW", Events = ["UPDATE", "INSERT"], Enabled = true, DefinitionHash = SchemaNormalizer.HashDefinition("EXECUTE FUNCTION audit()") }],
    };

    private static TableSchema Customers() => new()
    {
        Name = "customers",
        Columns = [Col("id", "integer", false, 1, identity: "always"), Col("name", "text", false, 2)],
        PrimaryKey = new KeySchema { Name = "customers_pkey", Columns = ["id"] },
    };

    private static SchemaSnapshot Db(params TableSchema[] tables) => Db(tables, null);

    private static SchemaSnapshot Db(TableSchema[] tables, Action<SchemaNamespace> more) => SchemaNormalizer.Normalize(new SchemaSnapshot
    {
        Provider = "PostgreSql",
        Database = "shop",
        Schemas = [Schema(tables, more)],
    });

    private static SchemaNamespace Schema(TableSchema[] tables, Action<SchemaNamespace> more)
    {
        var schema = new SchemaNamespace
        {
            Name = "public",
            Tables = [.. tables],
            Views = [new ViewSchema { Name = "big_orders", DefinitionHash = SchemaNormalizer.HashDefinition("SELECT * FROM orders WHERE total > 100"), Definition = "SELECT * FROM orders WHERE total > 100" }],
            Routines = [new RoutineSchema { Name = "add(integer, integer)", Kind = "function", Signature = "(a integer, b integer)", Returns = "integer", DefinitionHash = SchemaNormalizer.HashDefinition("SELECT a + b") }],
            Sequences = [new SequenceSchema { Name = "invoice_no", Type = "bigint", Start = "1", Increment = "1", Min = "1", Max = "9223372036854775807" }],
        };

        more?.Invoke(schema);

        return schema;
    }

    private static SchemaSnapshot Base() => Db(Orders(), Customers());

    private static SchemaSnapshot With(Action<TableSchema> changeOrders, Action<SchemaNamespace> more = null)
    {
        var orders = Orders();
        changeOrders?.Invoke(orders);

        return Db([orders, Customers()], more);
    }

    private static SchemaChange Single(SchemaDiffResult diff) => diff.Changes.Should().ContainSingle().Subject;

    #endregion

    #region Canonical form

    [Fact]
    public void Normalize_ShouldGiveEqualJsonAndFingerprint_ForEqualSchemasReadInAnotherOrder()
    {
        var shuffled = Orders();
        shuffled.Columns = [Col("note", "character varying(200)", true, 9), Col("total", "numeric(10,2)", false, 7, "0"), Col("id", "integer", false, 1, identity: "always"), Col("customer_id", "integer", false, 3)];
        shuffled.Triggers[0].Events = ["INSERT", "UPDATE", "INSERT"];

        var a = Db(Orders(), Customers());
        var b = Db(Customers(), shuffled);

        SchemaNormalizer.ToJson(b).Should().Be(SchemaNormalizer.ToJson(a));
        SchemaNormalizer.Fingerprint(b).Should().Be(SchemaNormalizer.Fingerprint(a)).And.StartWith("sha256:");
        b.Schemas[0].Tables.Select(t => t.Name).Should().Equal("customers", "orders");
        b.Schemas[0].Tables[1].Columns.Select(c => (c.Name, c.Position)).Should().Equal(("id", 1), ("customer_id", 2), ("total", 3), ("note", 4));
        b.Schemas[0].Tables[1].Triggers[0].Events.Should().Equal("INSERT", "UPDATE");
    }

    [Fact]
    public void Normalize_ShouldDropEmptySchemas_AndKeepKeyColumnOrder()
    {
        var table = Orders();
        table.PrimaryKey = new KeySchema { Name = "pk", Columns = ["total", "id"] };

        var snapshot = SchemaNormalizer.Normalize(new SchemaSnapshot { Schemas = [new SchemaNamespace { Name = "empty" }, new SchemaNamespace { Name = "public", Tables = [table] }] });

        snapshot.Schemas.Should().ContainSingle().Which.Name.Should().Be("public");
        snapshot.Schemas[0].Tables[0].PrimaryKey.Columns.Should().Equal("total", "id");
    }

    [Fact]
    public void Json_ShouldLeaveOutNullsAndEmptyLists()
    {
        var json = SchemaNormalizer.ToJson(Db(Customers()));

        json.Should().NotContain(":null").And.NotContain("\"triggers\"").And.NotContain("\"foreignKeys\"").And.Contain("\"primaryKey\"");
        SchemaNormalizer.FromJson(json).Schemas[0].Tables[0].Triggers.Should().BeEmpty();
    }

    [Fact]
    public void Fingerprint_ShouldIgnoreDefinitionTexts_ButNotTheirHashes()
    {
        var withText = Base();
        var withoutText = Base();
        withoutText.Schemas[0].Views[0].Definition = null;

        SchemaNormalizer.Fingerprint(withoutText).Should().Be(SchemaNormalizer.Fingerprint(withText));
        SchemaNormalizer.ToComparableJson(withText).Should().NotContain("SELECT *");
        SchemaNormalizer.ToJson(withText).Should().Contain("SELECT *");

        withoutText.Schemas[0].Views[0].DefinitionHash = SchemaNormalizer.HashDefinition("SELECT 1");
        SchemaNormalizer.Fingerprint(withoutText).Should().NotBe(SchemaNormalizer.Fingerprint(withText));
    }

    [Fact]
    public void Fingerprint_ShouldKeepCheckDefinitions_WhichAreTheConstraintItself()
        => SchemaNormalizer.ToComparableJson(Base()).Should().Contain("CHECK (total >= 0)");

    [Fact]
    public void HashDefinition_ShouldIgnoreIndentationAndLineEndings()
    {
        SchemaNormalizer.HashDefinition("SELECT a,\r\n       b\r\nFROM t  ").Should().Be(SchemaNormalizer.HashDefinition("SELECT a,\n b\nFROM t"));
        SchemaNormalizer.HashDefinition("SELECT a FROM t").Should().NotBe(SchemaNormalizer.HashDefinition("SELECT b FROM t")).And.HaveLength(32);
        SchemaNormalizer.HashDefinition("  ").Should().BeNull();
    }

    [Fact]
    public void Compress_ShouldRoundTrip()
    {
        var json = SchemaNormalizer.ToComparableJson(Base());

        SchemaNormalizer.Decompress(SchemaNormalizer.Compress(json)).Should().Be(json);
    }

    #endregion

    #region Filter and keys

    [Fact]
    public void Filter_ShouldApplySchemaAndTablePatterns()
    {
        var snapshot = new SchemaSnapshot
        {
            Schemas =
            [
                new SchemaNamespace { Name = "dbo", Tables = [new TableSchema { Name = "Orders" }, new TableSchema { Name = "tmp_load" }, new TableSchema { Name = "__EFMigrationsHistory" }], Views = [new ViewSchema { Name = "vOrders" }] },
                new SchemaNamespace { Name = "staging", Tables = [new TableSchema { Name = "Orders" }] },
                new SchemaNamespace { Name = "audit", Tables = [new TableSchema { Name = "Log" }] },
            ],
        };
        var statistics = new List<TableStatistics> { new() { Schema = "dbo", Table = "tmp_load" }, new() { Schema = "dbo", Table = "Orders" }, new() { Schema = "audit", Table = "Log" } };

        SchemaFilter.Create(["dbo", "stag*"], ["STAGING"], null, ["tmp_*", "dbo.__EF*"]).Apply(snapshot, statistics);

        snapshot.Schemas.Select(s => s.Name).Should().Equal("dbo");
        snapshot.Schemas[0].Tables.Select(t => t.Name).Should().Equal("Orders");
        snapshot.Schemas[0].Views.Should().ContainSingle();
        statistics.Should().ContainSingle().Which.Table.Should().Be("Orders");
    }

    [Fact]
    public void Filter_ShouldIncludeOnlyTheNamedTables()
    {
        var filter = SchemaFilter.Create(null, null, ["dbo.Ord?rs", "Invoice*"], null);

        filter.KeepsTable("dbo", "Orders").Should().BeTrue();
        filter.KeepsTable("sales", "Orders").Should().BeFalse();
        filter.KeepsTable("sales", "invoices").Should().BeTrue();
        filter.Describe.Should().Contain("it=dbo.Ord?rs,Invoice*");
        SchemaFilter.All.Describe.Should().BeEmpty();
    }

    [Fact]
    public void Keys_ShouldBeValidForTheStore_AndDependOnThePatterns()
    {
        SchemaSnapshotStore.NormalizeKey("  orders db (prod)!").Should().Be("orders-db--prod--");
        SchemaSnapshotStore.NormalizeKey("--x").Should().Be("x");
        SchemaSnapshotStore.NormalizeKey(new string('a', 300)).Should().HaveLength(200);

        var plain = SchemaSnapshotStore.DefaultKey("Orders", "SqlServer", "db1", "OrdersDb", "");
        plain.Should().Be("Orders/OrdersDb");
        SchemaSnapshotStore.DefaultKey(null, "PostgreSql", "db.local", "shop", "").Should().Be("PostgreSql-db.local/shop");
        SchemaSnapshotStore.DefaultKey("Orders", "SqlServer", "db1", "OrdersDb", "is=dbo;").Should().StartWith("Orders/OrdersDb@").And.NotBe(plain);
    }

    #endregion

    #region Comparison

    [Fact]
    public void Compare_ShouldReportNothing_ForTheFirstSnapshot()
    {
        var diff = SchemaDiff.Compare(null, Base());

        diff.Changed.Should().BeFalse();
        diff.Changes.Should().BeEmpty();
        diff.Summary.Kinds.Keys.Should().BeEquivalentTo(SchemaDiff.Kinds);
        diff.Summary.Kinds.Values.Should().OnlyContain(k => k.Added == 0 && k.Removed == 0 && k.Changed == 0);
    }

    [Fact]
    public void Compare_ShouldReportNothing_ForEqualSchemas()
        => SchemaDiff.Compare(Base(), Base()).Changed.Should().BeFalse();

    [Fact]
    public void Compare_ShouldListAnAddedTableOnce_WithoutItsColumns()
    {
        var diff = SchemaDiff.Compare(Db(Orders()), Base());

        var change = Single(diff);
        change.Should().BeEquivalentTo(new { Kind = "table", Object = "public.customers", Change = "added", Breaking = (bool?)null });
        diff.Summary.Kinds["table"].Added.Should().Be(1);
        diff.Summary.Added.Should().Be(1);
    }

    [Fact]
    public void Compare_ShouldMarkARemovedTableBreaking_WithoutListingItsChildren()
    {
        var diff = SchemaDiff.Compare(Base(), Db(Customers()));

        var change = Single(diff);
        change.Should().BeEquivalentTo(new { Kind = "table", Object = "public.orders", Change = "removed", Breaking = (bool?)true });
        diff.Summary.Breaking.Should().Be(1);
    }

    [Fact]
    public void Compare_ShouldReportARenameAsRemovedAndAdded()
    {
        var diff = SchemaDiff.Compare(Base(), With(t => t.Columns[3].Name = "remark"));

        diff.Changes.Select(c => (c.Kind, c.Object, c.Change)).Should().BeEquivalentTo([("column", "public.orders.note", "removed"), ("column", "public.orders.remark", "added")]);
        diff.Changes.Single(c => c.Change == "removed").Breaking.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, null, false)]
    [InlineData(false, "0", false)]
    [InlineData(false, null, true)]
    public void Compare_ShouldMarkAnAddedColumnBreaking_OnlyWhenItIsRequiredWithoutAValue(bool nullable, string @default, bool breaking)
    {
        var diff = SchemaDiff.Compare(Base(), With(t => t.Columns.Add(Col("status", "text", nullable, 5, @default))));

        var change = Single(diff);
        change.Change.Should().Be("added");
        (change.Breaking == true).Should().Be(breaking);
    }

    [Fact]
    public void Compare_ShouldMarkARemovedColumnBreaking()
        => Single(SchemaDiff.Compare(Base(), With(t => t.Columns.RemoveAt(3)))).Should().BeEquivalentTo(new { Kind = "column", Object = "public.orders.note", Change = "removed", Breaking = (bool?)true });

    [Theory]
    [InlineData("character varying(200)", "character varying(500)", false)]
    [InlineData("character varying(200)", "text", false)]
    [InlineData("character varying(200)", "character varying(20)", true)]
    [InlineData("character varying(200)", "integer", true)]
    public void Compare_ShouldMarkANarrowerTypeBreaking(string before, string after, bool breaking)
    {
        var diff = SchemaDiff.Compare(Base(), With(t => t.Columns[3].Type = after));

        var change = Single(diff);
        change.Details.Should().ContainSingle().Which.Should().BeEquivalentTo(new SchemaChangeDetail { Property = "type", Before = before, After = after });
        (change.Breaking == true).Should().Be(breaking);
        diff.Summary.Breaking.Should().Be(breaking ? 1 : 0);
    }

    [Fact]
    public void Compare_ShouldMarkNullableToNotNullBreaking_ButNotTheOtherWay()
    {
        Single(SchemaDiff.Compare(Base(), With(t => t.Columns[3].Nullable = false))).Breaking.Should().BeTrue();

        var relaxed = Single(SchemaDiff.Compare(Base(), With(t => t.Columns[2].Nullable = true)));
        relaxed.Breaking.Should().BeNull();
        relaxed.Details.Should().ContainSingle().Which.Should().BeEquivalentTo(new SchemaChangeDetail { Property = "nullable", Before = false, After = true });
    }

    [Fact]
    public void Compare_ShouldReportDefaultIdentityAndCollationChanges()
    {
        var change = Single(SchemaDiff.Compare(Base(), With(t =>
        {
            t.Columns[2].Default = "1";
            t.Columns[2].Collation = "C";
        })));

        change.Details.Select(d => (d.Property, d.Before, d.After)).Should().Equal(("collation", null, "C"), ("default", "0", "1"));
        change.Breaking.Should().BeNull();
    }

    [Fact]
    public void Compare_ShouldNotMoveColumnsAfterOneAddedInTheMiddle()
    {
        var diff = SchemaDiff.Compare(Base(), With(t => t.Columns.Insert(1, Col("created_at", "timestamp with time zone", true, 2))));

        Single(diff).Should().BeEquivalentTo(new { Object = "public.orders.created_at", Change = "added" });
    }

    [Fact]
    public void Compare_ShouldReportColumnsWhoseOrderChanged()
    {
        var diff = SchemaDiff.Compare(Base(), With(t => (t.Columns[2].Position, t.Columns[3].Position) = (4, 3)));

        diff.Changes.Should().HaveCount(2).And.OnlyContain(c => c.Kind == "column" && c.Change == "changed" && c.Details.Single().Property == "position");
        diff.Changes.Single(c => c.Object == "public.orders.note").Details[0].Should().BeEquivalentTo(new SchemaChangeDetail { Property = "position", Before = 4, After = 3 });
    }

    [Fact]
    public void Compare_ShouldReportKeyIndexAndConstraintChanges()
    {
        var diff = SchemaDiff.Compare(Base(), With(t =>
        {
            t.PrimaryKey.Columns = ["id", "customer_id"];
            t.Indexes[0].Columns = ["total DESC"];
            t.Indexes[0].Include = ["note"];
            t.ForeignKeys[0].OnDelete = "CASCADE";
            t.UniqueConstraints[0].Columns = ["note", "customer_id"];
            t.CheckConstraints[0].Definition = "CHECK (total > 0)";
        }));

        diff.Changes.Select(c => (c.Kind, c.Change)).Should().BeEquivalentTo([("primaryKey", "changed"), ("index", "changed"), ("foreignKey", "changed"), ("uniqueConstraint", "changed"), ("checkConstraint", "changed")]);
        diff.Changes.Single(c => c.Kind == "index").Details.Select(d => d.Property).Should().Equal("columns", "include");
        diff.Changes.Single(c => c.Kind == "foreignKey").Details.Single().Should().BeEquivalentTo(new SchemaChangeDetail { Property = "onDelete", Before = "NO ACTION", After = "CASCADE" });
        diff.Changes.Single(c => c.Kind == "primaryKey").Details.Single().After.Should().Be("id, customer_id");
        diff.Summary.Breaking.Should().Be(0);
    }

    [Fact]
    public void Compare_ShouldReportAddedAndRemovedIndexes()
    {
        var diff = SchemaDiff.Compare(Base(), With(t => t.Indexes = [new IndexSchema { Name = "ix_orders_customer", Columns = ["customer_id"], Unique = false, Type = "btree" }]));

        diff.Changes.Select(c => (c.Object, c.Change)).Should().BeEquivalentTo([("public.orders.ix_orders_customer", "added"), ("public.orders.ix_orders_total", "removed")]);
        diff.Summary.Kinds["index"].Should().BeEquivalentTo(new SchemaKindSummary { Added = 1, Removed = 1 });
        diff.Summary.Breaking.Should().Be(0);
    }

    [Fact]
    public void Compare_ShouldReportDefinitionChangesOfViewsRoutinesAndTriggers()
    {
        var diff = SchemaDiff.Compare(Base(), With(t => t.Triggers[0].DefinitionHash = SchemaNormalizer.HashDefinition("EXECUTE FUNCTION audit_v2()"), s =>
        {
            s.Views[0].DefinitionHash = SchemaNormalizer.HashDefinition("SELECT * FROM orders WHERE total > 500");
            s.Routines[0].DefinitionHash = SchemaNormalizer.HashDefinition("SELECT a + b + 0");
        }));

        diff.Changes.Select(c => (c.Kind, c.Change, c.Details.Single().Property)).Should().BeEquivalentTo([("trigger", "changed", "definitionHash"), ("view", "changed", "definitionHash"), ("function", "changed", "definitionHash")]);
        diff.Summary.Breaking.Should().Be(0);
    }

    [Fact]
    public void Compare_ShouldReportADisabledTrigger()
        => Single(SchemaDiff.Compare(Base(), With(t => t.Triggers[0].Enabled = false))).Details.Single().Should().BeEquivalentTo(new SchemaChangeDetail { Property = "enabled", Before = true, After = false });

    [Fact]
    public void Compare_ShouldMarkRemovedViewsAndRoutinesBreaking_ButNotSequences()
    {
        var diff = SchemaDiff.Compare(Base(), With(null, s =>
        {
            s.Views.Clear();
            s.Routines.Clear();
            s.Sequences.Clear();
        }));

        diff.Changes.Select(c => (c.Kind, c.Breaking)).Should().BeEquivalentTo([("view", (bool?)true), ("function", (bool?)true), ("sequence", (bool?)null)]);
        diff.Summary.Breaking.Should().Be(2);
        diff.Changes.Select(c => c.Kind).Should().Equal("view", "function", "sequence");
    }

    [Fact]
    public void Compare_ShouldReportSequenceChanges()
        => Single(SchemaDiff.Compare(Base(), With(null, s => s.Sequences[0].Increment = "10"))).Should().BeEquivalentTo(new { Kind = "sequence", Object = "public.invoice_no", Change = "changed" });

    [Fact]
    public void Compare_ShouldListBreakingChangesFirst_AndCapTheList()
    {
        var tables = Enumerable.Range(0, 600).Select(i => new TableSchema { Name = $"t{i:000}", Columns = [Col("id", "integer", false, 1)] }).ToArray();
        var before = Db([Orders(), .. tables], null);
        var after = Db(Customers());

        var diff = SchemaDiff.Compare(before, after, maxChanges: 500);

        diff.Truncated.Should().BeTrue();
        diff.Changes.Should().HaveCount(500);
        diff.Summary.Removed.Should().Be(601);
        diff.Summary.Added.Should().Be(1);
        diff.Summary.Breaking.Should().Be(601);
        diff.Changes.Should().OnlyContain(c => c.Breaking == true);

        var all = SchemaDiff.Compare(before, after, maxChanges: 1000);
        all.Truncated.Should().BeFalse();
        all.Changes.Last().Should().BeEquivalentTo(new { Object = "public.customers", Change = "added" });
    }

    [Fact]
    public void Compare_ShouldSkipWhatASnapshotCouldNotRead()
    {
        var current = With(t =>
        {
            t.Triggers.Clear();
            t.Columns[2].Default = null;
        });
        current.Unread = ["column.default", "trigger"];

        var diff = SchemaDiff.Compare(Base(), current);

        diff.Changed.Should().BeFalse();
        diff.NotCompared.Should().Equal("column.default", "trigger");
    }

    #endregion

    #region Types

    [Theory]
    [InlineData("int", "bigint", false)]
    [InlineData("bigint", "int", true)]
    [InlineData("int(11)", "int(10)", false)]
    [InlineData("int unsigned", "int", true)]
    [InlineData("int unsigned", "bigint", false)]
    [InlineData("int", "int unsigned", true)]
    [InlineData("smallint", "numeric(10,0)", false)]
    [InlineData("int", "decimal(5,0)", true)]
    [InlineData("numeric(10,2)", "numeric(12,2)", false)]
    [InlineData("numeric(10,2)", "numeric(10,3)", true)]
    [InlineData("decimal(18,2)", "decimal(18,1)", true)]
    [InlineData("numeric(10,2)", "numeric", false)]
    [InlineData("real", "double precision", false)]
    [InlineData("float(53)", "real", true)]
    [InlineData("nvarchar(50)", "nvarchar(max)", false)]
    [InlineData("nvarchar(max)", "nvarchar(4000)", true)]
    [InlineData("nvarchar(50)", "varchar(50)", true)]
    [InlineData("varchar(50)", "nvarchar(50)", false)]
    [InlineData("char(10)", "varchar(10)", false)]
    [InlineData("text", "varchar(255)", true)]
    [InlineData("varchar(255)", "longtext", false)]
    [InlineData("datetime2(7)", "datetime2(3)", true)]
    [InlineData("timestamp(3) without time zone", "timestamp(6) without time zone", false)]
    [InlineData("enum('a','b')", "enum('a','b','c')", false)]
    [InlineData("enum('a','b')", "enum('a')", true)]
    [InlineData("date", "timestamp without time zone", true)]
    [InlineData("uuid", "uuid", false)]
    public void IsNarrowing_ShouldKnowTheCommonWidenings(string before, string after, bool narrowing)
        => SchemaTypes.IsNarrowing(before, after).Should().Be(narrowing);

    [Theory]
    [InlineData("nvarchar", 100, 0, 0, "nvarchar(50)")]
    [InlineData("varchar", -1, 0, 0, "varchar(max)")]
    [InlineData("decimal", 9, 18, 2, "decimal(18,2)")]
    [InlineData("datetime2", 8, 27, 7, "datetime2(7)")]
    [InlineData("int", 4, 10, 0, "int")]
    public void SqlServerType_ShouldWriteLengthPrecisionAndScale(string name, long maxLength, long precision, long scale, string expected)
        => SchemaReader.SqlServerType(name, maxLength, precision, scale).Should().Be(expected);

    [Fact]
    public void PostgreSqlTriggerType_ShouldReadTheTimingAndEventBits()
    {
        var (timing, events) = SchemaReader.PostgreSqlTriggerType(1 | 2 | 4 | 16);
        timing.Should().Be("BEFORE EACH ROW");
        events.Should().Equal("INSERT", "UPDATE");
        SchemaReader.PostgreSqlTriggerType(8 | 32).Timing.Should().Be("AFTER EACH STATEMENT");
        SchemaReader.PostgreSqlTriggerType(64 | 1 | 4).Timing.Should().Be("INSTEAD OF EACH ROW");
    }

    #endregion

    #region Reading

    private sealed class MissingObjectException(string message) : DbException(message);

    private static SchemaRow Row(params (string Name, object Value)[] values) => new(values.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase));

    [Fact]
    public async Task Reader_ShouldLeaveOutAPartTheDatabaseDoesNotHave_AndMarkItUnread()
    {
        SchemaQuery query = (sql, _) =>
        {
            if (sql.Contains("DB_NAME()"))
                return Task.FromResult(new List<SchemaRow> { Row(("database_name", "Shop")) });

            if (sql.Contains("sys.default_constraints"))
                throw new MissingObjectException("Invalid object name 'sys.default_constraints'.");

            if (sql.Contains("FROM sys.tables t") && sql.Contains("sys.columns c ON c.object_id = t.object_id"))
                return Task.FromResult(new List<SchemaRow>
                {
                    Row(("schema_name", "dbo"), ("table_name", "Orders"), ("column_name", "Total"), ("position", 2), ("type_name", "decimal"), ("max_length", (short)9), ("precision", (byte)18), ("scale", (byte)2), ("is_nullable", false)),
                    Row(("schema_name", "dbo"), ("table_name", "Orders"), ("column_name", "Id"), ("position", 1), ("type_name", "int"), ("max_length", (short)4), ("precision", (byte)10), ("scale", (byte)0), ("is_nullable", false), ("is_identity", true)),
                });

            if (sql.Contains("sys.triggers"))
                throw new MissingObjectException("Invalid object name 'sys.triggers'.");

            return Task.FromResult(new List<SchemaRow>());
        };

        var read = await SchemaReader.ReadAsync(SqlProviderType.SqlServer, query, new SchemaReadOptions(), CancellationToken.None);

        read.Snapshot.Database.Should().Be("Shop");
        read.Snapshot.Schemas.Single().Tables.Single().Columns.Select(c => (c.Name, c.Type, c.Identity)).Should().Equal(("Id", "int", "identity(1,1)"), ("Total", "decimal(18,2)", null));
        read.Snapshot.Unread.Should().Equal("column.default", "column.generated", "column.identity", "trigger");
        read.Warnings.Should().HaveCount(2).And.Contain(w => w.StartsWith("Triggers were not read"));
        read.Statistics.Should().BeNull();
    }

    [Fact]
    public async Task Reader_ShouldFail_WhenATimeoutHitsAnOptionalPart()
    {
        SchemaQuery query = (sql, _) => sql.Contains("sys.views")
            ? throw new MissingObjectException("Execution Timeout Expired.")
            : Task.FromResult(new List<SchemaRow>());

        var act = () => SchemaReader.ReadAsync(SqlProviderType.SqlServer, query, new SchemaReadOptions(), CancellationToken.None);

        await act.Should().ThrowAsync<DbException>();
    }

    #endregion

    #region Storage and CompareTo

    private sealed class MemoryKv : IJobKv
    {
        public Dictionary<string, JobKvEntry> Entries { get; } = [];

        public Exception Failure { get; set; }

        public Task<T> GetAsync<T>(string key, string @namespace = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<JobKvEntry> GetEntryAsync(string key, string @namespace = null, CancellationToken cancellationToken = default)
            => Failure != null ? throw Failure : Task.FromResult(Entries.GetValueOrDefault($"{@namespace}|{key}"));

        public Task<JobKvEntry> SetAsync<T>(string key, T value, TimeSpan? ttl = null, long? expectedVersion = null, string @namespace = null, CancellationToken cancellationToken = default)
        {
            var current = Entries.GetValueOrDefault($"{@namespace}|{key}");

            if (expectedVersion is { } expected && (current?.Version ?? 0) != expected)
                throw new KvVersionConflictException("changed", current);

            var entry = new JobKvEntry(@namespace, key, JsonSerializer.SerializeToNode(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)), (current?.Version ?? 0) + 1, null);
            Entries[$"{@namespace}|{key}"] = entry;

            return Task.FromResult(entry);
        }

        public Task<decimal> IncrementAsync(string key, decimal by = 1, TimeSpan? ttl = null, string @namespace = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> DeleteAsync(string key, long? expectedVersion = null, string @namespace = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static IJobContext Context(IJobKv kv, bool files = false)
    {
        var fileStore = new Mock<IJobFiles>();
        fileStore.SetupGet(f => f.IsAvailable).Returns(files);

        var context = new Mock<IJobContext>();
        context.SetupGet(c => c.Kv).Returns(kv);
        context.SetupGet(c => c.Files).Returns(fileStore.Object);
        context.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);

        return context.Object;
    }

    [Fact]
    public async Task Store_ShouldKeepTheSnapshotInTheProjectKv_AndReadItBack()
    {
        var kv = new MemoryKv();
        var context = Context(kv);
        var snapshot = Base();
        var warnings = new List<string>();
        var takenAt = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);

        (await SchemaSnapshotStore.LoadAsync(context, "orders/shop", warnings)).Should().BeNull();

        (await SchemaSnapshotStore.SaveAsync(context, "orders/shop", snapshot, SchemaNormalizer.Fingerprint(snapshot), takenAt, 0, warnings)).Should().Be("kv");

        kv.Entries.Keys.Should().Equal($"{SchemaSnapshotStore.Namespace}|orders/shop");

        var loaded = await SchemaSnapshotStore.LoadAsync(context, "orders/shop", warnings);

        loaded.Version.Should().Be(1);
        loaded.Stored.TakenAt.Should().Be(takenAt);
        loaded.Stored.Fingerprint.Should().Be(SchemaNormalizer.Fingerprint(snapshot));
        SchemaNormalizer.Fingerprint(loaded.Snapshot).Should().Be(SchemaNormalizer.Fingerprint(snapshot));
        SchemaDiff.Compare(loaded.Snapshot, snapshot).Changed.Should().BeFalse();
        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Store_ShouldKeepTheOtherRunsSnapshot_WhenTwoRunsSaveAtOnce()
    {
        var kv = new MemoryKv();
        var context = Context(kv);
        var warnings = new List<string>();

        await SchemaSnapshotStore.SaveAsync(context, "k", Base(), "a", DateTime.UtcNow, 0, warnings);

        (await SchemaSnapshotStore.SaveAsync(context, "k", Base(), "b", DateTime.UtcNow, 0, warnings)).Should().BeNull();

        warnings.Should().ContainSingle().Which.Should().Contain("Another run");
        kv.Entries.Single().Value.Value["fingerprint"]!.GetValue<string>().Should().Be("a");
    }

    [Fact]
    public async Task Store_ShouldRefuseASnapshotTooLargeForTheKv_WithoutFiles()
    {
        var table = new TableSchema { Name = "wide", Columns = [.. Enumerable.Range(1, 12000).Select(i => Col(Guid.NewGuid().ToString("N"), "text", true, i))] };
        var snapshot = Db(table);

        var act = () => SchemaSnapshotStore.SaveAsync(Context(new MemoryKv()), "k", snapshot, "f", DateTime.UtcNow, 0, []);

        await act.Should().ThrowAsync<PermanentJobException>().WithMessage("*more than the key/value store holds*");
    }

    [Fact]
    public async Task Store_ShouldFailWithoutRetries_WhenTheWorkerHasNoKvAccess()
    {
        var kv = new MemoryKv { Failure = new FulowKvException("The key/value store needs the API.") };

        var act = () => SchemaSnapshotStore.LoadAsync(Context(kv), "k", []);

        await act.Should().ThrowAsync<PermanentJobException>().WithMessage("*Worker:Kv:ApiBaseUrl*");
    }

    [Fact]
    public async Task Store_ShouldLetAnUnreachableApiBeRetried()
    {
        var kv = new MemoryKv { Failure = new FulowKvException("The API could not be reached.", inner: new HttpRequestException("refused")) };

        var act = () => SchemaSnapshotStore.LoadAsync(Context(kv), "k", []);

        await act.Should().ThrowAsync<FulowKvException>();
    }

    [Fact]
    public async Task Store_ShouldIgnoreASnapshotOfAnotherFormatVersion()
    {
        var kv = new MemoryKv();
        await kv.SetAsync("k", new StoredSchemaSnapshot { FormatVersion = 99, Data = "x" }, @namespace: SchemaSnapshotStore.Namespace);
        var warnings = new List<string>();

        var loaded = await SchemaSnapshotStore.LoadAsync(Context(kv), "k", warnings);

        loaded.Snapshot.Should().BeNull();
        loaded.Version.Should().Be(1);
        warnings.Should().ContainSingle().Which.Should().Contain("format version 99");
    }

    [Fact]
    public void CompareTo_ShouldTakeAJobResult_ASnapshot_OrEitherAsText()
    {
        var snapshot = Base();
        var result = new SchemaSnapshotResult { TakenAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), Snapshot = snapshot, Changes = [], Summary = new SchemaDiffSummary() };
        var fingerprint = SchemaNormalizer.Fingerprint(snapshot);

        var fromResult = SchemaSnapshotStore.ReadCompareTo(JsonDocument.Parse(result.ToJson()).RootElement);
        SchemaNormalizer.Fingerprint(fromResult.Snapshot).Should().Be(fingerprint);
        fromResult.TakenAt.Should().Be(result.TakenAt);

        SchemaNormalizer.Fingerprint(SchemaSnapshotStore.ReadCompareTo(JsonDocument.Parse(SchemaNormalizer.ToJson(snapshot)).RootElement).Snapshot).Should().Be(fingerprint);

        var asText = JsonSerializer.SerializeToElement(SchemaNormalizer.ToJson(snapshot));
        SchemaNormalizer.Fingerprint(SchemaSnapshotStore.ReadCompareTo(asText).Snapshot).Should().Be(fingerprint);

        var stored = JsonSerializer.SerializeToElement(SchemaSnapshotStore.Pack(snapshot, fingerprint, DateTime.UtcNow), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        SchemaNormalizer.Fingerprint(SchemaSnapshotStore.ReadCompareTo(stored).Snapshot).Should().Be(fingerprint);

        SchemaSnapshotStore.ReadCompareTo(null).Snapshot.Should().BeNull();
        FluentActions.Invoking(() => SchemaSnapshotStore.ReadCompareTo(JsonDocument.Parse("""{"changed":true}""").RootElement)).Should().Throw<PermanentJobException>().WithMessage("*holds no snapshot*");
        FluentActions.Invoking(() => SchemaSnapshotStore.ReadCompareTo(JsonSerializer.SerializeToElement("not json"))).Should().Throw<PermanentJobException>();
    }

    [Fact]
    public void Result_ShouldKeepItsListsForExpressions_AndCountObjects()
    {
        var snapshot = Base();
        var diff = SchemaDiff.Compare(snapshot, snapshot);
        var result = new SchemaSnapshotResult { Summary = diff.Summary, Changes = diff.Changes, Counts = SchemaSnapshotResult.CountObjects(snapshot) };

        var json = JsonNode.Parse(result.ToJson())!;

        json["changes"]!.AsArray().Should().BeEmpty();
        json["changed"]!.GetValue<bool>().Should().BeFalse();
        json["summary"]!["kinds"]!["table"]!["removed"]!.GetValue<int>().Should().Be(0);
        json["counts"]!["table"]!.GetValue<int>().Should().Be(2);
        json["counts"]!["column"]!.GetValue<int>().Should().Be(6);
        json["counts"]!["schema"]!.GetValue<int>().Should().Be(1);
        json["warnings"].Should().BeNull();
    }

    [Fact]
    public void Statistics_ShouldSumAndListTheLargestTablesFirst()
    {
        var summary = SchemaSnapshotResult.Summarize([
            new TableStatistics { Schema = "s", Table = "small", Rows = 10, SizeBytes = 8192 },
            new TableStatistics { Schema = "s", Table = "big", Rows = 1000, SizeBytes = 81920 },
            new TableStatistics { Schema = "s", Table = "unknown" },
        ]);

        summary.TableCount.Should().Be(3);
        summary.TotalRows.Should().Be(1010);
        summary.TotalSizeBytes.Should().Be(90112);
        summary.Tables.Select(t => t.Table).Should().Equal("big", "small", "unknown");
        SchemaSnapshotResult.Summarize(null).Should().BeNull();
    }

    #endregion
}
