# AI features

Fulow ships no model. **Settings → AI connections** holds the providers of a project: `Anthropic`, `OpenAI`, `Gemini` or `OpenAICompatible` (Ollama, vLLM, Azure OpenAI, OpenRouter), each with its models, prices (of the connection, or of a single model in its row) and a key kept as a secret. One connection is the project's default.

## Which feature

| The user wants | Use |
|---|---|
| One prompt, on a schedule or as a step | AI worker, `AiPromptJob` |
| A model that decides which tools to call | Agent node in a workflow |
| Answers from their own documents | Knowledge base, with a Knowledge node or as an agent's tool |
| A chat page or a widget on their site | Chat trigger on a workflow with an Agent node |
| To compare prompts or models | AI evaluations (a dataset and up to 6 variants) |
| To ask about jobs inside Fulow | The assistant; it changes nothing without confirmation unless allowed |
| Failures looked into without asking | The background agent: read-only, proposes changes people apply |
| Claude Code, Cursor and others on Fulow | The MCP server at `/mcp` with an API key |
| A workflow as a tool for AI clients | "Expose as tool" on the workflow |

## Agent node

```json
{ "connection": "main", "instructions": "Refund duplicate orders.",
  "tools": [
    { "kind": "Job", "name": "refund", "id": "<job id>" },
    { "kind": "Workflow", "name": "lookup", "id": "<workflow id>" },
    { "kind": "KnowledgeBase", "name": "faq", "knowledgeBase": "faq", "topK": 5 },
    { "kind": "Mcp", "name": "crm", "url": "https://mcp.example.com", "mcpTools": ["find_customer"], "headers": { "Authorization": "{{secret:crm}}" } }
  ],
  "maxTurns": 10, "maxTokens": 100000, "approveTools": ["refund"],
  "memory": { "keyField": "session", "maxMessages": 20, "ttlDays": 30 } }
```

`instructions` take no expressions: earlier results go into the step's input. The answer is `steps.<key>.result.text` (`json` when it is JSON). Put every tool that spends money, sends or deletes into `approveTools`.

## Knowledge bases

Needs a connection whose provider has an embedding model (not Anthropic). Documents: text, pdf, docx, xlsx, html, md, txt, csv, json. The Knowledge node has `add`, `search` (`query`, `topK`, `minScore`; `result.context` is ready for a prompt) and `delete`.

## Cost

**AI usage** shows calls, tokens and cost. A budget per day or month warns or stops. A stopping budget refuses calls of a connection without prices: enter the prices (0 for a model on your own server).

Pages: `ai-worker`, `ai-assistant`, `ai-evaluations`, `knowledge-bases`, `forms-and-chat`, `ai-drafting`, `ai-memory`, `background-agent`, `local-models`, `mcp-server`.
