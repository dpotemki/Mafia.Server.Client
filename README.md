# Mafia.Server.ReferenceClient

Легковесный reference-клиент (HTTP + WS) для интеграции с API Mafia Server.
Проект не зависит от внутренних серверных assembly и может быть вынесен отдельно.

Дополнительный пошаговый гайд для интеграторов:
- `tools/Mafia.Server.ReferenceClient/INTEGRATOR_GUIDE.md`

## Режимы запуска
- `sample` (по умолчанию): демонстрационный REST+WS flow из `Program.cs`.
- `mcp`: локальный MCP `stdio` сервер (player-only tools).
- `agent`: автономный player-agent (event-driven loop).

## Что умеет
- HTTP:
  - auth/login,
  - create/join/create-and-join,
  - room rules (defaults/guide/rules),
  - rooms list/details/summary/snapshot,
  - debug access token + debug command gateway.
- WS:
  - player stream: `/api/v1/ws?roomSessionToken=...`
  - snapshot-first / fromSeq reconnect.

## Быстрый старт
1. Поднять backend.
2. Настроить `reference-client.config.json`.
3. Запустить:
```bash
dotnet run --project tools/Mafia.Server.ReferenceClient
```

## MCP запуск (локально, без отдельного деплоя)
```bash
dotnet run --project tools/Mafia.Server.ReferenceClient -- --mode mcp --config tools/Mafia.Server.ReferenceClient/reference-client.config.json
```

Опционально можно переопределить URL:
```bash
dotnet run --project tools/Mafia.Server.ReferenceClient -- --mode mcp --base-url http://localhost:5000
```
или через env:
```bash
set REFERENCE_CLIENT_BASE_URL=http://localhost:5000
dotnet run --project tools/Mafia.Server.ReferenceClient -- --mode mcp
```

### MCP tools (player-only)
- `auth_login`
- `rooms_list`
- `room_create`
- `room_join`
- `room_snapshot`
- `command_send`
- `ws_pull_events`

Admin tools отсутствуют по design-policy.

## Agent запуск (host/joiner)
Пример host-agent:
```bash
dotnet run --project tools/Mafia.Server.ReferenceClient -- --mode agent --agent-role host --config tools/Mafia.Server.ReferenceClient/reference-client.config.json
```

Пример joiner-agent:
```bash
dotnet run --project tools/Mafia.Server.ReferenceClient -- --mode agent --agent-role joiner --room-id <roomId> --config tools/Mafia.Server.ReferenceClient/reference-client.config.json
```

Если `roomId` не передан, joiner ищет lobby-комнату по `agent.roomNameFilter` (или `roomName`) через `rooms_list`.

### Agent роли
- `host-agent`:
  - создает комнату,
  - входит в комнату,
  - ставит `SetReady`,
  - отправляет `StartGame`, когда все игроки готовы.
- `joiner-agent`:
  - находит/получает `roomId`,
  - входит в комнату,
  - ставит `SetReady`,
  - участвует в голосовании/ночных действиях.

### Agent decision providers (`rules|llm`)
- `agent.decisionProvider = "Rules"`:
  - встроенная rule-based стратегия (дефолт).
- `agent.decisionProvider = "Llm"`:
  - решения делегируются LLM provider,
  - при ошибке/таймауте/недоступности автоматически включается fallback на `Rules`.

