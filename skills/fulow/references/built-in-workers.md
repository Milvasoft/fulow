# Built-in workers

Ready images, `milvasoft/fulow-<name>-worker`. `list_workers` shows which are running, the exact `workerId` and each job type's data schema: read the schema before writing job data. Credentials belong in the worker's configuration or in `{{secret:name}}` references, never as plain values.

## Which one

| Need | Worker | Job types |
|---|---|---|
| Call an HTTP API, scrape a page | HTTP | `HttpRequestSenderJob`, `WebScrapeJob` |
| Query PostgreSQL, SQL Server, MySQL, or a warehouse: Azure Synapse, Microsoft Fabric, Snowflake, BigQuery, ClickHouse, DuckDB, Databricks SQL; detect schema changes | SQL | `SqlExecutionJob`, `SchemaSnapshotJob` |
| Send an email | Email | `SendEmailJob` |
| Ask an AI model | AI | `AiPromptJob` |
| Run inline code in a container | Script | `ScriptJob` |
| Run a Jupyter notebook with parameters | Script | `NotebookJob` |
| Run an allow-listed program of the worker's machine | Command | `CommandExecutionJob` |
| Run commands on a remote host | SSH | `RunSshCommandJob` |
| Run dbt (build, run, test, seed, snapshot) | Container | `DbtRunJob` |
| Run a container or Kubernetes work | Container | `RunContainerJob`, `StartServiceContainerJob`, `StopServiceContainerJob`, `RunKubernetesJob`, `KubectlApplyJob`, `RolloutRestartJob` |
| SFTP, FTP, SMB, archives, PGP | File transfer | `FileListJob`, `FileDownloadJob`, `FileUploadJob`, `FileCopyJob`, `FileMoveJob`, `FileDeleteJob`, `ArchiveCompressJob`, `ArchiveDecompressJob`, `PgpEncryptJob`, `PgpDecryptJob`, `PgpSignJob`, `PgpVerifyJob` |
| S3, Azure Blob, Google Cloud Storage | Storage | `StorageListJob`, `StorageUploadJob`, `StorageDownloadJob`, `StorageCopyJob`, `StorageMoveJob`, `StorageDeleteJob`, `StoragePresignJob` |
| Publish to or read from a broker | Messaging | `KafkaPublishJob`, `KafkaConsumeBatchJob`, `RabbitMqPublishJob`, `RabbitMqConsumeBatchJob`, `SqsPublishJob`, `SqsConsumeBatchJob`, `ServiceBusPublishJob`, `ServiceBusConsumeBatchJob`, `EventHubsPublishJob`, `PubSubPublishJob`, `NatsPublishJob`, `MqttPublishJob`, `RedisStreamAddJob` |
| MongoDB, Redis, Elasticsearch, OpenSearch | NoSQL | `MongoJob`, `RedisJob`, `SearchJob` |
| Start work on a cloud service and wait for it | Cloud jobs | `AwsLambdaInvokeJob`, `AwsGlueStartJobRunJob`, `AwsAthenaQueryJob`, `AwsEcsRunTaskJob`, `DatabricksRunJob`, `GcpCloudRunJobExecuteJob`, `AzureContainerAppsJobStartJob`, `AzureDataFactoryPipelineRunJob`, `AzureDataFactoryPipelineRunStatusJob`, `AzureFunctionInvokeJob` |
| Refresh a Power BI semantic model or dataflow and wait, run a DAX query, export a report to PDF/PPTX/PNG/Excel | Cloud jobs | `PowerBiDatasetRefreshJob`, `PowerBiDataflowRefreshJob`, `PowerBiExecuteDaxQueryJob`, `PowerBiExportReportJob`, `PowerBiRefreshHistoryJob` |
| Clean up Fulow's own data | Maintenance | `OccurrenceRetentionJob`, `OccurrenceArchiveJob`, `FailedOccurrenceCleanupJob`, `WorkflowRunRetentionJob`, `ActivityLogCleanupJob`, `NotificationCleanupJob`, `KvExpiryCleanupJob`, `RedisCleanupJob`, `DatabaseMaintenanceJob` |
| Reports about Fulow's own jobs | Reporter | `FailureRateTrendReportJob`, `PercentileDurationsReportJob`, `TopSlowJobsReportJob`, `WorkerThroughputReportJob`, `WorkerUtilizationTrendReportJob`, `CronScheduleVsActualReportJob`, `JobHealthScoreReportJob`, `WorkflowSuccessRateReportJob`, `WorkflowStepBottleneckReportJob`, `WorkflowDurationTrendReportJob` |

An app (Gmail, Slack, Google Sheets, GitHub, Jira, Notion, Stripe, Shopify, WhatsApp, Teams, Telegram and more) is better reached through a **connector**: a saved connection plus an action, run by the HTTP worker. See the `connectors` page before writing raw HTTP for one of them. Transforming, filtering, reading CSV/Excel and key/value access in a workflow need no worker: use the Transform, File and KvStore nodes.

