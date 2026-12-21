using Fulow.Application.Features.Workflows.WorkflowTriggers.Events;
using Fulow.Domain;
using Microsoft.Data.SqlClient;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Fulow.Infrastructure.Services.Triggers.Sources;

/// <summary>
/// Reads the changes of the tables of a <see cref="DatabaseTriggerConfig"/> from SQL Server change data capture and hands
/// them out as messages, in the shape the PostgreSQL trigger gives.
/// </summary>
/// <remarks>
/// <para>Change data capture must be on for the database and the tables (<c>sys.sp_cdc_enable_db</c>,
/// <c>sys.sp_cdc_enable_table</c>); the trigger turns nothing on. Each table is read through its newest capture
/// instance with <c>cdc.fn_cdc_get_all_changes_*</c>, every <see cref="DatabaseTriggerConfig.PollSeconds"/> seconds.</para>
/// <para>A read takes the changes up to the database's highest LSN at that moment, a window. The next window starts once
/// every change of this one was acknowledged, and the position (the trigger's watermark) is the end of the last window
/// whose changes were all acknowledged, so a restart goes on after it. A trigger without a watermark starts at the
/// current highest LSN: changes from then on. A watermark older than what change data capture still keeps (its cleanup
/// job removes old changes) goes on from the oldest change that is left.</para>
/// <para>Ids are <c>startLsn:seqval:operation</c>, so a window read again after a restart starts no second run.</para>
/// </remarks>
internal sealed class SqlServerChangeConsumer : IQueueTriggerConsumer
{
    private readonly DatabaseTriggerConfig _config;
    private readonly string _connectionString;
    private readonly Queue<QueueMessage> _ready = new();
    private readonly Queue<QueueMessage> _givenBack = new();
    private readonly Lock _lock = new();

    private List<(string Table, string Schema, string Name, string Instance)> _instances;
    private byte[] _from;
    private byte[] _windowEnd;
    private int _outstanding;
    private DateTime _lastPoll = DateTime.MinValue;
    private string _position;

    private const string _allUpdateOld = "all update old";

    private SqlServerChangeConsumer(DatabaseTriggerConfig config, string connectionString, string watermark)
    {
        _config = config;
        _connectionString = connectionString;

        if (TryParseLsn(watermark, out var lsn))
        {
            _position = watermark;
            _from = Increment(lsn);
        }
    }

    /// <inheritdoc/>
    public string Position => _position;

    /// <summary>
    /// Checks that the database can be reached and has change data capture on. Nothing is read yet.
    /// </summary>
    /// <exception cref="EventTriggerException">It cannot, or change data capture is off.</exception>
    public static async Task<SqlServerChangeConsumer> CreateAsync(WorkflowTrigger trigger, DatabaseTriggerConfig config, string connectionString, bool allowPrivate, CancellationToken cancellationToken)
    {
        var builder = await CheckConnectionStringAsync(connectionString, allowPrivate, cancellationToken);

        await using (var connection = new SqlConnection(builder.ConnectionString))
        {
            await OpenAsync(connection, cancellationToken);
            await CheckCdcEnabledAsync(connection, cancellationToken);
        }

        return new SqlServerChangeConsumer(config, builder.ConnectionString, trigger.Watermark);
    }

    /// <summary>
    /// The connection string with Fulow's application name, once its host was checked.
    /// </summary>
    public static async Task<SqlConnectionStringBuilder> CheckConnectionStringAsync(string connectionString, bool allowPrivate, CancellationToken cancellationToken)
    {
        SqlConnectionStringBuilder builder;

        try
        {
            builder = new SqlConnectionStringBuilder(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
        {
            throw new EventTriggerException("The connection secret of a SQL Server trigger must be a SQL Server connection string (Server=…;Database=…;User Id=…;Password=…).");
        }

        var host = HostOfDataSource(builder.DataSource);

        if (string.IsNullOrWhiteSpace(host))
            throw new EventTriggerException("The connection string names no server.");

        await TriggerNetwork.CheckAsync([host], allowPrivate, cancellationToken);

        builder.ApplicationName = "fulow-trigger";
        builder.ConnectTimeout = Math.Clamp(builder.ConnectTimeout, 5, 30);
        builder.Pooling = false;

        return builder;
    }

    /// <summary>
    /// The host of a SQL Server data source: <c>tcp:host,1433</c>, <c>host\instance</c> and <c>host,port</c> give host.
    /// </summary>
    public static string HostOfDataSource(string dataSource)
    {
        var text = dataSource?.Trim();

        if (string.IsNullOrEmpty(text))
            return null;

        var colon = text.IndexOf(':');

        if (colon > 0 && text[..colon].ToLowerInvariant() is "tcp" or "np" or "lpc" or "admin")
            text = text[(colon + 1)..];

        var end = text.IndexOfAny([',', '\\']);

        return (end < 0 ? text : text[..end]).Trim();
    }

    private static async Task OpenAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await connection.OpenAsync(cancellationToken);
        }
        catch (SqlException ex)
        {
            throw new EventTriggerException(ex.Number == 18456 ? "SQL Server refused the login." : $"SQL Server cannot be reached: {ex.Message}");
        }
    }

