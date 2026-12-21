---
id: schema-changes
title: Schema Changes
sidebar_position: 15.6
description: Snapshot a SQL Server, Azure SQL, PostgreSQL or MySQL schema after each deploy, compare it with the previous snapshot and report added, removed and changed tables, columns, keys, indexes, views, procedures and triggers.
keywords: [schema snapshot, schema diff, schema drift, database changes, migration check, breaking change, ci/cd, azure devops, ddl]
---

`SchemaSnapshotJob` of the [SQL Worker](15-sql-worker.md) reads the schema of a database from its catalog, compares it with the snapshot of the previous run and returns what changed. It reads the catalog only: no table data and no `COUNT(*)`. A typical use is a CI/CD pipeline that calls a workflow webhook after each deploy. The workflow's first step takes the snapshot. The steps after it decide what to do with the result, for example a Condition on `changed` and a Teams message or an approval.

### What it captures

Per schema, with include and exclude patterns for schemas and tables:

| Object | Properties |
|---|---|
| Table | Name |
| Column | Position, type with length, precision and scale, nullability, default, identity, generated expression, collation (when not the default) |
| Primary key, unique constraint | Name, columns in key order |
| Foreign key | Columns, referenced table and columns, `ON DELETE`, `ON UPDATE`, disabled (SQL Server) |
| Check constraint | Definition, disabled (SQL Server) |
| Index | Columns with `DESC`, included columns, unique, filter, type, disabled (SQL Server). Indexes behind a primary key or unique constraint are reported as those constraints. |
| View | Materialized (PostgreSQL), hash of the definition |
| Procedure, function | Signature, return type, hash of the definition. On PostgreSQL the name includes the argument types, so overloads are separate objects. |
| Trigger | Timing, events, enabled, hash of the definition |
| Sequence | Type, start, increment, min, max, cycle |

Definitions are compared by a SHA-256 hash of the text with whitespace collapsed, so a change of indentation is not reported. The text itself is returned only with `includeDefinitions`. With `includeStatistics` the result also has the approximate row count and size of each table, from the database's own statistics (`sys.dm_db_partition_stats` or `sys.partitions`, `pg_class.reltuples` and `pg_total_relation_size`, `information_schema.TABLES`).

| Provider | Notes |
|---|---|
| SQL Server, Azure SQL | Reads `sys.*` catalog views. The login needs `VIEW DEFINITION` on the objects. Database-level DDL triggers are not captured. |
| Azure Synapse, Fabric warehouse | Read as SQL Server. A catalog view the platform lacks (for example triggers or default constraints) is skipped with a warning, and the matching part of the comparison is turned off (see `notCompared`) so nothing is reported as removed. |
| PostgreSQL | Reads `pg_catalog`. Leaves out system schemas, objects owned by extensions and table partitions (the partitioned table is captured). PostgreSQL 11 or later. |
| MySQL, MariaDB | Reads `information_schema`. In MySQL a schema is a database: without `includeSchemas` only the connection's database is read. |

Other providers are refused with a message.

### Job data

| Field | Default | |
|---|---|---|
| `connectionName` | | A connection of the worker's configuration, as for `SqlExecutionJob`. |
| `connectionString` | | A project secret reference, for example `{{secret:orders-db}}`, used when `connectionName` is empty. Needs `provider`. |
| `provider` | | `SqlServer`, `PostgreSql` or `MySql`, with `connectionString`. |
| `snapshotKey` | connection and database | The name the snapshot is stored under. The next run with the same key compares with it. Default: `{connectionName}/{database}` (without a connection name, `{provider}-{server}/{database}`), plus `@` and a short hash of the patterns when there are any. Use one key per database and environment, for example `orders-prod`. |
| `includeSchemas`, `excludeSchemas` | all user schemas | Schema names with `*` and `?` wildcards, not case-sensitive. |
| `includeTables`, `excludeTables` | all | Table and view names with wildcards. A pattern with a dot matches `schema.table`, for example `dbo.__EFMigrationsHistory`. |
| `includeStatistics` | `false` | Row counts and sizes, see above. |
| `includeDefinitions` | `false` | Definition texts in the returned snapshot. |
| `save` | `true` | Stores this snapshot for the next run. `false` compares without storing: a dry check. |
| `includeSnapshot` | `false` | Returns the whole snapshot in the result. |
| `compareTo` | | A snapshot to compare with instead of the stored one: an earlier result of this job that has `snapshot` (run with `includeSnapshot`), a snapshot, or either as JSON text. For example `{{ steps.before.result }}`. |
| `maxChanges` | `500` | Changes listed at most. The summary still counts all of them and `truncated` is `true` when some were left out. |
| `failOnBreaking` | `false` | Fails the job when a change is breaking. The snapshot is stored first, so the next run compares with the new schema. |
| `timeoutSeconds` | connection default | Timeout of each catalog query. |

