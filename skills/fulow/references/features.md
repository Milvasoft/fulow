# Feature map

Everything Fulow can do, what it is for, and the page that explains it. Find the feature here, then read the page before you answer or build: with the MCP server call `docs_search`; without it open `https://portal.milvasoft.com/docs/fulow/<page>` or `docs/portaldocs/` in the repository `github.com/Milvasoft/fulow`. If something is not in this map or on its page, say that you did not find it; do not make up a setting.

## Start

| Page | For |
|---|---|
| `introduction` | What Fulow is, when it fits and when it does not |
| `quick-start` | Running in minutes with Docker Compose |
| `core-concepts` | Jobs, occurrences, workers, architecture |
| `ui-screenshots` | What each dashboard page shows |
| `keyboard-shortcuts` | Command palette (Ctrl+K) and shortcuts |
| `fulow-doc-guide` | Index of the documentation |

## Scheduling and jobs

| Page | For |
|---|---|
| `scheduling` | Cron with seconds, one-time runs, missed runs, priority, overlapping runs |
| `time-zones` | Run at a local time, daylight saving time |
| `exclusion-calendars` | Skip holidays, weekends, maintenance days |
| `reliability` | Retries, dead letter queue, lost workers, auto-disable |
| `concurrency-and-rate-limits` | Runs at once per customer, one limit across jobs, calls per minute to an API |
| `secret-references` | `{{secret:name}}`, HashiCorp Vault, Azure Key Vault |
| `external-schedulers` | Show Hangfire and Quartz.NET jobs in Fulow without moving them |
| `importing` | Move in from n8n, Kestra, crontab, Kubernetes CronJobs, Hangfire, Quartz.NET, Temporal |

## Workflows

| Page | For |
|---|---|
| `workflows` | Steps, branches, loops, approvals, waiting, sub-workflows, expressions, retries, tests, drafts and versions |
| `event-triggers` | Start on database changes, broker messages, WebSockets, new files; Git sync |
| `data-assets` | Tables and files steps read and write, materializations, stale assets, lineage, asset triggers |
| `forms-and-chat` | Public form or chat page, chat widget for a site |
| `workflow-endpoints` | Serve a workflow as an HTTP API with OpenAPI |
| `connectors` | Gmail, Slack, Google Sheets, GitHub, Jira, Stripe, WhatsApp and more; OAuth sign-in; own connectors from OpenAPI |
| `files` | Pass files between steps, `fulow://` references, uploads |
| `browser-workflows` | Headless browser and web scraping |
| `apps` | Internal tools and pages on top of workflows |

## Workers

| Page | For |
|---|---|
| `your-first-worker` | A first .NET worker, step by step |
| `implementing-jobs` | Job data, dependency injection, cancellation, errors, results |
| `durable-execution` | A job that sleeps for days or waits for an event without holding a worker |
| `local-job-testing` | Unit test jobs without infrastructure |
| `other-language-workers` | Node.js, Python, Go, Java, PHP, Rust, Ruby |
| `http-worker` | HTTP calls, web scraping |
| `sql-worker` | Queries and stored procedures; Synapse, Fabric, Snowflake, BigQuery, ClickHouse, DuckDB, Databricks SQL |
| `dbt` | dbt build/run/test as jobs, per-model results |
| `schema-changes` | Snapshot a database schema (tables, columns, keys, indexes, views, procedures, triggers) after each deploy and report what changed, breaking changes marked |
| `email-worker` | SMTP mail with attachments |
| `command-worker` | Allow-listed programs and scripts |
| `python-and-notebooks` | Python packages with uv (list, requirements.txt, PEP 723), Jupyter notebooks with papermill |
| `cloud-jobs-worker` | Azure Data Factory pipelines (rerun from failure), Databricks, AWS Glue/Athena/ECS/Lambda, Cloud Run, Container Apps, Azure Functions |
| `power-bi` | Power BI semantic model and dataflow refreshes that wait for the result, DAX queries as checks, report exports to PDF, PowerPoint or Excel, Power BI models in the lineage |
| `maintenance-worker` | Retention and clean-up of Fulow's own data |
| `reporter-worker` | Jobs that make the metric reports |
| `reports` | Reading the metric reports |
| `worker-gateway` | Workers over HTTP with an API key, no broker |
| `worker-transports` | Broker, HTTP or gRPC: which to choose |

## AI

| Page | For |
|---|---|
| `ai-worker` | Prompts as jobs, AI connections, usage, budgets |
| `ai-assistant` | Ask and act in the dashboard, approval mode |
| `ai-drafting` | Build or fix a workflow with the assistant |
| `ai-memory` | What the assistant remembers |
| `background-agent` | Investigates failures on its own |
| `ai-evaluations` | Compare prompts and models |
| `knowledge-bases` | Search documents by meaning (RAG) |
| `local-models` | Ollama, vLLM, llama.cpp, small models |
| `mcp-server` | Claude Code, Cursor, Copilot and others on Fulow |
| `fulow-skill` | This skill |

## As code

| Page | For |
|---|---|
| `jobs-as-code` | CLI, Terraform, promotion from test to prod |
| `kubernetes-operator` | Jobs and workflows as Kubernetes resources |
| `api-keys` | Keys for CI, scripts, MCP clients |

## Running Fulow

| Page | For |
|---|---|
| `configuration` | Every setting of the API and the workers |
| `deployment` | Compose files, first-run setup, dashboard in its own container |
| `kubernetes-helm` | Helm chart, autoscaling with KEDA |
| `using-kafka` | Kafka instead of RabbitMQ |
| `scaling` | More API replicas and workers |
| `monitoring` | Health checks, metrics, logs, OpenTelemetry |
| `alerting` | Email, Slack, Teams, Telegram, Google Chat, webhooks |
| `maintenance` | Retention and database care |
| `operations-runbook` | Sizing, backup and restore, incidents, upgrades |
| `adoption-guide` | Bring Fulow into a company step by step |
| `upgrading-to-v2` | From 1.6.x |

## Security and teams

| Page | For |
|---|---|
| `security` | Sign-in, SSO (OpenID Connect, LDAP), TLS, hardening |
| `security-defaults-upgrade` | Defaults changed in December 2026 and how to undo each |
| `enterprise-features` | Users, roles, permissions, activity log |
| `projects` | Several teams in one installation |

## Often asked

- **Which way to start work?** At a time: a job's or workflow's schedule. On an event: a trigger. From a program that needs the answer: an endpoint. From a person: a form, a chat or an app.
- **Job or workflow?** One piece of work: a job. Several steps, waiting, branches, approval: a workflow.
- **State between runs:** the key/value store (`get_kv_entry`, the KvStore node, `context.Kv`). Files: the file store. Documents to search: a knowledge base.
- **Limit what runs at once:** concurrency policy of the job, a concurrency key (per customer), a concurrency group across jobs, a rate limit for an API (`save_rate_limit`, then name it in the `rateLimits` of each job or step), `MaxParallelJobs` of the worker.
- **Cost and licence:** Apache-2.0, every feature is free. AI calls are paid to the provider you connect.
