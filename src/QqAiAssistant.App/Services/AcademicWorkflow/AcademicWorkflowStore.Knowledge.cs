using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>The old group memory of one group, as the knowledge migration reads it.</summary>
internal sealed record AcademicKnowledgeMigrationInput(string GroupId, AcademicGroupBackground? Background,
    AcademicGroupMemoryRevision? Revision, string? Note, AcademicKnowledgeMigration Stamp);

public sealed partial class AcademicWorkflowStore
{
    internal const int MaximumKnowledgeCards = 3000;

    private AcademicKnowledgeCard[] KnowledgeCards => _state.KnowledgeCards ?? [];

    // The switch of 新规则生效方式 also decides whether model-proposed knowledge is used at once.
    private bool AutoAppliesKnowledge => _state.Learning?.Settings.AutoApplyLearnedRules ?? true;

    /// <summary>Every-group cards and the cards of the given groups; replaced cards only when asked for.</summary>
    internal IReadOnlyList<AcademicKnowledgeCard> ReadKnowledgeCards(IReadOnlySet<string> visibleGroups, bool includeReplaced = false)
    {
        ArgumentNullException.ThrowIfNull(visibleGroups);
        lock (_sync)
            return KnowledgeCards.Where(card => (card.GroupId is null || visibleGroups.Contains(card.GroupId)) &&
                (includeReplaced || card.Status != AcademicKnowledgeStatus.Replaced)).Select(WithLegacyAnswerScope).ToArray();
    }

    /// <summary>Adds a card the user wrote, or saves the user's edit of an existing card (which then counts as theirs).</summary>
    internal AcademicKnowledgeCard SaveUserKnowledgeCard(string? id, AcademicKnowledgeKind kind, string text, string? key,
        string? groupId, IReadOnlySet<string> visibleGroups, DateTimeOffset now, AcademicKnowledgeOrigin origin = AcademicKnowledgeOrigin.Manual)
    {
        ArgumentNullException.ThrowIfNull(visibleGroups);
        text = MemoryDisplayText.Clean((text ?? string.Empty).Trim());
        key = string.IsNullOrWhiteSpace(key) ? null : key.Trim();
        if (!Enum.IsDefined(kind) || !AcademicKnowledgeText.ValidText(text, AcademicKnowledgeCard.MaximumUserTextLength) ||
            key is not null && (!AcademicKnowledgeText.ValidText(key, AcademicKnowledgeCard.MaximumKeyLength) || key.Contains('\n')) ||
            now == default)
            throw new ArgumentException($"知识内容不能为空，最多 {AcademicKnowledgeCard.MaximumUserTextLength} 字；关键词最多 {AcademicKnowledgeCard.MaximumKeyLength} 字。");
        if (groupId is not null && !visibleGroups.Contains(groupId))
            throw new InvalidOperationException("此群已隐藏或不在当前可编辑范围中。");
        lock (_sync)
        {
            var cards = KnowledgeCards.ToList();
            AcademicKnowledgeCard saved;
            if (id is null)
            {
                saved = new AcademicKnowledgeCard(NewId(), kind, text, groupId, origin, AcademicKnowledgeStatus.UserWritten,
                    now.ToUniversalTime(), now.ToUniversalTime()) { Key = key };
                cards.Add(saved);
            }
            else
            {
                var index = cards.FindIndex(card => card.Id == id);
                if (index < 0) throw new InvalidOperationException("这条知识已不存在，请刷新。");
                var current = cards[index];
                if (current.GroupId is { } owner && !visibleGroups.Contains(owner))
                    throw new InvalidOperationException("此群已隐藏或不在当前可编辑范围中。");
                saved = current with
                {
                    Kind = kind, Text = text, Key = key, GroupId = groupId, Status = AcademicKnowledgeStatus.UserWritten,
                    // Once edited, a card taken from the old memory text is simply the user's own.
                    Origin = current.Origin == AcademicKnowledgeOrigin.Migration ? AcademicKnowledgeOrigin.Manual : current.Origin,
                    ConflictsWithId = null, ReplacedById = null, ReplacedAtUtc = null
                };
                cards[index] = saved;
            }
            PersistKnowledge(cards);
            return saved;
        }
    }

