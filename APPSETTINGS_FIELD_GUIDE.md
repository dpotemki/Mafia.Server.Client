# APPSETTINGS Field Guide

Цель этого файла: чтобы интегратор быстро понял, что заполнять и зачем.

## Как использовать конфиги
- `appsettings.json`: единственный обязательный файл для запуска.
- `appsettings.advanced.json`: опциональный overlay с расширенными настройками.
- При запуске `appsettings.advanced.json` автоматически накладывается поверх `appsettings.json`, если файл существует.
- Дефолтный `appsettings.advanced.json` безопасен: в нем те же базовые значения, он нужен как точка для тюнинга.

## Блок `server`
`server.url`
- Тип: `string`
- Обязательно: да
- Что делает: задает адрес backend API.
- Пример: `https://localhost:7230`

## Блок `auth`
`auth.mode`
- Тип: `string`
- Обязательно: да
- Значения: `login` | `token`
- Что делает: выбирает способ авторизации.

`auth.user`
- Тип: `string`
- Обязательно: только при `mode=login`
- Что делает: логин пользователя.

`auth.password`
- Тип: `string`
- Обязательно: только при `mode=login`
- Что делает: пароль пользователя.

`auth.token`
- Тип: `string`
- Обязательно: только при `mode=token`
- Что делает: готовый access token.

Важно:
- В reference client нет `useDevAccessToken` и нет выдачи admin/debug токенов.

## Блок `bot`
`bot.role`
- Тип: `string`
- Обязательно: да
- Значения: `host` | `joiner`
- Что делает: определяет сценарий подключения.

`bot.displayName`
- Тип: `string`
- Обязательно: да
- Что делает: имя игрока в лобби/игре.

`bot.roomName`
- Тип: `string`
- Обязательно: рекомендуется
- Что делает: имя комнаты для создания/поиска.

`bot.roomId`
- Тип: `string`
- Обязательно: нет
- Что делает: если задан, joiner идет сразу в конкретную комнату.

`bot.playersCount`
- Тип: `int`
- Обязательно: да
- Диапазон: `4..20` (клампится)
- Что делает: целевой размер комнаты при создании.

`bot.preset`
- Тип: `string`
- Обязательно: да
- Что делает: id/имя пресета правил комнаты.

`bot.style`
- Тип: `string`
- Обязательно: да
- Значения: `quiet` | `balanced` | `aggressive`
- Что делает: готовый профиль “разговорчивости” и темпа chat-решений.

`bot.autoReady`
- Тип: `bool`
- Обязательно: нет
- Что делает: автоматически отправлять `SetReady`.

`bot.autoStartIfHost`
- Тип: `bool`
- Обязательно: нет
- Что делает: для `host` автоматически стартовать матч, когда все готовы.

`bot.maxRuntimeSeconds`
- Тип: `int`
- Обязательно: нет
- Диапазон: `10..7200` (клампится)
- Что делает: ограничивает длительность одного запуска агента.

## Блок `ai`
`ai.enabled`
- Тип: `bool`
- Обязательно: да
- Что делает: включает LLM decisions.
- `false`: rules-only, без затрат на модель.

`ai.apiKey`
- Тип: `string`
- Обязательно: при `enabled=true`
- Что делает: ключ провайдера OpenAI-compatible API.

`ai.quality`
- Тип: `string`
- Обязательно: нет
- Значения: `cheap` | `balanced` | `high`
- Что делает: выбирает профиль моделей.

Профили качества:
- `cheap`: `gpt-4.1-nano` для всех шаблонов.
- `balanced`: `gpt-4.1-nano` + `gpt-4.1-mini` для голосования.
- `high`: `gpt-4.1-mini` для всех шаблонов.

`ai.baseUrl`
- Тип: `string`
- Обязательно: нет
- Что делает: endpoint провайдера (`https://api.openai.com`).

`ai.timeoutMs`
- Тип: `int`
- Обязательно: нет
- Диапазон: `500..120000` (клампится)
- Что делает: таймаут запроса к модели.

`ai.temperature`
- Тип: `double`
- Обязательно: нет
- Что делает: вариативность генерации.

`ai.maxTokens`
- Тип: `int`
- Обязательно: нет
- Диапазон: `64..4096` (клампится)
- Что делает: верхняя граница длины ответа модели.

## Блок `advanced` (опционально)
Использовать, когда базовой схемы уже недостаточно.

`advanced.roomRulesOverrides`
- Тип: `object|null`
- Что делает: override правил комнаты при создании.

`advanced.saveDiagnosticsArtifact`
- Тип: `bool`
- Что делает: сохранять JSON-артефакт запуска агента.

`advanced.diagnosticsDirectory`
- Тип: `string`
- Что делает: путь, куда сохранять артефакты.

`advanced.artifactFilePrefix`
- Тип: `string`
- Что делает: префикс имени артефакта.

`advanced.diagnosticsMaxEntries`
- Тип: `int`
- Диапазон: `200..20000` (клампится)
- Что делает: ограничение объема timeline в артефакте.

### `advanced.prompt`
`persona`
- Роль/архетип агента для модели.

`behavioralStyle`
- Тон и стиль коммуникации.

`additionalSystemInstruction`
- Дополнительные системные ограничения/правила.

`objectiveVoting`
- Цель в фазе дневного голосования.

`objectiveNightActions`
- Цель в фазе ночных действий.

`objectiveChat`
- Цель в chat-решениях.

`objectiveGeneral`
- Цель для прочих фаз/ситуаций.

`chatContextMessages`
- Сколько последних сообщений чата отправлять в prompt.

`snapshotMaxChars`
- Ограничение размера snapshot-контекста для prompt.

### `advanced.decisionPolicy`
`llmCanControlLobbyCommands`
- Может ли LLM управлять лобби-командами (`SetReady`, `StartGame`).

`llmCanIssueSetPhaseReady`
- Может ли LLM отправлять `SetPhaseReady`.

`requireVoteBeforeChatInVoting`
- Приоритет голоса над chat в voting-фазе.

`chatAllowedInLobby`
- Разрешать чат в лобби.

`chatAllowedInDayDiscussion`
- Разрешать чат в дневной дискуссии.

`chatAllowedInDayVoting`
- Разрешать чат в дневном голосовании.

`chatAllowedInNight`
- Разрешать чат ночью.

`minVoteCommandRemainingMs`
- Минимум времени до дедлайна, чтобы отправлять vote-команду.

`minNightActionRemainingMs`
- Минимум времени до дедлайна, чтобы отправлять night action.

`minChatRemainingMs`
- Минимум времени до дедлайна, чтобы отправлять chat.

`llmAllowedCommandTypes`
- Явный allow-list типов команд для LLM.

## Рекомендованный порядок запуска
1. Запустить с `appsettings.json` и `ai.enabled=false`.
2. Проверить стабильность flow (join/ready/start/phase progression).
3. Включить LLM: `ai.enabled=true`, `quality=cheap`.
4. Переходить к `appsettings.advanced.json` только для продуктового тюнинга.
