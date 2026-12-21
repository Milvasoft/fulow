---
id: cloud-jobs-worker
title: Cloud Jobs Worker
sidebar_position: 22.1
description: Built-in worker that starts work on cloud services (Azure Data Factory, Power BI, Databricks, AWS Glue, Athena, ECS, Lambda, Cloud Run, Container Apps, Azure Functions) and waits for it.
keywords: [fulow azure data factory, adf orchestration, power bi refresh, databricks job, aws glue, athena, cloud run job, container apps job, kestra alternative]
---

# Cloud Jobs Worker

The Cloud Jobs Worker starts work on a cloud service, waits until it ends and brings the outcome back into Fulow. The work keeps running where it runs today: Fulow schedules it, chains it with other steps in a workflow, passes parameters to it, retries it, cancels it and shows every run in the occurrence log.

| Job | Does | Waits |
| --- | --- | --- |
| `AzureDataFactoryPipelineRunJob` | Runs a Data Factory pipeline with parameters, or reruns an earlier run from its failed activities | until Succeeded / Failed / Cancelled |
| `AzureDataFactoryPipelineRunStatusJob` | Reads a pipeline run once, with its activity runs | no |
| `DatabricksRunJob` | Jobs API `run-now` with job or notebook parameters | until the run terminates |
| `AwsGlueStartJobRunJob` | Starts a Glue job run with arguments and worker overrides | until it succeeds or fails |
| `AwsAthenaQueryJob` | Runs a query and returns its rows | until it succeeds or fails |
| `AwsEcsRunTaskJob` | Runs an ECS task (Fargate or EC2) | until it stops; a non-zero exit code fails the job |
| `AwsLambdaInvokeJob` | Invokes a Lambda function | the call itself |
| `GcpCloudRunJobExecuteJob` | Runs a Cloud Run job with overrides | until the execution completes |
| `AzureContainerAppsJobStartJob` | Starts a Container Apps job execution | until it succeeds or fails |
| `AzureFunctionInvokeJob` | Calls an HTTP-triggered function with its key | the call itself |
| `PowerBiDatasetRefreshJob`, `PowerBiDataflowRefreshJob`, `PowerBiExecuteDaxQueryJob`, `PowerBiExportReportJob`, `PowerBiRefreshHistoryJob` | Refreshes semantic models and dataflows, runs DAX queries, exports reports: see [Power BI](69-power-bi.md) | until the refresh or export ends |

## Azure Data Factory

Fulow does not replace Data Factory: the pipelines, linked services and integration runtimes stay as they are. Fulow adds what is hard to do in Data Factory alone: one schedule and one view across pipelines, Databricks jobs, SQL, files and APIs; dependencies on things outside the factory; alerts, approvals and retries in one place.

### Run a pipeline

```json
{
  "ConnectionName": "Prod",
  "ResourceGroup": "rg-data",
  "FactoryName": "adf-prod",
  "PipelineName": "LoadSales",
  "Parameters": { "date": "2026-12-21", "tables": ["orders", "customers"] },
  "TimeoutMinutes": 180
}
```

- The occurrence log shows each change of the run's status and the link to the run in Data Factory Studio.
- When the run ends, the result lists its activity runs: name, type, status, start, end, duration, error and output (cut to 2 KB). A workflow step after it can read, for example, the rows a copy activity wrote.
- A failed run fails the job with the errors of the activities that failed, so the failure page and alerts say what went wrong without opening the Azure portal.
- Cancelling the occurrence, or a timeout with `CancelOnTimeout`, cancels the pipeline run and the pipelines it started.
- `Wait: false` returns as soon as the run started; `AzureDataFactoryPipelineRunStatusJob` reads it later by `RunId`.

### Rerun from the failed activities

- **By hand:** set `ReferencePipelineRunId` to the failed run and `StartFromFailure: true` (or `StartActivityName` to start from one activity). Data Factory reruns it in recovery mode, in the same run group.
- **Automatically on retry:** with `RerunFromFailureOnRetry: true`, a failed run fails the job in a way the worker retries, up to the job's retry count. The retry does not start the pipeline from scratch: it reruns the failed run from its failed activities. The worker keeps the run id of each occurrence in its memory and, so that a retry on another worker instance finds it too, in the project's [key/value store](20-workflows.md#kv-nodes) under the namespace `fulow-cloud-jobs` for 7 days. That needs the worker's `Worker:Kv` settings; without them only a retry on the same instance reruns from failure.

Whatever the setting, a retried occurrence first looks at the run its earlier attempt started: while that run still runs, the retry waits for it instead of starting the pipeline a second time.

### Connection and permissions

Azure connections are configured on the worker and chosen with `ConnectionName`:

```json
"CloudJobsWorker": {
  "Azure": { "Prod": { "SubscriptionId": "...", "TenantId": "...", "ClientId": "...", "ClientSecret": "..." } }
}
```

Without a client secret the worker signs in with its managed identity (`ClientId` picks a user-assigned one). The identity needs the **Data Factory Contributor** role on the factory, or a custom role with `pipelines/createrun/action`, `pipelineruns/read`, `pipelineruns/cancel/action` and `pipelineruns/queryactivityruns/action` of `Microsoft.DataFactory/factories`.

## Waiting, timeouts and retries

Every waiting job reads the status every `PollIntervalSeconds` (the worker's default when empty), logs each change and ends when the run ends:

- a successful run returns the result;
- a failed or cancelled run fails the job without retries, since a retry would start another run (Data Factory's `RerunFromFailureOnRetry` is the exception);
- after `TimeoutMinutes` (capped by the worker's `MaxWaitMinutes`) the job fails and, with `CancelOnTimeout`, stops the run;
- a few failed status reads in a row (network, throttling) are tolerated before the job gives up and is retried.

Keep `MaxWaitMinutes` below the job consumers' `ExecutionTimeoutSeconds`, so the worker stops the remote run itself before the occurrence times out.

## Connections and secrets

Connections are configured under `CloudJobsWorker` (`Aws`, `Gcp`, `Azure`, `Databricks`, `AzureFunctions`, `PowerBi`) and picked with `ConnectionName`; the names appear as a drop-down in the job form. A job may fill connection fields with [secret references](30-secret-references.md) such as `{{secret:databricks-token}}`. `AllowInlineConnections: false` limits jobs to the configured connections.

The worker's README (`src/Workers/CloudJobsWorker/README.md`) lists every field and setting.
