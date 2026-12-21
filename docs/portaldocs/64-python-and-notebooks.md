---
id: python-and-notebooks
title: "Python Packages and Jupyter Notebooks"
sidebar_label: "Python and Notebooks"
sidebar_position: 22.1
description: "Run Python with packages installed by uv, from a list, a requirements.txt or a PEP 723 block, and run Jupyter notebooks with papermill parameters, keeping the executed notebook and failing on the cell that raised."
keywords: [python job, uv, pep 723, requirements.txt, jupyter notebook, papermill, ipynb, notebook scheduler, kestra python, data team]
---

# Python Packages and Jupyter Notebooks

The [Script worker](https://github.com/Milvasoft/fulow/blob/master/src/Workers/ScriptWorker/README.md) runs code in a fresh container per run. For Python it installs packages with [uv](https://docs.astral.sh/uv/), and its `NotebookJob` runs Jupyter notebooks with [papermill](https://papermill.readthedocs.io): the notebook you already have becomes a scheduled job or a workflow step, with parameters, logs, retries and the executed notebook kept for every run.

## Python packages

A `ScriptJob` in Python can name its packages three ways. They are merged into one requirements file and installed with `uv pip install` before the code runs:

| Where | Example |
|---|---|
| `dependencies` | `["requests==2.32.3", "pandas>=2.2"]` |
| `requirements` | the content of a requirements.txt: one requirement per line, comments and `--hash=` pins allowed |
| A PEP 723 block at the top of `code` | see below |

```python
# /// script
# dependencies = [
#   "httpx<1",
#   "polars>=1.20",
# ]
# ///
import httpx, polars as pl
```

The same script runs on a laptop with `uv run main.py`, so a data team can test it locally and paste it into Fulow unchanged.

- **uv is fast and cached.** The default Python image is `ghcr.io/astral-sh/uv:python3.13-bookworm-slim`, which has uv. Every run mounts the Docker volume `fulow-uv-cache` as uv's cache, so a package is downloaded once per Docker host, not once per run. An image without uv gets it from pip for the run; the log says so.
- **The install is logged.** uv's output (`Resolved 12 packages`, `+ pandas==2.2.3`) goes to the occurrence log as information. A failed install fails the job with `Installing Python packages failed (exit code 1), so the script did not run.` and uv's own message.
- **Option lines are refused.** A requirement cannot start with `-`, and `requirements` may not hold `--index-url`, `-r`, `-e` or other options, so a job cannot change where packages come from.
- **Your own index.** `Script:Python:IndexUrl` (and `ExtraIndexUrls`) point uv at a mirror such as Nexus, Artifactory or devpi. Put credentials in the URL there, in the worker's configuration, never in job data.
- **No network.** With `networkEnabled: false`, or `Script:Docker:AllowNetwork` off, packages are installed with `UV_OFFLINE=1` from the cache volume only: a package an earlier run installed works, a new one fails with uv's "not found in the cache" error. For locked-down hosts, allow the network but join runs to a Docker network that reaches only your mirror (`Script:Docker:NetworkMode`), and set `IndexUrl` to it.
- **pip** is still there: `Script:Python:Installer: Pip`.

## Jupyter notebooks

`NotebookJob` runs an `.ipynb` with papermill. In the workflow builder it is the **Notebook** step under **Data**.

```json
{
  "notebookFile": "fulow://analytics/uploads/3f2a.../daily-sales.ipynb",
  "parameters": { "run_date": "{{ run.startedAt }}", "region": "EU", "limit": 500 },
  "dependencies": ["pandas==2.2.3", "sqlalchemy"],
  "environment": { "WAREHOUSE_URL": "{{secret:warehouse-url}}" },
  "cellTimeoutSeconds": 600,
  "timeoutSeconds": 3600
}
```

| Field | Description |
|---|---|
| `notebook` | The `.ipynb` content itself. Set this or `notebookFile`. |
| `notebookFile` | A notebook in [Fulow Files](47-files.md), or a file an earlier step returned. Needs the worker's file settings. |
| `parameters` | Values injected as Python variables. |
| `dependencies`, `requirements` | Packages installed with uv next to papermill and ipykernel. |
| `environment`, `inputFiles` | As in `ScriptJob`. |
| `cellTimeoutSeconds` | Seconds one cell may run; 0 = no limit per cell. |
| `saveExecutedNotebook` | Keep the executed notebook (default `true`). |
| `runner`, `image`, `networkEnabled`, `cpuLimit`, `memoryLimit`, `timeoutSeconds` | As in `ScriptJob`. |

### Parameters

Parameters work the papermill way. Tag the cell that holds the defaults `parameters` (in JupyterLab: the cell's property inspector, **Add Tag**). The worker puts a cell tagged `injected-parameters` right after it, so the step's values override the defaults:

```python
# Parameters
run_date = "2026-12-21T06:00:00Z"
region = "EU"
limit = 500
```

Strings, numbers, booleans, `null` (`None`), lists and objects (dicts) are written as Python literals. Names must be Python variable names. Without a `parameters` cell the values go into a cell at the top, and the log warns.

### Result

```json
{
  "ExitCode": 0,
  "Outputs": { "rows": 1240 },
  "CodeCells": 9,
  "CellsRun": 9,
  "LastOutput": "   region  total\n0      EU  1240",
  "HasParametersCell": true,
  "NotebookFile": "fulow://analytics/occurrences/.../daily-sales-executed.ipynb",
  "DurationMs": 18250,
  "Runner": "Docker",
  "Image": "ghcr.io/astral-sh/uv:python3.13-bookworm-slim"
}
```

- **The executed notebook**, with every cell's output, charts included, is stored as a file of the run (`NotebookFile`); open it from the occurrence or pass it to the next step, for example an email. When the worker has no file settings, a notebook up to `Script:Notebook:MaxInlineNotebookBytes` (256 KiB) is put in the result as `ExecutedNotebook` instead.
- **Outputs** work as in scripts: a cell that prints `::fulow-output::{"rows": 1240}` or writes a JSON object to `os.environ["FULOW_OUTPUTS_FILE"]` returns values later steps read as `steps.<key>.result.Outputs.rows`.
- **Each cell's output** goes to the occurrence log as the cell runs.

### When a cell fails

The job fails with the cell, its error and the traceback, and still keeps the executed notebook:

```
Cell #4 of the notebook (index 3, In [4]) failed with KeyError: 'region'.
KeyError                                  Traceback (most recent call last)
Cell In[4], line 2
...
Executed notebook: fulow://analytics/occurrences/.../daily-sales-executed.ipynb
```

Cell numbers count every cell of the notebook as you wrote it, markdown included; the injected parameters cell is not counted. A bad parameter value that breaks the injected cell is reported as such. The job is retried as its consumer's `MaxRetries` says (default 0).

### Worker settings

| Setting | Default | Description |
|---|---|---|
| `Script:Notebook:Packages` | `papermill`, `ipykernel` | Installed for every notebook run. Pin them (`papermill==2.6.0`) for repeatable runs. |
| `Script:Notebook:InstallPackages` | `true` | Turn off when the image already has papermill and ipykernel. |
| `Script:Notebook:MaxNotebookBytes` | 20 MiB | Largest executed notebook read back. |
| `Script:Notebook:MaxInlineNotebookBytes` | 256 KiB | Largest executed notebook put in the result when files are not set up. |
| `Script:Notebook:RetentionDays` | API default | Days the stored executed notebook is kept. |
| `Script:Docker:UvCacheVolume` | `fulow-uv-cache` | Docker volume for uv's cache; empty turns the shared cache off. |
| `Script:Python:Installer` | `Uv` | `Uv` or `Pip`. |
| `Script:Python:IndexUrl` / `ExtraIndexUrls` | PyPI | Package indexes. |
| `JobConsumers:NotebookJob:MaxParallelJobs` | 2 | Notebooks running at once. |

Storing notebooks as files needs `Worker:Files:ApiBaseUrl` and `Worker:Files:ApiKey` (see [Files](47-files.md)). Notebooks need more memory than most scripts: give heavy ones `memoryLimit: "2g"`.

### Limits

- Python notebooks only (the `python3` kernel). R or Julia notebooks are refused.
- The notebook comes from job data or Fulow Files; a notebook in a git repository is read by an earlier step (for example the HTTP worker) and passed in as `notebook`.
- On the Process runner, uv must be on the worker's PATH (or `Script:Process:Executables:uv`), and packages go to uv's user cache.
