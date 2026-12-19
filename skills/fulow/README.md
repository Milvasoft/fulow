# Fulow skill

An [Agent Skill](https://agentskills.io) that teaches an AI agent Fulow: its features, its MCP tools, workflows and apps, writing workers, installation and jobs as code.

- **Claude Code:** run `/plugin marketplace add Milvasoft/fulow`, then `/plugin install fulow@fulow`. Or copy this folder to `~/.claude/skills/fulow` (`.claude/skills/fulow` in a project). To work with a server, connect the Fulow MCP server (`docs/portaldocs/25-mcp-server.md`).
- **Claude Desktop / claude.ai:** zip the folder and add it under Settings → Capabilities → Skills.
- **Fulow's own assistant** has the same files built in: `SKILL.md` in its instructions (`SKILL.compact.md` for small models), the references through `read_guide`. Agents connected over MCP get the guide from the `fulow_guide` prompt and `read_guide`.

Keep it in step with the code; tests in `AiAssistantTests` check it:

- every tool it names exists in `src/Fulow.Api/Mcp`,
- `references/features.md` has a row for every page in `docs/portaldocs`,
- `references/built-in-workers.md` names every job type of the built-in workers,
- `SKILL.md` and `SKILL.compact.md` name every reference. Also name a new one in the `read_guide` tool.
