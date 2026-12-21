# Cloud Jobs Worker

Built-in worker that starts work on cloud services and waits for it, like Kestra's `aws.lambda.Invoke`,
`aws.glue.StartJobRun`, `aws.athena.Query`, `aws.ecs` RunTask, `databricks.job.*`, `azure.datafactory.CreateRun`, Cloud Run
jobs, Azure Container Apps jobs, Azure Functions and Power BI (semantic model and dataflow refreshes, DAX queries, report
exports).

## Jobs

| Job | Does | Waits |
| --- | --- | --- |
| `AwsLambdaInvokeJob` | Invokes a function (RequestResponse, Event or DryRun) and returns its response | the call itself |
| `AwsGlueStartJobRunJob` | `StartJobRun` with arguments and worker overrides | until SUCCEEDED / FAILED / TIMEOUT / STOPPED |
| `AwsAthenaQueryJob` | `StartQueryExecution`, then returns up to `MaxRows` rows as objects | until SUCCEEDED / FAILED / CANCELLED |
| `AwsEcsRunTaskJob` | `RunTask` (Fargate/EC2, awsvpc networking, container overrides) | until STOPPED; fails on a non-zero exit code |
| `DatabricksRunJob` | Jobs API 2.1 `run-now` with job/notebook parameters | until TERMINATED / SKIPPED / INTERNAL_ERROR |
| `GcpCloudRunJobExecuteJob` | Runs a Cloud Run job with args, env, task count and timeout overrides | until the execution completes |
| `AzureContainerAppsJobStartJob` | `Microsoft.App/jobs/{job}/start` with an optional template override | until Succeeded / Failed / Stopped |
| `AzureDataFactoryPipelineRunJob` | Data Factory `pipelines/{pipeline}/createRun` with parameters, or a rerun of an earlier run (from its failed activities or from an activity); returns the activity runs | until Succeeded / Failed / Cancelled |
| `AzureDataFactoryPipelineRunStatusJob` | Reads a pipeline run once, with its activity runs | no |
| `AzureFunctionInvokeJob` | HTTP call with `x-functions-key`; 4xx fails at once, 5xx/429 are retried | the call itself |
| `PowerBiDatasetRefreshJob` | Refreshes a semantic model: plain, or enhanced with tables/partitions, commit mode, parallelism | until Completed / Failed / Cancelled |
| `PowerBiDataflowRefreshJob` | Refreshes a dataflow (Gen1) and follows its refresh transaction | until it succeeds or fails |
| `PowerBiExecuteDaxQueryJob` | `executeQueries` on a semantic model; returns the rows as objects | the call itself |
| `PowerBiExportReportJob` | `ExportTo` a Power BI report (PDF/PPTX/PNG) or paginated report; stores the file with the run | until the export is ready |
| `PowerBiRefreshHistoryJob` | Reads a semantic model's refresh history; optionally fails on a failed newest refresh | no |

### Waiting

The waiting jobs share one loop: start, read the status every `PollIntervalSeconds` (default: the worker's
`DefaultPollIntervalSeconds`, never below `MinPollIntervalSeconds`), log each change of state (and the unchanged state
every 5 minutes) to the occurrence log, and stop when the run ends:

- success returns the result;
- a failed, cancelled or timed-out remote run fails the job without retries (a retry would start a second run);
- after `TimeoutMinutes` (capped by the worker's `MaxWaitMinutes`) the job fails and, with `CancelOnTimeout`, asks the
  run to stop (Glue `BatchStopJobRun`, Athena `StopQueryExecution`, ECS `StopTask`, Databricks `runs/cancel`, Cloud Run
  `CancelExecution`, Container Apps `executions/{name}/stop`, Data Factory `pipelineruns/{id}/cancel?isRecursive=true`);
- cancelling the occurrence also asks the run to stop;
- up to 5 status reads in a row may fail (network, throttling) before the job gives up and is retried.

`Wait: false` returns as soon as the run started, with its id in `RunId`.

Athena (`ClientRequestToken`), ECS (`ClientToken`) and Databricks (`idempotency_token`) get the occurrence id as their
idempotency token, so a retried occurrence attaches to the run it already started.

### Azure Data Factory

Fulow runs Data Factory pipelines; it does not replace them. Schedule a pipeline, chain it with other steps in a
workflow, pass parameters from earlier steps, and see each run with its activities in the occurrence.

```json
{ "ConnectionName": "Prod", "ResourceGroup": "rg-data", "FactoryName": "adf-prod", "PipelineName": "LoadSales",
  "Parameters": { "date": "2026-12-21", "tables": ["orders", "customers"] }, "TimeoutMinutes": 180 }
```

- The occurrence log gets the run's Data Factory Studio monitoring link (`Details.monitorUrl`).
- When the run ends, `Output` lists its activity runs: `name`, `type`, `status`, `start`, `end`, `durationMs`, `error`
  and `output` (cut to 2 KB). `IncludeActivityRuns: false` leaves them out; `MaxActivityRuns` caps them (default 200).
- A failed run fails the job with the errors of its failed activities, for example
  `activity 'MergeSales' (SqlServerStoredProcedure) failed: 2402: Execution failed against SQL Server: deadlock`.
- Cancelling the occurrence (or a timeout with `CancelOnTimeout`) cancels the pipeline run with its child pipelines.
- **Rerun**: `ReferencePipelineRunId` reruns an earlier run in recovery mode, from its failed activities
  (`StartFromFailure: true`) or from one activity (`StartActivityName`).
- **Rerun from failure on retry**: with `RerunFromFailureOnRetry: true` a failed run fails the job in a way the worker
  retries (`MaxRetries` of the consumer), and the retry reruns the same run from its failed activities instead of the
  whole pipeline. The worker remembers which run an occurrence started in its own memory and, for retries that land on
  another worker instance, in the project's key/value store (namespace `fulow-cloud-jobs`, kept 7 days; needs
  `Worker:Kv`, otherwise only a retry on the same instance finds the run).
