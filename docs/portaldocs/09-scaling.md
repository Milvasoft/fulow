---
id: scaling
title: Scaling
sidebar_position: 9
description: Horizontal and vertical scaling strategies for Fulow components.
---


# Scaling Guide

This guide covers strategies for scaling Fulow horizontally and vertically to handle increasing workloads.

## Scaling Overview

Fulow is designed for horizontal scaling:

| Component | Scaling Type | Strategy |
|-----------|-------------|----------|
| **API Server** | Horizontal | Add more instances behind load balancer |
| **Workers** | Horizontal | Add more instances per job type |
| **PostgreSQL** | Vertical / Read replicas | Larger instance or read replicas |
| **Redis** | Vertical / Cluster | Larger instance or Redis Cluster |
| **RabbitMQ** | Horizontal | Clustering with replicated queues |

---

## Scaling Workers

Workers are **stateless (unless you make them stateful)** – scaling is straightforward.

### Basic Scaling

```bash
# Docker Compose - scale to 5 instances
docker compose up -d --scale email-worker=5

# Kubernetes - scale deployment
kubectl scale deployment email-worker --replicas=5

# Kubernetes HPA (automatic)
kubectl autoscale deployment email-worker --min=2 --max=10 --cpu-percent=70
```

### Capacity Planning

**Jobs per second = Workers × MaxParallelJobs × (1 / AvgJobDuration)**

Example:

* 3 workers
* MaxParallelJobs: 10
* Average job duration: 2 seconds

```
Throughput = 3 × 10 × (1 / 2) = 15 jobs/second = 900 jobs/minute
```

### Specialized Workers

Create job-specific workers for resource optimization:

**Email Worker (I/O-bound, high concurrency)**

```json
{
  "Worker": {
    "WorkerId": "email-worker",
    "MaxParallelJobs": 100
  }
}
```

**Report Worker (CPU-bound, low concurrency)**

```json
{
  "Worker": {
    "WorkerId": "report-worker",
    "MaxParallelJobs": 4
  }
}
```

### Worker Affinity

Route specific jobs to specific worker pools:

```
+---------------------+
|      RabbitMQ       |
|    Topic Exchange   |
+---------------------+
            |
   -------------------------
   |           |           |
sendemail.*  report.*   migration.*
   |           |           |
+---------+ +---------+ +------------+
| Email   | | Report  | | Migration  |
| Workers | | Workers | | Worker     |
| (x10)   | | (x2)    | | (x1)        |
+---------+ +---------+ +------------+
```

---

## Scaling API Server

### Horizontal Scaling

The API is **stateless** – scale by adding instances:

```yaml
# docker-compose.yml
services:
  fulow-api:
    image: milvasoft/fulow-api:latest
    deploy:
      replicas: 3
```

### Load Balancer Configuration

**NGINX example:**

```nginx
upstream fulow_api {
    least_conn;
    server api-1:5000;
    server api-2:5000;
    server api-3:5000;
}

server {
    listen 80;

    # Metrics are scraped from the instances directly, never through the public proxy.
    location = /api/metrics {
        return 404;
    }

    location / {
        proxy_pass http://fulow_api;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
}
```