    /// <summary>
    /// The user adopts a card: a pending one comes into use, a model-proposed one counts as confirmed. A card the user
    /// adopts over one of their own, or over another reading of the same thing, replaces it.
    /// </summary>
    internal void ConfirmKnowledgeCard(string id, DateTimeOffset now)
    {
        lock (_sync)
        {
            var cards = KnowledgeCards.ToList();
            var index = cards.FindIndex(card => card.Id == id);
            if (index < 0 || cards[index].Status is AcademicKnowledgeStatus.Replaced) return;
            var adopted = cards[index] with { Status = AcademicKnowledgeStatus.UserConfirmed, ConflictsWithId = null };
            cards[index] = adopted;
            for (var other = 0; other < cards.Count; other++)
                if (other != index && cards[other].IsInUse && SameKnowledgeSubject(cards[other], adopted) &&
                    !SameKnowledgeText(cards[other], adopted))
                    cards[other] = cards[other] with
                        { Status = AcademicKnowledgeStatus.Replaced, ReplacedById = adopted.Id, ReplacedAtUtc = now.ToUniversalTime() };
            PersistKnowledge(cards);
        }
    }

    /// <summary>Removes a card (the user's 删除, or 不要 on a pending card).</summary>
    internal void DeleteKnowledgeCard(string id)
    {
        lock (_sync)
        {
            var cards = KnowledgeCards.ToList();
            if (cards.RemoveAll(card => card.Id == id) == 0) return;
            PersistKnowledge(cards);
        }
    }

    /// <summary>
    /// Saves the cards organizing proposed on the messages it accepted, as 新规则生效方式 says. A card proposed on a
    /// message of a group outside the given ones is left out.
    /// </summary>
    internal int SaveProposedKnowledge(IReadOnlyList<AcademicKnowledgeProposal> proposals, IReadOnlySet<string> groups,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(proposals);
        ArgumentNullException.ThrowIfNull(groups);
        lock (_sync)
        {
            var (next, saved) = WithProposedKnowledge(_state, proposals, groups, now);
            if (saved > 0) Persist(next);
            return saved;
        }
    }

    private static (AcademicWorkflowState State, int Saved) WithProposedKnowledge(AcademicWorkflowState state,
        IReadOnlyList<AcademicKnowledgeProposal> proposals, IReadOnlySet<string> groups, DateTimeOffset now,
        bool fitAvailableCapacity = false)
    {
        var cards = (state.KnowledgeCards ?? []).ToList();
        var autoApply = state.Learning?.Settings.AutoApplyLearnedRules ?? true;
        var saved = 0;
        foreach (var proposal in proposals.Where(proposal => proposal.Accepted && groups.Contains(proposal.Source.GroupId)))
        {
            var card = proposal.ToCard(now);
            if (!card.IsValid) continue;
            if (fitAvailableCapacity && cards.Count >= MaximumKnowledgeCards)
            {
                var candidate = cards.ToList();
                IntegrateKnowledge(candidate, card, autoApply, now);
                TrimReplacedKnowledge(candidate);
                if (candidate.Count > MaximumKnowledgeCards) continue;
                cards = candidate;
            }
            else IntegrateKnowledge(cards, card, autoApply, now);
            saved++;
        }
        return (saved > 0 ? WithKnowledge(state, cards) : state, saved);
    }

    /// <summary>The saved item with this id, as it is now.</summary>
    internal AcademicItem? ReadItem(string id)
    {
        lock (_sync) return _state.Items.FirstOrDefault(item => item.Id == id && !item.RemovedFromUnrelated);
    }

