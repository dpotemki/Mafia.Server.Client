using System.Text;

namespace Mafia.Server.ReferenceClient;

public sealed record ReferenceAgentPromptTemplate(
    string Version,
    string TemplateId,
    string SystemPrompt,
    string UserPrompt);

public static class ReferenceAgentPromptPack
{
    public const string PromptVersion = "mcpp-107.v1";

    public static ReferenceAgentPromptTemplate Build(
        ReferenceAgentDecisionContext context,
        ReferenceAgentPromptConfig? promptConfig = null)
    {
        var cfg = promptConfig ?? new ReferenceAgentPromptConfig();
        var templateId = SelectTemplate(context);
        return new ReferenceAgentPromptTemplate(
            PromptVersion,
            templateId,
            BuildSystemPrompt(templateId, cfg),
            BuildUserPrompt(context, templateId, cfg));
    }

    private static string SelectTemplate(ReferenceAgentDecisionContext context)
    {
        if (context.LatestChatSeq > context.LastDecisionChatSeq)
        {
            return "Chat";
        }

        if (string.Equals(context.MainPhase, "Day", StringComparison.OrdinalIgnoreCase)
            && string.Equals(context.SubPhase, "Voting", StringComparison.OrdinalIgnoreCase))
        {
            return "Voting";
        }

        if (string.Equals(context.MainPhase, "Night", StringComparison.OrdinalIgnoreCase)
            && string.Equals(context.SubPhase, "NightActions", StringComparison.OrdinalIgnoreCase))
        {
            return "NightActions";
        }

        return "General";
    }

    private static string BuildSystemPrompt(string templateId, ReferenceAgentPromptConfig config)
    {
        var persona = string.IsNullOrWhiteSpace(config.Persona)
            ? "Rational teammate"
            : config.Persona.Trim();
        var style = string.IsNullOrWhiteSpace(config.BehavioralStyle)
            ? "Calm, concise, evidence-based."
            : config.BehavioralStyle.Trim();
        var templateInstruction = templateId switch
        {
            "Voting" => CoalesceObjective(config.ObjectiveVoting,
                "Focus on day voting decision quality. Return Command Vote, Chat, or Skip."),
            "NightActions" => CoalesceObjective(config.ObjectiveNightActions,
                "Focus on valid night action for your role. Return SubmitNightAction, Chat, or Skip."),
            "Chat" => CoalesceObjective(config.ObjectiveChat,
                "Focus on social inference from recent chat. Decide to Chat or Skip unless command is clearly needed."),
            _ => CoalesceObjective(config.ObjectiveGeneral,
                "Focus on safe progress in current phase with minimum invalid commands.")
        };
        var additionalInstruction = string.IsNullOrWhiteSpace(config.AdditionalSystemInstruction)
            ? null
            : config.AdditionalSystemInstruction.Trim();

        return $$"""
You are an AI player in Mafia.
PromptVersion: {{PromptVersion}}
PromptTemplate: {{templateId}}
Persona: {{persona}}
BehavioralStyle: {{style}}

Game constraints:
- Use only player-visible information.
- Do not invent hidden roles or server internals.
- If unsure or action is unsafe, choose Skip.

Output contract (strict JSON only, no markdown):
{
  "actionType": "Command|Chat|Skip",
  "commandType": "string or null",
  "payload": {} or null,
  "chat": { "channel": "Public|Mafia|Dead", "text": "string" } or null,
  "reason": "short reason",
  "confidence": 0.0-1.0
}

Template objective:
{{templateInstruction}}
{{(additionalInstruction is null ? string.Empty : $"\nAdditional instruction:\n{additionalInstruction}")}}
""";
    }

    private static string BuildUserPrompt(
        ReferenceAgentDecisionContext context,
        string templateId,
        ReferenceAgentPromptConfig config)
    {
        var chatLimit = Math.Clamp(config.ChatContextMessages, 1, 30);
        var snapshotMaxChars = Math.Clamp(config.SnapshotMaxChars, 300, 12000);
        var builder = new StringBuilder();
        builder.AppendLine($"template={templateId}");
        builder.AppendLine("state:");
        builder.AppendLine($"- roomId: {context.RoomId}");
        builder.AppendLine($"- playerId: {context.PlayerId}");
        builder.AppendLine($"- status: {context.Status}");
        builder.AppendLine($"- phase: {context.MainPhase}/{context.SubPhase} day={context.DayIndex} night={context.NightIndex}");
        builder.AppendLine($"- selfRole: {context.SelfRole}");
        builder.AppendLine($"- selfAlive: {context.IsSelfAlive}");
        builder.AppendLine($"- selfReady: {context.IsSelfReady}");
        builder.AppendLine($"- selfPhaseReady: {context.IsSelfPhaseReady}");
        builder.AppendLine($"- selfNightActionSubmitted: {context.SelfNightActionSubmitted}");
        builder.AppendLine($"- selfVoteTarget: {context.SelfVoteTarget}");
        builder.AppendLine($"- allowedVoteTargets: [{string.Join(", ", context.AllowedVoteTargets)}]");

        builder.AppendLine("recentChat:");
        if (context.RecentChat.Count == 0)
        {
            builder.AppendLine("- []");
        }
        else
        {
            foreach (var chat in context.RecentChat.TakeLast(chatLimit))
            {
                var senderId = ReferenceAgentPromptSafety.SanitizeUntrustedChat(chat.SenderPlayerId, 48);
                var senderDisplay = ReferenceAgentPromptSafety.SanitizeUntrustedChat(chat.SenderDisplayName, 48);
                var chatText = ReferenceAgentPromptSafety.SanitizeUntrustedChat(chat.Text, 220);
                builder.AppendLine(
                    $"- [untrusted_chat] seq={chat.Seq} channel={chat.Channel} sender={senderDisplay}({senderId}) text={chatText}");
            }
        }

        // Keep payload bounded to avoid prompt bloat.
        var snapshotText = context.SnapshotPayload.GetRawText();
        builder.AppendLine("snapshotPayload:");
        builder.AppendLine(ReferenceAgentPromptSafety.SanitizeSnapshot(snapshotText, snapshotMaxChars));
        builder.AppendLine("Decide now.");
        return builder.ToString();
    }

    private static string CoalesceObjective(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}
