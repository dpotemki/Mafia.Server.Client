# Integrator Guide (Manual / MCP / Agent)

This guide is for engineers who start from zero and need to run the reference client quickly.

## 1. Prerequisites
- .NET SDK (same target as solution).
- Running backend (`baseUrl` reachable).
- Test users available for `/api/v1/auth/login`.

## 2. Quickstart: Manual mode (`REST + WS`)
1. Configure `tools/Mafia.Server.ReferenceClient/reference-client.config.json`:
   - `baseUrl`,
   - `userId` / `password`.
2. Run:
```bash
dotnet run --project tools/Mafia.Server.ReferenceClient
```
3. Validate flow:
   - login,
   - create room,
   - join room,
   - player WS snapshot/event stream.

## 3. Quickstart: MCP mode (`stdio`)
Run local MCP server:
```bash
dotnet run --project tools/Mafia.Server.ReferenceClient -- --mode mcp --config tools/Mafia.Server.ReferenceClient/reference-client.config.json
```

Available player-only tools:
- `auth_login`
- `rooms_list`
- `room_create`
- `room_join`
- `room_snapshot`
- `command_send`
- `ws_pull_events`

No admin tools are exposed in client MCP mode.

## 4. Quickstart: Agent mode (`host` / `joiner`)
Host:
```bash
dotnet run --project tools/Mafia.Server.ReferenceClient -- --mode agent --agent-role host --config tools/Mafia.Server.ReferenceClient/reference-client.config.json
```

Joiner:
```bash
dotnet run --project tools/Mafia.Server.ReferenceClient -- --mode agent --agent-role joiner --room-id <roomId> --config tools/Mafia.Server.ReferenceClient/reference-client.config.json
```

Artifacts are written when enabled:
- `agent.saveDiagnosticsArtifact = true`
- output folder: `agent.diagnosticsDirectory`

## 5. Agent decision providers (`rules` / `llm`)

### `rules` (default)
- deterministic rule-based fallback logic.

### `llm`
- OpenAI-compatible endpoint (`/v1/chat/completions`).
- `apiKeyEnv` supports:
  - environment variable name (recommended),
  - direct key literal (dev-only convenience).
- invalid LLM output or provider failure => fallback to `rules`.

Config example:
```json
{
  "agent": {
    "decisionProvider": "Llm",
    "decisionRetryBudget": 1,
    "llm": {
      "provider": "OpenAICompatible",
      "baseUrl": "https://api.openai.com",
      "model": "gpt-4.1-mini",
      "apiKeyEnv": "OPENAI_API_KEY",
      "timeoutMs": 5000,
      "temperature": 0.2,
      "maxTokens": 300
    }
  }
}
```

## 6. Host/Joiner config templates

### Host profile
```json
{
  "agent": {
    "role": "Host",
    "autoReady": true,
    "autoStartIfHost": true
  }
}
```

### Joiner profile
```json
{
  "agent": {
    "role": "Joiner",
    "roomNameFilter": "Reference Room",
    "discoverTimeoutSeconds": 120
  }
}
```

## 7. Prompt/safety behavior
- Prompt pack version: `mcpp-107.v1`.
- Templates: `Voting`, `NightActions`, `Chat`, `General`.
- Untrusted chat is sanitized before model call.
- Secret/token-like data is redacted in diagnostics logs.
- Chat send rate guards:
  - `chatDecisionEnabled`,
  - `chatMinIntervalMs`,
  - `chatMaxMessagesPerPhase`.

## 8. Out of Scope (integrator-owned)
- tournament orchestration,
- room fleet scheduling,
- cross-table matchmaking logic,
- external policy engines around the client.

Reference client provides core transport + MCP tools + agent runtime, but not orchestration platform.

## 9. Troubleshooting
- Reconnect:
  - use `ws_pull_events` with `fromSeq`,
  - verify `lastSeenSeq` continuity in outputs.
- Model timeout/fallback:
  - increase `llm.timeoutMs`,
  - adjust `decisionRetryBudget`,
  - check timeline entries `DecisionProviderRetry` / `DecisionProvider:fallback`.
- Chat policy conflicts:
  - verify game phase supports chat,
  - check `DecisionGate` entries (phase/rate limits),
  - tune `chatMinIntervalMs` and `chatMaxMessagesPerPhase`.

## 10. Extension points
- Replace decision strategy by providing another decision provider.
- Override prompts/templates by extending prompt pack module.
- Consume diagnostics artifacts for offline evaluation pipelines.