A connection with `ReadOnly` opens a read-only session on PostgreSQL and MySQL; the job only reads either way.

### Result

```json
{
  "snapshotKey": "orders-prod",
  "provider": "SqlServer",
  "database": "Orders",
  "takenAt": "2026-12-21T09:30:00Z",
  "changed": true,
  "breaking": true,
  "firstSnapshot": false,
  "fingerprint": "sha256:5f1c…",
  "previousFingerprint": "sha256:9a07…",
  "previousTakenAt": "2026-12-20T17:02:11Z",
  "comparedWith": "stored",
  "saved": true,
  "storedAs": "kv",
  "summary": {
    "added": 2, "removed": 1, "changed": 1, "breaking": true,
    "kinds": { "table": { "added": 0, "removed": 0, "changed": 0 }, "column": { "added": 1, "removed": 1, "changed": 1 }, "index": { "added": 1, "removed": 0, "changed": 0 } }
  },
  "changes": [
    { "kind": "column", "object": "dbo.Orders.Note", "change": "removed", "breaking": true },
    { "kind": "column", "object": "dbo.Orders.Total", "change": "changed",
      "details": [ { "property": "type", "before": "decimal(10,2)", "after": "decimal(12,2)" } ] },
    { "kind": "column", "object": "dbo.Orders.Status", "change": "added" },
    { "kind": "index", "object": "dbo.Orders.IX_Orders_Status", "change": "added" }
  ],
  "truncated": false,
  "counts": { "schema": 1, "table": 42, "column": 388, "index": 61, "view": 7, "procedure": 12, "trigger": 3 }
}
```

`summary.kinds` lists every kind (`table`, `column`, `primaryKey`, `uniqueConstraint`, `foreignKey`, `checkConstraint`, `index`, `trigger`, `view`, `procedure`, `function`, `sequence`), with zeros, so an expression such as `steps.schema.result.summary.kinds.table.removed > 0` always works. `changes` is always a list, empty when nothing changed. Breaking changes come first, then by kind and name.

The other fields that can appear:

- `notCompared`: parts left out of the comparison because one of the two snapshots could not read them, such as `trigger` or `column.default`.
- `warnings`: what could not be read and why.
- `statistics`: with `includeStatistics`, `{ tableCount, totalRows, totalSizeBytes, tables }`. `tables` holds the 100 largest tables.
- `snapshot`: with `includeSnapshot`.

`fingerprint` is the SHA-256 of the canonical snapshot: every list sorted by name, column positions renumbered from 1, definition texts left out. Two runs on an unchanged schema give the same fingerprint.

**First run.** With no stored snapshot under the key, the result is `changed: false`, `firstSnapshot: true` and an empty `changes`; the snapshot is stored for the next run.

**Renames.** A rename is reported as a removed and an added object. The job does not guess renames.

**Column order.** A column added in the middle does not report the columns after it as moved. A `position` change is reported only when the order of columns that exist in both snapshots changed.

**Breaking changes** have `breaking: true`:

- a table, column, view, procedure or function removed
- a column type narrowed, for example `varchar(200)` to `varchar(50)`, `bigint` to `int`, `decimal(18,2)` to `decimal(18,1)`, `nvarchar` to `varchar`, an enum value removed, or a change to an unrelated type. Widening (`int` to `bigint`, `varchar(50)` to `varchar(max)` or `text`) is not breaking.
- a column changed from nullable to `NOT NULL`
- a `NOT NULL` column added without a default, identity or generated expression

### Where the previous snapshot is kept

In the project's [key/value store](20-workflows.md#kv-nodes), namespace `schema-snapshots`, key = `snapshotKey`. The store is in Fulow's database, so the snapshot survives restarts and every SQL worker instance finds the same one. Each save checks the version it read, so when two runs of the same key overlap, the second does not overwrite the first; it adds a warning instead. The value is the canonical snapshot as gzip-compressed JSON, without definition texts. A snapshot that is still larger than 200,000 characters compressed is uploaded to the project's file storage, kept as long as the API allows, and the key/value entry points to the file.

The SQL worker reaches the store over the API, with an API key of the project that has the key/value store permissions `KvStoreManagement.List` and `KvStoreManagement.Update`:

