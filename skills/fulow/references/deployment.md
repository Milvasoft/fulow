# Installing and operating Fulow

## Pick a setup

| Setup | Needs | When |
|---|---|---|
| `deploy/compose/standalone.yml` | PostgreSQL | Smallest. Workers connect over HTTP or gRPC with an API key. |
| `deploy/compose/all-in-one.yml` | PostgreSQL, Redis, RabbitMQ, file storage | One server, or to try it. Includes the HTTP, SQL, email, AI, maintenance and reporter workers; the command worker with `--profile command`. |
| Helm chart `oci://ghcr.io/milvasoft/charts/fulow` | A cluster | Production on Kubernetes, several API replicas, autoscaling workers (KEDA). |
| `split.yml` on top of a compose file, or the `milvasoft/fulow-ui` image | | The dashboard in its own container, the API not public. |

```bash
curl -O https://raw.githubusercontent.com/Milvasoft/fulow/master/deploy/compose/all-in-one.yml
docker compose -f all-in-one.yml up -d
docker compose -f all-in-one.yml logs api | grep "setup token"
```

Open `http://localhost:5000`, enter the token and choose the password of `rootuser`. There is no default password. The port is on loopback only: put a TLS reverse proxy in front before opening it (`FULOW_PORT`, `FULOW_BIND`, `FULOW_VERSION` change the defaults).

## Configuration

Every setting of `appsettings.json` is also an environment variable with `__` between levels: `FulowConfig__RabbitMQ__Host`. Look settings up in the `configuration` page instead of guessing a name; an unknown key is ignored silently.

| Setting | Meaning |
|---|---|
| `ConnectionStrings:DefaultConnectionString` | PostgreSQL |
| `FulowConfig:Transport:Type` | `RabbitMQ`, `Kafka` or `Postgres`. Every direct worker must use the same. |
| `FulowConfig:Coordination:Type` | `Redis` or `Postgres` |
| `FulowConfig:Redis:KeyPrefix` | Must equal the workers' `Worker:Redis:KeyPrefix`, or cancelling does not reach them |
| `FulowConfig:RabbitMQ:QueueType` | `Classic` or `Quorum`, the same on API and workers |
| `FulowConfig:BasePath` | Serve under a path such as `/fulow` |
| `FileStore:Provider` | Local disk, S3-compatible or Azure Blob |

## Health and monitoring

- API: `/api/v1/healthcheck/live`, `/ready`, `/startup`. Console workers write `/tmp/live` and `/tmp/ready` when `Worker:HealthCheck:Enabled` is true.
- OpenTelemetry metrics and Prometheus scraping: `monitoring` page. Alerts (email, Slack, Teams, Telegram, Google Chat, webhooks): `alerting` page.
- Through tools: `get_system_health`, `get_queue_stats`, `get_resource_usage`.

## Before production

Back up PostgreSQL and the secrets volumes (without the keys stored secrets cannot be read), set retention with the maintenance worker, put TLS in front, give people roles instead of sharing `rootuser`, pin image versions. The `operations-runbook` page has the full checklist, sizing, backup and restore, incident steps and the upgrade procedure.

## Upgrading

Back up, upgrade the API first, then the workers. Migrations run when the API starts. Coming from 1.6.x read `upgrading-to-v2`; from Milvaion names, `docs/githubdocs/MIGRATING-TO-FULOW.md`.
