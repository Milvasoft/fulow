---
id: power-bi
title: Power BI
sidebar_position: 22.2
description: Refresh Power BI semantic models and dataflows after the warehouse loads and wait until they finish, run DAX queries for checks, export reports to PDF, PowerPoint or Excel, and see Power BI models in the data lineage.
keywords: [power bi refresh, semantic model refresh, dataset refresh api, enhanced refresh, dataflow refresh, dax query, executequeries, export report pdf, paginated report, power bi orchestration, fabric, data lineage]
---

# Power BI

The [Cloud Jobs Worker](65-cloud-jobs-worker.md) runs Power BI work as workflow steps. The usual chain is: Data Factory or dbt loads the warehouse, then the Power BI semantic model is refreshed, then a DAX query checks the numbers, then the report goes out as a PDF. Every step waits for the one before it, so the report is never refreshed against half-loaded tables, and a failed refresh stops the chain and raises an alert instead of leaving yesterday's numbers on the dashboard.

| Job | Does | Waits |
| --- | --- | --- |
| `PowerBiDatasetRefreshJob` | Refreshes a semantic model (dataset): a plain refresh, or an enhanced one with tables, partitions, commit mode and parallelism | until Completed / Failed / Cancelled |
| `PowerBiDataflowRefreshJob` | Refreshes a dataflow (Gen1) | until the refresh transaction ends |
| `PowerBiExecuteDaxQueryJob` | Runs a DAX query on a semantic model and returns its rows | the call itself |
| `PowerBiExportReportJob` | Exports a Power BI report (PDF, PPTX, PNG) or a paginated report (also XLSX, DOCX, CSV, XML, MHTML, IMAGE) and stores the file with the run | until the export is ready |
| `PowerBiRefreshHistoryJob` | Reads a semantic model's refresh history, newest first | no |

In the workflow builder they are in the step panel under **Data**: **Power BI refresh**, **Power BI dataflow**, **DAX query** and **Power BI export**. The history job is picked as an inline task of the Cloud Jobs worker.

## Workspaces, models and reports by name

`Workspace`, `Dataset`, `Dataflow` and `Report` take either the id (a GUID) or the name. A name is looked up among the workspaces and items the identity can see; a name that is not found, or that more than one item has, fails the step at once with a message that says so. Ids are never looked up, so a step keeps working when someone renames the model.

## Refresh a semantic model

```json
{ "ConnectionName": "Prod", "Workspace": "Sales BI", "Dataset": "Sales Model", "TimeoutMinutes": 120 }
```

- The worker starts the refresh, reads its status every `PollIntervalSeconds` and writes each change to the occurrence log.
- When it ends, the result has the status, start and end time, `refreshDurationMs` and the job's own `DurationMs`.
- A failed, cancelled, disabled or timed-out refresh fails the step with Power BI's error, for example `ModelRefresh_ShortMessage_ProcessingError: Column 'Amount' cannot be found`. Such a failure is not retried, since a retry would start another refresh.
- `Wait: false` returns as soon as the refresh is accepted, with its request id in `RunId`.

### Enhanced refresh

