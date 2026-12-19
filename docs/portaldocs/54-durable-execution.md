---
id: durable-execution
title: Durable Execution
sidebar_position: 54
description: Write jobs that sleep for days or wait for an event without holding a worker, and go on where they stopped.
---

# Durable Execution

A durable job can sleep for days or wait for an outside event without holding a worker, and pick up where it stopped. Steps that already finished are not run again: their results are replayed from checkpoints.

```csharp
public class OrderJob : IAsyncJob<OrderData>
{
    public async Task ExecuteAsync(IJobContext ctx)
    {
        var order = ctx.GetData<OrderData>();

        // Runs once; on later runs the recorded result is returned.
        var chargeId = await ctx.StepAsync("charge", _ => payments.ChargeAsync(order));

        // Short sleeps (10 s or less) wait in the worker. Longer ones free the worker.
        await ctx.SleepAsync(TimeSpan.FromHours(24));

        // Suspends until the event arrives or the timeout passes.
        var approval = await ctx.WaitForEventAsync("order.approved", TimeSpan.FromDays(3), correlation: order.Id);

        if (!approval.Received)
        {
            await ctx.StepAsync("refund", _ => payments.RefundAsync(chargeId));
            return;
        }

        await ctx.StepAsync("ship", _ => shipping.ShipAsync(order, approval.GetPayload<Approval>()));
    }
}
```

## How it works

1. Each durable call (`StepAsync`, `SleepAsync`, `WaitForEventAsync`) gets a position: 0, 1, 2 and so on. When a step finishes, the worker reports its result to the API at once.
2. At a long sleep or an event wait, the occurrence becomes **Suspended**. The worker acknowledges the message and is free for other jobs.
3. When the timer is due, the event arrives or the wait times out, the API sends the occurrence again. The job code runs from the start. Every call that already finished returns its recorded result straight away, so the code reaches the point where it stopped without repeating side effects.

A resumed run goes through the [concurrency and rate limits](./53-concurrency-and-rate-limits.md) again, like any other run.

## Sending events

Events use the same endpoint as workflow event waits:

```http
POST /api/v1/workflows/events
{ "eventName": "order.approved", "correlation": "ord-1001", "payload": { "approvedBy": "ayse" } }
```

- An event goes to every suspended occurrence of the project that waits for that name. A wait with a correlation only takes an event with the same correlation. A wait without one takes any event of that name.
- An event that arrives a moment before the wait is reported (up to 10 seconds) still counts.
- A second event for a wait that already got one is ignored.

On the occurrence page, the **Durable steps** card shows every checkpoint and what the occurrence waits for. **Send event** opens a panel with the name and correlation filled in.

## Rules for durable code

- **Same path on every run.** The code between durable calls runs again on each resume. Read the clock, random numbers and outside data inside a step, not around it. Do not reorder, rename or remove steps while occurrences are still suspended. If a resumed run makes a different call at a position, the occurrence fails permanently with a message that names both calls.
- **One call at a time.** Await each durable call before the next one. Parallel durable calls are refused.
- **Do not swallow the suspension.** `SleepAsync` and `WaitForEventAsync` stop the code by throwing. If your code catches it anyway, the occurrence still suspends, and later durable calls in that run are refused.
- **Small results.** A step result is stored as JSON, up to 256 KB. Store large data in files or the key/value store and return a reference.
- At most 1000 durable calls per occurrence.

## Cancelling

A suspended occurrence can be cancelled from its page or with `POST /api/v1/jobs/occurrences/cancel`. It ends as Cancelled and is not resumed.

## Testing without a broker

`JobTestRunner` can play the resume:

```csharp
var runner = JobTestRunner.For(new OrderJob()).WithJobData(order);

var first = await runner.RunAsync();                       // Suspended at the sleep
var second = await runner.ResumeFrom(first).RunAsync();    // Suspended at the wait
var third = await runner.ResumeFrom(second, """{"approvedBy":"ayse"}""").RunAsync(); // Completed
```

`ResumeFrom(result)` without a payload plays the wait as timed out.

## Workers and SDK versions

All language SDKs speak the same protocol. It is documented in `WORKER-PROTOCOL.md` under "Durable execution". Every instance of a worker that runs durable jobs must use an SDK that supports it. If a resumed occurrence reaches an older worker, it fails permanently with a message asking you to update the SDK, instead of running the job again from scratch.

A new attempt of a workflow step starts without checkpoints.
