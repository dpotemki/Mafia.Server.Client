# Integrator Guide (Simple Path)

Этот гайд для интегратора, который хочет: заполнить конфиг и сразу запустить.

## 1. Что нужно перед стартом
- Запущенный backend Mafia.
- .NET SDK (как в решении).
- Доступный пользователь для логина или готовый access token.

## 2. Где настраивать
Базовый файл:
- `tools/Mafia.Server.ReferenceClient/appsettings.json`

Опциональный overlay-файл:
- `tools/Mafia.Server.ReferenceClient/appsettings.advanced.json`

Принцип:
- Все настройки в конфиге.
- Переменные окружения не обязательны.
- Секреты заполняет тот, кто запускает проект, прямо в своем конфиге.

Рекомендуемый путь:
1. Заполнить `appsettings.json`.
2. Запустить проект.
3. Если нужна тонкая настройка, править `appsettings.advanced.json` (он подхватится автоматически).

Примечание:
- `appsettings.advanced.json` в репозитории содержит дефолтные значения и не обязателен к изменению для первого запуска.

## 3. Минимум полей, чтобы завести проект
Обязательно заполнить:
- `server.url`
- `auth.mode`
- либо `auth.user` + `auth.password`, либо `auth.token`
- `bot.role`
- `ai.enabled`

## 4. Режимы запуска
`sample` (демо HTTP + WS):
```bash
dotnet run --project tools/Mafia.Server.ReferenceClient
```

`mcp` (локальный stdio MCP server):
```bash
dotnet run --project tools/Mafia.Server.ReferenceClient -- --mode mcp --config tools/Mafia.Server.ReferenceClient/appsettings.json
```

`agent`:
```bash
dotnet run --project tools/Mafia.Server.ReferenceClient -- --mode agent --config tools/Mafia.Server.ReferenceClient/appsettings.json
```

## 5. Быстрые профили
Профиль "дешево и стабильно":
```json
{
  "ai": {
    "enabled": false
  },
  "bot": {
    "style": "balanced"
  }
}
```

Профиль "LLM, но бюджетно":
```json
{
  "ai": {
    "enabled": true,
    "quality": "cheap",
    "apiKey": "YOUR_OPENAI_API_KEY"
  }
}
```

Профиль host:
```json
{
  "bot": {
    "role": "host",
    "autoReady": true,
    "autoStartIfHost": true
  }
}
```

Профиль joiner:
```json
{
  "bot": {
    "role": "joiner",
    "roomName": "Reference Room"
  }
}
```

## 6. Как выбрать модель и не сжечь бюджет
- `ai.enabled=false` -> модель не используется.
- `ai.enabled=true` + `quality=cheap` -> самый безопасный старт по цене.
- `quality=balanced` -> лучше качество голосований, выше цена.
- `quality=high` -> максимальное качество, самая высокая цена.

Рекомендованный порядок:
1. Сначала проверить продукт на rules (`ai.enabled=false`).
2. Потом включить `cheap` и сравнить метрики.
3. Только потом решать, нужен ли `balanced/high`.

## 7. Что делает prompt-инженер в конфиге
Опциональный блок `advanced`:
- `advanced.prompt.*` задает persona, стиль и цели.
- `advanced.decisionPolicy.*` задает ограничения действий LLM по фазам.

Это позволяет менять поведение агента без правок кода.

## 8. MCP surface
Доступны только player tools:
- `auth_login`
- `rooms_list`
- `room_create`
- `room_join`
- `room_snapshot`
- `command_send`
- `ws_pull_events`

Admin/debug tools не экспонируются в MCP.

## 9. Проверка после изменений
```bash
dotnet test src/Games/Mafia/Mafia.Server.Integration.Tests/Mafia.Server.Integration.Tests.csproj --filter "ReferenceClientAppSettingsMapperTests|ReferenceClientContractTests|RoomE2eTests"
```

## 10. Детальный разбор всех полей
- `tools/Mafia.Server.ReferenceClient/APPSETTINGS_FIELD_GUIDE.md`
