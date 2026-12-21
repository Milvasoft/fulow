---
id: data-assets
title: Data Assets and Lineage
sidebar_position: 55.5
description: Declare the tables, files and models workflow steps read and write, see when each was last materialized and by which run, find stale assets in the lineage graph, and start workflows when assets are refreshed.
keywords: [data assets, data lineage, materialization, asset trigger, stale data, data freshness, dagster assets, kestra, data orchestration, logical date]
---

A data asset is something a workflow produces or uses: a table, a file, a dbt model, a report. A step declares the assets it reads and writes; when the step completes, Fulow records a **materialization** of every asset it writes. From these Fulow shows when each asset was last refreshed and by which run, draws the lineage between assets, marks assets whose sources are newer than they are, and starts workflows when assets are refreshed.

### Declaring assets on a step

Any step can have `assets`, with up to 20 keys in each list:

```json
{
  "key": "build_mart",
  "nodeType": "Task",
  "jobId": "...",
  "assets": {
    "reads": ["dwh.orders", "dwh.customers"],
    "writes": ["mart.daily_sales"]
  }
}
```

A key is a lowercase dotted name: letters, digits, `_` and `-`, parts separated by dots, up to 10 parts and 200 characters (`dwh.mart.daily_sales`, `s3.raw.events`). The same key means the same asset in every workflow of the project. Saving a workflow refuses a key that does not match, a key listed twice, or more than 20 keys in a list.

In the builder, the step panel has a **Data assets** section with **Reads** and **Writes**; it suggests the keys the project already has. In YAML the same field is `assets: { reads: [...], writes: [...] }`. The MCP tool `update_workflow_step` takes `assets` too, and Git sync keeps them in the workflow file.

Steps inside a For each or a Try / catch body can declare assets as well.

### Materializations

When a step that writes assets completes successfully, Fulow records, for each asset it writes:

| Field | Value |
|-------|-------|
| asset key | The key |
| workflow, run, step | The workflow, the run and the step that wrote it |
| materialized at | When the step completed |
| logical date | The run's `run.logicalDate` (set by schedules and [backfills](20-workflows.md#backfill)), when it has one |
| row count | Read from the step's result: a JSON array's length, a `rowCount`, `row_count`, `rowsAffected` or `affectedRows` number, or the length of a `rows` list. Empty when the result says nothing about rows |

The record is written in the same transaction as the step's state. A step that fails, is skipped or is cancelled records nothing, and test runs from the editor record nothing. Each asset keeps its newest 500 materializations; older ones are deleted.

### The Assets page

**Assets** in the main menu lists the assets of the project: those a run has materialized and those a current workflow version declares. For each it shows when it was last refreshed, the run's logical date, the workflow and run that refreshed it, that run's status, and whether the asset is stale. The search finds an asset by its key or by the name of the workflow that writes it; **Stale only** keeps the stale ones. **Lineage** switches the table to the graph of all assets.

An asset's own page shows its latest materializations (time, logical date, workflow and run, run status, rows), the steps that write and read it, and the lineage around it, three assets up and down. A click on an asset in the graph opens it; a click on a step opens its workflow.

### Lineage and staleness

The lineage comes from the current workflow versions: an edge goes from an asset to every step that reads it, and from a step to every asset it writes. An asset that runs materialized but no current version declares is shown on its own.

An asset is **stale** when an asset it is made from (one read by a step that writes it) was materialized after it. The page names those upstream assets. An asset that was never materialized is not stale; it has no materialization at all. A step that reads and writes the same asset does not make it stale.

### Asset triggers

An `Asset` trigger (`WorkflowTriggerKind` 11) starts a run when assets are materialized:

| Setting | Meaning |
|---------|---------|
| `assets` | 1 to 20 asset keys to watch |
| `mode` | `any` (default): every materialization of one of the assets starts a run. `all`: a run starts once every asset has been materialized since the trigger last fired; then it waits for all of them again |
| `condition`, `inputTemplate` | As for other event triggers |

The run's input is:

```json
{
  "assets": [
    { "assetKey": "dwh.orders", "workflowId": "...", "runId": "...", "stepKey": "load", "logicalDate": "2026-12-20T00:00:00Z", "at": "2026-12-21T06:02:11Z", "rowCount": 1250 }
  ],
  "asset": { "assetKey": "dwh.orders", "...": "the materialization that completed the set" },
  "logicalDate": "2026-12-20T00:00:00Z",
  "depth": 0
}
```

The run gets the same `run.logicalDate` as the materialization that started it, so a downstream workflow loads the same day as its upstream one, in backfills too. In `all` mode it is the logical date of the last materialization, or the latest one among them.

Asset triggers are driven by the engine, right after it records the materializations; nothing polls. A materialization starts at most one run per trigger. A workflow is never started by an asset it writes itself: saving such a trigger is refused, and a materialization written by the trigger's own workflow is skipped. A chain of triggers stops at `EventTriggers:MaxFlowDepth` (default 5), like flow triggers.

**Test** on the trigger form shows the latest materialization of each watched asset and what the run's input would be.

Asset triggers are set on the **Triggers** tab, by the API, by the CLI (`kind: Asset`), by Git sync and by the MCP tools `create_trigger` and `update_trigger` (`kind: asset`).

### API

| Endpoint | Returns | Permission |
|----------|---------|------------|
| `PATCH /api/v1/workflows/assets` | The assets, with `searchTerm`, `staleOnly`, `pageNumber`, `rowCount` | `WorkflowManagement.List` |
| `GET /api/v1/workflows/assets/detail?key=...&take=50` | One asset with its materializations, newest first | `WorkflowManagement.Detail` |
| `GET /api/v1/workflows/assets/lineage?key=...&depth=3` | The lineage graph: nodes (assets and steps) and edges (`reads`, `writes`); without `key`, the whole project | `WorkflowManagement.Detail` |

### MCP tools

| Tool | What it does |
|------|--------------|
| `list_assets` | The assets with their last materialization, run status, logical date, writers, readers and stale flag |
| `get_asset_lineage` | The lineage graph; with `key`, the part around one asset and its latest materializations |

### Related Topics

- [Workflows](20-workflows.md#trigger-kinds)
- [Event Triggers](58-event-triggers.md)
- [dbt](66-dbt.md)
- [Power BI](69-power-bi.md#lineage-and-asset-triggers)
- [MCP Server](25-mcp-server.md)
