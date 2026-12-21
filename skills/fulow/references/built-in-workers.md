# Built-in workers

Ready images, `milvasoft/fulow-<name>-worker`. `list_workers` shows which are running, the exact `workerId` and each job type's data schema: read the schema before writing job data. Credentials belong in the worker's configuration or in `{{secret:name}}` references, never as plain values.

## Which one

| Need | Worker | Job types |
|---|---|---|
| Call an HTTP API, scrape a page | HTTP | `HttpRequestSenderJob`, `WebScrapeJob` |
| Query PostgreSQL, SQL Server, MySQL; detect schema changes | SQL | `SqlExecutionJob`, `SchemaSnapshotJob` |
| Send an email | Email | `SendEmailJob` |
| Ask an AI model | AI | `AiPromptJob` |
| Run inline code in a container | Script | `ScriptJob` |
| Run an allow-listed program of the worker's machine | Command | `CommandExecutionJob` |
| Run commands on a remote host | SSH | `RunSshCommandJob` |
| Run a container or Kubernetes work | Container | `RunContainerJob`, `StartServiceContainerJob`, `StopServiceContainerJob`, `RunKubernetesJob`, `KubectlApplyJob`, `RolloutRestartJob` |
| SFTP, FTP, SMB, archives, PGP | File transfer | `FileListJob`, `FileDownloadJob`, `FileUploadJob`, `FileCopyJob`, `FileMoveJob`, `FileDeleteJob`, `ArchiveCompressJob`, `ArchiveDecompressJob`, `PgpEncryptJob`, `PgpDecryptJob`, `PgpSignJob`, `PgpVerifyJob` |
| S3, Azure Blob, Google Cloud Storage | Storage | `StorageListJob`, `StorageUploadJob`, `StorageDownloadJob`, `StorageCopyJob`, `StorageMoveJob`, `StorageDeleteJob`, `StoragePresignJob` |
| Publish to or read from a broker | Messaging | `KafkaPublishJob`, `KafkaConsumeBatchJob`, `RabbitMqPublishJob`, `RabbitMqConsumeBatchJob`, `SqsPublishJob`, `SqsConsumeBatchJob`, `ServiceBusPublishJob`, `ServiceBusConsumeBatchJob`, `EventHubsPublishJob`, `PubSubPublishJob`, `NatsPublishJob`, `MqttPublishJob`, `RedisStreamAddJob` |
| MongoDB, Redis, Elasticsearch, OpenSearch | NoSQL | `MongoJob`, `RedisJob`, `SearchJob` |
| Start work on a cloud service and wait for it | Cloud jobs | `AwsLambdaInvokeJob`, `AwsGlueStartJobRunJob`, `AwsAthenaQueryJob`, `AwsEcsRunTaskJob`, `DatabricksRunJob`, `GcpCloudRunJobExecuteJob`, `AzureContainerAppsJobStartJob`, `AzureFunctionInvokeJob` |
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

SQL schema snapshot (`SchemaSnapshotJob`): reads the catalog of SQL Server/Azure SQL, PostgreSQL or MySQL, compares it with the snapshot stored under `snapshotKey` in the project key/value store (namespace `schema-snapshots`) and stores the new one.
```json
{ "connectionName": "MainDatabase", "snapshotKey": "orders-prod", "excludeTables": ["dbo.__EFMigrationsHistory"],
  "includeStatistics": false, "save": true, "failOnBreaking": false }
```
Result: `changed`, `breaking`, `firstSnapshot` (first run: `changed` false), `fingerprint`, `previousFingerprint`, `summary` (`added`, `removed`, `changed`, `breaking`, `kinds.<kind>`), `changes` (`kind`, `object`, `change`, `breaking`, `details` with `property`, `before`, `after`; at most `maxChanges`, 500), `truncated`. `save: false` is a dry check; `compareTo` compares with an earlier result that has `snapshot` (`includeSnapshot: true`). Renames show as removed + added. The worker needs `Worker:Kv:ApiBaseUrl` and `Worker:Kv:ApiKey`. Page `schema-changes`.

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

Command: only commands the worker's configuration lists.
```json
{ "command": "backup-database", "parameters": { "database": "orders" } }
```

SSH: `connection` (or `host`, `username`, `privateKey`, `hostKeyFingerprint`) and `commands`.

File transfer: give every step of a run `"workspaceId": "{{ run.id }}"` so they see the same files.

Storage, NoSQL, messaging, cloud jobs: name a connection of the worker's configuration (`Connection` or `ConnectionName`). Deletes need an explicit confirm field (`ConfirmDelete`, `ConfirmDestructive`).

## Where to read more

Portal pages: `http-worker`, `sql-worker`, `schema-changes`, `email-worker`, `ai-worker`, `command-worker`, `maintenance-worker`, `reporter-worker`, `browser-workflows`. The other workers are described in their README, `src/Workers/<Name>/README.md` in the repository `github.com/Milvasoft/fulow`.
