---
id: concurrency-and-rate-limits
title: Concurrency and Rate Limits
sidebar_position: 53
description: Limit how many runs of a job are active per customer, share one limit between jobs and workflows, and keep to the rate limit of an external API.
---

# Concurrency and Rate Limits

Fulow decides before a run goes to a worker whether it may start. These settings let you control that decision:

- **Concurrency keys:** how many runs of a job may be active at once, counted separately for each customer, tenant or document.
- **Concurrency groups:** one limit shared by several jobs and workflows, for example "at most 5 runs against the ERP at once".
- **Rate limits:** a number of units per second, minute, hour or day, shared by the jobs, workflow steps and worker code that use the same external API.

A run that may not start yet is not lost. It stays **Queued** and shows a hold reason, such as *Waiting for a run of key 'acme' to finish* or *Rate limit 'stripe-api' is spent until 10:42:00*. It is sent as soon as it fits. Jobs that use none of these settings work as before.

## Concurrency per key

On the job form (or in the workflow settings), set:

| Field | Meaning |
|---|---|
| Concurrency key | An expression that picks the key of a run from its input, for example `{{ input.customerId }}`. Leave it empty to treat the whole job as one key. |
| Max concurrent runs | How many runs of one key may be active at once. Empty means 1. |
| Concurrent execution policy | What happens to a run that does not fit (see below). |

| Policy | A run that does not fit… |
|---|---|
| Skip | is not created. |
| Queue | waits Queued until a run of the same key ends. |
| GroupRoundRobin | waits, and waiting runs are released one key at a time, so one busy customer cannot starve the others. |
| CancelInProgress | cancels the oldest active runs of the same key, then starts. Use it when only the latest input matters. |
| CancelNewest | is recorded as Cancelled with the reason; the active runs carry on. |

## Concurrency groups

Create a group under **Settings → Limits** with a name and a maximum number of runs, for example `erp-db` with 5. Then put the group name in the **Concurrency group** field of every job and workflow that should share it. Their runs count against the group together, on top of their own per-key limit.

## Rate limits

Create a rate limit under **Settings → Limits**:

| Field | Meaning |
|---|---|
| Name | How jobs refer to it, for example `stripe-api`. |
| Limit and window | Units allowed per second, minute, hour or day. The window is fixed: it starts again at the start of each second, minute, hour or day. |
| Per key | Count each key value separately, for example per customer. The job then gives the key, such as `{{ input.customerId }}`. |

A job or workflow step lists the limits each run spends from, with the units per run (default 1). Before a run is sent, Fulow spends the units of every limit it lists. If one of them is spent, the run waits Queued until that window frees. Retries spend again.

The Limits page shows the live usage of every limit and refreshes every few seconds.

### Spending from worker code

Code that calls an API several times in one run can spend units itself:

```http
POST /api/v1/limits/rate/consume
{ "name": "stripe-api", "key": "acme", "units": 1 }
```

The answer says whether the units were spent and, if not, how long to wait before trying again. The API key needs the `ExecutionLimitManagement.Consume` permission.

## Where it is enforced

Every way a run can start passes the same gate: the scheduler, manual triggers, retries, workflow steps and resumed [durable](./54-durable-execution.md) runs. Held runs are released by a background service on each API instance, so limits hold across instances. Rate limit counters live in Redis, or in PostgreSQL when Redis is not used.

The MCP server has tools to read and manage limits as well.