> **Note**: Enable WebSocket support for SignalR (`Upgrade` and `Connection` headers). Set `X-Real-IP` and `X-Forwarded-For` to the client address (do not pass on the client's own), and list the proxy under `FulowConfig__ForwardedHeaders__KnownProxies__0`, so that sign-in limits count per client. See [Security](12-security.md).

### Several Dispatchers

The dispatcher runs in **every API instance**, and all of them hand out jobs. A lock per job, in Redis or PostgreSQL, makes sure that each
run is sent only once:

```
1. Each API instance reads the jobs that are due
2. It takes the lock of each job; a job locked by another instance is left to that instance
3. It checks that the job is still due, sends it and releases the lock
4. If an instance dies, its locks expire and another instance takes over the jobs
```

Configure lock TTL:

```json
{
  "FulowConfig": {
    "JobDispatcher": {
      "LockTtlSeconds": 60
    }
  }
}
```

---

## Scaling Infrastructure

### PostgreSQL

**Vertical Scaling (Primary):**

| Workload | vCPU | RAM   | Storage    |
| -------- | ---- | ----- | ---------- |
| Small    | 2    | 4 GB  | 50 GB SSD  |
| Medium   | 4    | 8 GB  | 100 GB SSD |
| Large    | 8    | 16 GB | 500 GB SSD |

**Read Replicas:**

For heavy read workloads (dashboard, reports), add read replicas.

### Redis

**Vertical Scaling:**

| Workload | RAM   | Notes                            |
| -------- | ----- | -------------------------------- |
| Small    | 1 GB  | Single instance                  |
| Medium   | 4 GB  | Single instance with persistence |
| Large    | 8+ GB | Redis Cluster or Redis Sentinel  |

**Key Capacity Planning:**

* ~1 KB per scheduled job
* ~100 bytes per worker heartbeat
* ~500 bytes per distributed lock

**Example:** 10,000 active jobs ≈ 10 MB

### RabbitMQ

**Clustering:**

For high availability, use RabbitMQ clustering with quorum queues.

**Queue Capacity:**

* ~500 bytes per queued job message
* 100,000 pending jobs ≈ 50 MB

---

## Throughput Benchmarks

### Reference Numbers

Measured with Fulow 2.18.3 on 27-28 December 2026, with Redis and RabbitMQ and two HTTP workers. Everything ran on one
shared machine, so read the numbers as a guide, not as a promise for your servers. The [method](#how-it-was-measured) is
below.

**Handing out and running jobs.** One-time HTTP jobs, all due at the same second. Median of three runs, with the range:

| API instances | Jobs   | Throughput             | All done after | Wait until the start, p50 |
| ------------- | ------ | ---------------------- | -------------- | ------------------------- |
| 1             | 5,000  | 774 jobs/s (751-804)   | 6.5 s          | 4.1 s                     |
| 1             | 20,000 | 834 jobs/s (771-857)   | 24.0 s         | 12.2 s                    |
| 2             | 5,000  | 555 jobs/s (472-1,043) | 9.0 s          | 2.4 s                     |
| 2             | 20,000 | 519 jobs/s (503-697)   | 38.5 s         | 17.4 s                    |

**Jobs that run every second.** Two API instances, 120 seconds, three runs each:

| Jobs due every second | Runs skipped | Start delay, p99 |
| --------------------- | ------------ | ---------------- |
| 60                    | 0%           | 0.3-1.0 s        |
| 100                   | 0%           | 0.5-1.1 s        |
| 250                   | 0%           | 0.4-0.8 s        |
| 500                   | 14-45%       | 11-15 s          |
| 1,000                 | 54-64%       | 14-15 s          |

A run is skipped when the dispatcher gets to it so late that the next one is already due. The API writes a warning with
the number of skipped runs to its log, at most once a minute.

**Killing a component** while 4,000 jobs run, with two API instances and two workers, three runs each:

| Killed   | Jobs lost | Jobs that ran twice | All done after |
| -------- | --------- | ------------------- | -------------- |
| RabbitMQ | 0         | 0                   | 41-63 s        |
| Worker   | 0         | 63-64               | 17-18 s        |
| API      | 0         | 0                   | 12-15 s        |

The jobs that ran twice were running when the worker died. Nobody had finished them, so they started again; see
[Idempotency](08-reliability.md#idempotency).

**Lists and search** with 300,000 jobs and 2 million executions, one API instance, median response time:

| Request                                | 1 client | 128 clients |
| -------------------------------------- | -------- | ----------- |
| Job list                               | 2.5 ms   | 39 ms       |
| Job search, few matches                | 4.5 ms   | 43 ms       |
| Execution list                         | 3.4 ms   | 44 ms       |
| Execution search by job name           | 11 ms    | 210 ms      |
| Execution search without a match       | 7.0 ms   | 130 ms      |

What this says:

* **A second API instance is for availability, not for speed.** One instance handed out 20,000 jobs faster than two did
  in every run, also when both setups were measured in turns within the same hour (825 against 526 jobs/s). With two
  instances there were pauses of several seconds in which neither handed out a job: the count of running jobs drifted, and
  the workers looked full until their next heartbeat. This is fixed after 2.18.4. Measured in turns on a smaller machine,
  two instances then handed out 599-752 jobs/s instead of 321-401, about as many as one (655-687).
* **Keep jobs that run every second to about 250.** At 500 the dispatcher no longer keeps up here. Jobs with longer
  intervals only count in the second they are due.
* **Long jobs are different.** A job that takes seconds keeps its slot that long, and there the number of workers and
  `MaxParallelJobs` decide. Use the formula at the top of this page.

#### How it was measured

- Machine: one Windows PC with a Ryzen 9 9950X and Docker Desktop, shared with other containers. A run was
  repeated when the CPU was more than 40% busy before it, or when other programs used more than 55% during it.
- Limits: API 4 cores and 4 GB per instance, HTTP worker 2 cores and 2 GB each with 64 parallel jobs, PostgreSQL 4 cores
  and 8 GB, RabbitMQ 2 cores and 4 GB, Redis 1 core and 2 GB.
- Images: `fulow-api:2.18.3` and `fulow-http-worker:2.12.2`, dispatcher polling every second.
- Load: each job is a GET of a small HTTP server that answers at once and counts the calls. Lost jobs and second runs come
  from that count, not from Fulow's own records.

To measure your own machine:

```bash
node tools/load-test/run.mjs
```

### Bottleneck Identification

| Symptom                      | Likely Bottleneck           | Solution                    |
| ---------------------------- | --------------------------- | --------------------------- |
| High API CPU                 | Too many dashboard polls    | Add API replicas            |
| Redis high latency           | Too many ZSET operations    | Redis Cluster               |
| RabbitMQ queue depth growing | Workers too slow            | Add workers                 |
| PostgreSQL high CPU          | Too many occurrence inserts | Read replicas, partitioning |
| Worker high memory           | Job data too large          | Optimize job payloads       |

---

## Concurrency Policies

### Per-Job Concurrency

```json
{
  "concurrentExecutionPolicy": 0
}
```

| Value | Policy    | Behavior                                         |
| ----- | --------- | ------------------------------------------------ |
| 0     | **Skip**  | Do not create occurrence if already running      |
| 1     | **Queue** | Create occurrence, wait for previous to complete |

### Worker-Level Concurrency

```json
{
  "Worker": {
    "MaxParallelJobs": 10
  },
  "JobConsumers": {
    "SendEmailJob": { "MaxParallelJobs": 20 },
    "GenerateReportJob": { "MaxParallelJobs": 2 }
  }
}
```

---

## Auto-Scaling Patterns

### Kubernetes HPA

```yaml
apiVersion: autoscaling/v2
kind: HorizontalPodAutoscaler
metadata:
  name: email-worker-hpa
spec:
  scaleTargetRef:
    apiVersion: apps/v1
    kind: Deployment
    name: email-worker
  minReplicas: 2
  maxReplicas: 20
  metrics:
    - type: Resource
      resource:
        name: cpu
        target:
          type: Utilization
          averageUtilization: 70
```

### Queue-Based Scaling (KEDA)

```yaml
apiVersion: keda.sh/v1alpha1
kind: ScaledObject
metadata:
  name: email-worker-scaler
spec:
  scaleTargetRef:
    name: email-worker
  minReplicaCount: 1
  maxReplicaCount: 50
  triggers:
    - type: rabbitmq
      metadata:
        queueName: scheduled_jobs_queue.sendemail.wildcard
        host: amqp://guest:guest@rabbitmq:5672/
        mode: QueueLength
        value: "100"
```

---

## Scaling Checklist

### Before Scaling

* Identify the bottleneck (CPU, memory, I/O, network)
* Measure current throughput baseline
* Check infrastructure capacity (connections, disk)

### After Scaling

* Verify even load distribution
* Monitor for new bottlenecks
* Update connection pool sizes if needed
* Adjust timeout values for increased load

### Connection Limits

| Component  | Default Limit      | Recommendation          |
| ---------- | ------------------ | ----------------------- |
| PostgreSQL | 100 connections    | Increase to workers × 2 |
| Redis      | 10,000 connections | Usually sufficient      |
| RabbitMQ   | 65,535 connections | Usually sufficient      |

---

## PostgreSQL-Only Mode Compared

The PostgreSQL-only mode (`Transport:Type` and `Coordination:Type` set to `Postgres`, workers over the
[worker gateway](37-worker-gateway.md)) needs fewer services, and moves a little over half the work per second of Redis
and RabbitMQ. Measured on one machine with the same load in both modes:

| Mode | Run | All 1000 dispatched after | All 1000 done after | Throughput | Wait in queue, p50 / p95 |
|------|-----|---------------------------|---------------------|------------|--------------------------|
| PostgreSQL only | 1 | 0.5 s | 5.9 s | 201 jobs/s | 3.2 s / 5.3 s |
| PostgreSQL only | 2 | 0.8 s | 5.8 s | 202 jobs/s | 2.5 s / 4.8 s |
| Redis + RabbitMQ | 1 | 0.5 s | 3.6 s | 350 jobs/s | 1.6 s / 3.0 s |
| Redis + RabbitMQ | 2 | 1.0 s | 4.3 s | 316 jobs/s | 1.7 s / 3.1 s |

Method:

- Machine: one Windows 11 PC with 16 logical processors and Docker Desktop, shared with other work during the runs, so
  treat the numbers as a ratio, not as a capacity.
- Stacks: `deploy/compose/standalone.yml` and `deploy/compose/all-in-one.yml` (PostgreSQL, Redis, RabbitMQ and the API
  only), images built from the same commit, one API instance, default settings (dispatcher polling every second, batch
  size 1000).
- Worker: one HTTP worker container with `Worker:MaxParallelJobs` and the job's `MaxParallelJobs` set to 64, on `Http`
  in the first mode and on RabbitMQ in the second.
- Load: 1000 one-time `HttpRequestSenderJob` jobs, all due at the same second, each a GET of the API's
  `/api/v1/healthcheck/live` that writes five log lines. Times are taken from the occurrences in the database:
  dispatched is the last `CreatedAt`, done the last `EndTime`, both from the due time; throughput is completed jobs over
  first `StartTime` to last `EndTime`.
- Every job completed once in all four runs, with all of its log lines; there were no duplicates.

An HTTP worker asks for as many jobs as it has free slots (up to 100 per request), sends the status updates that pile up
while a request is on its way together in one `status/batch` request, and a log flush returns as soon as another one
has sent its lines. Before these changes the same load reached 45 to 57 jobs/s, against 154 to 187 for Redis and
RabbitMQ: every job waited for one round trip per job ahead of it to flush its logs. Which of the changes contributed
how much was not measured separately.

Several API and worker instances were measured for Redis and RabbitMQ only: see [Reference Numbers](#reference-numbers).
That load is larger and ran on another machine, so do not compare the two tables with each other.

---

## What's Next?

* **[Monitoring](10-monitoring.md)** – Metrics and alerting
* **[Database Maintenance](11-maintenance.md)** – Cleanup and retention