- **A worker that connects over HTTP or gRPC** uses its transport address and key by default. That key usually has only `WorkerGateway.Connect`, so the first snapshot that stores fails with `403 Forbidden`. In Fulow, open that API key and add the two permissions; nothing else changes. To keep the worker's key as it is, give the worker a second key that has them as `Worker__Kv__ApiKey`.
- **A worker that connects through the message broker** has no API address or key. Set `Worker__Kv__ApiBaseUrl` (the API's address) and `Worker__Kv__ApiKey` (a key with the two permissions).

The permissions are given per key, not to every worker of the project: a worker whose key has them can read and change every entry of the project's key/value store, not only the snapshots. A large snapshot also needs the [file storage](47-files.md) settings (`Worker:Files`). Without the store a job that stores its snapshot fails with a message that names the missing permission or setting, and does not retry; with `Save` off it still reads the schema and returns it, without a comparison and with a warning. A KV node of a workflow can read the stored entry: namespace `schema-snapshots`, the snapshot key.

Delete the entry to start over from a first snapshot.

### Example: check every deploy from Azure DevOps

The workflow `Schema check` has four nodes:

1. A webhook trigger with a signing secret (`schema-check-hook`) and `responseTimeoutSeconds: 60`.
2. Task `schema`: `SchemaSnapshotJob` on the SQL worker, with **Continue on Failure** on the workflow.
   ```json
   { "connectionName": "OrdersDb", "snapshotKey": "orders-{{ input.environment }}",
     "excludeTables": ["dbo.__EFMigrationsHistory"], "failOnBreaking": true }
   ```
3. Condition `changed`: `{{ steps.schema.result.changed || steps.schema.status == 'Failed' }}`.
4. On `true`, a Teams or email step. Its text can use `steps.schema.result.summary`, `steps.schema.result.changes` and, for breaking changes, `steps.schema.error`, which lists them.

With breaking changes the `schema` step fails after storing the snapshot. The run then ends `PartiallyCompleted`, and the pipeline fails on any status other than `Completed`. The webhook answer has the results only of completed Task steps that no other step follows, so the pipeline reads `status`, not the diff. The diff is in the run on the workflow page and in the notification.

Pipeline step after the deploy. `FULOW_HOOK_URL` is the webhook address and `FULOW_HOOK_SECRET` the value of the trigger's secret, both as secret pipeline variables:

```yaml
- task: Bash@3
  displayName: Check database schema changes
  env:
    HOOK_URL: $(FULOW_HOOK_URL)
    HOOK_SECRET: $(FULOW_HOOK_SECRET)
  inputs:
    targetType: inline
    script: |
      set -euo pipefail
      body=$(printf '{"environment":"%s","build":"%s","commit":"%s"}' "prod" "$(Build.BuildNumber)" "$(Build.SourceVersion)")
      ts=$(date +%s)
      sig=$(printf '%s.%s' "$ts" "$body" | openssl dgst -sha256 -hmac "$HOOK_SECRET" -hex | sed 's/^.* //')
      answer=$(curl -sS --fail-with-body -X POST "$HOOK_URL" \
        -H "Content-Type: application/json" \
        -H "X-Fulow-Timestamp: $ts" \
        -H "X-Fulow-Signature: sha256=$sig" \
        --data-binary "$body")
      echo "$answer"
      status=$(echo "$answer" | jq -r '.status')
      if [ "$status" != "Completed" ]; then
        echo "##vso[task.logissue type=error]Schema check ended $status: breaking schema changes or a failed check. See run $(echo "$answer" | jq -r '.runId') in Fulow."
        exit 1
      fi
```

The signature is computed over the exact bytes sent, so the body goes out with `--data-binary`. When the run takes longer than 60 seconds the answer is `202` with the status at that moment (`Running`), and the check above fails: raise the catalog query timeout only as far as the run still fits, or let the pipeline accept `Running` and rely on the notification.

To report changes without failing the job, leave `failOnBreaking` off and branch on `steps.schema.result.breaking` (true when a change is breaking) or `steps.schema.result.summary.breaking` (their number) instead.

### Other uses

- **Drift between environments.** Run on staging with `includeSnapshot: true` and `save: false`, then on production with `compareTo: "{{ steps.staging.result }}"` and `save: false`.
- **Scheduled drift check.** A daily schedule with the same key reports changes made outside the pipeline.
- **Statistics.** With `includeStatistics`, a later step can write `statistics.totalRows` and `totalSizeBytes` to a table or a key/value entry to track growth.