Any of these options switches to the [enhanced refresh API](https://learn.microsoft.com/power-bi/connect-data/asynchronous-refresh), which needs a Premium, Premium per user or Fabric capacity. `Enhanced: true` uses it without options.

| Field | Meaning |
| --- | --- |
| `Objects` | Only these tables or partitions: `[{ "Table": "Sales", "Partition": "2026" }, { "Table": "Customers" }]` |
| `Type` | `Full` (default), `Automatic`, `DataOnly`, `Calculate`, `ClearValues`, `Defragment` |
| `CommitMode` | `Transactional` (default: everything or nothing) or `PartialBatch` |
| `MaxParallelism` | Most objects processed at once |
| `RetryCount` | Retries inside Power BI before the refresh fails |
| `ApplyRefreshPolicy`, `EffectiveDate` | Incremental refresh policy, and the date it treats as today |

An enhanced refresh reports each table and partition (`Details.objects`), its warnings (logged, and in `Details.warnings`) and the tables that failed. Cancelling the occurrence, or a timeout with `CancelOnTimeout`, stops it. A plain refresh cannot be stopped from outside: Power BI finishes it on its own.

## Refresh a dataflow

```json
{ "ConnectionName": "Prod", "Workspace": "Sales BI", "Dataflow": "Staging Flow" }
```

The worker starts the refresh and follows the refresh transaction it created until it succeeds or fails. Cancelling the occurrence cancels the transaction.

## Run a DAX query

```json
{ "ConnectionName": "Prod", "Workspace": "Sales BI", "Dataset": "Sales Model",
  "Query": "EVALUATE SUMMARIZECOLUMNS('Date'[Year], \"Sales\", [Total Sales])", "MaxRows": 1000 }
```

`Output` is the rows as objects. With `ShortColumnNames` (on by default) `Date[Year]` and `[Sales]` become `Year` and `Sales`. `Details.rowCount` and `Details.columns` describe them. The rows show in the step's table view and later steps read them as `steps.<key>.result.Output`, for example in a condition that stops the workflow when the total is zero, or in a quality check.

`ImpersonatedUserName` runs the query as that user, so row-level security applies. `MaxRows` is capped by the worker's `MaxDaxRows` (default 10000) and the rows by its `MaxResultBytes`; `OutputTruncated` says when rows were cut. A DAX error fails the step with Power BI's message, such as `Cannot find table 'Salez'`. The tenant setting **Dataset Execute Queries REST API** must be on.

## Export a report

```json
{ "ConnectionName": "Prod", "Workspace": "Sales BI", "Report": "Sales Report", "Format": "PDF",
  "Pages": ["ReportSection2"], "Filter": "Store/Territory eq 'NC'", "FileName": "sales-{{ formatDate(run.logicalDate, 'yyyy-MM-dd') }}.pdf" }
```

- A Power BI report exports to `PDF`, `PPTX` or `PNG`, with `Pages` (internal page names), a `Filter` in URL filter syntax and a `Bookmark`.
- A paginated report also exports to `XLSX`, `DOCX`, `CSV`, `XML`, `MHTML`, `IMAGE` and `ACCESSIBLEPDF`, with `Parameters` (`{ "Year": "2026" }`).
- The file is stored as a [file of the run](47-files.md); `Output.file` is its `fulow://` ref, so an email step can attach it. `RetentionDays` sets how long it is kept.
- Storing needs Fulow Files on the worker (the HTTP or gRPC transport, or `Worker:Files:ApiBaseUrl` and `ApiKey`); without it the step fails before it starts the export.
- Exporting needs a Premium, Embedded or Fabric capacity and the tenant setting **Export reports as PDF / PowerPoint / image**.

## Read the refresh history

`PowerBiRefreshHistoryJob` returns the newest `Top` refreshes (status, type, start and end, error). `FailOnLastFailed: true` fails the step when the newest refresh failed: a check for models refreshed by Power BI's own schedule.

## Lineage and asset triggers

Declare the refreshed model as a data asset the step writes, and the [lineage](67-data-assets.md) shows the path from the warehouse tables to Power BI. When the step panel has a Power BI refresh step with its workspace and model filled in, the **Data assets** section offers the key with one click: **Add powerbi.sales_bi.sales_model**. The key is `powerbi.<workspace>.<model>`, lower-cased, with spaces and other signs turned into `_` (`Satış Raporu` becomes `satis_raporu`); the worker returns the same key in `Details.assetKey`.

```json
{ "key": "refresh_sales_model", "assets": { "reads": ["dwh.mart.daily_sales"], "writes": ["powerbi.sales_bi.sales_model"] } }
```

An [asset trigger](67-data-assets.md#asset-triggers) on `powerbi.sales_bi.sales_model` then starts, for example, the workflow that exports and mails the report, right after each successful refresh.

## Connection and permissions

```json
"CloudJobsWorker": {
  "PowerBi": {
    "Prod": { "TenantId": "...", "ClientId": "...", "ClientSecret": "" }
  }
}
```

| Field | Meaning |
| --- | --- |
| `TenantId`, `ClientId`, `ClientSecret` | An Entra app registration (service principal). Put the secret in the worker's environment, or in a job with `{{secret:pbi-secret}}` |
| `ApiEndpoint` | Default `https://api.powerbi.com`; another for sovereign clouds, such as `https://api.powerbigov.us` |
| `Scope` | Default `https://analysis.windows.net/powerbi/api/.default` |

Without a client secret the worker signs in with `DefaultAzureCredential`: managed identity (`ClientId` picks a user-assigned one), workload identity on Kubernetes, or the environment.

In Power BI:

1. In the admin portal, turn on **Service principals can use Fabric APIs** (formerly *Allow service principals to use Power BI APIs*) for a security group that holds the app.
2. Add the app (or the group) to each workspace as **Member** or **Contributor**; refreshing needs at least Contributor.
3. The semantic model's data source credentials must be set in Power BI; a refresh without them fails with `DMTS_DatasourceHasNoCredentialError`.

The app needs no Power BI API permissions in Entra: the tenant setting and the workspace role decide. A 401 or 403 answer fails the step with a hint about both.

## Related Topics

- [Cloud Jobs Worker](65-cloud-jobs-worker.md)
- [Data Assets and Lineage](67-data-assets.md)
- [dbt](66-dbt.md)
- [Files](47-files.md)
