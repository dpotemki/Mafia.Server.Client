using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mafia.Server.ReferenceClient;

public sealed record ReferenceAgentRunResult(
    string RoomId,
    string PlayerId,
    string Role,
    bool Completed,
    string? Winner,
    string StopReason,
    int CommandsAttempted,
    int CommandsSucceeded,
    int CommandsFailed,
    double ValidCommandRate,
    int InvalidCommandCount,
    double InvalidCommandRate,
    int DecisionCount,
    double DecisionLatencyAvgMs,
    double DecisionLatencyP95Ms,
    int LlmDecisionCount,
    int LlmPromptTokens,
    int LlmCachedPromptTokens,
    int LlmCompletionTokens,
    int LlmTotalTokens,
    double LlmEstimatedCostUsd,
    double LlmEstimatedCostPerDecisionUsd,
    int ReconnectAttempts,
    int ReconnectSuccesses,
    double ReconnectSuccessRate,
    int WsMessagesReceived,
    int SnapshotPolls,
    int TimelineEntries,
    IReadOnlyList<ReferenceAgentTimelineEntry> Timeline,
    DateTime StartedAtUtc,
    DateTime EndedAtUtc);

public sealed record ReferenceAgentTimelineEntry(
    DateTime TimestampUtc,
    string Kind,
    string RoomId,
    string PlayerId,
    long? EventSeq,
    string? Phase,
    Guid? CommandId,
    string? CommandType,
    string Outcome,
    string? Details);

public sealed class ReferenceAgentRunner
{
    private readonly ReferenceClient _client;
    private readonly int _schemaVersion;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly Func<ReferenceAgentConfig, JsonSerializerOptions, (IReferenceAgentDecisionProvider Primary, IReferenceAgentDecisionProvider Fallback)> _decisionProviderFactory;
    private readonly HashSet<string> _commandDedup = new(StringComparer.Ordinal);
    private readonly AgentDiagnosticsMetrics _metrics = new();
    private long _lastDecisionChatSeq;
    private DateTime _lastChatSentAtUtc;
    private string _chatPhaseFingerprint = string.Empty;
    private int _chatMessagesSentInPhase;

    public ReferenceAgentRunner(
        ReferenceClient client,
        int schemaVersion = 1,
        JsonSerializerOptions? jsonOptions = null,
        Func<ReferenceAgentConfig, JsonSerializerOptions, (IReferenceAgentDecisionProvider Primary, IReferenceAgentDecisionProvider Fallback)>? decisionProviderFactory = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _schemaVersion = schemaVersion;
        _jsonOptions = jsonOptions ?? ReferenceJson.Options;
        _decisionProviderFactory = decisionProviderFactory
            ?? ((agentConfig, options) => ReferenceAgentDecisionProviderFactory.Create(agentConfig, options));
    }

