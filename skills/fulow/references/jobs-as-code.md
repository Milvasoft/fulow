# Jobs and workflows as code

Definitions in Git, applied with an API key. Pick one tool per job: the `fulow` CLI (YAML), the Terraform provider (resources "fulow_job" and "fulow_workflow"), the Kubernetes operator (`FulowJob`, `FulowWorkflow`, `FulowCalendar`) or Git sync of a project (`get_git_sync_status`, `plan_git_pull`).

## CLI

Install from the GitHub releases tagged `cli-v*`. Log in with `fulow login --url … --api-key …`, or in CI set `FULOW_URL` and `FULOW_API_KEY`.

```bash
fulow export --kind all -o fulow/all.yaml   # start from what exists
fulow diff -f fulow/                        # what would change; --exit-code gives 2 on drift
fulow apply -f fulow/                       # --dry-run, --prune, --allow-replace, --force
fulow get jobs | workers | occurrences --job <name> --status Failed
fulow trigger <job> --data '{…}' --follow
fulow logs --job <job> -f
fulow jobs disable --tag billing            # and: jobs enable
fulow schema                                # every job field
```

## A job

```yaml
apiVersion: fulow/v1
kind: Job                          # several: kind: JobList with items, or documents separated by ---
metadata:
  name: nightly-invoice-report     # display name; apply finds the job by it
spec:
  worker: reporter-worker
  jobName: InvoiceReportJob
  cron: "0 0 2 * * *"              # six fields, seconds first; or executeAt for one run
  timeZone: Europe/Istanbul
  missedRunPolicy: RunOnce         # Skip, RunOnce, RunAll
  concurrencyPolicy: Skip          # Skip, Queue
  tags: [billing]
  jobData: {format: pdf}
  executionTimeoutSeconds: 900
  autoDisable: {enabled: true, threshold: 5, failureWindowMinutes: 60}
```

## A workflow

```yaml
apiVersion: fulow/v1
kind: Workflow
metadata: {name: nightly-etl}
spec:
  failureStrategy: StopOnFirstFailure
  schedule: {cron: "0 0 2 * * *", timeZone: Europe/Istanbul, overlapPolicy: Skip}
  inputSchema: {type: object, properties: {day: {type: string}}}
  steps:
    - key: extract
      job: etl-extract             # the job's display name
      input: {day: "{{ input.day }}"}
      policy: {maxAttempts: 3, backoff: exponential, backoffSeconds: 30}
    - key: approve
      type: Approval
      config: {title: "Load the data?", approverRoles: [Data Owners]}
    - {key: load, job: etl-load}
  edges:
    - {from: extract, to: approve}
    - {from: approve, to: load, fromPort: approved}
  triggers:
    - {name: from-ci, secret: ci_hook_secret, rateLimitPerMinute: 10}
```

The quickest way to a correct workflow file is to export one that exists.

## Watch out

- Renaming in the file creates a new job; rename in the dashboard first to keep the history.
- Changing `worker` replaces the job and drops its history: needs `--allow-replace`.
- `--prune` deletes only what apply manages (tag `managed-by:fulow-cli`). Give each repository its own `--managed-tag`.
- A field left out goes back to its default, except `timeZone`, `missedRunPolicy`, `maxCatchUpRuns`, `autoDisable`, and a workflow's `position`, `notes` and `triggers`.
- Apply refuses a workflow that was changed on the server since the last apply. Bring the change into the file; `--force` overwrites it, so ask first.
- Secrets are named, never written: trigger secrets as `secret://name`, job data as `{{secret:name}}`.
