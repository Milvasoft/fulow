---
id: dbt
title: dbt
sidebar_position: 15.5
description: Run dbt build, run, test, seed and snapshot as Fulow jobs on Synapse, Fabric, SQL Server, Snowflake, BigQuery, Databricks, Postgres and other warehouses, with per-model results.
keywords: [dbt, dbt core, dbt-fabric, dbt-synapse, dbt-sqlserver, data warehouse, run_results.json, elt]
---

`DbtRunJob` of the Container worker runs a dbt Core command (`build`, `run`, `test`, `seed` or `snapshot`) on a dbt project in a container, then reads `target/run_results.json` and puts every model, test, seed and snapshot into the job result: its status, duration, rows and message. A failed model or test fails the job with a summary that names them; warnings keep it a success. So a dbt run gets Fulow's schedules, retries, alerts, live logs and workflow steps around it: load with Azure Data Factory or the SQL worker, then `dbt build`, then notify or refresh a report.

### How it runs

1. The worker starts the adapter's image on its Docker host.
2. The project is cloned from git (`gitUrl`, shallow, optionally a branch or tag) or copied from a folder of the Docker host mounted read-only (`projectPath`).
3. dbt gets a `profiles.yml` made from the job's `profile` fields; string values, secrets included, stay in environment variables that the file reads with `env_var()`, so they are never written to disk or to a log.
4. `dbt deps` runs when the project has `packages.yml` or `dependencies.yml`, then the command with the job's arguments.
5. The worker reads `run_results.json` from the container, removes the container and returns the result.

### Job data

```json
{
  "command": "Build",
  "adapter": "Fabric",
  "gitUrl": "https://github.com/acme/analytics.git",
  "gitRef": "main",
  "gitToken": "{{secret:git-token}}",
  "select": ["tag:daily"],
  "exclude": ["tag:slow"],
  "vars": { "run_date": "2026-01-31" },
  "target": "prod",
  "profile": {
    "host": "x6eps4xrq2xudenlfv6naeo3i4-abc.datawarehouse.fabric.microsoft.com",
    "database": "SalesWarehouse",
    "schema": "analytics",
    "authentication": "ServicePrincipal",
    "tenant_id": "{{secret:azure-tenant-id}}",
    "client_id": "{{secret:dbt-client-id}}",
    "client_secret": "{{secret:dbt-client-secret}}"
  },
  "timeoutSeconds": 3600
}
```

| Field | Default | Description |
|---|---|---|
| `command` | `Build` | `Build`, `Run`, `Test`, `Seed` or `Snapshot` |
| `adapter` | `Postgres` | `Postgres`, `Redshift`, `Snowflake`, `BigQuery`, `Databricks`, `SqlServer`, `Synapse`, `Fabric`, `ClickHouse` or `DuckDb`; picks the image and the profile's `type` |
| `gitUrl`, `gitRef` | | An `https` repository and a branch or tag. One of `gitUrl` and `projectPath` |
| `gitToken`, `gitUsername` | | For a private repository; sent as an HTTP header, never put in the URL. Username defaults to `x-access-token` (GitHub); use your user name or any text for Azure DevOps |
| `projectPath` | | A folder of the Docker host, mounted read-only; needs `Docker:AllowHostMounts` and the folder under `Docker:AllowedHostPaths` |
| `projectSubdirectory` | root | Folder of `dbt_project.yml` in the repository |
| `select`, `exclude`, `selector` | | `--select`, `--exclude`, `--selector` |
| `target` | `fulow` with `profile` | `--target` |
| `vars` | | `--vars`, as JSON |
| `fullRefresh` | `false` | `--full-refresh` (build, run, seed) |
| `failFast` | `false` | `--fail-fast` |
| `threads` | profile's (4) | `--threads` |
| `profile` | | Fields of the adapter's profile output (everything but `type`). Without `profile` or `profilesYml` the project's own `profiles.yml` is used |
| `profilesYml` | | A whole `profiles.yml` instead of `profile`; read secrets with `env_var()` from `environment` |
| `environment` | | Variables for dbt, e.g. `DBT_ENV_SECRET_...` values |
| `files` | | Files written under `/fulow/files` before the run, e.g. a BigQuery key file |
| `extraArguments` | | More dbt arguments, e.g. `["--warn-error"]` |
| `image` | the adapter's | Another image (if the worker allows it) |
| `network`, `cpuLimit`, `memoryLimit`, `timeoutSeconds`, `pullPolicy`, `registryCredentials` | worker's | As in `RunContainerJob` |

### Profiles for Azure