- A retry of any occurrence attaches to the run its earlier attempt started while that run still runs, so a lost
  connection does not start the pipeline twice.
- `AzureDataFactoryPipelineRunStatusJob` reads a run by `RunId` once: for workflows that start a run with `Wait: false`
  and check on it later. `FailOnFailedRun` fails the job on a failed or cancelled run.

The Azure connection needs the **Data Factory Contributor** role on the factory (or a custom role with
`Microsoft.DataFactory/factories/pipelines/createrun/action`, `pipelineruns/read`, `pipelineruns/cancel/action` and
`pipelineruns/queryactivityruns/action`).

### Power BI

Workspaces, semantic models, dataflows and reports are given by id or by name. A refresh fails the job with Power BI's
error; an enhanced refresh (any of `Objects`, `Type`, `CommitMode`, `MaxParallelism`, `RetryCount`, `ApplyRefreshPolicy`,
`EffectiveDate`, or `Enhanced: true`) is stopped on cancel or timeout. A refresh returns `Details.assetKey`
(`powerbi.<workspace>.<model>`), the data asset key the builder offers for the step. Exports need Fulow Files
(`Worker:Files`). Connections go under `PowerBi`: an Entra service principal, or managed/workload identity without a
secret; the identity needs the tenant setting for service principals and a Contributor role in the workspace.
User guide: `docs/portaldocs/69-power-bi.md`.

### Result

```json
{ "Provider": "Aws", "Operation": "GlueStartJobRun", "RunId": "jr_...", "State": "SUCCEEDED", "Waited": true,
  "Succeeded": true, "DurationMs": 183000, "Output": null, "OutputTruncated": false,
  "Details": { "executionTimeSeconds": 170, "dpuSeconds": 340.0 } }
```

`Output` holds the Lambda or function response (parsed when JSON) or the Athena rows; it is cut at the worker's
`MaxResultBytes` / `MaxAthenaRows` and `OutputTruncated` says so.

## Connections and secrets

Connections are configured under `CloudJobsWorker` and picked with `ConnectionName`. A job may fill or override
connection fields in `Connection`, using project secret references that the API resolves at dispatch:

```json
{ "ConnectionName": "Prod", "Connection": { "Token": "{{secret:databricks-token}}" }, "JobId": 123 }
```

`AllowInlineConnections: false` restricts jobs to configured connections (and refuses function URLs in job data).

```json
"CloudJobsWorker": {
  "AllowInlineConnections": true,
  "DefaultPollIntervalSeconds": 15,
  "MinPollIntervalSeconds": 2,
  "MaxWaitMinutes": 1440,
  "MaxResultBytes": 1048576,
  "MaxAthenaRows": 10000,
  "MaxDaxRows": 10000,
  "Aws":            { "Prod": { "Region": "eu-west-1" } },
  "Gcp":            { "Prod": { "ProjectId": "my-project", "Region": "europe-west1", "CredentialsJson": "" } },
  "Azure":          { "Prod": { "SubscriptionId": "...", "TenantId": "...", "ClientId": "...", "ClientSecret": "..." } },
  "Databricks":     { "Prod": { "Host": "https://adb-123.4.azuredatabricks.net", "Token": "..." } },
  "AzureFunctions": { "Orders": { "BaseUrl": "https://orders.azurewebsites.net", "FunctionKey": "..." } },
  "PowerBi":        { "Prod": { "TenantId": "...", "ClientId": "...", "ClientSecret": "" } }
}
```

AWS without keys uses the default credential chain (task/instance role); Google Cloud without a key uses application
default credentials; Azure and Power BI without a client secret use `DefaultAzureCredential` (managed identity with `ClientId`, workload
identity).

Keep `MaxWaitMinutes` below the job consumers' `ExecutionTimeoutSeconds` in `JobConsumers`, so the worker stops the
remote run itself before the SDK's execution timeout ends the occurrence.

## Running

```bash
docker build -f src/Workers/CloudJobsWorker/Dockerfile -t fulow-cloud-jobs-worker .
docker run -d --name cloud-jobs-worker --network fulow_fulow-network fulow-cloud-jobs-worker

cd src/Workers/CloudJobsWorker && dotnet run
```
