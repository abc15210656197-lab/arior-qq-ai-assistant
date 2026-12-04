using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Pure, provider-neutral closed request validation. No credentials or I/O.</summary>
internal static class AiRequestPolicy
{
    internal static int CountEvidenceCharacters(AiEvidence item) => checked(item.Text.Length +
        (item.SourceLabel?.Length ?? 0) + (item.ReadOnlyOverlapPrefix?.Length ?? 0) +
        (item.AcademicLearningContext?.Length ?? 0) + (item.AcademicSender?.Length ?? 0) +
        (item.AcademicBackgroundGroupId?.Length ?? 0) + item.ReplyToMessageIds.Sum(id => id.Length) +
        item.AcademicQqMentions.Sum(mention => 40 + mention.TargetId.Length + (mention.DisplayName?.Length ?? 0)));

    internal static AiRequest ValidateAndCapture(AiRequest request, Func<string, bool> modelAllowed,
        Func<string, LocalAiException> error)
    {
        if (request is null || !IsModelId(request.ModelId)) throw error("invalid_input");
        if (!modelAllowed(request.ModelId)) throw error("model_not_listed");
        RequireText(request.Question, LocalAiClient.MaximumQuestionCharacters, error);
        if (!Enum.IsDefined(request.EvidenceKind)) throw error("invalid_input");
        if (!Enum.IsDefined(request.FullReadResponse)) throw error("invalid_input");
        if (request.IncludeFullReadOverview && request.FullReadResponse != FullReadResponseKind.Arrangement)
            throw error("invalid_input");
        if (request.EnablePublicWeb && !IsIsolatedPublicWebRequest(request)) throw error("invalid_input");
        if (request.IsNoFindingsAnswer && (request.EnablePublicWeb || !HasOnlyCurrentQuestionText(request)))
            throw error("invalid_input");
        if (request.AllowPublicWebRoute && !request.IsChatRouting) throw error("invalid_input");
        if (request.IsChatRouting && (request.FullReadResponse != FullReadResponseKind.None ||
            request.IsAcademicExtraction || request.IsAcademicCommunityExtraction || request.IsAcademicMemoryLearning ||
            request.IsMemoryEditing || request.IsQuoteRepair || request.EvidenceKind != AiEvidenceKind.Original ||
            // A direct answer is the final answer: it uses the profile and confirmed context like any other.
            request.Evidence is not { Count: 0 } || request.WorkspaceFeedback is not null))
            throw error("invalid_input");
        if (request.IsKnowledgeReading && (request.FullReadResponse != FullReadResponseKind.None || request.IsChatRouting ||
            request.IsAcademicExtraction || request.IsAcademicCommunityExtraction || request.IsAcademicMemoryLearning ||
            request.IsAcademicGroupBackground || request.IsMemoryEditing || request.IsQuoteRepair || request.EnablePublicWeb ||
            request.EvidenceKind != AiEvidenceKind.Original || request.Evidence is not { Count: 0 } ||
            request.SourceMessageIds is not null || request.WorkspaceMemory is not null || request.DynamicContextMemory is not null ||
            request.WorkspaceFeedback is not null || request.ConversationTurns is not { Count: 0 }))
            throw error("invalid_input");
        if (request.IsMemoryEditing && (request.FullReadResponse != FullReadResponseKind.None ||
            request.IsAcademicExtraction || request.IsAcademicCommunityExtraction || request.IsAcademicMemoryLearning ||
            request.IsQuoteRepair || request.EvidenceKind != AiEvidenceKind.DerivedSummary ||
            request.SourceMessageIds is not { Count: 0 } || request.WorkspaceMemory is not null || request.DynamicContextMemory is not null ||
            request.WorkspaceFeedback is not null || request.ConversationTurns is not { Count: 0 } ||
            request.AcademicExistingItems is not { Count: 0 } ||
            request.AcademicExpandedSavedItems is not { Count: 0 } || request.Evidence is not { Count: 1 } ||
            request.Evidence[0] is not { MessageId: "memory-draft", SourceLabel: null, Metadata: null, LocalAttachment: null } ||
            request.Evidence[0].ReplyToMessageIds is not { Count: 0 } || request.Evidence[0].AcademicRelatedGroupName is not null))
            throw error("invalid_input");
        var repairs = request.QuoteRepairTargets?.ToArray() ?? throw error("invalid_input");
        var isQuoteRepair = repairs.Length > 0;
        if (isQuoteRepair && request.FullReadResponse != FullReadResponseKind.Findings) throw error("invalid_input");
        if (repairs.Length > LocalAiClient.MaximumEvidenceCount) throw error("input_too_large");
        var reviewFindings = request.ReviewFindings?.ToArray() ?? throw error("invalid_input");
        if (reviewFindings.Length > LocalAiClient.MaximumEvidenceCount) throw error("input_too_large");
        if (!request.IsEvidenceReview && reviewFindings.Length != 0 ||
            request.IsEvidenceReview && (request.EvidenceKind != AiEvidenceKind.Original || isQuoteRepair))
            throw error("invalid_input");
        if (request.FullReadResponse != FullReadResponseKind.None &&
            (request.IsAcademicExtraction || request.IsAcademicCommunityExtraction || request.IsAcademicMemoryLearning ||
             request.FullReadResponse == FullReadResponseKind.Findings && request.EvidenceKind != AiEvidenceKind.Original ||
             request.FullReadResponse == FullReadResponseKind.Arrangement && request.EvidenceKind != AiEvidenceKind.DerivedSummary))
            throw error("invalid_input");
        if (request.MaximumOutputTokens is < 1 or > AiQuestionBudgetSettings.DefaultMaximumOutputTokens) throw error("invalid_input");
        if (!ReasoningEffortPolicy.IsCapturedValue(request.ReasoningEffort)) throw error("invalid_input");
        if (request.EvidenceKind == AiEvidenceKind.Original && request.SourceMessageIds is not null)
            throw error("invalid_input");
        if (request.SourceMessageIds is { Count: > LocalAiClient.MaximumEvidenceCount }) throw error("input_too_large");
        if (request.EvidenceKind == AiEvidenceKind.DerivedSummary && request.SourceMessageIds is null)
            throw error("invalid_input");
        var sourceIds = request.SourceMessageIds?.ToArray();
        if (sourceIds is not null && (sourceIds.Any(id => !IsSourceId(id)) ||
            sourceIds.Distinct(StringComparer.Ordinal).Count() != sourceIds.Length)) throw error("invalid_input");
        if (request.Evidence is null || request.Evidence.Count > LocalAiClient.MaximumEvidenceCount)
            throw error("input_too_large");
        var evidence = request.Evidence.ToArray();
        if (evidence.Length > LocalAiClient.MaximumEvidenceCount) throw error("input_too_large");
        var total = 0;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < evidence.Length; index++)
        {
            var item = evidence[index];
            if (item is null || !IsSourceId(item.MessageId) || !ids.Add(item.MessageId)) throw error("invalid_input");
            if (string.IsNullOrEmpty(item.Text) || item.Text.IndexOf('\0') >= 0) throw error("invalid_input");
            if (item.Text.Length > LocalAiClient.MaximumEvidenceCharacters) throw error("input_too_large");
            if (item.IsReadOnlyOverlapContext || item.ReadOnlyOverlapPrefix is not null)
            {
                if (request.FullReadResponse is not (FullReadResponseKind.Findings or FullReadResponseKind.EvidenceReview) ||
                    item.ReadOnlyOverlapPrefix is { } prefix &&
                    (item.IsReadOnlyOverlapContext || prefix.Length is 0 or > FullReadPlanner.SliceOverlapCharacters ||
                     prefix.Contains('\0')))
                    throw error("invalid_input");
            }
            if (item.SourceLabel is not null) RequireText(item.SourceLabel, 1024, error);
            if (item.AcademicLearningContext is { } learningContext)
            {
                if (!request.IsAcademicMemoryLearning) throw error("invalid_input");
                RequireText(learningContext, 160_000, error);
            }
            if (!request.IsAcademicExtraction && (item.AcademicLinkedMaterial is not null || item.AcademicLinkedMaterialUnread))
                throw error("invalid_input");
            if (item.ReplyToMessageIds is null || item.ReplyToMessageIds.Count > LocalAiClient.MaximumEvidenceCount)
                throw error("input_too_large");
            var replies = item.ReplyToMessageIds.ToArray();
            if (replies.Any(id => !IsSourceId(id))) throw error("invalid_input");
            if (item.AcademicQqMentions is null || item.AcademicQqMentions.Count > AcademicExtractionWire.MaximumMentionsPerMessage ||
                item.AcademicQqMentions.Count > 0 && !request.IsAcademicExtraction) throw error("invalid_input");
            var mentions = item.AcademicQqMentions.ToArray();
            if (mentions.Any(mention => mention is null ||
                (mention.TargetId == QqMention.All ? mention.DisplayName is not null :
                    mention.TargetId is not { Length: > 0 and <= 20 } || mention.TargetId[0] == '0' ||
                    !mention.TargetId.All(char.IsAsciiDigit)) ||
                mention.DisplayName is { } label && (label.Length is 0 or > AcademicExtractionWire.MaximumMentionNameLength ||
                    label.Any(char.IsControl) || string.IsNullOrWhiteSpace(label) || label != label.Trim()) ||
                mention.DisplayName is null && mention.IsCurrentGroupCard)) throw error("invalid_input");
            evidence[index] = item with
            {
                ReplyToMessageIds = Array.AsReadOnly(replies), AcademicQqMentions = Array.AsReadOnly(mentions)
            };
            total = checked(total + CountEvidenceCharacters(evidence[index]));
            if (total > LocalAiClient.MaximumTotalEvidenceCharacters) throw error("input_too_large");
        }
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var repair in repairs)
        {
            if (repair is null || string.IsNullOrWhiteSpace(repair.Key) || repair.Key.Length > 80 ||
                repair.Key.Any(char.IsControl) || !keys.Add(repair.Key) || !ids.Contains(repair.MessageId))
                throw error("invalid_input");
            RequireText(repair.FindingText, LocalAiClient.MaximumEvidenceCharacters, error);
            RequireText(repair.InvalidQuote, LocalAiClient.MaximumEvidenceCharacters, error);
            total = checked(total + repair.Key.Length + repair.MessageId.Length + repair.FindingText.Length + repair.InvalidQuote.Length);
            if (total > LocalAiClient.MaximumTotalEvidenceCharacters) throw error("input_too_large");
        }
        keys.Clear();
        for (var index = 0; index < reviewFindings.Length; index++)
        {
            var finding = reviewFindings[index];
            if (finding is null || string.IsNullOrWhiteSpace(finding.Key) || finding.Key.Length > 80 ||
                finding.Key != finding.Key.Trim() || finding.Key.Any(char.IsControl) || !keys.Add(finding.Key))
                throw error("invalid_input");
            RequireText(finding.Text, LocalAiClient.MaximumEvidenceCharacters, error);
            RequireText(finding.Topic, 160, error);
            if (finding.Topic != finding.Topic.Trim() || finding.Topic.Any(char.IsControl) || finding.Sources is null)
                throw error("invalid_input");
            if (finding.Sources.Count > LocalAiClient.MaximumEvidenceCount) throw error("input_too_large");
            var sources = finding.Sources.ToArray();
            if (!finding.Editable && sources.Length != 0) throw error("invalid_input");
            total = checked(total + finding.Key.Length + finding.Text.Length + finding.Topic.Length);
            if (total > LocalAiClient.MaximumTotalEvidenceCharacters) throw error("input_too_large");
            foreach (var source in sources)
            {
                if (source is null || !IsSourceId(source.MessageId) || !ids.Contains(source.MessageId))
                    throw error("invalid_input");
                RequireText(source.Quote, LocalAiClient.MaximumEvidenceCharacters, error);
                total = checked(total + source.MessageId.Length + source.Quote.Length);
                if (total > LocalAiClient.MaximumTotalEvidenceCharacters) throw error("input_too_large");
            }
            reviewFindings[index] = finding with { Sources = Array.AsReadOnly(sources) };
        }
        var existing = request.AcademicExistingItems?.ToArray() ?? throw error("invalid_input");
        var comparison = request.AcademicSavedItemComparisons?.ToArray() ?? throw error("invalid_input");
        var expanded = request.AcademicExpandedSavedItems?.ToArray() ?? throw error("invalid_input");
        var academicImages = request.AcademicImages?.ToArray() ?? throw error("invalid_input");
        if (academicImages.Length > 0 && (!request.IsAcademicExtraction ||
            academicImages.Any(image => image is null || string.IsNullOrWhiteSpace(image.AcademicEvidenceAlias) ||
                !ids.Contains(image.AcademicEvidenceAlias)) ||
            academicImages.Sum(image => (long)image.EncodedBytes.Length) > CodexCliAiClient.MaximumRequestImageBytes))
            throw error("invalid_input");
        if (request.AcademicBatchExtraRules is { } extraRules)
        {
            if (!request.IsAcademicExtraction || request.IsAcademicMemoryLearning) throw error("invalid_input");
            RequireText(extraRules, 16_000, error);
        }
        if (request.IsAcademicMultiGroupExtraction && (!request.IsAcademicExtraction || request.IsAcademicCommunityExtraction ||
            request.IsAcademicScheduleReview || request.IsAcademicMemoryLearning || request.AcademicGroupName is not null ||
            request.AcademicGroupCode is not null))
            throw error("invalid_input");
        if (request.AcademicGroupCode is not null && (!request.IsAcademicExtraction || request.IsAcademicMemoryLearning))
            throw error("invalid_input");
        if (request.IsAcademicScheduleReview && (!request.IsAcademicExtraction || request.IsAcademicCommunityExtraction ||
            request.IsAcademicMemoryLearning || request.AcademicBatchExtraRules is not null || request.AppendSession is not null))
            throw error("invalid_input");
        if (request.IsAcademicGroupBackground && !request.IsAcademicMemoryLearning ||
            request.IsAcademicChronologicalRead && (!request.IsAcademicExtraction || !request.IsAcademicCommunityExtraction) ||
            !request.IsAcademicChronologicalRead && evidence.Any(item => item.AcademicTranscriptOnly) ||
            ((comparison.Length > 0 || expanded.Length > 0) && (!request.IsAcademicExtraction || request.IsAcademicMemoryLearning)) ||
            (request.IsAcademicMemoryLearning ? !AcademicMemoryWire.IsValid(request, evidence, existing) :
            request.IsAcademicExtraction ? !AcademicExtractionWire.IsValid(request, evidence, existing, comparison, expanded) :
            request.IsAcademicCommunityExtraction || request.WorkspaceFeedback is not null || existing.Length != 0 ||
            request.AcademicGroupName is not null || request.AcademicGroupCode is not null || request.AcademicBatchExtraRules is not null || evidence.Any(item =>
                item.AcademicContextFor is not null || item.AcademicBackgroundOnly || item.AcademicExplicitReplyContext ||
                item.AcademicCommunityGroup is not null || item.AcademicBackgroundGroupId is not null ||
                item.AcademicSender is not null)))
            throw error("invalid_input");
        IReadOnlyList<AiConversationTurn> conversationTurns;
        try { conversationTurns = isQuoteRepair ? [] : LocalAiRequestSizer.CaptureConversationTurns(request.ConversationTurns); }
        catch (ArgumentException) { throw error("invalid_input"); }
        return new AiRequest(request.ModelId, request.Question, Array.AsReadOnly(evidence), request.EvidenceKind,
            sourceIds is null ? null : Array.AsReadOnly(sourceIds))
        {
            EnablePublicWeb = request.EnablePublicWeb,
            QuestionAfterMaterial = request.QuestionAfterMaterial,
            FullReadResponse = request.FullReadResponse,
            IncludeFullReadOverview = request.IncludeFullReadOverview,
            IsStandaloneArchiveSummary = request.IsStandaloneArchiveSummary,
            QuoteRepairTargets = Array.AsReadOnly(repairs),
            ReviewFindings = Array.AsReadOnly(reviewFindings),
            IsAcademicExtraction = request.IsAcademicExtraction,
            IsAcademicScheduleReview = request.IsAcademicScheduleReview,
            IsAcademicCommunityExtraction = request.IsAcademicCommunityExtraction,
            IsAcademicChronologicalRead = request.IsAcademicChronologicalRead,
            IsAcademicMemoryLearning = request.IsAcademicMemoryLearning,
            IsAcademicGroupBackground = request.IsAcademicGroupBackground,
            IsMemoryEditing = request.IsMemoryEditing,
            IsChatRouting = request.IsChatRouting,
            AllowPublicWebRoute = request.AllowPublicWebRoute,
            IsKnowledgeReading = request.IsKnowledgeReading,
            AcademicExistingItems = Array.AsReadOnly(existing),
            AcademicSavedItemComparisons = Array.AsReadOnly(comparison),
            AcademicExpandedSavedItems = Array.AsReadOnly(expanded),
            AcademicOpenFragments = Array.AsReadOnly(CaptureOpenFragments(request, error)),
            AcademicImages = Array.AsReadOnly(academicImages),
            AcademicGroupName = request.AcademicGroupName,
            IsAcademicMultiGroupExtraction = request.IsAcademicMultiGroupExtraction,
            AcademicGroupCode = request.AcademicGroupCode,
            AcademicBatchExtraRules = request.AcademicBatchExtraRules,
            WorkspaceMemory = isQuoteRepair ? null : WorkspaceMemoryPrompt.Capture(request.WorkspaceMemory, error),
            WorkspaceFeedback = WorkspaceMemoryPrompt.CaptureFeedback(request.WorkspaceFeedback, error),
            DynamicContextMemory = isQuoteRepair ? null : WorkspaceMemoryPrompt.CaptureDynamic(request.DynamicContextMemory, error),
            GroupBackgroundScope = isQuoteRepair ? null : request.GroupBackgroundScope,
            PriorGroupBackground = isQuoteRepair ? null : request.PriorGroupBackground,
            ConversationTurns = conversationTurns, MaximumOutputTokens = request.MaximumOutputTokens, ReasoningEffort = request.ReasoningEffort,
            AppendSession = request.AppendSession
        };
    }

    internal const int MaximumAcademicOpenFragments = 30;

    // Open fragments are local metadata of an official extraction: bounded, aliased, and never sent anywhere else.
    private static AiAcademicOpenFragment[] CaptureOpenFragments(AiRequest request, Func<string, LocalAiException> error)
    {
        var fragments = request.AcademicOpenFragments?.ToArray() ?? throw error("invalid_input");
        if (fragments.Length == 0) return [];
        if (!request.IsAcademicExtraction || request.IsAcademicCommunityExtraction || fragments.Length > MaximumAcademicOpenFragments ||
            fragments.Any(fragment => fragment is null || string.IsNullOrWhiteSpace(fragment.Id) || fragment.Id.Length > 16 ||
                string.IsNullOrWhiteSpace(fragment.SentAtLabel) || fragment.SentAtLabel.Length > 80 ||
                string.IsNullOrWhiteSpace(fragment.Quote) || fragment.Quote.Length > 400 ||
                string.IsNullOrWhiteSpace(fragment.Missing) || fragment.Missing.Length > 80 ||
                fragment.BackgroundGroupId is { } group && !request.Evidence.Any(item =>
                    item.AcademicContextFor is null && item.AcademicBackgroundGroupId == group)) ||
            fragments.Select(fragment => fragment.Id).Distinct(StringComparer.Ordinal).Count() != fragments.Length)
            throw error("invalid_input");
        return fragments;
    }

    internal static bool IsIsolatedPublicWebRequest(AiRequest request) =>
        request.FullReadResponse == FullReadResponseKind.None && HasOnlyCurrentQuestionText(request);

    private static bool HasOnlyCurrentQuestionText(AiRequest request) =>
        request.Evidence is { Count: 0 } && request.EvidenceKind == AiEvidenceKind.Original &&
        request.SourceMessageIds is null && request.ConversationTurns is { Count: 0 } &&
        request.WorkspaceMemory is null && request.DynamicContextMemory is null && request.WorkspaceFeedback is null &&
        request.GroupBackgroundScope is null && request.PriorGroupBackground is null && request.AppendSession is null &&
        request.QuestionAfterMaterial is null &&
        !request.IsStandaloneArchiveSummary && !request.IsKnowledgeReading && !request.AllowPublicWebRoute &&
        request.QuoteRepairTargets is { Count: 0 } && request.ReviewFindings is { Count: 0 } &&
        request.AcademicExistingItems is { Count: 0 } && request.AcademicSavedItemComparisons is { Count: 0 } &&
        request.AcademicExpandedSavedItems is { Count: 0 } && request.AcademicOpenFragments is { Count: 0 } &&
        request.AcademicImages is { Count: 0 } &&
        request.AcademicGroupName is null && request.AcademicGroupCode is null && !request.IsAcademicMultiGroupExtraction &&
        request.AcademicBatchExtraRules is null &&
        !request.IsChatRouting && !request.IsAcademicExtraction && !request.IsAcademicScheduleReview && !request.IsAcademicCommunityExtraction &&
        !request.IsAcademicChronologicalRead && !request.IsAcademicMemoryLearning && !request.IsAcademicGroupBackground && !request.IsMemoryEditing;

    internal static bool IsModelId(string? id) => !string.IsNullOrEmpty(id) && id.Length <= 128 &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':' or '/');

    private static bool IsSourceId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 160 &&
        id.All(character => character >= '!' && character <= '~' && character is not '[' and not ']');

    private static void RequireText(string? text, int maximumLength, Func<string, LocalAiException> error)
    {
        if (string.IsNullOrWhiteSpace(text) || text.IndexOf('\0') >= 0) throw error("invalid_input");
        if (text.Length > maximumLength) throw error("input_too_large");
    }
}
