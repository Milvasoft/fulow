# Writing workers

A worker is a process you write that registers job types with Fulow and runs them. First check whether a built-in worker already does the work (`references/built-in-workers.md`): an HTTP call, SQL, an email or a short script needs no worker of its own.

## .NET

```bash
dotnet new install Milvasoft.Templates.Fulow
dotnet new fulow-console-worker -n MyCompany.BillingWorker   # or fulow-api-worker, with HTTP health endpoints
```

```csharp
// Program.cs
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddScoped<IBillingService, BillingService>();
builder.Services.AddFulowWorkerWithJobs(builder.Configuration);   // finds every job class; keep it last
var host = builder.Build();
return await host.RunFulowWorkerAsync();

// Jobs/GenerateInvoiceJob.cs
public class GenerateInvoiceJob(IBillingService billing) : IAsyncJobWithResult<InvoiceJobData, InvoiceResult>
{
    public async Task<InvoiceResult> ExecuteAsync(IJobContext context)
    {
        var data = context.GetRequiredData<InvoiceJobData>();      // bad data fails at once, without retries

        if (data.OrderId <= 0)
            throw new PermanentJobException("orderId must be positive.");

        context.LogInformation($"Creating the invoice of order {data.OrderId}");

        return await billing.CreateAsync(data.OrderId, context.CancellationToken);
    }
}
```

- Interfaces: `IAsyncJob`, `IAsyncJobWithResult<TResult>`, and the typed `IAsyncJob<TData>`, `IAsyncJobWithResult<TData, TResult>`, whose data class gives the dashboard its job data form. The sync `IJob` forms exist; prefer async.
- `context`: `OccurrenceId`, `Job`, `CancellationToken`, `GetRequiredData<T>()`, `GetDataOrNew<T>()`, `GetData<T>()`, `LogInformation/LogWarning/LogError`, `Files` (file store), `Kv` (key/value store), and for durable jobs `StepAsync`, `SleepAsync`, `WaitForEventAsync`.
- Settings per job are in `JobConsumers:<JobClassName>`: `ConsumerId`, `MaxParallelJobs`, `ExecutionTimeoutSeconds`, `MaxRetries`, `BaseRetryDelaySeconds`.
- Worker settings are in `Worker`: `WorkerId` (the same on every replica; jobs name it), `MaxParallelJobs`, `Transport`, `RabbitMQ`, `Redis`, `HealthCheck`. As environment variables: `Worker__RabbitMQ__Host`.
- Test without any infrastructure: `JobTestRunner.For(new MyJob()).WithJobData(data).WithTimeout(10).RunAsync()` from `Milvasoft.Fulow.Sdk.Worker.Testing`, then check `result.Status`.

## Other languages

| Language | Install | Handler |
|---|---|---|
| Node.js 20+ | `npm install @milvasoft/fulow-worker` | `worker.addJob('Name', async ctx => …)`, `worker.start()` |
| Python 3.10+ | `pip install fulow-worker` | `@worker.job("Name")`, `worker.run()` |
| Go 1.25+ | `go get github.com/Milvasoft/fulow/sdks/go/fulow` | `worker.Handle("Name", func(ctx, job) (any, error))`, `worker.Run(ctx)` |
| Java 17+ | Maven `com.milvasoft:fulow-worker` | `worker.job("Name", ctx -> …)`, `worker.run()` |
| PHP 8.2+ | `composer require milvasoft/fulow-worker` | `$worker->job('Name', function (JobContext $ctx) …)`, `$worker->run()` |
| Rust 1.89+ | `cargo add fulow-worker` | `worker.handle("Name", \|ctx\| async move …)?`, `worker.run_until_signal()` |
| Ruby 3.1+ | `gem install fulow-worker` | `worker.job("Name") { \|ctx\| … }`, `worker.run` |

```python
from fulow import JobContext, PermanentJobError, Worker

worker = Worker(worker_id="mail-worker", rabbitmq_url="amqp://guest:guest@localhost:5672/", redis_url="redis://localhost:6379")

@worker.job("SendEmailJob")
async def send_email(ctx: JobContext) -> dict:
    if not (ctx.data or {}).get("to"):
        raise PermanentJobError('Job data needs "to".')
    ctx.log(f"Sending to {ctx.data['to']}")
    return {"sent": True}

worker.run()
```

Without a broker, over HTTPS only:

```python
from fulow import HttpOptions, Worker

worker = Worker(worker_id="mail-worker", transport="http",
                http=HttpOptions(base_url="https://fulow.example.com", api_key=os.environ["FULOW_API_KEY"]))
```

Settings can come from the environment: `FULOW_WORKER_ID`, `FULOW_RABBITMQ_URL`, `FULOW_REDIS_URL`, `FULOW_EXECUTION_TIMEOUT_SECONDS`; for the gateway `FULOW_TRANSPORT=http`, `FULOW_BASE_URL` and `FULOW_API_KEY`; for Kafka `FULOW_TRANSPORT=kafka` and `FULOW_KAFKA_BOOTSTRAP_SERVERS`. In Python the worker reads them with `Worker(WorkerOptions.from_env())`. Page: `other-language-workers`; each SDK's README under `sdks/` has the full reference.

## How a job ends (every language)

| The handler | Outcome |
|---|---|
| returns | Completed; the value is the result (workflow steps read it) |
| throws | Retried with exponential backoff, then Failed and in the dead letter queue |
| throws the permanent error (`PermanentJobException`, `PermanentJobError`, `fulow.Permanentf` …) | Failed at once, no retry |
| throws the retry-after error (`RetryAfterException(at, message)` …) | In a workflow the step runs again at that time; a standalone job ends Failed |
| runs past its timeout | TimedOut |

Rules: delivery is at least once, so make handlers idempotent (the occurrence id stays the same across retries); pass the cancellation token on everywhere; never log secrets.

## Connecting a worker

| Transport (`Worker:Transport:Type`) | When |
|---|---|
| `RabbitMQ` (default), `Kafka` | Next to the broker. Needs the broker and Redis. Must match the API's transport. |
| `Http` | Only HTTPS to the API is possible, or the API runs on PostgreSQL alone. Needs `Worker:Http:BaseUrl` and an API key with `WorkerGateway.Connect`. |
| `Grpc` | Like `Http`, pushed over one HTTP/2 stream; the API needs `WorkerGateway:Grpc:Enabled=true`. |

`standalone.yml` (PostgreSQL only) accepts only `Http` and `Grpc` workers.

## Then

Start the worker, find it with `list_workers`, and create a job with its `workerId` and the job class or registered name as `selectedJobName`.
