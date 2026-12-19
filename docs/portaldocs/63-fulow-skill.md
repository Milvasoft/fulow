---
id: fulow-skill
title: "Fulow Skill for AI Agents"
sidebar_label: "Fulow Skill for AI Agents"
sidebar_position: 22.74
description: "The Fulow skill teaches AI agents such as Claude Code and Claude Desktop everything about Fulow: its MCP tools, workflows, workers, installation and jobs as code. The built-in assistant uses the same guide."
keywords: [fulow skill, agent skills, claude code skill, claude desktop, mcp, fulow_guide, read_guide]
---

# Fulow Skill for AI Agents

The Fulow skill is a guide for AI agents: every feature and the page that explains it, how to investigate a failure, how to build workflows and apps, how to write a worker, how to install Fulow, and which tool does what. It is useful without a server too, for example to write a worker in your own project. It is an [Agent Skill](https://agentskills.io), kept in the repository under `skills/fulow`:

| File | Content |
|---|---|
| `SKILL.md` | The guide: concepts, working rules, common tasks |
| `SKILL.compact.md` | A short version for small models |
| `references/tools.md` | Every tool by group, and which ones change things |
| `references/workflows.md` | Node types, ports, expressions, retries, a worked example |
| `references/troubleshooting.md` | Failure patterns and what to check |
| `references/apps.md` | The app definition |
| `references/features.md` | Every feature, what it is for and its documentation page |
| `references/built-in-workers.md` | The ready-made workers, their job types and job data |
| `references/writing-workers.md` | Workers in .NET and seven other languages |
| `references/deployment.md` | Installing, configuring and upgrading |
| `references/jobs-as-code.md` | The CLI and the YAML of jobs and workflows |
| `references/ai.md` | Agents, knowledge bases, budgets |

## In Claude Code

Install it as a plugin:

```text
/plugin marketplace add Milvasoft/fulow
/plugin install fulow@fulow
```

Or copy the folder to `~/.claude/skills/fulow` (for every project) or `.claude/skills/fulow` (for one project). Claude Code loads the skill when you talk about Fulow. To let it work with your server, connect the [MCP server](./25-mcp-server.md) as well.

## In Claude Desktop and claude.ai

Zip the `fulow` folder and add it under **Settings → Capabilities → Skills**, then add the MCP server as a connector.

## Without Installing It

Every Fulow server serves the same guide over MCP, so agents that do not support skills get it too:

- The prompt `fulow_guide` returns the guide.
- The tool `read_guide` returns a reference by topic, named like the files above (`features`, `workflows`, `writing-workers` ...).
- The server's instructions point the agent to both.

## In the Built-in Assistant

The [assistant](./36-ai-assistant.md) and the [background agent](./61-background-agent.md) have the guide in their instructions (the short version for [small models](./62-local-models.md)) and read the references with `read_guide`. The guide is part of the server image, so it always matches the server's tools; tests check that every tool it names exists, and that its feature map covers every documentation page and every built-in job type.