**Microsoft Fabric** (`dbt-fabric`), Warehouse or lakehouse SQL endpoint:

```json
{ "host": "<id>.datawarehouse.fabric.microsoft.com", "database": "SalesWarehouse", "schema": "analytics",
  "authentication": "ServicePrincipal", "tenant_id": "{{secret:tenant}}", "client_id": "{{secret:client}}", "client_secret": "{{secret:secret}}" }
```

**Azure Synapse** (`dbt-synapse`), dedicated SQL pool:

```json
{ "server": "acme.sql.azuresynapse.net", "port": 1433, "database": "dw", "schema": "analytics",
  "authentication": "ServicePrincipal", "tenant_id": "{{secret:tenant}}", "client_id": "{{secret:client}}", "client_secret": "{{secret:secret}}" }
```

**SQL Server and Azure SQL** (`dbt-sqlserver`):

```json
{ "server": "sql.example.com", "port": 1433, "database": "dwh", "schema": "analytics", "user": "dbt", "password": "{{secret:dwh-password}}", "encrypt": true, "trust_cert": false }
```

The three Microsoft adapters need the ODBC driver; the worker writes `driver: "ODBC Driver 18 for SQL Server"` unless the profile names one. Each adapter documents the sign-ins it supports; in a container a service principal fits best, since sign-ins that open a browser or read an Azure CLI login have nobody and nothing to use there.

### Images

dbt Labs publishes images for Postgres, Redshift, Snowflake and BigQuery (`ghcr.io/dbt-labs/dbt-<adapter>:1.9.latest`), which the worker uses by default. For SQL Server, Synapse, Fabric, Databricks, ClickHouse and DuckDB, build one with the Dockerfile in the repository, then name it in the worker's settings:

```bash
docker build -f build/dbt/Dockerfile --build-arg DBT_ADAPTER=dbt-fabric -t registry.example.com/dbt-fabric:1.9 build/dbt
```

```json
{ "ContainerWorker": { "Dbt": { "Images": { "fabric": "registry.example.com/dbt-fabric:1.9", "synapse": "registry.example.com/dbt-synapse:1.9" } } } }
```

Any image works if it has `dbt` with the adapter, `/bin/sh` and, for `gitUrl`, `git`.

| Setting | Default | Description |
|---|---|---|
| `ContainerWorker:Dbt:Enabled` | `true` | Turns `DbtRunJob` on or off |
| `ContainerWorker:Dbt:Images` | dbt Labs images | Image per adapter (`postgres`, `fabric`, `synapse`, `sqlserver`, ...) |
| `ContainerWorker:Dbt:AllowCustomImage` | `true` | Whether job data may name another image (it must still match `Docker:AllowedImagePrefixes`) |
| `ContainerWorker:Dbt:MaxRunResultsBytes` | 32 MiB | Largest `run_results.json` read |
| `ContainerWorker:Dbt:MaxResultNodes` | 500 | Nodes listed in the result, failures first; the counts always cover all |

### Result

```json
{
  "command": "build",
  "success": false,
  "summary": "PASS=41 WARN=1 ERROR=1 SKIP=3 TOTAL=46",
  "statusCounts": { "success": 30, "pass": 11, "warn": 1, "fail": 1, "skipped": 3 },
  "total": 46,
  "elapsedSeconds": 182.4,
  "dbtVersion": "1.9.4",
  "results": [
    { "uniqueId": "test.analytics.not_null_orders_id.4b1d", "name": "not_null_orders_id.4b1d", "resourceType": "test",
      "status": "fail", "failures": 3, "message": "Got 3 results, configured to fail if != 0", "executionTimeSeconds": 0.6 },
    { "uniqueId": "model.analytics.fct_orders", "name": "fct_orders", "resourceType": "model", "status": "success",
      "rowsAffected": 120345, "relationName": "\"SalesWarehouse\".\"analytics\".\"fct_orders\"", "executionTimeSeconds": 41.2 }
  ],
  "exitCode": 1
}
```

The job fails when a node ends in `error`, `fail` or `runtime error`, or when dbt stops before writing `run_results.json` (a compile error, a missing profile); the message names the failed nodes or ends with dbt's last output lines. A workflow can branch on `success`, read `statusCounts` or pass `results` to a notification.

### Security

The job runs on the Container worker, so its [Docker settings](https://github.com/Milvasoft/fulow/tree/master/src/Workers/ContainerWorker) apply: image prefixes, networks, limits, host mounts. Put warehouse credentials and git tokens in [secrets](30-secret-references.md); the worker logs only the command, adapter, image and where the project comes from.