## Job data

HTTP:
```json
{ "url": "https://api.example.com/users/{id}", "method": "POST", "pathParameters": { "id": "1" },
  "body": { "type": "Json", "content": { "name": "Ada" } },
  "authentication": { "type": "Bearer", "credential": "{{secret:api-token}}" },
  "timeoutSeconds": 30, "validation": { "expectedStatusCodes": [200, 201] } }
```
Result: `StatusCode`, `Status`, `ContentLength`, `Body` (text). With `"resultFormat": "Body"` the result is the JSON answer itself, which is what a workflow usually wants.

`authentication.type`: `Bearer`, `Basic` (`credential` + `secret`), `ApiKey` (`keyName`, `keyLocation`), `OAuth2` (`tokenUrl`, `clientId`, `clientSecret`, `scopes`).

SQL: `connectionName` from the worker's settings, or `connectionString` (a secret reference) with `provider`.
```json
{ "connectionName": "MainDatabase", "query": "SELECT id, total FROM orders WHERE day = @day",
  "parameters": { "day": "2026-12-19" }, "queryType": "Reader", "maxRows": 1000 }
```
`queryType`: `NonQuery` (default) → `affectedRows`, `Scalar` → `value`, `Reader` → `data`, `rowCount`. Always use `parameters`, never text put into the query.
`provider`: `PostgreSql`, `SqlServer`, `MySql`, `AzureSynapse`, `MicrosoftFabric`, `Snowflake`, `BigQuery`, `ClickHouse`, `DuckDb`, `Databricks`. Write parameters as `@name` for every one; the worker rewrites them for the database. Synapse and Fabric take SQL Server connection strings, with Entra ID sign-in through `Authentication=Active Directory Service Principal` (client id as `User ID`, secret as `Password`), `Active Directory Managed Identity` or `Active Directory Default`. ClickHouse, BigQuery and Databricks have no `useTransaction`; Snowflake, BigQuery and Databricks call procedures with `CALL` in a Text query. The page `sql-worker` lists each connection string.

dbt: a project from git (or a host folder) and the adapter's profile fields; secrets as references.
```json
{ "command": "Build", "adapter": "Fabric", "gitUrl": "https://github.com/acme/analytics.git", "gitToken": "{{secret:git-token}}",
  "select": ["tag:daily"], "vars": { "run_date": "2026-01-31" },
  "profile": { "host": "<id>.datawarehouse.fabric.microsoft.com", "database": "dw", "schema": "analytics", "authentication": "ServicePrincipal",
               "tenant_id": "{{secret:tenant}}", "client_id": "{{secret:client}}", "client_secret": "{{secret:secret}}" } }
```
Adapters: `Postgres`, `Redshift`, `Snowflake`, `BigQuery`, `Databricks`, `SqlServer`, `Synapse`, `Fabric`, `ClickHouse`, `DuckDb`. Result: `success`, `summary` (`PASS= WARN= ERROR= SKIP= TOTAL=`), `statusCounts`, and `results` per node (`status`, `executionTimeSeconds`, `rowsAffected`, `failures`, `message`). A failed model or test fails the job; warnings do not.

SQL schema snapshot (`SchemaSnapshotJob`): reads the catalog of SQL Server/Azure SQL, PostgreSQL or MySQL, compares it with the snapshot stored under `snapshotKey` in the project key/value store (namespace `schema-snapshots`) and stores the new one.
```json
{ "connectionName": "MainDatabase", "snapshotKey": "orders-prod", "excludeTables": ["dbo.__EFMigrationsHistory"],
  "includeStatistics": false, "save": true, "failOnBreaking": false }
```
Result: `changed`, `breaking`, `firstSnapshot` (first run: `changed` false), `fingerprint`, `previousFingerprint`, `summary` (`added`, `removed`, `changed`, `breaking`, `kinds.<kind>`), `changes` (`kind`, `object`, `change`, `breaking`, `details` with `property`, `before`, `after`; at most `maxChanges`, 500), `truncated`. `save: false` is a dry check; `compareTo` compares with an earlier result that has `snapshot` (`includeSnapshot: true`). Renames show as removed + added. The worker needs an API key with `KvStoreManagement.List` and `KvStoreManagement.Update`: over HTTP/gRPC add them to its transport key (a 403 means they are missing); over the broker set `Worker:Kv:ApiBaseUrl` and `Worker:Kv:ApiKey`. With `save: false` and no store it still returns the snapshot, uncompared, with a warning. Page `schema-changes`.

Email:
```json
{ "configName": "Default", "to": ["a@example.com"], "subject": "Report", "body": "<h1>Hi</h1>", "isHtml": true }
```
The sender is the configuration's `DefaultFromEmail` unless the worker allows others.

