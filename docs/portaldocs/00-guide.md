---
id: fulow-doc-guide
title: Documentation Guide
sidebar_position: 0
description: Documentation guide of Fulow.
---

<p align="center">
  <img src={require('./src/logo256.png').default} alt="Fulow" />
</p>

# Fulow Documentation

Welcome to the official Fulow documentation. This documentation will help you understand, set up, and operate Fulow - a distributed job scheduling system.

## Documentation Structure

### Start

| Document | Description |
|----------|-------------|
| [Introduction](01-introduction.md) | What Fulow is, when it fits and when it does not |
| [Quick Start](02-quick-start.md) | Running in minutes with Docker Compose |
| [Core Concepts](03-core-concepts.md) | Jobs, occurrences, workers, architecture |
| [Dashboard Screenshots](13-dashboard-screenshots.md) | What each dashboard page shows |
| [Keyboard Shortcuts](51-keyboard-shortcuts.md) | Command palette (Ctrl+K) and shortcuts |

### Scheduling and jobs

| Document | Description |
|----------|-------------|
| [Scheduling Options](31-scheduling.md) | Cron with seconds, one-time runs, missed runs, priority, overlapping runs |
| [Time Zones](32-time-zones.md) | Run at a local time, daylight saving time |
| [Exclusion Calendars](33-exclusion-calendars.md) | Skip holidays, weekends, maintenance days |
| [Reliability](08-reliability.md) | Retries, dead letter queue, lost workers, auto-disable |
| [Concurrency and Rate Limits](53-concurrency-and-rate-limits.md) | Runs at once per customer, one limit across jobs, calls per minute to an API |
| [Secret References](30-secret-references.md) | `{{secret:name}}`, HashiCorp Vault, Azure Key Vault |
| [External Scheduler Integration](18-external-scheduler.md) | Show Hangfire and Quartz.NET jobs in Fulow without moving them |
| [Importing from Other Schedulers](44-importing.md) | Move in from n8n, Kestra, crontab, Kubernetes CronJobs, Hangfire, Quartz.NET, Temporal |

### Workflows

| Document | Description |
|----------|-------------|
| [Workflows](20-workflows.md) | Steps, branches, loops, approvals, waiting, sub-workflows, expressions, retries, tests, drafts and versions |
| [Event Triggers](58-event-triggers.md) | Start on database changes, broker messages, WebSockets, new files; Git sync |
| [Data Assets and Lineage](67-data-assets.md) | Tables and files steps read and write, materializations, stale assets, lineage graph, asset triggers |
| [Forms and Chat](49-forms-and-chat.md) | Public form or chat page, chat widget for a site |
| [Workflow Endpoints](50-workflow-endpoints.md) | Serve a workflow as an HTTP API with OpenAPI |
| [Connectors](39-connectors.md) | Gmail, Slack, Google Sheets, GitHub, Jira, Stripe, WhatsApp and more; OAuth sign-in; own connectors from OpenAPI |
| [Files for Jobs and Workflows](47-files.md) | Pass files between steps, `fulow://` references, uploads |
| [Browser Steps in Workflows](52-browser-workflows.md) | Headless browser and web scraping |
| [Apps](57-apps.md) | Internal tools and pages on top of workflows |

### Workers

| Document | Description |
|----------|-------------|
| [Your First Worker](04-your-first-worker.md) | A first .NET worker, step by step |
| [Implementing Jobs](05-implementing-jobs.md) | Job data, dependency injection, cancellation, errors, results |
| [Durable Execution](54-durable-execution.md) | A job that sleeps for days or waits for an event without holding a worker |
| [Local Job Testing](23-local-job-testing.md) | Unit test jobs without infrastructure |
| [Workers in Other Languages](26-other-language-workers.md) | Node.js, Python, Go, Java, PHP, Rust, Ruby |
| [HTTP Worker](14-http-worker.md) | HTTP calls, web scraping |
| [SQL Worker](15-sql-worker.md) | Queries and stored procedures; Synapse, Fabric, Snowflake, BigQuery, ClickHouse, DuckDB, Databricks SQL |
| [dbt](66-dbt.md) | dbt build, run and test as jobs, with per-model results |
| [Schema Changes](68-schema-changes.md) | Snapshot a database schema after each deploy and report what changed |
| [Email Worker](16-email-worker.md) | SMTP mail with attachments |
| [Command Worker](27-command-worker.md) | Allow-listed programs and scripts |
| [Python and Notebooks](64-python-and-notebooks.md) | Python packages with uv, Jupyter notebooks with papermill |
| [Cloud Jobs Worker](65-cloud-jobs-worker.md) | Azure Data Factory, Databricks, AWS Glue/Athena/ECS/Lambda, Cloud Run, Container Apps, Azure Functions |
| [Power BI](69-power-bi.md) | Semantic model and dataflow refreshes that wait until they finish, DAX queries, report exports to PDF/PowerPoint/Excel |
| [Maintenance Worker](17-maintenance-worker.md) | Retention and clean-up of Fulow's own data |
| [Reporter Worker](21-reporter-worker.md) | Jobs that make the metric reports |
| [Metric Reports](22-reports.md) | Reading the metric reports |
| [Worker Gateway](37-worker-gateway.md) | Workers over HTTP with an API key, no broker |
| [Choosing a Worker Transport](46-worker-transports.md) | Broker, HTTP or gRPC: which to choose |