    /// <summary>
    /// What to run when change data capture is off for the database.
    /// </summary>
    public const string CdcOffMessage = "Change data capture is off for this database. A sysadmin turns it on with EXEC sys.sp_cdc_enable_db, then for each table "
                                        + "EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'orders', @role_name = NULL; SQL Server Agent must run "
                                        + "(on Azure SQL Database the scheduler does it).";

    private static async Task CheckCdcEnabledAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT is_cdc_enabled FROM sys.databases WHERE name = DB_NAME()", connection);

        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
            throw new EventTriggerException(CdcOffMessage);
    }

    /// <summary>
    /// The newest capture instance of every table; fails naming the tables without one.
    /// </summary>
    private async Task<List<(string Table, string Schema, string Name, string Instance)>> ReadInstancesAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var instances = new List<(string, string, string, string)>();
        var missing = new List<string>();

        foreach (var table in _config.Tables)
        {
            var (schema, name) = DatabaseTriggerConfig.SplitTable(table, "dbo");

            await using var find = new SqlCommand("""
                SELECT TOP 1 ct.capture_instance
                FROM cdc.change_tables ct
                WHERE ct.source_object_id = OBJECT_ID(@table)
                ORDER BY ct.create_date DESC
                """, connection);
            find.Parameters.AddWithValue("@table", $"{Bracket(schema)}.{Bracket(name)}");

            if (await find.ExecuteScalarAsync(cancellationToken) is string instance)
                instances.Add((table, schema, name, instance));
            else
                missing.Add(table);
        }

        if (missing.Count > 0)
            throw new EventTriggerException($"Change data capture is not on for {string.Join(", ", missing)} (or the table does not exist). "
                                            + "Turn it on with EXEC sys.sp_cdc_enable_table @source_schema = N'<schema>', @source_name = N'<table>', @role_name = NULL.");

        return instances;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<QueueMessage>> ReceiveAsync(int max, TimeSpan wait, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_givenBack.Count > 0 || _ready.Count > 0)
                return Take(max);

            // A window is done once every change of it was acknowledged: the position moves to its end.
            if (_windowEnd != null && _outstanding == 0)
                CloseWindow();
        }

        var due = _lastPoll + TimeSpan.FromSeconds(_config.PollSeconds) - DateTime.UtcNow;

        // Changes still out, or not yet time to read again.
        if (Volatile.Read(ref _outstanding) > 0 || _windowEnd != null || due > TimeSpan.Zero)
        {
            var pause = due > TimeSpan.Zero && due < wait ? due : wait;
            await Task.Delay(pause < TimeSpan.FromSeconds(1) ? pause : TimeSpan.FromSeconds(1), cancellationToken);
            return [];
        }

        _lastPoll = DateTime.UtcNow;

        await PollAsync(cancellationToken);

        lock (_lock)
            return Take(max);
    }

    private List<QueueMessage> Take(int max)
    {
        var taken = new List<QueueMessage>();

        while (taken.Count < max && (_givenBack.Count > 0 || _ready.Count > 0))
            taken.Add(_givenBack.Count > 0 ? _givenBack.Dequeue() : _ready.Dequeue());

        _outstanding += taken.Count;

        return taken;
    }

    private void CloseWindow()
    {
        _position = FormatLsn(_windowEnd);
        _from = Increment(_windowEnd);
        _windowEnd = null;
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await OpenAsync(connection, cancellationToken);

        try
        {
            _instances ??= await ReadInstancesAsync(connection, cancellationToken);

            await using var maxLsn = new SqlCommand("SELECT sys.fn_cdc_get_max_lsn()", connection);
            var to = await maxLsn.ExecuteScalarAsync(cancellationToken) as byte[];

            // The capture job has not written anything yet.
            if (to == null)
                return;

            // The first start: changes from now on.
            if (_from == null)
            {
                _position = FormatLsn(to);
                _from = Increment(to);
                return;
            }

            if (Compare(_from, to) > 0)
                return;

            var changes = new List<(byte[] Lsn, byte[] Seq, int Operation, JsonObject Row, DateTime? Time, string Schema, string Name)>();

            foreach (var (_, schema, name, instance) in _instances)
                await ReadChangesAsync(connection, instance, schema, name, to, changes, cancellationToken);

            var messages = Build(changes);

            lock (_lock)
            {
                foreach (var message in messages)
                    _ready.Enqueue(message);

                _windowEnd = to;

                if (_ready.Count == 0 && _outstanding == 0)
                    CloseWindow();
            }
        }
        catch (SqlException ex)
        {
            throw new EventTriggerException(ex.Number == 229 || ex.Number == 297
                ? $"The database user may not read the change tables: {ex.Message} Give it SELECT on the cdc schema, or the gating role named when the table's capture was turned on."
                : $"The changes could not be read: {ex.Message}");
        }
    }

    private async Task ReadChangesAsync(SqlConnection connection, string instance, string schema, string name, byte[] to,
                                        List<(byte[] Lsn, byte[] Seq, int Operation, JsonObject Row, DateTime? Time, string Schema, string Name)> changes,
                                        CancellationToken cancellationToken)
    {
        // The commit time is the server's local time; it is moved to UTC by the server's own offset.
        // Changes older than what the capture instance keeps are gone; go on from its oldest one.
        await using var minLsn = new SqlCommand("SELECT sys.fn_cdc_get_min_lsn(@instance)", connection);
        minLsn.Parameters.AddWithValue("@instance", instance);
        var from = _from;

        if (await minLsn.ExecuteScalarAsync(cancellationToken) is byte[] min && Compare(min, from) > 0)
            from = min;

        if (Compare(from, to) > 0)
            return;

        await using var read = new SqlCommand($"""
            SELECT DATEADD(minute, DATEDIFF(minute, SYSDATETIME(), SYSUTCDATETIME()), sys.fn_cdc_map_lsn_to_time(c.__$start_lsn)) AS [__$fulow_time], c.*
            FROM cdc.{Bracket($"fn_cdc_get_all_changes_{instance}")}(@from, @to, @filter) AS c
            ORDER BY c.__$start_lsn, c.__$seqval, c.__$operation
            """, connection);
        read.Parameters.Add("@from", System.Data.SqlDbType.Binary, 10).Value = from;
        read.Parameters.Add("@to", System.Data.SqlDbType.Binary, 10).Value = to;
        read.Parameters.AddWithValue("@filter", _allUpdateOld);

        await using var reader = await read.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new JsonObject();

            for (var i = 0; i < reader.FieldCount; i++)
            {
                var column = reader.GetName(i);

                if (!column.StartsWith("__$", StringComparison.Ordinal))
                    row[column] = Convert(reader.IsDBNull(i) ? null : reader.GetValue(i));
            }

            changes.Add(((byte[])reader["__$start_lsn"], (byte[])reader["__$seqval"], System.Convert.ToInt32(reader["__$operation"], CultureInfo.InvariantCulture), row,
                         reader["__$fulow_time"] is DateTime time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : null, schema, name));
        }
    }

    /// <summary>
    /// The messages of the changes of a window, in commit order. An update's before (3) and after (4) rows become one
    /// change with its old row.
    /// </summary>
    private List<QueueMessage> Build(List<(byte[] Lsn, byte[] Seq, int Operation, JsonObject Row, DateTime? Time, string Schema, string Name)> changes)
    {
        var operations = new HashSet<string>(_config.EffectiveOperations);
        var messages = new List<QueueMessage>();
        var ordered = changes.OrderBy(c => c.Lsn, LsnComparer.Instance).ThenBy(c => c.Seq, LsnComparer.Instance).ThenBy(c => c.Operation).ToList();

        for (var i = 0; i < ordered.Count; i++)
        {
            var change = ordered[i];
            JsonObject oldRow = null;
            string operation;

            switch (change.Operation)
            {
                case 1:
                    operation = "delete";
                    oldRow = change.Row;
                    break;

                case 2:
                    operation = "insert";
                    break;

                case 3:
                    // The before image; its after image follows with the same seqval.
                    if (i + 1 < ordered.Count && ordered[i + 1].Operation == 4 && LsnComparer.Instance.Compare(ordered[i + 1].Seq, change.Seq) == 0)
                    {
                        oldRow = change.Row;
                        change = ordered[++i];
                    }

                    operation = "update";
                    break;

                case 4:
                    operation = "update";
                    break;

                default:
                    continue;
            }

            if (!operations.Contains(operation))
                continue;

            var lsn = FormatLsn(change.Lsn);
            var id = $"{lsn}:{FormatLsn(change.Seq)}:{operation[0]}";

            var data = new JsonObject
            {
                ["operation"] = operation,
                ["schema"] = change.Schema,
                ["table"] = change.Name,
                ["row"] = operation == "delete" ? null : change.Row,
                ["oldRow"] = oldRow,
                ["lsn"] = lsn,
                ["commitLsn"] = lsn,
                ["transactionId"] = null,
                ["commitTime"] = change.Time,
            };

            messages.Add(new QueueMessage(id, [], [], null) { Event = data });
        }

        return messages;
    }

    /// <summary>
    /// The JSON value of a column: numbers, booleans and dates keep their type, binary is base64, the rest is text.
    /// </summary>
    public static JsonNode Convert(object value) => value switch
    {
        null or DBNull => null,
        bool b => b,
        byte or short or int or long => System.Convert.ToInt64(value, CultureInfo.InvariantCulture),
        decimal d => d,
        float f => (double)f,
        double d => d,
        DateTime dt => dt.ToString(dt.Kind == DateTimeKind.Utc ? "yyyy-MM-ddTHH:mm:ss.FFFFFFFZ" : "yyyy-MM-ddTHH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
        TimeSpan ts => ts.ToString("c", CultureInfo.InvariantCulture),
        Guid g => g.ToString(),
        byte[] bytes => System.Convert.ToBase64String(bytes),
        _ => System.Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    /// <summary>An LSN as SQL Server writes it: 0x and 20 hex digits.</summary>
    public static string FormatLsn(byte[] lsn) => "0x" + System.Convert.ToHexString(lsn);

    /// <summary>Reads an LSN written by <see cref="FormatLsn"/>.</summary>
    public static bool TryParseLsn(string text, out byte[] lsn)
    {
        lsn = null;

        if (string.IsNullOrWhiteSpace(text) || !text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || text.Length != 22)
            return false;

        try
        {
            lsn = System.Convert.FromHexString(text.AsSpan(2));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>The next LSN: the bytes as one big-endian number, plus one.</summary>
    public static byte[] Increment(byte[] lsn)
    {
        var next = (byte[])lsn.Clone();

        for (var i = next.Length - 1; i >= 0; i--)
        {
            if (++next[i] != 0)
                break;
        }

        return next;
    }

    private static int Compare(byte[] a, byte[] b) => LsnComparer.Instance.Compare(a, b);

    private sealed class LsnComparer : IComparer<byte[]>
    {
        public static readonly LsnComparer Instance = new();

        public int Compare(byte[] x, byte[] y) => x.AsSpan().SequenceCompareTo(y);
    }

    private static string Bracket(string identifier) => $"[{identifier.Replace("]", "]]")}]";

    /// <inheritdoc/>
    public Task AckAsync(QueueMessage message, CancellationToken cancellationToken)
    {
        lock (_lock)
            _outstanding = Math.Max(0, _outstanding - 1);

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task NackAsync(QueueMessage message, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _outstanding = Math.Max(0, _outstanding - 1);
            _givenBack.Enqueue(message);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task<(string, IReadOnlyList<QueueMessage>)> DescribeAsync(int max, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await OpenAsync(connection, cancellationToken);

        var instances = await ReadInstancesAsync(connection, cancellationToken);

        await using var agent = new SqlCommand("SELECT sys.fn_cdc_get_max_lsn()", connection);
        var maxLsn = await agent.ExecuteScalarAsync(cancellationToken) as byte[];

        var text = $"Change data capture is on for the database and the {instances.Count} table(s) ({string.Join(", ", instances.Select(i => i.Instance))}). "
                   + (_position != null ? $"The trigger goes on after {_position}." : "Changes from when the trigger starts start runs.")
                   + (maxLsn == null ? " The capture job has written nothing yet: check that SQL Server Agent runs." : "");

        return (text, []);
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