AI: the answer is in `Text`; with `"responseFormat": "Json"` the object is in `Json`.
```json
{ "connection": "claude", "prompt": "Summarize:\n{{orders}}", "variables": { "orders": "…" }, "maxTokens": 1000 }
```

Script: Python, Node, TypeScript, Deno, Go, Rust, Java, Groovy, Ruby, Php, Perl, Lua, R, Julia, Elixir, Nushell, Ansible, CSharp, PowerShell, Bash, Sh.
```json
{ "language": "Python", "code": "import json\nprint('::fulow-output::' + json.dumps({'count': 3}))",
  "dependencies": ["requests==2.32.3"], "environment": { "TOKEN": "{{secret:token}}" }, "timeoutSeconds": 300 }
```
A line `::fulow-output::{…}` (or JSON in the file `$FULOW_OUTPUTS_FILE`) becomes part of the result; a non-zero exit code fails the job. The container worker's jobs use the same output line.

Python packages are installed with uv: `dependencies`, `requirements` (requirements.txt text) and a PEP 723 `# /// script` block in the code are merged. Option lines such as `--index-url` are refused; the worker's index is used. A failed install fails the job before the code runs.

Notebook (`NotebookJob`): runs an `.ipynb` with papermill.
```json
{ "notebook": "{ \"nbformat\": 4, \"cells\": [ … ] }", "parameters": { "run_date": "{{ run.startedAt }}", "limit": 500 },
  "dependencies": ["pandas==2.2.3"], "cellTimeoutSeconds": 600 }
```
Or `notebookFile` with a `fulow://` ref instead of `notebook`. Parameters go into a cell after the one tagged `parameters`. Result: `Outputs`, `CodeCells`, `CellsRun`, `LastOutput`, `NotebookFile` (the executed notebook as a file ref). A failed cell fails the job with `Cell #N of the notebook (index N-1, In [k]) failed with Error: message` and the traceback.

Command: only commands the worker's configuration lists.
```json
{ "command": "backup-database", "parameters": { "database": "orders" } }
```

SSH: `connection` (or `host`, `username`, `privateKey`, `hostKeyFingerprint`) and `commands`.

File transfer: give every step of a run `"workspaceId": "{{ run.id }}"` so they see the same files.

Azure Data Factory (Fulow orchestrates the pipeline, ADF still runs it):
```json
{ "connectionName": "Prod", "resourceGroup": "rg-data", "factoryName": "adf-prod", "pipelineName": "LoadSales",
  "parameters": { "date": "{{ formatDate(now(), 'yyyy-MM-dd') }}" }, "timeoutMinutes": 180, "rerunFromFailureOnRetry": true }
```
Waits until Succeeded/Failed/Cancelled; `Output` is the activity runs (name, type, status, durationMs, error, output); a failed run fails the job with the failed activities' errors; cancelling the occurrence cancels the run. `referencePipelineRunId` with `startFromFailure` or `startActivityName` reruns an earlier run; `rerunFromFailureOnRetry` makes the job's retry rerun the failed run from its failed activities. `AzureDataFactoryPipelineRunStatusJob` reads a run by `runId` once.

Power BI (connection under `CloudJobsWorker:PowerBi`: Entra service principal or managed identity, which needs the tenant setting for service principals and a Contributor role in the workspace):
```json
{ "connectionName": "Prod", "workspace": "Sales BI", "dataset": "Sales Model", "timeoutMinutes": 120 }
```
`workspace`, `dataset`, `dataflow`, `report` take an id or a name. The refresh waits until Completed/Failed and fails the step with Power BI's error; `objects` (`[{ "table": "Sales", "partition": "2026" }]`), `commitMode`, `maxParallelism`, `type` switch to the enhanced API (Premium/Fabric), which can also be cancelled. Declare the model as an asset the step writes, `powerbi.<workspace>.<model>` lower-cased with `_` for spaces (also returned as `Details.assetKey`), so lineage and asset triggers see it. `PowerBiExecuteDaxQueryJob` (`query`, `maxRows`) returns rows in `Output`; `PowerBiExportReportJob` (`report`, `format`, `pages`, `filter`, `parameters` for paginated reports) stores the file and returns its `fulow://` ref in `Output.file`. Page `power-bi`.

Storage, NoSQL, messaging, cloud jobs: name a connection of the worker's configuration (`Connection` or `ConnectionName`). Deletes need an explicit confirm field (`ConfirmDelete`, `ConfirmDestructive`).

## Where to read more

Portal pages: `http-worker`, `sql-worker`, `schema-changes`, `dbt`, `email-worker`, `ai-worker`, `command-worker`, `python-and-notebooks`, `maintenance-worker`, `reporter-worker`, `cloud-jobs-worker`, `browser-workflows`. The other workers are described in their README, `src/Workers/<Name>/README.md` in the repository `github.com/Milvasoft/fulow`.