### AI

| Document | Description |
|----------|-------------|
| [AI Worker](35-ai-worker.md) | Prompts as jobs, AI connections, usage, budgets |
| [AI Assistant](36-ai-assistant.md) | Ask and act in the dashboard, approval mode |
| [Drafting with AI](59-ai-drafting.md) | Build or fix a workflow with the assistant |
| [Assistant Memory](60-ai-memory.md) | What the assistant remembers |
| [Background Agent](61-background-agent.md) | Investigates failures on its own |
| [AI Evaluations](38-ai-evaluations.md) | Compare prompts and models |
| [Knowledge Bases (RAG)](48-knowledge-bases.md) | Search documents by meaning (RAG) |
| [Local and Small Models](62-local-models.md) | Ollama, vLLM, llama.cpp, small models |
| [MCP Server](25-mcp-server.md) | Claude Code, Cursor, Copilot and others on Fulow |
| [Fulow Skill for AI Agents](63-fulow-skill.md) | The skill that teaches AI agents to use Fulow |

### As code

| Document | Description |
|----------|-------------|
| [Jobs as Code](29-jobs-as-code.md) | CLI, Terraform, promotion from test to prod |
| [Kubernetes Operator](56-kubernetes-operator.md) | Jobs and workflows as Kubernetes resources |
| [Api Keys](24-api-keys.md) | Keys for CI, scripts, MCP clients |

### Running Fulow

| Document | Description |
|----------|-------------|
| [Configuration](06-configuration.md) | Every setting of the API and the workers |
| [Deployment](07-deployment.md) | Compose files, first-run setup, dashboard in its own container |
| [Installing on Kubernetes with Helm](28-kubernetes-helm.md) | Helm chart, autoscaling with KEDA |
| [Using Kafka](34-using-kafka.md) | Kafka instead of RabbitMQ |
| [Scaling](09-scaling.md) | More API replicas and workers |
| [Monitoring](10-monitoring.md) | Health checks, metrics, logs, OpenTelemetry |
| [Alerting System](19-alerting.md) | Email, Slack, Teams, Telegram, Google Chat, webhooks |
| [Maintenance](11-maintenance.md) | Retention and database care |
| [Operations Runbook](43-operations-runbook.md) | Sizing, backup and restore, incidents, upgrades |
| [Adoption Guide](42-adoption-guide.md) | Bring Fulow into a company step by step |
| [Upgrading to 2.0](40-upgrading-to-v2.md) | From 1.6.x |

### Security and teams

| Document | Description |
|----------|-------------|
| [Security](12-security.md) | Sign-in, SSO (OpenID Connect, LDAP), TLS, hardening |
| [Upgrade Note: Safer Defaults](45-security-defaults-upgrade.md) | Defaults changed in December 2026 and how to undo each |
| [Enterprise Features](20-enterprise-features.md) | Users, roles, permissions, activity log |
| [Projects](41-projects.md) | Several teams in one installation |

## Quick Links

- **First time →** Start with [Introduction](01-introduction.md)
- **Want to run it →** Jump to [Quick Start](02-quick-start.md)
- **Building a worker →** See [Your First Worker](04-your-first-worker.md)
- **Going to production →** Read [Deployment](07-deployment.md) and the [Operations Runbook](43-operations-runbook.md)
- **Replacing Hangfire, Quartz.NET or cron →** Follow the [Adoption Guide](42-adoption-guide.md)
- **Upgrading from 1.6.x →** Read [Upgrading to 2.0](40-upgrading-to-v2.md)
- **Security considerations →** Read [Security](12-security.md)
- **Fulow UI Features →** See [UI Screenshots](13-dashboard-screenshots.md)
- **Built-in Workers →** See [Built-in Workers](14-http-worker.md)
- **Workflows →** See [Workflows](20-workflows.md)
- **Using it from an AI assistant →** See [MCP Server](25-mcp-server.md)
- **CI or script access →** See [Api Keys](24-api-keys.md)
- **Coming from another scheduler →** See [Importing](44-importing.md)

## Reading Order

For new users, we recommend reading in this order:

```
1. Introduction      → Understand what Fulow is
2. Quick Start       → Get it running locally
3. Core Concepts     → Understand the architecture
4. Your First Worker → Build something real
5. Configuration     → Reference as needed
6. (Optional) Reliability, Scaling, Monitoring, Security for production, Built-in workers
```

## Version

This documentation covers **Fulow 2.0** with:
- .NET 11
- PostgreSQL 16
- Redis 7
- RabbitMQ 3.x

## Feedback

Found an issue or want to suggest improvements? Open an issue on [GitHub](https://github.com/Milvasoft/fulow).