    /// <summary>Those of the given groups whose old memory text has been taken into cards.</summary>
    internal IReadOnlySet<string> ReadKnowledgeMigratedGroups(IReadOnlySet<string> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        lock (_sync)
            return groups.Where(IsKnowledgeMigrated).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Whether the group's old memory text has been taken into cards, so the old text is no longer used.</summary>
    private bool IsKnowledgeMigrated(string groupId) =>
        _state.KnowledgeMigrations?.Any(migration => migration.GroupId == groupId) == true;

    /// <summary>The groups whose old memory (background, the user's text or note) changed since it was last taken into cards.</summary>
    internal IReadOnlyList<AcademicKnowledgeMigrationInput> ReadKnowledgeMigrationInputs(IReadOnlySet<string> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        lock (_sync)
        {
            var result = new List<AcademicKnowledgeMigrationInput>();
            foreach (var group in groups.Order(StringComparer.Ordinal))
            {
                var single = new HashSet<string>(StringComparer.Ordinal) { group };
                var background = ReadGroupBackgrounds(single).FirstOrDefault(item => item.IsComplete);
                var revision = ReadGroupMemoryRevisions(single).GetValueOrDefault(group);
                var note = ReadGroupBackgroundNotes(single).GetValueOrDefault(group);
                if (background is null && revision is null && string.IsNullOrWhiteSpace(note)) continue;
                var stamp = new AcademicKnowledgeMigration(group, background?.UpdatedAtUtc, revision?.Version, Fingerprint(note))
                    { Reading = AcademicKnowledgeMigration.CurrentReading };
                if (_state.KnowledgeMigrations?.FirstOrDefault(migration => migration.GroupId == group) == stamp) continue;
                result.Add(new AcademicKnowledgeMigrationInput(group, background, revision, note, stamp));
            }
            return result;
        }
    }

    /// <summary>
    /// Takes one group's old memory into cards: the cards read from its background, and the user's own memory text and
    /// note kept word for word as the user's cards. Nothing changes if that memory changed meanwhile.
    /// </summary>
    internal bool CompleteKnowledgeMigration(AcademicKnowledgeMigrationInput input, IReadOnlyList<AcademicKnowledgeCard> modelCards,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(modelCards);
        lock (_sync)
        {
            if (ReadKnowledgeMigrationInputs(new HashSet<string>(StringComparer.Ordinal) { input.GroupId })
                    .FirstOrDefault()?.Stamp != input.Stamp) return false;
            var cards = KnowledgeCards.ToList();
            var autoApply = AutoAppliesKnowledge;
            foreach (var card in modelCards.Where(card => card.IsValid)) IntegrateKnowledge(cards, card, autoApply, now);
            // The user's own text is written into a card only when it changed since it was last taken through, so a
            // later background update never overwrites their edit of that card or brings back one they deleted.
            var previous = _state.KnowledgeMigrations?.FirstOrDefault(migration => migration.GroupId == input.GroupId);
            if (input.Revision?.IncludedAnswers is not { Count: > 0 } &&
                (previous is null || previous.RevisionVersion != input.Stamp.RevisionVersion))
                ReplaceMigratedUserCard(cards, input.GroupId, "revision", input.Revision?.Text, input.Revision?.UpdatedAtUtc ?? now);
            if (previous is null || previous.NoteFingerprint != input.Stamp.NoteFingerprint)
                ReplaceMigratedUserCard(cards, input.GroupId, "note", input.Note, now);
            var migrations = (_state.KnowledgeMigrations ?? []).Where(migration => migration.GroupId != input.GroupId)
                .Append(input.Stamp).ToArray();
            PersistKnowledge(cards, migrations);
            return true;
        }
    }

    /// <summary>
    /// Adds a model-proposed card. The same reading refreshes the existing card; another reading of the same thing
    /// replaces a model-proposed card but only waits beside the user's own card; a new card is in use at once or
    /// waits for the user, as 新规则生效方式 says.
    /// </summary>
    private static void IntegrateKnowledge(List<AcademicKnowledgeCard> cards, AcademicKnowledgeCard incoming, bool autoApply,
        DateTimeOffset now)
    {
        var subject = cards.Select((card, index) => (Card: card, Index: index))
            .Where(entry => entry.Card.Status != AcademicKnowledgeStatus.Replaced && SameKnowledgeSubject(entry.Card, incoming))
            .ToArray();
        if (subject.FirstOrDefault(entry => SameKnowledgeText(entry.Card, incoming)) is { Card: not null } same)
        {
            cards[same.Index] = same.Card with
            {
                LastSeenUtc = same.Card.LastSeenUtc > incoming.LastSeenUtc ? same.Card.LastSeenUtc : incoming.LastSeenUtc,
                Citations = incoming.Citations.Concat(same.Card.Citations)
                    .DistinctBy(citation => (citation.GroupId, citation.MessageId, citation.Quote))
                    .Take(AcademicKnowledgeCard.MaximumCitations).ToArray()
            };
            return;
        }
        if (subject.FirstOrDefault(entry => entry.Card.IsUsers) is { Card: not null } users)
        {
            AddPending(incoming with { Status = AcademicKnowledgeStatus.Pending, ConflictsWithId = users.Card.Id });
            return;
        }
        if (!autoApply)
        {
            AddPending(incoming with { Status = AcademicKnowledgeStatus.Pending });
            return;
        }
        var added = incoming with { Status = AcademicKnowledgeStatus.ModelProposed };
        foreach (var entry in subject.Where(entry => entry.Card.Status == AcademicKnowledgeStatus.ModelProposed))
            cards[entry.Index] = entry.Card with
                { Status = AcademicKnowledgeStatus.Replaced, ReplacedById = added.Id, ReplacedAtUtc = now.ToUniversalTime() };
        cards.Add(added);

        // One reading waits per subject: a newer one takes the place of the one waiting before it.
        void AddPending(AcademicKnowledgeCard pending)
        {
            foreach (var entry in subject.Where(entry => entry.Card.Status == AcademicKnowledgeStatus.Pending))
                cards[entry.Index] = entry.Card with
                    { Status = AcademicKnowledgeStatus.Replaced, ReplacedById = pending.Id, ReplacedAtUtc = now.ToUniversalTime() };
            cards.Add(pending);
        }
    }

    // The same thing: the same scope and key (or, without a key, the same wording).
    // A group has one overview, whatever its wording.
    private static bool SameKnowledgeSubject(AcademicKnowledgeCard first, AcademicKnowledgeCard second) =>
        first.GroupId == second.GroupId && (first.Kind == AcademicKnowledgeKind.Overview || second.Kind == AcademicKnowledgeKind.Overview
            ? first.Kind == second.Kind :AcademicKnowledgeText.Normalize(first.Key) is { Length: > 0 } key
            ? key == AcademicKnowledgeText.Normalize(second.Key)
            : AcademicKnowledgeText.Normalize(second.Key).Length == 0 && SameKnowledgeText(first, second));

    private static bool SameKnowledgeText(AcademicKnowledgeCard first, AcademicKnowledgeCard second) =>
        AcademicKnowledgeText.Normalize(first.Text) == AcademicKnowledgeText.Normalize(second.Text);

    private static void ReplaceMigratedUserCard(List<AcademicKnowledgeCard> cards, string groupId, string part, string? text,
        DateTimeOffset when)
    {
        var id = MigratedUserCardId(groupId, part);
        var index = cards.FindIndex(card => card.Id == id);
        text = string.IsNullOrWhiteSpace(text) ? null : MemoryDisplayText.Clean(text.Trim());
        if (text is not null && text.Length > AcademicKnowledgeCard.MaximumUserTextLength)
            text = text[..AcademicKnowledgeCard.MaximumUserTextLength];
        if (text is null)
        {
            if (index >= 0) cards.RemoveAt(index);
            return;
        }
        var card = new AcademicKnowledgeCard(id, AcademicKnowledgeKind.Convention, text, groupId, AcademicKnowledgeOrigin.Migration,
            AcademicKnowledgeStatus.UserWritten, index >= 0 ? cards[index].CreatedAtUtc : when.ToUniversalTime(), when.ToUniversalTime());
        if (index >= 0) cards[index] = card;
        else cards.Add(card);
    }

    private static string? Fingerprint(string? text) => string.IsNullOrWhiteSpace(text) ? null :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Trim())))[..32];

    private void PersistKnowledge(List<AcademicKnowledgeCard> cards, AcademicKnowledgeMigration[]? migrations = null) =>
        Persist(WithKnowledge(_state, cards, migrations));

    private static AcademicWorkflowState WithKnowledge(AcademicWorkflowState state, List<AcademicKnowledgeCard> cards,
        AcademicKnowledgeMigration[]? migrations = null)
    {
        TrimReplacedKnowledge(cards);
        if (cards.Count > MaximumKnowledgeCards) throw new InvalidOperationException("知识卡片已达上限，请先删除不需要的卡片。");
        return state with { KnowledgeCards = cards.ToArray(), KnowledgeMigrations = migrations ?? state.KnowledgeMigrations };
    }

    private static void TrimReplacedKnowledge(List<AcademicKnowledgeCard> cards)
    {
        // Past the limit, the oldest replaced cards go first; cards in use are never dropped here.
        var excess = cards.Count - MaximumKnowledgeCards;
        if (excess <= 0) return;
        var drop = cards.Where(card => card.Status == AcademicKnowledgeStatus.Replaced)
            .OrderBy(card => card.ReplacedAtUtc ?? card.CreatedAtUtc).Take(excess).Select(card => card.Id)
            .ToHashSet(StringComparer.Ordinal);
        cards.RemoveAll(card => drop.Contains(card.Id));
    }

    /// <summary>Saved cards that are not well formed are left out on reading rather than failing the whole state.</summary>
    private static AcademicKnowledgeCard[]? ReadableKnowledge(AcademicKnowledgeCard[]? cards) =>
        cards?.Where(card => card is not null && card.IsValid).DistinctBy(card => card.Id).ToArray();

    private static string KnowledgeKindName(AcademicKnowledgeKind kind) => kind switch
    {
        AcademicKnowledgeKind.Person => "person",
        AcademicKnowledgeKind.Place => "place",
        AcademicKnowledgeKind.Convention => "convention",
        AcademicKnowledgeKind.MyRelation => "my_relation",
        AcademicKnowledgeKind.Overview => "overview",
        _ => "wording"
    };

    /// <summary>
    /// The cards to hand to the model with the given groups, in the order they keep their place when space runs short:
    /// the user's own, then those whose key appears in what is being read, then the most recently seen. Where a group
    /// has its own card for a key, the every-group card for that key is left out.
    /// </summary>
    private IReadOnlyList<object> KnowledgePromptRows(IReadOnlySet<string> groups, string? matchText, bool includeGenerated,
        bool restrictKnowledgeSources)
    {
        var inUse = KnowledgeCards.Where(card => card.GroupId is null || groups.Contains(card.GroupId))
            .Select(WithLegacyAnswerScope).Where(card => card.IsInUse &&
            (includeGenerated || card.IsUsers) &&
            (!restrictKnowledgeSources || IsKnowledgeSourceInScope(card, groups))).ToList();
        var groupKeys = inUse.Where(card => card.GroupId is not null && card.Key is not null)
            .Select(card => AcademicKnowledgeText.Normalize(card.Key)).ToHashSet(StringComparer.Ordinal);
        inUse.RemoveAll(card => card.GroupId is null && card.Key is not null &&
            groupKeys.Contains(AcademicKnowledgeText.Normalize(card.Key)));
        return inUse
            .OrderBy(card => card.IsUsers ? 0 : AcademicKnowledgeText.Mentions(matchText, card.Key) ? 1 : 2)
            .ThenByDescending(card => card.LastSeenUtc).ThenBy(card => card.Id, StringComparer.Ordinal)
            .Select(card => (object)new
            {
                knowledge_card = new
                {
                    scope = card.GroupId is null ? "global" : "group",
                    group_id = card.GroupId is null ? null : AcademicExtractionWire.BackgroundGroupId(card.GroupId),
                    kind = KnowledgeKindName(card.Kind),
                    key = card.Key,
                    text = MemoryDisplayText.Clean(card.Text),
                    status = card.IsUsers ? "user" : "model",
                    last_seen = card.IsUsers ? (DateTimeOffset?)null : card.LastSeenUtc
                }
            }).ToArray();
    }

    private static bool IsKnowledgeSourceInScope(AcademicKnowledgeCard card, IReadOnlySet<string> groups)
    {
        // Global applicability is independent of authorization to send the QQ-derived text.
        if (card.SourceGroupId is { } source && !groups.Contains(source)) return false;
        // Matching later QQ proposals can corroborate the user's own global wording.
        // Only the original text is sent; citations and last-seen dates are not sent for user cards.
        if (card.IsGlobal && card.SourceGroupId is null && card.Status == AcademicKnowledgeStatus.UserWritten &&
            card.Origin is AcademicKnowledgeOrigin.Manual or AcademicKnowledgeOrigin.Chat) return true;
        if (card.Citations.Length > 0) return card.Citations.All(citation => groups.Contains(citation.GroupId));
        return card.OwnerGroupId is not null;
    }
}