    public async Task<ReferenceAgentRunResult> RunAsync(
        ReferenceClientConfig config,
        CancellationToken cancellationToken = default)
    {
        if (config is null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        _commandDedup.Clear();
        _lastDecisionChatSeq = 0;
        _lastChatSentAtUtc = DateTime.MinValue;
        _chatPhaseFingerprint = string.Empty;
        _chatMessagesSentInPhase = 0;
        _metrics.Reset(Math.Clamp(config.Agent.DiagnosticsMaxEntries, 200, 20_000));
        var (primaryDecisionProvider, fallbackDecisionProvider) = _decisionProviderFactory(config.Agent, _jsonOptions);

        var startedAtUtc = DateTime.UtcNow;
        var role = ParseRole(config.Agent.Role);
        var accessToken = await ResolveAccessTokenAsync(_client, config, cancellationToken);
        var session = await PrepareSessionAsync(config, role, accessToken, cancellationToken);
        _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
            DateTime.UtcNow,
            Kind: "SessionPrepared",
            RoomId: session.RoomId,
            PlayerId: session.PlayerId,
            EventSeq: null,
            Phase: null,
            CommandId: null,
                CommandType: null,
                Outcome: "ok",
                Details: $"role={role}"));
        if (!primaryDecisionProvider.IsAvailable)
        {
            _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
                DateTime.UtcNow,
                Kind: "DecisionProvider",
                RoomId: session.RoomId,
                PlayerId: session.PlayerId,
                EventSeq: null,
                Phase: null,
                CommandId: null,
                CommandType: null,
                Outcome: "fallback",
                Details: primaryDecisionProvider.UnavailableReason ?? "primary unavailable"));
        }

        var state = new AgentRuntimeState(session.RoomId, session.PlayerId);
        var stopReason = "MaxRuntimeExceeded";
        var maxRuntime = TimeSpan.FromSeconds(Math.Clamp(config.Agent.MaxRuntimeSeconds, 10, 7200));
        var deadline = DateTime.UtcNow.Add(maxRuntime);
        var wsTimeout = TimeSpan.FromMilliseconds(Math.Clamp(config.Agent.WsReadTimeoutMs, 200, 10_000));
        var loopDelay = TimeSpan.FromMilliseconds(Math.Clamp(config.Agent.LoopIdleMs, 25, 2000));

        ReferenceWebSocketClient? socket = null;
        try
        {
            socket = await ConnectPlayerSocketAsync(session, fromSeq: null, isReconnect: false, cancellationToken);
            var initialSnapshot = await socket.WaitForSnapshotAsync(TimeSpan.FromSeconds(10), cancellationToken);
            state.ApplySnapshot(initialSnapshot);
            _metrics.RecordWsMessage();
            _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
                DateTime.UtcNow,
                Kind: "WsSnapshot",
                RoomId: state.RoomId,
                PlayerId: state.SelfPlayerId,
                EventSeq: initialSnapshot.SnapshotSeq,
                Phase: state.PhaseFingerprint,
                CommandId: null,
                CommandType: null,
                Outcome: "received",
                Details: null));
        }
        catch (TimeoutException)
        {
            stopReason = "InitialSnapshotTimeout";
            return BuildResult(state, role, completed: false, stopReason, startedAtUtc);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var fallbackSnapshot = await _client.GetSnapshotAsync(session.RoomId, session.AccessToken, cancellationToken);
            state.ApplySnapshot(fallbackSnapshot);
            _metrics.RecordSnapshotPoll();
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                await RunDecisionCycleAsync(
                    config,
                    role,
                    session,
                    state,
                    primaryDecisionProvider,
                    fallbackDecisionProvider,
                    cancellationToken);
                if (state.Status == "Finished")
                {
                    stopReason = "Finished";
                    return BuildResult(state, role, completed: true, stopReason, startedAtUtc);
                }

                if (socket is not null)
                {
                    try
                    {
                        var message = await socket.ReadNextAsync(wsTimeout, cancellationToken);
                        state.ApplyServerMessage(message);
                        _metrics.RecordWsMessage();
                        _metrics.AddTimeline(ToTimelineEntry(message, state));
                    }
                    catch (TimeoutException)
                    {
                        // keep loop alive to allow polling snapshot + decisions
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        socket = await TryReconnectAsync(socket, session, state, cancellationToken);
                    }
                    catch (Exception)
                    {
                        socket = await TryReconnectAsync(socket, session, state, cancellationToken);
                    }
                }

                if (loopDelay > TimeSpan.Zero)
                {
                    await Task.Delay(loopDelay, cancellationToken);
                }
            }
        }
        finally
        {
            if (socket is not null)
            {
                await socket.DisposeAsync();
            }
        }

        stopReason = cancellationToken.IsCancellationRequested ? "Canceled" : "MaxRuntimeExceeded";
        return BuildResult(state, role, completed: state.Status == "Finished", stopReason, startedAtUtc);
    }

    private async Task RunDecisionCycleAsync(
        ReferenceClientConfig config,
        AgentRole role,
        AgentSession session,
        AgentRuntimeState state,
        IReferenceAgentDecisionProvider primaryDecisionProvider,
        IReferenceAgentDecisionProvider fallbackDecisionProvider,
        CancellationToken cancellationToken)
    {
        var decisionStarted = Stopwatch.GetTimestamp();
        try
        {
            var decisionPolicy = config.Agent.DecisionPolicy;
            var snapshot = await _client.GetSnapshotAsync(session.RoomId, session.AccessToken, cancellationToken);
            state.ApplySnapshot(snapshot);
            _metrics.RecordSnapshotPoll();

            if (state.Status == "Finished")
            {
                return;
            }

            if (!string.Equals(primaryDecisionProvider.Name, fallbackDecisionProvider.Name, StringComparison.OrdinalIgnoreCase)
                && primaryDecisionProvider.IsAvailable)
            {
                var decisionContext = state.BuildDecisionContext(_lastDecisionChatSeq);
                var primaryDecision = await TryGetPrimaryDecisionAsync(
                    primaryDecisionProvider,
                    fallbackDecisionProvider,
                    decisionContext,
                    state,
                    config.Agent,
                    cancellationToken);
                if (primaryDecision is not null)
                {
                    if (string.Equals(primaryDecision.PromptTemplate, "Chat", StringComparison.OrdinalIgnoreCase)
                        && decisionContext.LatestChatSeq > 0)
                    {
                        _lastDecisionChatSeq = Math.Max(_lastDecisionChatSeq, decisionContext.LatestChatSeq);
                    }

                    var applied = await TryApplyDecisionAsync(
                        state,
                        session.RoomSessionToken,
                        primaryDecision,
                        config.Agent,
                        cancellationToken);
                    if (applied)
                    {
                        return;
                    }
                }
            }

            if (state.Status == "Lobby")
            {
                if (config.Agent.AutoReady && !state.IsSelfReady)
                {
                    await SendCommandAsync(
                        state,
                        session.RoomSessionToken,
                        "SetReady",
                        new { isReady = true },
                        dedupeSuffix: "ready-true",
                        cancellationToken);
                    return;
                }

                if (role == AgentRole.Host
                    && config.Agent.AutoStartIfHost
                    && state.PlayerCount >= Math.Max(config.PlayersCount, 1)
                    && state.AllPlayersReady)
                {
                    await SendCommandAsync(
                        state,
                        session.RoomSessionToken,
                        "StartGame",
                        new { },
                        dedupeSuffix: "start-game",
                        cancellationToken);
                }

                return;
            }

            if (state.Status != "InGame" || !state.IsSelfAlive)
            {
                return;
            }

            if (state.PhaseReadyEnabled && !state.IsSelfPhaseReady)
            {
                await SendCommandAsync(
                    state,
                    session.RoomSessionToken,
                    "SetPhaseReady",
                    new { isReady = true },
                    dedupeSuffix: "phase-ready-true",
                    cancellationToken);
                return;
            }

            if (state.MainPhase == "Day" && state.SubPhase == "Voting")
            {
                var minVoteRemainingMs = Math.Clamp(decisionPolicy.MinVoteCommandRemainingMs, 0, 60_000);
                if (state.HasTimeForCommand(TimeSpan.FromMilliseconds(minVoteRemainingMs)))
                {
                    var voteTarget = PickVoteTarget(state);
                    if (!string.IsNullOrWhiteSpace(voteTarget)
                        && !string.Equals(voteTarget, state.SelfVoteTarget, StringComparison.Ordinal))
                    {
                        await SendCommandAsync(
                            state,
                            session.RoomSessionToken,
                            "Vote",
                            new { targetPlayerId = voteTarget },
                            dedupeSuffix: $"vote:{voteTarget}",
                            cancellationToken);
                    }
                }

                return;
            }

            if (state.MainPhase == "Night" && state.SubPhase == "NightActions" && !state.SelfNightActionSubmitted)
            {
                var minNightActionRemainingMs = Math.Clamp(decisionPolicy.MinNightActionRemainingMs, 0, 60_000);
                if (!state.HasTimeForCommand(TimeSpan.FromMilliseconds(minNightActionRemainingMs)))
                {
                    return;
                }

                if (state.IsMafiaSelf)
                {
                    var killTarget = PickNightKillTarget(state);
                    if (!string.IsNullOrWhiteSpace(killTarget))
                    {
                        await SendCommandAsync(
                            state,
                            session.RoomSessionToken,
                            "SubmitNightAction",
                            new { actionType = "MafiaKill", targetPlayerId = killTarget },
                            dedupeSuffix: $"night:kill:{killTarget}",
                            cancellationToken);
                    }

                    return;
                }

                if (string.Equals(state.SelfRole, "Sheriff", StringComparison.Ordinal))
                {
                    var checkTarget = PickSheriffTarget(state);
                    if (!string.IsNullOrWhiteSpace(checkTarget))
                    {
                        await SendCommandAsync(
                            state,
                            session.RoomSessionToken,
                            "SubmitNightAction",
                            new { actionType = "SheriffCheck", targetPlayerId = checkTarget },
                            dedupeSuffix: $"night:check:{checkTarget}",
                            cancellationToken);
                    }

                    return;
                }

                if (string.Equals(state.SelfRole, "Doctor", StringComparison.Ordinal))
                {
                    var healTarget = PickDoctorTarget(state);
                    if (!string.IsNullOrWhiteSpace(healTarget))
                    {
                        await SendCommandAsync(
                            state,
                            session.RoomSessionToken,
                            "SubmitNightAction",
                            new { actionType = "DoctorHeal", targetPlayerId = healTarget },
                            dedupeSuffix: $"night:heal:{healTarget}",
                            cancellationToken);
                    }
                }
            }
        }
        finally
        {
            _metrics.RecordDecisionLatency(Stopwatch.GetElapsedTime(decisionStarted).TotalMilliseconds);
        }
    }

    private async Task<ReferenceAgentDecision?> TryGetPrimaryDecisionAsync(
        IReferenceAgentDecisionProvider primaryDecisionProvider,
        IReferenceAgentDecisionProvider fallbackDecisionProvider,
        ReferenceAgentDecisionContext context,
        AgentRuntimeState state,
        ReferenceAgentConfig agentConfig,
        CancellationToken cancellationToken)
    {
        var maxAttempts = Math.Clamp(agentConfig.DecisionRetryBudget, 0, 3) + 1;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var decision = await primaryDecisionProvider.DecideAsync(context, cancellationToken);
                if (decision.LlmUsage is not null)
                {
                    _metrics.RecordLlmUsage(decision.LlmUsage);
                }

                _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
                    DateTime.UtcNow,
                    Kind: "Decision",
                    RoomId: state.RoomId,
                    PlayerId: state.SelfPlayerId,
                    EventSeq: state.LastSeenSeq > 0 ? (long?)state.LastSeenSeq : null,
                    Phase: state.PhaseFingerprint,
                    CommandId: null,
                    CommandType: decision.CommandType,
                    Outcome: $"{primaryDecisionProvider.Name}:{decision.Type}",
                    Details: BuildDecisionDetails(decision)));
                return decision;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt < maxAttempts)
                {
                    _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
                        DateTime.UtcNow,
                        Kind: "DecisionProviderRetry",
                        RoomId: state.RoomId,
                        PlayerId: state.SelfPlayerId,
                        EventSeq: state.LastSeenSeq > 0 ? (long?)state.LastSeenSeq : null,
                        Phase: state.PhaseFingerprint,
                        CommandId: null,
                        CommandType: null,
                        Outcome: "retry",
                        Details: $"{primaryDecisionProvider.Name} attempt {attempt}/{maxAttempts}: {Truncate(ex.Message, 200)}"));
                    continue;
                }

                _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
                    DateTime.UtcNow,
                    Kind: "DecisionProvider",
                    RoomId: state.RoomId,
                    PlayerId: state.SelfPlayerId,
                    EventSeq: state.LastSeenSeq > 0 ? (long?)state.LastSeenSeq : null,
                    Phase: state.PhaseFingerprint,
                    CommandId: null,
                    CommandType: null,
                    Outcome: "fallback",
                    Details: $"{primaryDecisionProvider.Name}->{fallbackDecisionProvider.Name}: {Truncate(ex.Message, 200)}"));
                return null;
            }
        }

        return null;
    }

    private async Task<bool> TryApplyDecisionAsync(
        AgentRuntimeState state,
        string roomSessionToken,
        ReferenceAgentDecision decision,
        ReferenceAgentConfig agentConfig,
        CancellationToken cancellationToken)
    {
        switch (decision.Type)
        {
            case ReferenceAgentDecisionType.Skip:
                // Skip means "no provider command". Keep running built-in fallback logic.
                return false;
            case ReferenceAgentDecisionType.Chat:
            {
                var decisionPolicy = agentConfig.DecisionPolicy;
                if (!agentConfig.ChatDecisionEnabled)
                {
                    AddDecisionGateTimeline(state, decision, "chat-disabled", "chat decisions disabled by config");
                    return true;
                }

                if (!CanSendChatInCurrentState(state, decisionPolicy))
                {
                    AddDecisionGateTimeline(state, decision, "chat-phase-gate", "chat not allowed in current status/phase");
                    return false;
                }

                if (string.IsNullOrWhiteSpace(decision.ChatText))
                {
                    AddDecisionGateTimeline(state, decision, "chat-empty", "chat text is empty");
                    return false;
                }

                if (decisionPolicy.RequireVoteBeforeChatInVoting
                    && state.MainPhase == "Day"
                    && state.SubPhase == "Voting"
                    && string.IsNullOrWhiteSpace(state.SelfVoteTarget))
                {
                    AddDecisionGateTimeline(state, decision, "chat-priority-gate", "vote is pending; command action has priority");
                    return false;
                }

                var minChatRemainingMs = Math.Clamp(decisionPolicy.MinChatRemainingMs, 0, 60_000);
                if (!state.HasTimeForCommand(TimeSpan.FromMilliseconds(minChatRemainingMs)))
                {
                    AddDecisionGateTimeline(state, decision, "chat-time-gate", "phase is about to switch; skip chat send");
                    return true;
                }

                if (!IsLlmCommandAllowedByPolicy(decisionPolicy, "SendChatMessage"))
                {
                    AddDecisionGateTimeline(
                        state,
                        decision,
                        "chat-policy-gate",
                        "SendChatMessage is not allowed by decisionPolicy.llmAllowedCommandTypes");
                    return false;
                }

                if (!TryAcquireChatPermit(state, agentConfig, out var denyReason))
                {
                    AddDecisionGateTimeline(state, decision, "chat-rate-gate", denyReason);
                    return true;
                }

                var channel = string.IsNullOrWhiteSpace(decision.ChatChannel)
                    ? "Public"
                    : decision.ChatChannel;
                var sent = await SendCommandAsync(
                    state,
                    roomSessionToken,
                    "SendChatMessage",
                    new { channel, text = decision.ChatText },
                    dedupeSuffix: $"chat:{channel}:{decision.ChatText.GetHashCode(StringComparison.Ordinal)}",
                    cancellationToken);
                if (sent)
                {
                    _lastChatSentAtUtc = DateTime.UtcNow;
                    _chatPhaseFingerprint = state.PhaseFingerprint;
                    _chatMessagesSentInPhase++;
                }

                return sent;
            }
            case ReferenceAgentDecisionType.Command:
            {
                var decisionPolicy = agentConfig.DecisionPolicy;
                if (string.IsNullOrWhiteSpace(decision.CommandType) || decision.CommandPayload is null)
                {
                    AddDecisionGateTimeline(state, decision, "command-invalid", "missing commandType or payload");
                    return false;
                }

                if (!IsLlmCommandAllowedByPolicy(decisionPolicy, decision.CommandType))
                {
                    var allowed = decisionPolicy.LlmAllowedCommandTypes is { Length: > 0 }
                        ? string.Join(", ", decisionPolicy.LlmAllowedCommandTypes)
                        : "<all>";
                    AddDecisionGateTimeline(
                        state,
                        decision,
                        "command-policy-gate",
                        $"command '{decision.CommandType}' is not allowed by decisionPolicy.llmAllowedCommandTypes=[{allowed}]");
                    return false;
                }

                if (state.Status == "Lobby"
                    && (string.Equals(decision.CommandType, "SetReady", StringComparison.Ordinal)
                        || string.Equals(decision.CommandType, "StartGame", StringComparison.Ordinal))
                    && !decisionPolicy.LlmCanControlLobbyCommands)
                {
                    AddDecisionGateTimeline(
                        state,
                        decision,
                        "command-policy-gate",
                        $"lobby command '{decision.CommandType}' is rule-engine-owned");
                    return false;
                }

                if (!CanSendCommandByGate(state, decision.CommandType, decisionPolicy))
                {
                    AddDecisionGateTimeline(state, decision, "command-phase-gate", $"command '{decision.CommandType}' is not allowed now");
                    return false;
                }

                if (!TryValidateCommandPayload(state, decision.CommandType, decision.CommandPayload, out var payloadReason))
                {
                    AddDecisionGateTimeline(state, decision, "command-payload-gate", payloadReason);
                    return false;
                }

                var sent = await SendCommandAsync(
                    state,
                    roomSessionToken,
                    decision.CommandType,
                    decision.CommandPayload,
                    dedupeSuffix: $"provider:{decision.CommandType}:{decision.CommandPayload.ToJsonString().GetHashCode(StringComparison.Ordinal)}",
                    cancellationToken);
                return sent;
            }
            default:
                return false;
        }
    }

    private static bool TryValidateCommandPayload(
        AgentRuntimeState state,
        string commandType,
        JsonNode payload,
        out string reason)
    {
        reason = string.Empty;

        if (payload is not JsonObject payloadObject)
        {
            reason = "payload must be a JSON object";
            return false;
        }

        switch (commandType)
        {
            case "Vote":
            {
                if (!TryReadPayloadString(payloadObject, "targetPlayerId", out var targetPlayerId))
                {
                    reason = "vote targetPlayerId is required";
                    return false;
                }

                if (string.Equals(targetPlayerId, state.SelfPlayerId, StringComparison.Ordinal))
                {
                    reason = "cannot vote self";
                    return false;
                }

                if (state.AllowedVoteTargets.Count > 0 && !state.AllowedVoteTargets.Contains(targetPlayerId))
                {
                    reason = "vote target is not allowed by snapshot";
                    return false;
                }

                if (!state.Players.TryGetValue(targetPlayerId, out var targetPlayer) || !targetPlayer.IsAlive)
                {
                    reason = "vote target must be alive";
                    return false;
                }

                return true;
            }
            case "SubmitNightAction":
            {
                if (!TryReadPayloadString(payloadObject, "actionType", out var actionType))
                {
                    reason = "night actionType is required";
                    return false;
                }

                if (!TryReadPayloadString(payloadObject, "targetPlayerId", out var targetPlayerId))
                {
                    reason = "night targetPlayerId is required";
                    return false;
                }

                if (!IsNightActionAllowedForRole(state.SelfRole, actionType))
                {
                    reason = $"action '{actionType}' not allowed for role '{state.SelfRole ?? "unknown"}'";
                    return false;
                }

                if (!state.Players.TryGetValue(targetPlayerId, out var targetPlayer) || !targetPlayer.IsAlive)
                {
                    reason = "night target must be alive";
                    return false;
                }

                if (string.Equals(targetPlayerId, state.SelfPlayerId, StringComparison.Ordinal)
                    && (string.Equals(actionType, "MafiaKill", StringComparison.Ordinal)
                        || string.Equals(actionType, "SheriffCheck", StringComparison.Ordinal)))
                {
                    reason = $"self-target is not allowed for '{actionType}'";
                    return false;
                }

                return true;
            }
            case "SetPhaseReady":
            case "SetReady":
            {
                if (!TryReadPayloadBool(payloadObject, "isReady", out _))
                {
                    reason = "isReady bool is required";
                    return false;
                }

                return true;
            }
            case "SendChatMessage":
            {
                if (!TryReadPayloadString(payloadObject, "text", out _))
                {
                    reason = "chat text is required";
                    return false;
                }

                return true;
            }
            default:
                return true;
        }
    }

    private static bool IsNightActionAllowedForRole(string? role, string actionType)
    {
        return actionType switch
        {
            "MafiaKill" => string.Equals(role, "Mafia", StringComparison.Ordinal)
                           || string.Equals(role, "Don", StringComparison.Ordinal),
            "SheriffCheck" => string.Equals(role, "Sheriff", StringComparison.Ordinal),
            "DoctorHeal" => string.Equals(role, "Doctor", StringComparison.Ordinal),
            _ => false
        };
    }

    private static bool TryReadPayloadString(JsonObject payload, string propertyName, out string value)
    {
        value = string.Empty;
        if (!payload.TryGetPropertyValue(propertyName, out var node))
        {
            return false;
        }

        if (node is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var parsed) && !string.IsNullOrWhiteSpace(parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private static bool TryReadPayloadBool(JsonObject payload, string propertyName, out bool value)
    {
        value = false;
        if (!payload.TryGetPropertyValue(propertyName, out var node))
        {
            return false;
        }

        return node is JsonValue jsonValue && jsonValue.TryGetValue<bool>(out value);
    }

    private bool TryAcquireChatPermit(AgentRuntimeState state, ReferenceAgentConfig agentConfig, out string denyReason)
    {
        if (!string.Equals(_chatPhaseFingerprint, state.PhaseFingerprint, StringComparison.Ordinal))
        {
            _chatPhaseFingerprint = state.PhaseFingerprint;
            _chatMessagesSentInPhase = 0;
        }

        var maxPerPhase = Math.Clamp(agentConfig.ChatMaxMessagesPerPhase, 1, 20);
        if (_chatMessagesSentInPhase >= maxPerPhase)
        {
            denyReason = $"per-phase limit reached ({_chatMessagesSentInPhase}/{maxPerPhase})";
            return false;
        }

        var minInterval = TimeSpan.FromMilliseconds(Math.Clamp(agentConfig.ChatMinIntervalMs, 0, 60_000));
        if (minInterval > TimeSpan.Zero
            && _lastChatSentAtUtc != DateTime.MinValue
            && (DateTime.UtcNow - _lastChatSentAtUtc) < minInterval)
        {
            var remainingMs = (int)Math.Ceiling((minInterval - (DateTime.UtcNow - _lastChatSentAtUtc)).TotalMilliseconds);
            denyReason = $"cooldown active ({remainingMs} ms left)";
            return false;
        }

        denyReason = string.Empty;
        return true;
    }

    private static bool CanSendChatInCurrentState(AgentRuntimeState state, ReferenceAgentDecisionPolicyConfig decisionPolicy)
    {
        if (state.Status == "Lobby")
        {
            return decisionPolicy.ChatAllowedInLobby;
        }

        if (state.Status != "InGame")
        {
            return false;
        }

        if (state.MainPhase == "Day" && state.SubPhase == "Discussion")
        {
            return decisionPolicy.ChatAllowedInDayDiscussion;
        }

        if (state.MainPhase == "Day" && state.SubPhase == "Voting")
        {
            return decisionPolicy.ChatAllowedInDayVoting;
        }

        if (state.MainPhase == "Night")
        {
            return decisionPolicy.ChatAllowedInNight;
        }

        return false;
    }

    private static bool CanSendCommandByGate(
        AgentRuntimeState state,
        string commandType,
        ReferenceAgentDecisionPolicyConfig decisionPolicy)
    {
        return commandType switch
        {
            "SetReady" => decisionPolicy.LlmCanControlLobbyCommands && state.Status == "Lobby",
            "StartGame" => decisionPolicy.LlmCanControlLobbyCommands && state.Status == "Lobby",
            "SetPhaseReady" => decisionPolicy.LlmCanIssueSetPhaseReady
                               && state.Status == "InGame"
                               && state.PhaseReadyEnabled
                               && !state.IsSelfPhaseReady,
            "Vote" => state.Status == "InGame" && state.MainPhase == "Day" && state.SubPhase == "Voting",
            "SubmitNightAction" => state.Status == "InGame"
                                   && state.MainPhase == "Night"
                                   && state.SubPhase == "NightActions"
                                   && !state.SelfNightActionSubmitted,
            "SendChatMessage" => CanSendChatInCurrentState(state, decisionPolicy),
            _ => false
        };
    }

    private static bool IsLlmCommandAllowedByPolicy(
        ReferenceAgentDecisionPolicyConfig decisionPolicy,
        string commandType)
    {
        if (string.IsNullOrWhiteSpace(commandType))
        {
            return false;
        }

        var allowList = decisionPolicy.LlmAllowedCommandTypes;
        if (allowList is null || allowList.Length == 0)
        {
            return true;
        }

        return allowList.Any(item => string.Equals(item?.Trim(), commandType, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> SendCommandAsync(
        AgentRuntimeState state,
        string roomSessionToken,
        string commandType,
        object payload,
        string dedupeSuffix,
        CancellationToken cancellationToken)
    {
        var dedupeKey = $"{commandType}|{state.PhaseFingerprint}|{dedupeSuffix}";
        if (_commandDedup.Contains(dedupeKey))
        {
            return false;
        }

        var command = CommandEnvelope.Create(
            state.RoomId,
            commandType,
            payload,
            schemaVersion: _schemaVersion,
            clientLastSeenSeq: state.LastSeenSeq > 0 ? state.LastSeenSeq : null,
            options: _jsonOptions);

        _metrics.RecordCommandAttempt();
        _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
            DateTime.UtcNow,
            Kind: "CommandAttempt",
            RoomId: state.RoomId,
            PlayerId: state.SelfPlayerId,
            EventSeq: state.LastSeenSeq > 0 ? state.LastSeenSeq : null,
            Phase: state.PhaseFingerprint,
            CommandId: command.CommandId,
            CommandType: commandType,
            Outcome: "attempt",
            Details: null));

        try
        {
            await _client.SendDebugCommandAsync(command, roomSessionToken, cancellationToken);
            _metrics.RecordCommandSuccess();
            _commandDedup.Add(dedupeKey);
            _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
                DateTime.UtcNow,
                Kind: "CommandOutcome",
                RoomId: state.RoomId,
                PlayerId: state.SelfPlayerId,
                EventSeq: state.LastSeenSeq > 0 ? state.LastSeenSeq : null,
                Phase: state.PhaseFingerprint,
                CommandId: command.CommandId,
                CommandType: commandType,
                Outcome: "success",
                Details: null));
            return true;
        }
        catch (HttpRequestException ex)
        {
            _metrics.RecordCommandFailure();
            if (IsLikelyInvalidCommand(ex))
            {
                _metrics.RecordInvalidCommand();
            }

            _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
                DateTime.UtcNow,
                Kind: "CommandOutcome",
                RoomId: state.RoomId,
                PlayerId: state.SelfPlayerId,
                EventSeq: state.LastSeenSeq > 0 ? state.LastSeenSeq : null,
                Phase: state.PhaseFingerprint,
                CommandId: command.CommandId,
                CommandType: commandType,
                Outcome: "failed",
                Details: $"status={(int?)ex.StatusCode}; message={Truncate(ex.Message, 220)}"));
            return false;
        }
    }

    private async Task<AgentSession> PrepareSessionAsync(
        ReferenceClientConfig config,
        AgentRole role,
        string accessToken,
        CancellationToken cancellationToken)
    {
        if (role == AgentRole.Host)
        {
            var create = await _client.CreateRoomAsync(
                new CreateRoomRequest(config.PlayersCount, config.RoomName, config.PresetId, config.RoomRulesOverrides),
                accessToken,
                cancellationToken);

            var join = await _client.JoinRoomAsync(
                create.RoomId,
                new JoinRoomRequest(config.DisplayName),
                accessToken,
                cancellationToken);

            return new AgentSession(accessToken, join.RoomId, join.PlayerId, join.RoomSessionToken);
        }

        var roomId = await ResolveRoomForJoinerAsync(config, accessToken, cancellationToken);
        var joined = await _client.JoinRoomAsync(
            roomId,
            new JoinRoomRequest(config.DisplayName),
            accessToken,
            cancellationToken);

        return new AgentSession(accessToken, joined.RoomId, joined.PlayerId, joined.RoomSessionToken);
    }

    private async Task<string> ResolveRoomForJoinerAsync(
        ReferenceClientConfig config,
        string accessToken,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(config.Agent.RoomId))
        {
            return config.Agent.RoomId;
        }

        var pollDelayMs = Math.Clamp(config.Agent.DiscoverPollMs, 100, 30_000);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(config.Agent.DiscoverTimeoutSeconds, 5, 3600));
        var deadline = DateTime.UtcNow.Add(timeout);
        var textFilter = !string.IsNullOrWhiteSpace(config.Agent.RoomNameFilter)
            ? config.Agent.RoomNameFilter
            : config.RoomName;

        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            var rooms = await _client.GetRoomsAsync(
                cursor: null,
                take: 20,
                status: "Lobby",
                hasSlots: true,
                text: textFilter,
                accessToken: accessToken,
                cancellationToken: cancellationToken);

            var found = rooms.Items.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(found?.RoomId))
            {
                return found.RoomId;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(pollDelayMs), cancellationToken);
        }

        throw new TimeoutException("Joiner could not discover target room in time.");
    }

    private static string? PickVoteTarget(AgentRuntimeState state)
    {
        var candidates = state.AllowedVoteTargets.Count > 0
            ? state.AllowedVoteTargets.ToHashSet(StringComparer.Ordinal)
            : state.Players.Values
                .Where(p => p.IsAlive)
                .Select(p => p.PlayerId)
                .ToHashSet(StringComparer.Ordinal);

        candidates.Remove(state.SelfPlayerId);
        if (candidates.Count == 0)
        {
            return null;
        }

        if (state.IsMafiaSelf)
        {
            var townTarget = candidates
                .Where(playerId => !state.MafiaTeamIds.Contains(playerId))
                .OrderBy(playerId => playerId, StringComparer.Ordinal)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(townTarget))
            {
                return townTarget;
            }
        }
        else
        {
            var suspect = candidates
                .Where(playerId => state.SheriffSuspectedMafia.Contains(playerId))
                .OrderBy(playerId => playerId, StringComparer.Ordinal)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(suspect))
            {
                return suspect;
            }
        }

        return candidates.OrderBy(playerId => playerId, StringComparer.Ordinal).FirstOrDefault();
    }

    private static string? PickNightKillTarget(AgentRuntimeState state)
    {
        var candidates = state.Players.Values
            .Where(p => p.IsAlive)
            .Select(p => p.PlayerId)
            .Where(playerId => !string.Equals(playerId, state.SelfPlayerId, StringComparison.Ordinal))
            .Where(playerId => !state.MafiaTeamIds.Contains(playerId))
            .OrderBy(playerId => playerId, StringComparer.Ordinal)
            .ToList();
        return candidates.Count > 0 ? candidates[0] : null;
    }

    private static string? PickSheriffTarget(AgentRuntimeState state)
    {
        var candidates = state.Players.Values
            .Where(p => p.IsAlive)
            .Select(p => p.PlayerId)
            .Where(playerId => !string.Equals(playerId, state.SelfPlayerId, StringComparison.Ordinal))
            .OrderBy(playerId => playerId, StringComparer.Ordinal)
            .ToList();
        return candidates.Count > 0 ? candidates[0] : null;
    }

    private static string? PickDoctorTarget(AgentRuntimeState state)
        => state.SelfPlayerId;

    private ReferenceAgentRunResult BuildResult(
        AgentRuntimeState state,
        AgentRole role,
        bool completed,
        string stopReason,
        DateTime startedAtUtc)
    {
        var endedAtUtc = DateTime.UtcNow;
        var attempted = _metrics.CommandsAttempted;
        var validRate = attempted == 0
            ? 0d
            : (_metrics.CommandsSucceeded * 100d) / attempted;
        var invalidRate = attempted == 0
            ? 0d
            : (_metrics.InvalidCommandCount * 100d) / attempted;
        var reconnectRate = _metrics.ReconnectAttempts == 0
            ? 100d
            : (_metrics.ReconnectSuccesses * 100d) / _metrics.ReconnectAttempts;
        var (decisionAvg, decisionP95) = _metrics.GetDecisionLatencyStats();
        var llmAverageCostPerDecision = _metrics.LlmDecisionCount == 0
            ? 0d
            : _metrics.LlmEstimatedCostUsd / _metrics.LlmDecisionCount;
        var timeline = _metrics.GetTimeline();

        return new ReferenceAgentRunResult(
            RoomId: state.RoomId,
            PlayerId: state.SelfPlayerId,
            Role: role.ToString(),
            Completed: completed,
            Winner: state.Winner,
            StopReason: stopReason,
            CommandsAttempted: attempted,
            CommandsSucceeded: _metrics.CommandsSucceeded,
            CommandsFailed: _metrics.CommandsFailed,
            ValidCommandRate: Math.Round(validRate, 2, MidpointRounding.AwayFromZero),
            InvalidCommandCount: _metrics.InvalidCommandCount,
            InvalidCommandRate: Math.Round(invalidRate, 2, MidpointRounding.AwayFromZero),
            DecisionCount: _metrics.DecisionCount,
            DecisionLatencyAvgMs: Math.Round(decisionAvg, 2, MidpointRounding.AwayFromZero),
            DecisionLatencyP95Ms: Math.Round(decisionP95, 2, MidpointRounding.AwayFromZero),
            LlmDecisionCount: _metrics.LlmDecisionCount,
            LlmPromptTokens: _metrics.LlmPromptTokens,
            LlmCachedPromptTokens: _metrics.LlmCachedPromptTokens,
            LlmCompletionTokens: _metrics.LlmCompletionTokens,
            LlmTotalTokens: _metrics.LlmTotalTokens,
            LlmEstimatedCostUsd: Math.Round(_metrics.LlmEstimatedCostUsd, 8, MidpointRounding.AwayFromZero),
            LlmEstimatedCostPerDecisionUsd: Math.Round(llmAverageCostPerDecision, 8, MidpointRounding.AwayFromZero),
            ReconnectAttempts: _metrics.ReconnectAttempts,
            ReconnectSuccesses: _metrics.ReconnectSuccesses,
            ReconnectSuccessRate: Math.Round(reconnectRate, 2, MidpointRounding.AwayFromZero),
            WsMessagesReceived: _metrics.WsMessagesReceived,
            SnapshotPolls: _metrics.SnapshotPolls,
            TimelineEntries: timeline.Count,
            Timeline: timeline,
            StartedAtUtc: startedAtUtc,
            EndedAtUtc: endedAtUtc);
    }

    private async Task<ReferenceWebSocketClient> ConnectPlayerSocketAsync(
        AgentSession session,
        long? fromSeq,
        bool isReconnect,
        CancellationToken cancellationToken)
    {
        if (isReconnect)
        {
            _metrics.RecordReconnectAttempt();
            _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
                DateTime.UtcNow,
                Kind: "ReconnectAttempt",
                RoomId: session.RoomId,
                PlayerId: session.PlayerId,
                EventSeq: fromSeq,
                Phase: null,
                CommandId: null,
                CommandType: null,
                Outcome: "attempt",
                Details: null));
        }

        var socket = await _client.ConnectPlayerAsync(session.RoomSessionToken, fromSeq, cancellationToken);
        if (isReconnect)
        {
            _metrics.RecordReconnectSuccess();
            _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
                DateTime.UtcNow,
                Kind: "ReconnectOutcome",
                RoomId: session.RoomId,
                PlayerId: session.PlayerId,
                EventSeq: fromSeq,
                Phase: null,
                CommandId: null,
                CommandType: null,
                Outcome: "success",
                Details: null));
        }

        return socket;
    }

    private async Task<ReferenceWebSocketClient?> TryReconnectAsync(
        ReferenceWebSocketClient currentSocket,
        AgentSession session,
        AgentRuntimeState state,
        CancellationToken cancellationToken)
    {
        await currentSocket.DisposeAsync();
        try
        {
            var fromSeq = state.LastSeenSeq > 0 ? (long?)state.LastSeenSeq : null;
            return await ConnectPlayerSocketAsync(session, fromSeq, isReconnect: true, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
                DateTime.UtcNow,
                Kind: "ReconnectOutcome",
                RoomId: session.RoomId,
                PlayerId: session.PlayerId,
                EventSeq: state.LastSeenSeq > 0 ? (long?)state.LastSeenSeq : null,
                Phase: state.PhaseFingerprint,
                CommandId: null,
                CommandType: null,
                Outcome: "failed",
                Details: Truncate(ex.Message, 220)));
            return null;
        }
    }

    private static ReferenceAgentTimelineEntry ToTimelineEntry(ServerMessage message, AgentRuntimeState state)
    {
        return message.Kind switch
        {
            ServerMessageKind.Snapshot when message.Snapshot is not null => new ReferenceAgentTimelineEntry(
                DateTime.UtcNow,
                Kind: "WsSnapshot",
                RoomId: state.RoomId,
                PlayerId: state.SelfPlayerId,
                EventSeq: message.Snapshot.SnapshotSeq,
                Phase: state.PhaseFingerprint,
                CommandId: null,
                CommandType: null,
                Outcome: "received",
                Details: null),
            ServerMessageKind.ClientEvent when message.ClientEvent is not null => new ReferenceAgentTimelineEntry(
                DateTime.UtcNow,
                Kind: "WsClientEvent",
                RoomId: state.RoomId,
                PlayerId: state.SelfPlayerId,
                EventSeq: message.ClientEvent.Seq,
                Phase: state.PhaseFingerprint,
                CommandId: null,
                CommandType: message.ClientEvent.Type,
                Outcome: "received",
                Details: null),
            ServerMessageKind.Error when message.Error is not null => new ReferenceAgentTimelineEntry(
                DateTime.UtcNow,
                Kind: "WsError",
                RoomId: state.RoomId,
                PlayerId: state.SelfPlayerId,
                EventSeq: null,
                Phase: state.PhaseFingerprint,
                CommandId: message.Error.CommandId,
                CommandType: null,
                Outcome: "error",
                Details: $"{message.Error.Code}: {Truncate(message.Error.Message, 180)}"),
            _ => new ReferenceAgentTimelineEntry(
                DateTime.UtcNow,
                Kind: "WsUnknown",
                RoomId: state.RoomId,
                PlayerId: state.SelfPlayerId,
                EventSeq: null,
                Phase: state.PhaseFingerprint,
                CommandId: null,
                CommandType: null,
                Outcome: "received",
                Details: null)
        };
    }

    private static string Truncate(string? value, int maxLength)
    {
        var safe = ReferenceAgentPromptSafety.RedactSecrets(value);
        if (string.IsNullOrWhiteSpace(safe) || safe.Length <= maxLength)
        {
            return safe;
        }

        return safe[..maxLength];
    }

    private static string BuildDecisionDetails(ReferenceAgentDecision decision)
    {
        var reason = Truncate(decision.Reason, 140);
        var promptVersion = string.IsNullOrWhiteSpace(decision.PromptVersion) ? "n/a" : decision.PromptVersion;
        var promptTemplate = string.IsNullOrWhiteSpace(decision.PromptTemplate) ? "n/a" : decision.PromptTemplate;
        if (decision.LlmUsage is null)
        {
            return $"promptVersion={promptVersion}; promptTemplate={promptTemplate}; reason={reason}";
        }

        var usage = decision.LlmUsage;
        var model = string.IsNullOrWhiteSpace(usage.ResponseModel)
            ? usage.RequestedModel
            : usage.ResponseModel;
        var cacheKey = string.IsNullOrWhiteSpace(usage.PromptCacheKey)
            ? "n/a"
            : Truncate(usage.PromptCacheKey, 60);
        var cost = usage.EstimatedCostUsd.HasValue
            ? usage.EstimatedCostUsd.Value.ToString("0.########", CultureInfo.InvariantCulture)
            : "n/a";
        return $"promptVersion={promptVersion}; promptTemplate={promptTemplate}; model={model}; tokens={usage.PromptTokens}/{usage.CachedPromptTokens}/{usage.CompletionTokens}/{usage.TotalTokens}; cacheKey={cacheKey}; estCostUsd={cost}; reason={reason}";
    }

    private void AddDecisionGateTimeline(
        AgentRuntimeState state,
        ReferenceAgentDecision decision,
        string outcome,
        string details)
    {
        _metrics.AddTimeline(new ReferenceAgentTimelineEntry(
            DateTime.UtcNow,
            Kind: "DecisionGate",
            RoomId: state.RoomId,
            PlayerId: state.SelfPlayerId,
            EventSeq: state.LastSeenSeq > 0 ? state.LastSeenSeq : null,
            Phase: state.PhaseFingerprint,
            CommandId: null,
            CommandType: decision.CommandType ?? "SendChatMessage",
            Outcome: outcome,
            Details: Truncate(details, 180)));
    }

    private static AgentRole ParseRole(string? value)
    {
        if (string.Equals(value, "host", StringComparison.OrdinalIgnoreCase))
        {
            return AgentRole.Host;
        }

        return AgentRole.Joiner;
    }

    private static bool IsLikelyInvalidCommand(HttpRequestException ex)
    {
        return ex.StatusCode is System.Net.HttpStatusCode.BadRequest
            or System.Net.HttpStatusCode.Forbidden;
    }

    private static async Task<string> ResolveAccessTokenAsync(
        ReferenceClient client,
        ReferenceClientConfig config,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(config.AccessToken))
        {
            return config.AccessToken;
        }

        if (string.IsNullOrWhiteSpace(config.UserId) || string.IsNullOrWhiteSpace(config.Password))
        {
            throw new InvalidOperationException(
                "Auth is not configured. Set either auth.token (token mode) or auth.user/auth.password (login mode).");
        }

        var login = await client.LoginAsync(
            new AuthLoginRequest(config.UserId, config.Password),
            cancellationToken);
        return login.AccessToken;
    }

    private enum AgentRole
    {
        Host = 0,
        Joiner = 1
    }

    private sealed record AgentSession(string AccessToken, string RoomId, string PlayerId, string RoomSessionToken);

    private sealed class AgentDiagnosticsMetrics
    {
        private readonly List<double> _decisionLatencyMs = [];
        private readonly List<ReferenceAgentTimelineEntry> _timeline = [];
        private int _maxTimelineEntries = 2000;

        public int CommandsAttempted { get; private set; }
        public int CommandsSucceeded { get; private set; }
        public int CommandsFailed { get; private set; }
        public int InvalidCommandCount { get; private set; }
        public int DecisionCount => _decisionLatencyMs.Count;
        public int ReconnectAttempts { get; private set; }
        public int ReconnectSuccesses { get; private set; }
        public int WsMessagesReceived { get; private set; }
        public int SnapshotPolls { get; private set; }
        public int LlmDecisionCount { get; private set; }
        public int LlmPromptTokens { get; private set; }
        public int LlmCachedPromptTokens { get; private set; }
        public int LlmCompletionTokens { get; private set; }
        public int LlmTotalTokens { get; private set; }
        public double LlmEstimatedCostUsd { get; private set; }

        public void Reset(int maxTimelineEntries)
        {
            CommandsAttempted = 0;
            CommandsSucceeded = 0;
            CommandsFailed = 0;
            InvalidCommandCount = 0;
            ReconnectAttempts = 0;
            ReconnectSuccesses = 0;
            WsMessagesReceived = 0;
            SnapshotPolls = 0;
            LlmDecisionCount = 0;
            LlmPromptTokens = 0;
            LlmCachedPromptTokens = 0;
            LlmCompletionTokens = 0;
            LlmTotalTokens = 0;
            LlmEstimatedCostUsd = 0d;
            _decisionLatencyMs.Clear();
            _timeline.Clear();
            _maxTimelineEntries = Math.Clamp(maxTimelineEntries, 200, 20_000);
        }

        public void RecordCommandAttempt() => CommandsAttempted++;
        public void RecordCommandSuccess() => CommandsSucceeded++;
        public void RecordCommandFailure() => CommandsFailed++;
        public void RecordInvalidCommand() => InvalidCommandCount++;
        public void RecordReconnectAttempt() => ReconnectAttempts++;
        public void RecordReconnectSuccess() => ReconnectSuccesses++;
        public void RecordWsMessage() => WsMessagesReceived++;
        public void RecordSnapshotPoll() => SnapshotPolls++;

        public void RecordLlmUsage(ReferenceAgentLlmUsage usage)
        {
            LlmDecisionCount++;
            LlmPromptTokens += Math.Max(usage.PromptTokens, 0);
            LlmCachedPromptTokens += Math.Max(usage.CachedPromptTokens, 0);
            LlmCompletionTokens += Math.Max(usage.CompletionTokens, 0);
            LlmTotalTokens += Math.Max(usage.TotalTokens, 0);
            if (usage.EstimatedCostUsd.HasValue && usage.EstimatedCostUsd.Value > 0)
            {
                LlmEstimatedCostUsd += usage.EstimatedCostUsd.Value;
            }
        }

        public void RecordDecisionLatency(double milliseconds)
        {
            if (milliseconds < 0 || double.IsNaN(milliseconds) || double.IsInfinity(milliseconds))
            {
                return;
            }

            _decisionLatencyMs.Add(milliseconds);
        }

        public void AddTimeline(ReferenceAgentTimelineEntry entry)
        {
            if (_timeline.Count >= _maxTimelineEntries)
            {
                _timeline.RemoveAt(0);
            }

            _timeline.Add(entry);
        }

        public (double AvgMs, double P95Ms) GetDecisionLatencyStats()
        {
            if (_decisionLatencyMs.Count == 0)
            {
                return (0d, 0d);
            }

            var average = _decisionLatencyMs.Average();
            var ordered = _decisionLatencyMs.OrderBy(x => x).ToArray();
            var index = Math.Max(0, (int)Math.Ceiling(ordered.Length * 0.95) - 1);
            var p95 = ordered[index];
            return (average, p95);
        }

        public IReadOnlyList<ReferenceAgentTimelineEntry> GetTimeline()
            => _timeline.ToArray();
    }

    private sealed class AgentRuntimeState
    {
        private readonly Dictionary<string, AgentPlayerState> _players = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _votes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _allowedVoteTargets = new(StringComparer.Ordinal);
        private readonly HashSet<string> _phaseReadyByPlayerId = new(StringComparer.Ordinal);
        private readonly HashSet<string> _requiredPhaseReadyPlayerIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _mafiaTeamIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _sheriffSuspectedMafia = new(StringComparer.Ordinal);
        private readonly List<ReferenceAgentChatMessageContext> _recentChat = [];
        private JsonElement _lastSnapshotPayload;
        private bool _hasSnapshotPayload;

        public AgentRuntimeState(string roomId, string selfPlayerId)
        {
            RoomId = roomId;
            SelfPlayerId = selfPlayerId;
            Status = "Lobby";
        }

        public string RoomId { get; }
        public string SelfPlayerId { get; private set; }
        public string Status { get; private set; }
        public string? Winner { get; private set; }
        public string? SelfRole { get; private set; }
        public bool IsSelfAlive { get; private set; } = true;
        public bool IsSelfReady { get; private set; }
        public bool IsSelfPhaseReady => _phaseReadyByPlayerId.Contains(SelfPlayerId);
        public bool PhaseReadyEnabled { get; private set; }
        public string? MainPhase { get; private set; }
        public string? SubPhase { get; private set; }
        public int DayIndex { get; private set; }
        public int NightIndex { get; private set; }
        public DateTime? PhaseDeadlineUtc { get; private set; }
        public bool SelfNightActionSubmitted { get; private set; }
        public string? SelfVoteTarget { get; private set; }
        public long LastSeenSeq { get; private set; }

        public IReadOnlyDictionary<string, AgentPlayerState> Players => _players;
        public IReadOnlySet<string> AllowedVoteTargets => _allowedVoteTargets;
        public IReadOnlySet<string> MafiaTeamIds => _mafiaTeamIds;
        public IReadOnlySet<string> SheriffSuspectedMafia => _sheriffSuspectedMafia;
        public IReadOnlyList<ReferenceAgentChatMessageContext> RecentChat => _recentChat;
        public int PlayerCount => _players.Count;
        public bool AllPlayersReady => _players.Count > 0 && _players.Values.All(p => p.IsReady);
        public bool IsMafiaSelf => string.Equals(SelfRole, "Mafia", StringComparison.Ordinal)
                                   || string.Equals(SelfRole, "Don", StringComparison.Ordinal);
        public string PhaseFingerprint => $"{Status}:{MainPhase}:{SubPhase}:{DayIndex}:{NightIndex}";
        public bool HasTimeForCommand(TimeSpan minRemaining)
            => !PhaseDeadlineUtc.HasValue || (PhaseDeadlineUtc.Value - DateTime.UtcNow) > minRemaining;

        public void ApplyServerMessage(ServerMessage message)
        {
            if (message.Kind == ServerMessageKind.Snapshot && message.Snapshot is not null)
            {
                ApplySnapshot(message.Snapshot);
                return;
            }

            if (message.Kind == ServerMessageKind.ClientEvent && message.ClientEvent is not null)
            {
                ApplyClientEvent(message.ClientEvent);
                return;
            }
        }

        public void ApplySnapshot(SnapshotEnvelope snapshot)
        {
            LastSeenSeq = Math.Max(LastSeenSeq, snapshot.SnapshotSeq);
            var payload = snapshot.SnapshotPayload;
            _lastSnapshotPayload = payload.Clone();
            _hasSnapshotPayload = true;

            Status = ReadString(payload, "status") ?? Status;
            Winner = ReadString(payload, "winner");

            if (TryReadProperty(payload, "players", out var playersElement) && playersElement.ValueKind == JsonValueKind.Array)
            {
                _players.Clear();
                foreach (var item in playersElement.EnumerateArray())
                {
                    var playerId = ReadString(item, "playerId");
                    if (string.IsNullOrWhiteSpace(playerId))
                    {
                        continue;
                    }

                    _players[playerId] = new AgentPlayerState(
                        playerId,
                        ReadBool(item, "isAlive", fallback: true),
                        ReadBool(item, "isReady", fallback: false),
                        ReadString(item, "revealedRole"));
                }
            }

            if (TryReadProperty(payload, "self", out var selfElement) && selfElement.ValueKind == JsonValueKind.Object)
            {
                var selfPlayerId = ReadString(selfElement, "playerId");
                if (!string.IsNullOrWhiteSpace(selfPlayerId))
                {
                    SelfPlayerId = selfPlayerId;
                }

                SelfRole = ReadString(selfElement, "role");
                if (IsMafiaSelf)
                {
                    _mafiaTeamIds.Add(SelfPlayerId);
                }

                if (_players.TryGetValue(SelfPlayerId, out var selfPlayer))
                {
                    IsSelfAlive = selfPlayer.IsAlive;
                    IsSelfReady = selfPlayer.IsReady;
                }

                if (TryReadProperty(selfElement, "nightAction", out var nightAction)
                    && nightAction.ValueKind == JsonValueKind.Object)
                {
                    SelfNightActionSubmitted = ReadBool(nightAction, "submitted", fallback: false);
                }
                else
                {
                    SelfNightActionSubmitted = false;
                }
            }

            if (TryReadProperty(payload, "phase", out var phaseElement) && phaseElement.ValueKind == JsonValueKind.Object)
            {
                MainPhase = ReadString(phaseElement, "mainPhase");
                SubPhase = ReadString(phaseElement, "subPhase");
                DayIndex = ReadInt32(phaseElement, "dayIndex", fallback: DayIndex);
                NightIndex = ReadInt32(phaseElement, "nightIndex", fallback: NightIndex);
                PhaseDeadlineUtc = ReadDateTime(phaseElement, "deadlineUtc");
            }
            else
            {
                MainPhase = null;
                SubPhase = null;
                PhaseDeadlineUtc = null;
            }

            _allowedVoteTargets.Clear();
            _votes.Clear();
            SelfVoteTarget = null;
            if (TryReadProperty(payload, "voting", out var votingElement) && votingElement.ValueKind == JsonValueKind.Object)
            {
                if (TryReadProperty(votingElement, "allowedTargets", out var targetsElement) && targetsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in targetsElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        var target = item.GetString();
                        if (!string.IsNullOrWhiteSpace(target))
                        {
                            _allowedVoteTargets.Add(target);
                        }
                    }
                }

                if (TryReadProperty(votingElement, "votes", out var votesElement) && votesElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in votesElement.EnumerateObject())
                    {
                        var target = property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()
                            : null;
                        _votes[property.Name] = target;
                    }
                }

                if (_votes.TryGetValue(SelfPlayerId, out var selfVote))
                {
                    SelfVoteTarget = selfVote;
                }
            }

            PhaseReadyEnabled = false;
            _requiredPhaseReadyPlayerIds.Clear();
            _phaseReadyByPlayerId.Clear();
            if (TryReadProperty(payload, "phaseReady", out var phaseReadyElement)
                && phaseReadyElement.ValueKind == JsonValueKind.Object)
            {
                PhaseReadyEnabled = ReadBool(phaseReadyElement, "enabled", fallback: false);
                ReadStringArray(phaseReadyElement, "requiredPlayerIds", _requiredPhaseReadyPlayerIds);
                ReadStringArray(phaseReadyElement, "readyByPlayerId", _phaseReadyByPlayerId);
            }

            if (TryReadProperty(payload, "chatTail", out var chatTailElement)
                && chatTailElement.ValueKind == JsonValueKind.Array)
            {
                _recentChat.Clear();
                foreach (var chat in chatTailElement.EnumerateArray())
                {
                    var item = ParseChatMessage(chat);
                    if (item is not null)
                    {
                        _recentChat.Add(item);
                    }
                }

                if (_recentChat.Count > 30)
                {
                    _recentChat.RemoveRange(0, _recentChat.Count - 30);
                }
            }
        }

        private void ApplyClientEvent(ClientEventEnvelope clientEvent)
        {
            LastSeenSeq = Math.Max(LastSeenSeq, clientEvent.Seq);
            var payload = clientEvent.Payload;
            switch (clientEvent.Type)
            {
                case "GameEnded":
                    Winner = ReadString(payload, "winner");
                    Status = "Finished";
                    break;
                case "RoleAssigned":
                {
                    var role = ReadString(payload, "role");
                    if (!string.IsNullOrWhiteSpace(role))
                    {
                        SelfRole = role;
                        if (IsMafiaSelf)
                        {
                            _mafiaTeamIds.Add(SelfPlayerId);
                        }
                    }

                    break;
                }
                case "MafiaTeamRevealed":
                {
                    if (TryReadProperty(payload, "members", out var members) && members.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var member in members.EnumerateArray())
                        {
                            var playerId = ReadString(member, "playerId");
                            if (!string.IsNullOrWhiteSpace(playerId))
                            {
                                _mafiaTeamIds.Add(playerId);
                            }
                        }
                    }

                    break;
                }
                case "SheriffCheckResult":
                {
                    var targetPlayerId = ReadString(payload, "targetPlayerId");
                    var isMafia = ReadBool(payload, "isMafia", fallback: false);
                    if (!string.IsNullOrWhiteSpace(targetPlayerId) && isMafia)
                    {
                        _sheriffSuspectedMafia.Add(targetPlayerId);
                    }

                    break;
                }
                case "VoteUpdated":
                {
                    var voter = ReadString(payload, "voterPlayerId");
                    var target = ReadString(payload, "targetPlayerId");
                    if (!string.IsNullOrWhiteSpace(voter))
                    {
                        _votes[voter] = target;
                        if (string.Equals(voter, SelfPlayerId, StringComparison.Ordinal))
                        {
                            SelfVoteTarget = target;
                        }
                    }

                    break;
                }
                case "ChatMessageReceived":
                {
                    var item = ParseChatMessage(payload);
                    if (item is not null)
                    {
                        _recentChat.Add(item);
                        if (_recentChat.Count > 30)
                        {
                            _recentChat.RemoveRange(0, _recentChat.Count - 30);
                        }
                    }

                    break;
                }
                default:
                    break;
            }
        }

        public ReferenceAgentDecisionContext BuildDecisionContext(long lastDecisionChatSeq)
        {
            var snapshotPayload = _hasSnapshotPayload
                ? _lastSnapshotPayload.Clone()
                : JsonSerializer.SerializeToElement(new JsonObject());
            var latestChatSeq = _recentChat.Count > 0 ? _recentChat[^1].Seq : 0;
            return new ReferenceAgentDecisionContext(
                RoomId,
                SelfPlayerId,
                Status,
                MainPhase,
                SubPhase,
                DayIndex,
                NightIndex,
                SelfRole,
                IsSelfAlive,
                IsSelfReady,
                IsSelfPhaseReady,
                SelfNightActionSubmitted,
                SelfVoteTarget,
                AllowedVoteTargets.ToArray(),
                latestChatSeq,
                lastDecisionChatSeq,
                _recentChat.ToArray(),
                snapshotPayload);
        }

        private static ReferenceAgentChatMessageContext? ParseChatMessage(JsonElement source)
        {
            var seq = ReadInt64(source, "seq", 0);
            if (seq <= 0)
            {
                return null;
            }

            var channel = ReadString(source, "channel") ?? "Public";
            var text = ReadString(source, "text");
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var createdAt = ReadDateTime(source, "createdAtUtc") ?? DateTime.UtcNow;
            string senderPlayerId;
            string senderDisplayName;
            if (TryReadProperty(source, "sender", out var senderElement) && senderElement.ValueKind == JsonValueKind.Object)
            {
                senderPlayerId = ReadString(senderElement, "playerId") ?? "unknown";
                senderDisplayName = ReadString(senderElement, "displayName") ?? senderPlayerId;
            }
            else
            {
                senderPlayerId = ReadString(source, "senderPlayerId") ?? "unknown";
                senderDisplayName = ReadString(source, "senderDisplayName") ?? senderPlayerId;
            }

            return new ReferenceAgentChatMessageContext(
                seq,
                channel,
                senderPlayerId,
                senderDisplayName,
                text,
                createdAt);
        }

        private static void ReadStringArray(JsonElement source, string propertyName, ISet<string> destination)
        {
            if (!TryReadProperty(source, propertyName, out var element) || element.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    destination.Add(value);
                }
            }
        }

        private static int ReadInt32(JsonElement source, string propertyName, int fallback)
        {
            if (!TryReadProperty(source, propertyName, out var element))
            {
                return fallback;
            }

            return element.ValueKind switch
            {
                JsonValueKind.Number when element.TryGetInt32(out var value) => value,
                JsonValueKind.String when int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => fallback
            };
        }

        private static long ReadInt64(JsonElement source, string propertyName, long fallback)
        {
            if (!TryReadProperty(source, propertyName, out var element))
            {
                return fallback;
            }

            return element.ValueKind switch
            {
                JsonValueKind.Number when element.TryGetInt64(out var value) => value,
                JsonValueKind.String when long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => fallback
            };
        }

        private static DateTime? ReadDateTime(JsonElement source, string propertyName)
        {
            if (!TryReadProperty(source, propertyName, out var element))
            {
                return null;
            }

            if (element.ValueKind == JsonValueKind.String
                && DateTime.TryParse(
                    element.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var parsed))
            {
                return parsed;
            }

            return null;
        }

        private static bool ReadBool(JsonElement source, string propertyName, bool fallback)
        {
            if (!TryReadProperty(source, propertyName, out var element))
            {
                return fallback;
            }

            return element.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String when bool.TryParse(element.GetString(), out var parsed) => parsed,
                _ => fallback
            };
        }

        private static string? ReadString(JsonElement source, string propertyName)
        {
            if (!TryReadProperty(source, propertyName, out var element))
            {
                return null;
            }

            if (element.ValueKind == JsonValueKind.String)
            {
                return element.GetString();
            }

            if (element.ValueKind == JsonValueKind.Null || element.ValueKind == JsonValueKind.Undefined)
            {
                return null;
            }

            return element.GetRawText();
        }

        private static bool TryReadProperty(JsonElement source, string propertyName, out JsonElement value)
        {
            if (source.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in source.EnumerateObject())
                {
                    if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                    {
                        value = property.Value;
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }
    }
}

public sealed record AgentPlayerState(string PlayerId, bool IsAlive, bool IsReady, string? RevealedRole);