Минимальный пример LLM-конфига:
```json
{
  "agent": {
    "decisionProvider": "Llm",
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

Секреты:
- `llm.apiKeyEnv` поддерживает два режима:
  - имя env-переменной (например `OPENAI_API_KEY`),
  - direct key literal (удобно для локальной dev-валидации).
- Рекомендуемый прод-режим: env-переменная.
- API key редактируется в диагностике и не логируется в открытом виде.

### Prompt pack и strict decision contract
- Версия prompt pack: `mcpp-107.v1`.
- Шаблоны, которые выбираются автоматически:
  - `Voting`,
  - `NightActions`,
  - `Chat`,
  - `General` (fallback-template).
- Модель обязана вернуть строго JSON c полями:
  - `actionType` (`Command|Chat|Skip`),
  - `commandType` + `payload` (для `Command`),
  - `chat.channel` + `chat.text` (для `Chat`),
  - `reason`,
  - `confidence` (`0..1`).
- Ответ вне схемы считается invalid и не отправляется в backend:
  - provider бросает ошибку,
  - agent автоматически переключается на rule-based fallback.
- Chat и пользовательский текст маркируются как `untrusted` и санитизируются перед отправкой в модель.
- Секреты в диагностике редактируются (`[REDACTED]`), включая token/API-key-like значения.
- В timeline каждого LLM-решения логируются:
  - `promptVersion`,
  - `promptTemplate`.

### Agent command gate
Перед отправкой команд агент проверяет актуальный snapshot:
- статус/фаза,
- self state (`alive`, `ready`, `nightAction submitted`),
- допустимость цели голосования/действия.
Также действует duplicate guard по фазовому ключу.

Для chat-решений дополнительно применяются rate-gates:
- `agent.chatDecisionEnabled` — включение/выключение chat-решений,
- `agent.chatMinIntervalMs` — минимальный интервал между сообщениями,
- `agent.chatMaxMessagesPerPhase` — лимит сообщений в одной фазе.
- `agent.decisionRetryBudget` — количество retry-попыток LLM decision перед fallback на rules.

### Agent diagnostics
`agent` run возвращает метрики:
- `validCommandRate` / `invalidCommandRate`,
- `decisionLatencyAvgMs` / `decisionLatencyP95Ms`,
- `reconnectAttempts` / `reconnectSuccessRate`,
- `wsMessagesReceived`, `snapshotPolls`.

Структурированная timeline (`eventSeq`, `commandId`, `roomId`, outcome) входит в `result.timeline`.

Опционально создается JSON artifact:
- включение: `agent.saveDiagnosticsArtifact`,
- директория: `agent.diagnosticsDirectory`,
- префикс файла: `agent.artifactFilePrefix`,
- лимит timeline: `agent.diagnosticsMaxEntries`.

## Конфиг
`reference-client.config.json` поддерживает 3 режима auth:
- `accessToken` — использовать уже готовый токен.
- `useDevAccessToken = true` — получить токен через `/api/v1/debug/access-tokens`.
- иначе — login через `/api/v1/auth/login` (`userId` + `password`).

Минимальный пример:
```json
{
  "baseUrl": "https://localhost:7230",
  "accessToken": null,
  "useDevAccessToken": false,
  "userId": "alice",
  "password": "alice-pass",
  "playersCount": 4,
  "roomName": "Reference Room",
  "presetId": "Party",
  "displayName": "Player",
  "schemaVersion": 1
}
```

## Пример player flow
```csharp
using var client = new ReferenceClient(new Uri("https://localhost:7230"));
var login = await client.LoginAsync(new AuthLoginRequest("alice", "alice-pass"));

var room = await client.CreateRoomAsync(
    new CreateRoomRequest(4, "Hackathon Room", "Party", null),
    login.AccessToken);

var join = await client.JoinRoomAsync(
    room.RoomId,
    new JoinRoomRequest("Alice"),
    login.AccessToken);

await using var ws = await client.ConnectPlayerAsync(join.RoomSessionToken);
var snapshot = await ws.WaitForSnapshotAsync(TimeSpan.FromSeconds(5));

var command = CommandEnvelope.Create(
    room.RoomId,
    "SetReady",
    new { isReady = true },
    schemaVersion: 1);
await ws.SendCommandAsync(command);
```

## WS сообщения
`ReferenceWebSocketClient` распознает:
- `SnapshotEnvelope` (player snapshot),
- `ClientEventEnvelope` (player event),
- `ErrorEnvelope`.

Полезные методы ожидания:
- `WaitForSnapshotAsync(...)`
- `WaitForClientEventAsync(type, ...)`
- `WaitForErrorAsync(...)`

## Важные правила
- Для player WS нужен `roomSessionToken` (из `JoinRoom`/`CreateAndJoin`).
- `fromSeq` позволяет догружать хвост событий после реконнекта.
- Команды в WS/HTTP gateway должны отправляться в `CommandEnvelope` со `schemaVersion=1`.
- MCP режим работает только на player-domain surface.

## Ошибки
- Неуспешный HTTP ответ кидает `HttpRequestException` с `StatusCode` и payload.
- WS ошибки приходят как `ErrorEnvelope`.

## Проверка изменений
Рекомендованный smoke:
```bash
dotnet test tests/Mafia.Server.Integration.Tests --filter ReferenceClientContractTests
```
