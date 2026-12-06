using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal const int MaximumClarificationAnswerCharacters = 4000;
    private const int MaximumClarificationQuestions = 2048;
    private const int MaximumClarificationProposalsPerBatch = 64;

    internal IReadOnlyList<AcademicClarificationQuestion> ReadClarifications(IReadOnlySet<string> visibleGroups)
    {
        ArgumentNullException.ThrowIfNull(visibleGroups);
        lock (_sync)
            return ReadClarificationState().Questions.Where(question => visibleGroups.Contains(question.Source.GroupId))
                .Select(question => VisibleClarification(question, visibleGroups))
                .OrderBy(question => question.Status).ThenByDescending(question => question.UpdatedAtUtc)
                .ThenBy(question => question.Id, StringComparer.Ordinal)
                .Select(question => question with { Options = question.Options.ToArray() }).ToArray();
    }

    // Proposals are untrusted model output. A bad proposal must not discard a successful
    // schedule batch; validate each independently and skip anything not backed by its source.
    internal int SaveClarificationProposals(IReadOnlyList<AcademicClarificationProposal> proposals,
        IReadOnlySet<string> allowedGroups, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(proposals);
        ArgumentNullException.ThrowIfNull(allowedGroups);
        if (now == default) throw new ArgumentException("问题生成时间无效。", nameof(now));
        if (proposals.Count == 0 || allowedGroups.Count == 0) return 0;
        lock (_sync)
        {
            var (previous, stored) = ReadClarificationState();
            var (questions, added) = AddClarificationProposals(stored, proposals, allowedGroups, now, _state.Items);
            if (added > 0) WriteClarificationState(previous, questions);
            return added;
        }
    }

    private (IEnumerable<AcademicClarificationQuestion> Questions, int Added) AddClarificationProposals(
        AcademicClarificationQuestion[] stored, IReadOnlyList<AcademicClarificationProposal> proposals,
        IReadOnlySet<string> allowedGroups, DateTimeOffset now, AcademicItem[] items)
    {
        var questions = stored.ToDictionary(question => question.Id, StringComparer.Ordinal);
        long storedBytes = 2 + Math.Max(0, stored.Length - 1) + stored.Sum(question =>
            (long)JsonSerializer.SerializeToUtf8Bytes(question, JsonOptions).Length);
        var added = 0;
        foreach (var input in proposals.Take(MaximumClarificationProposalsPerBatch))
        {
            AcademicClarificationProposal proposal;
            string id;
            string? activityItemId;
            try
            {
                proposal = NormalizeClarificationProposal(input);
                if (!allowedGroups.Contains(proposal.Source.GroupId) || !HasClarificationQuote(proposal)) continue;
                id = SourceClarificationId(proposal);
                activityItemId = ClarificationActivityItemId(proposal.Source, allowedGroups, proposal.Quote, items);
            }
            catch (ArgumentException) { continue; }
            catch (InvalidDataException) { continue; } // An invalid source payload cannot support a question.
            // Keep the original wording and evidence even while pending. The UI may hold
            // a draft answer for this id, so replacing its question would misapply that draft.
            if (questions.ContainsKey(id) || questions.Count >= MaximumClarificationQuestions ||
                questions.Values.Any(question => MatchesClarification(question, proposal, activityItemId, allowedGroups, items))) continue;
            var created = now.ToUniversalTime();
            var next = new AcademicClarificationQuestion(id, proposal.Topic, proposal.SubjectKey, proposal.SubjectLabel,
                proposal.Question, proposal.Reason, proposal.Source, proposal.Quote, AcademicClarificationStatus.Pending,
                null, created, created) { Options = proposal.Options, ActivityItemId = activityItemId };
            // Capacity rejection applies to this model proposal, never to stored user answers.
            var extraBytes = JsonSerializer.SerializeToUtf8Bytes(next, JsonOptions).Length + (questions.Count == 0 ? 0 : 1);
            if (storedBytes + extraBytes > EncryptedMessageArchive.MaximumAcademicClarificationBytes) continue;
            questions.Add(id, next);
            storedBytes += extraBytes;
            added++;
        }
        return (questions.Values, added);
    }

    internal void AnswerClarification(string id, string answer, IReadOnlySet<string> visibleGroups, DateTimeOffset now)
    {
        answer = ClarificationAnswer(MemoryDisplayText.Clean(ClarificationAnswer(answer)));
        ChangeClarification(id, visibleGroups, now, question =>
            question.Status == AcademicClarificationStatus.Answered && question.Answer == answer ? question : question with
            {
                Status = AcademicClarificationStatus.Answered, Answer = answer,
                UpdatedAtUtc = now > question.UpdatedAtUtc ? now.ToUniversalTime() : question.UpdatedAtUtc.AddTicks(1)
            });
    }

    internal void DismissClarification(string id, IReadOnlySet<string> visibleGroups, DateTimeOffset now) =>
        ChangeClarification(id, visibleGroups, now, question => question.Status != AcademicClarificationStatus.Pending
            ? question : question with { Status = AcademicClarificationStatus.Dismissed, UpdatedAtUtc = now.ToUniversalTime() });

    internal int SaveClarificationResolutions(IReadOnlyList<AcademicClarificationResolution> resolutions,
        IReadOnlySet<string> allowedGroups, IReadOnlyCollection<AcademicSource> acceptedSources, DateTimeOffset now,
        IReadOnlyList<AcademicClarificationProposal>? proposals = null)
    {
        ArgumentNullException.ThrowIfNull(resolutions);
        ArgumentNullException.ThrowIfNull(allowedGroups);
        ArgumentNullException.ThrowIfNull(acceptedSources);
        if (now == default) throw new ArgumentException("问题核对时间无效。", nameof(now));
        lock (_sync)
        {
            var (previous, questions) = ReadClarificationState();
            var changed = ApplyClarificationResolutions(questions, resolutions, allowedGroups, acceptedSources, now,
                proposals, _state.Items);
            if (changed > 0) WriteClarificationState(previous, questions);
            return changed;
        }
    }

    private int ApplyClarificationResolutions(AcademicClarificationQuestion[] questions,
        IReadOnlyList<AcademicClarificationResolution> resolutions, IReadOnlySet<string> allowedGroups,
        IReadOnlyCollection<AcademicSource> acceptedSources, DateTimeOffset now,
        IReadOnlyList<AcademicClarificationProposal>? proposals, AcademicItem[] items)
    {
        var stillAsked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in proposals ?? [])
        {
            try
            {
                var proposal = NormalizeClarificationProposal(input);
                if (!allowedGroups.Contains(proposal.Source.GroupId)) continue;
                foreach (var question in questions.Where(question => SameClarificationSource(question.Source, proposal.Source) &&
                         SameClarificationSubject(question, proposal))) stillAsked.Add(question.Id);
            }
            catch (ArgumentException) { }
        }
        var changed = 0;
        foreach (var resolution in resolutions.Take(MaximumClarificationProposalsPerBatch))
        {
            if (resolution is null || resolution.Source is null || !acceptedSources.Contains(resolution.Source) ||
                !allowedGroups.Contains(resolution.Source.GroupId)) continue;
            if (resolution.ReopensDeferredQuestion)
            {
                if (ReopenDeferredClarification(questions, resolution, allowedGroups, now, items)) changed++;
                continue;
            }
            if (stillAsked.Contains(resolution.QuestionId)) continue;
            var index = Array.FindIndex(questions, question => question.Id == resolution.QuestionId &&
                question.Status == AcademicClarificationStatus.Pending && question.Source.GroupId == resolution.Source.GroupId &&
                question.Source.MessageId == resolution.Source.MessageId && question.Source.SentAtUtc == resolution.Source.SentAtUtc &&
                question.Source.IsCommunity == resolution.Source.IsCommunity && now >= question.UpdatedAtUtc);
            if (index < 0) continue;
            try
            {
                _ = ClarificationField(resolution.Reason, 160);
                var quote = ClarificationField(resolution.Quote, 1200, multiline: true);
                var question = questions[index];
                if (!HasClarificationQuote(new(question.Topic, question.SubjectKey, question.SubjectLabel,
                    question.Question, question.Reason, resolution.Source, quote))) continue;
            }
            catch (ArgumentException) { continue; }
            catch (InvalidDataException) { continue; }
            questions[index] = questions[index] with { Status = AcademicClarificationStatus.Resolved, UpdatedAtUtc = now.ToUniversalTime() };
            changed++;
        }
        return changed;
    }

    private ArchiveAcademicClarificationChange? PrepareBatchClarifications(AcademicWorkflowState next,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> results, IReadOnlySet<string> allowedGroups,
        IReadOnlyCollection<AcademicSource> acceptedSources, DateTimeOffset now)
    {
        if (acceptedSources.Count == 0 || allowedGroups.Count == 0) return null;
        var proposals = AcademicExtractionResult.Questions(results)
            .Where(question => acceptedSources.Contains(question.Source)).ToArray();
        var resolutions = AcademicExtractionResult.Resolutions(results);
        if (proposals.Length == 0 && resolutions.Count == 0) return null;
        var (previous, questions) = ReadClarificationState();
        var resolved = ApplyClarificationResolutions(questions, resolutions, allowedGroups, acceptedSources, now, proposals, next.Items);
        var (updated, added) = proposals.Length == 0 ? (questions, 0) :
            AddClarificationProposals(questions, proposals, allowedGroups, now, next.Items);
        return resolved + added == 0 ? null : new(previous, SerializeClarifications(updated));
    }

    internal string? BuildClarificationPrompt(IReadOnlySet<string> authorizedGroups, IReadOnlySet<string> presentGroups,
        int maximumBytes = 12 * 1024)
    {
        ArgumentNullException.ThrowIfNull(authorizedGroups);
        ArgumentNullException.ThrowIfNull(presentGroups);
        if (maximumBytes < 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        var relevant = authorizedGroups.Intersect(presentGroups, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        if (relevant.Count == 0 || maximumBytes == 0) return null;
        var saved = ReadClarifications(relevant);
        if (saved.Count == 0) return null;
        // Resolving a pending question is taught by AcademicExtractionPrompt.ResolveQuestionModule, which is added whenever
        // the batch's groups have one; the reopen instruction is only needed when a dismissed question is listed.
        const string heading = "question_registry 只登记原问题。同一期同一问题不要重复问。";
        const string omittedNotice = "另有已保存的问题未放入本轮材料。\n";
        var head = heading + (saved.Any(question => question.Status == AcademicClarificationStatus.Dismissed)
            ? DeferredClarificationInstructions : "") + "\n";
        var result = new StringBuilder(head);
        var bytes = Encoding.UTF8.GetByteCount(head);
        var reserve = Encoding.UTF8.GetByteCount(omittedNotice);
        if (bytes + reserve > maximumBytes) return null;
        var omitted = false;
        foreach (var question in saved)
        {
            var line = ClarificationRegistryLine(question, relevant);
            var lineBytes = Encoding.UTF8.GetByteCount(line);
            if (bytes + lineBytes + reserve > maximumBytes) { omitted = true; continue; }
            result.Append(line); bytes += lineBytes;
        }
        if (omitted) result.Append(omittedNotice);
        return result.ToString();
    }

    private const string DeferredClarificationInstructions = "暂不回答不表示否定。若新通知实质改变本人待办、决定或截止，且不是 prior_changes 中已提醒的变化，可在 questions 返回 {\"reopen_question_id\":\"原 dismissed 的 question_id\",\"reason\":\"具体改变及为何需回答\",\"evidence\":\"本条消息中新增要求的连续原句\"}。";

    private static string ClarificationRegistryLine(AcademicClarificationQuestion question, IReadOnlySet<string> visible) =>
        JsonSerializer.Serialize(new
        {
            question_registry = new
            {
                group_id = AcademicExtractionWire.BackgroundGroupId(question.Source.GroupId),
                question_id = question.Status is AcademicClarificationStatus.Pending or AcademicClarificationStatus.Dismissed ? question.Id : null,
                source_sent_at = question.Source.SentAtUtc, source_quote = question.Quote,
                topic = question.Topic, subject_key = question.SubjectKey, subject_label = MemoryDisplayText.Clean(question.SubjectLabel),
                question = MemoryDisplayText.Clean(question.Question),
                prior_changes = question.Reminders.Where(reminder => visible.Contains(reminder.Source.GroupId))
                    .Select(reminder => new { reason = reminder.Reason, evidence = reminder.Quote }),
                status = question.Status switch
                {
                    AcademicClarificationStatus.Pending => "pending",
                    AcademicClarificationStatus.Resolved => "resolved",
                    AcademicClarificationStatus.Answered => "answered",
                    _ => "dismissed"
                }
            }
        }, JsonOptions) + "\n";

    private void ChangeClarification(string id, IReadOnlySet<string> visibleGroups, DateTimeOffset now,
        Func<AcademicClarificationQuestion, AcademicClarificationQuestion> change)
    {
        ArgumentNullException.ThrowIfNull(visibleGroups);
        if (string.IsNullOrWhiteSpace(id) || now == default) throw new ArgumentException("问题或修改时间无效。");
        lock (_sync)
        {
            var (previous, questions) = ReadClarificationState();
            var index = Array.FindIndex(questions, question => question.Id == id && visibleGroups.Contains(question.Source.GroupId));
            if (index < 0) throw new InvalidOperationException("问题已不存在，或其群聊已隐藏。");
            if (now < questions[index].CreatedAtUtc) throw new ArgumentException("修改时间不能早于问题生成时间。", nameof(now));
            var next = change(questions[index]);
            if (next == questions[index]) return;
            questions[index] = next;
            WriteClarificationState(previous, questions);
        }
    }

    private (string? Payload, AcademicClarificationQuestion[] Questions) ReadClarificationState()
    {
        var payload = _archive.ReadAcademicClarificationState(_accountId);
        if (payload is null) return (null, []);
        try
        {
            var questions = JsonSerializer.Deserialize<AcademicClarificationQuestion[]>(payload, JsonOptions)
                ?? throw new InvalidDataException("待补充问题记录为空。");
            if (questions.Length > MaximumClarificationQuestions || questions.Any(question => question is null) ||
                questions.Select(question => question.Id).Distinct(StringComparer.Ordinal).Count() != questions.Length)
                throw new InvalidDataException("待补充问题记录数量或身份无效。");
            for (var index = 0; index < questions.Length; index++)
            {
                var question = questions[index];
                var normalized = NormalizeClarificationProposal(new(question.Topic, question.SubjectKey, question.SubjectLabel,
                    question.Question, question.Reason, question.Source, question.Quote) { Options = question.Options });
                if ((question.Id != SourceClarificationId(normalized) &&
                     question.Id != ClarificationId(normalized.Source.GroupId, normalized.Topic, normalized.SubjectKey)) ||
                    !Enum.IsDefined(question.Status) || question.CreatedAtUtc == default || question.UpdatedAtUtc < question.CreatedAtUtc ||
                    (question.Status == AcademicClarificationStatus.Answered
                        ? question.Answer != ClarificationAnswer(question.Answer!) : question.Answer is not null))
                    throw new InvalidDataException("待补充问题状态无效。");
                ValidateClarificationReminders(question);
                questions[index] = question with { Options = normalized.Options };
            }
            return (payload, questions);
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        { throw new InvalidDataException("待补充问题或答案格式无效。", error); }
    }

    private void WriteClarificationState(string? previous, IEnumerable<AcademicClarificationQuestion> questions) =>
        _archive.WriteAcademicClarificationState(_accountId, previous, SerializeClarifications(questions));

    private static string SerializeClarifications(IEnumerable<AcademicClarificationQuestion> questions) =>
        JsonSerializer.Serialize(questions.OrderBy(question => question.Id, StringComparer.Ordinal), JsonOptions);

    private static AcademicClarificationProposal NormalizeClarificationProposal(AcademicClarificationProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ValidateSource(proposal.Source);
        if (proposal.Source.SentAtUtc.UtcTicks >= DateTimeOffset.MaxValue.UtcTicks)
            throw new ArgumentException("问题原文时间无效。");
        return proposal with
        {
            Topic = ClarificationField(proposal.Topic, 80), SubjectKey = ClarificationField(proposal.SubjectKey, 200),
            SubjectLabel = ClarificationField(proposal.SubjectLabel, 200), Question = ClarificationField(proposal.Question, 600),
            Reason = ClarificationField(proposal.Reason, 600), Quote = ClarificationField(proposal.Quote, 1200, multiline: true),
            Options = AcademicClarificationOptions.Normalize(proposal.Options)
        };
    }

    private bool HasClarificationQuote(AcademicClarificationProposal proposal)
    {
        var start = proposal.Source.SentAtUtc.ToUniversalTime();
        var original = _archive.ReadAcademicContextReply(_accountId,
            new QueryScope([proposal.Source.GroupId], start, start.AddTicks(1), allowContext: true), proposal.Source.MessageId);
        return original is not null && (original.Conversation is null || original.Conversation.AccountId == _accountId &&
            original.Conversation.Kind == ConversationKind.Group) && original.VisibleText.Contains(proposal.Quote, StringComparison.Ordinal);
    }

    private string ClarificationId(string groupId, string topic, string subjectKey)
    {
        var identity = JsonSerializer.Serialize(new[] { _accountId, groupId,
            topic.Normalize(NormalizationForm.FormKC).ToUpperInvariant(), subjectKey.Normalize(NormalizationForm.FormKC).ToUpperInvariant() });
        return "clarification_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    private static string ClarificationAnswer(string answer)
    {
        answer = ClarificationField(answer, MaximumClarificationAnswerCharacters, multiline: true);
        if (Encoding.UTF8.GetByteCount(answer) > AriorMemoryDocument.MaximumUtf8Bytes) throw new ArgumentException("答案不能超过 48 KiB，未保存本次修改。", nameof(answer));
        return answer;
    }

    private static string ClarificationField(string value, int maximum, bool multiline = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        value = value.Trim();
        if (value.Length > maximum || value.Any(character => char.IsControl(character) &&
                !(multiline && character is '\n' or '\r' or '\t')))
            throw new ArgumentException($"内容不能超过 {maximum} 字或包含无效控制字符。");
        try { _ = new UTF8Encoding(false, true).GetByteCount(value); }
        catch (EncoderFallbackException error) { throw new ArgumentException("内容包含不完整字符，未保存本次修改。", error); }
        return value;
    }
}
