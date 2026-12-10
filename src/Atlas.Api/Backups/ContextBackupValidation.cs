using System.Text.Json;
using Atlas.Api.Context;
using Atlas.Api.Research;

namespace Atlas.Api.Backups;

internal static class ContextBackupValidation
{
    public static IEnumerable<string> Ids(BackupSnapshot data) => data.ChatAttachments.Select(a => a.Id).Concat(data.ConversationMemories.Select(m => m.Id));
    public static IEnumerable<object> Records(BackupSnapshot data) => data.ChatAttachments.Cast<object>().Concat(data.ConversationMemories);

    public static void Validate(BackupSnapshot data)
    {
        if (data.ChatAttachments.Count > 20_000 || data.ConversationMemories.Count > 10_000)
            throw AtlasProblem.Invalid("The backup exceeds supported chat document or memory record limits.");
        var conversations = data.Conversations.ToDictionary(c => c.Id);
        var messages = data.Messages.ToDictionary(m => m.Id);
        foreach (var conversation in data.Conversations) conversation.ContextProfile = ContextPolicy.ProfileId(conversation.ContextProfile);
        foreach (var attachment in data.ChatAttachments)
        {
            if (attachment.WorkspaceId != data.Workspace.Id || !conversations.ContainsKey(attachment.ConversationId)
                || !messages.TryGetValue(attachment.MessageId, out var message) || message.ConversationId != attachment.ConversationId || message.Role != "user")
                throw AtlasProblem.Invalid("A chat document must belong to its saved user message and conversation in this workspace.");
            var validated = ContextPolicy.ValidateAttachments([new(attachment.FileName, attachment.Content, attachment.MediaType)]).Single();
            if (attachment.Sha256 != validated.Sha256 || attachment.ByteCount != validated.ByteCount || attachment.CharacterCount != validated.CharacterCount
                || attachment.MediaType != validated.MediaType)
                throw AtlasProblem.Invalid("A chat document does not match its saved hash, type, or original text length.");
        }
        if (data.ChatAttachments.GroupBy(a => a.MessageId).Any(g => g.Count() > ContextPolicy.MaxAttachments))
            throw AtlasProblem.Invalid("A saved message has more than four chat documents.");
        foreach (var memory in data.ConversationMemories)
        {
            if (memory.WorkspaceId != data.Workspace.Id || !conversations.ContainsKey(memory.ConversationId))
                throw AtlasProblem.Invalid("A conversation memory belongs to a missing or foreign conversation.");
            InputRules.Text(memory.Content, "Conversation memory", 16_000);
            InputRules.Text(memory.Provider, "Memory provider", 100, false); InputRules.Text(memory.Model, "Memory model", 300, false);
            if (memory.CoveredMessageIdsJson is null || memory.CoveredMessageIdsJson.Length > 2_500_000) throw AtlasProblem.Invalid("A conversation memory has invalid coverage metadata.");
            var ids = memory.CoveredIds();
            if (ids.Length is < 1 or > 50_000 || ids.Distinct().Count() != ids.Length || ids.Any(id => !messages.TryGetValue(id, out var m) || m.ConversationId != memory.ConversationId))
                throw AtlasProblem.Invalid("A conversation memory references missing, duplicate, or foreign original turns.");
            if (memory.InputTokens < 0 || memory.OutputTokens < 0 || memory.Revision?.Length > 64 || memory.ScopeKey?.Length > 64 || memory.InstructionsHash?.Length > 64)
                throw AtlasProblem.Invalid("A conversation memory has invalid revision or usage metadata.");
        }
        if (data.ConversationMemories.GroupBy(m => m.ConversationId).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup repeats a conversation's derived memory.");
        foreach (var message in data.Messages)
        {
            message.Attachments = []; // Authoritative originals live in ChatAttachments.
            if (message.ContextReport is not { } report) continue;
            if (report.Attachments is null || report.Notices is null || report.Attachments.Length > 4 || report.Notices.Length > 100
                || report.Notices.Any(n => n is null || n.Length > 8000) || report.InputTokenBudget is < 0 or > 2_000_000
                || report.EstimatedInputTokens < 0 || report.ActualInputTokens < 0 || report.ActualOutputTokens < 0)
                throw AtlasProblem.Invalid("A saved chat context report is malformed.");
            ContextPolicy.ProfileId(report.Profile);
            foreach (var coverage in report.Attachments)
                if (coverage is null || coverage.Id is null || !data.ChatAttachments.Any(a => a.Id == coverage.Id && a.ConversationId == message.ConversationId))
                    throw AtlasProblem.Invalid("A chat context report references a missing or foreign original document.");
        }
        if (data.ConversationMemories.Count > 0) data.Warnings.Add("Conversation memories are retained for reference but invalidated on restore. No compaction or model calls are started.");
        data.Warnings.Add("Derived summaries and global settings are not imported. Original research and documents are preserved; the application's current global memory settings apply to this workspace. Research investigations and pending chat actions never restart from a backup.");
    }

    public static void Remap(BackupSnapshot data, Func<string, string> map)
    {
        foreach (var attachment in data.ChatAttachments)
        {
            attachment.Id = map(attachment.Id); attachment.WorkspaceId = data.Workspace.Id;
            attachment.ConversationId = map(attachment.ConversationId); attachment.MessageId = map(attachment.MessageId);
        }
        foreach (var memory in data.ConversationMemories)
        {
            memory.Id = map(memory.Id); memory.WorkspaceId = data.Workspace.Id; memory.ConversationId = map(memory.ConversationId);
            memory.CoveredMessageIdsJson = JsonSerializer.Serialize(memory.CoveredIds().Select(map).ToArray());
            // The original prose is retained verbatim for audit. Embedded IDs and the
            // derived cache cannot be assumed current after a restore boundary.
            memory.Revision = ""; memory.ScopeKey = ""; memory.InstructionsHash = "";
        }
        foreach (var message in data.Messages)
            if (message.ContextReport is { } report)
                message.ContextReport = report with { Attachments = report.Attachments.Select(a => a with { Id = map(a.Id!) }).ToArray() };
    }
}
