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
                (includeReplaced || card.Status != AcademicKnowledgeStatus.Replaced)).ToArray();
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
            var cards = KnowledgeCards.ToList();
            var autoApply = AutoAppliesKnowledge;
            var saved = 0;
            foreach (var proposal in proposals.Where(proposal => proposal.Accepted && groups.Contains(proposal.Source.GroupId)))
            {
                var card = proposal.ToCard(now);
                if (!card.IsValid) continue;
                IntegrateKnowledge(cards, card, autoApply, now);
                saved++;
            }
            if (saved > 0) PersistKnowledge(cards);
            return saved;
        }
    }

    /// <summary>The saved item with this id, as it is now.</summary>
    internal AcademicItem? ReadItem(string id)
    {
        lock (_sync) return _state.Items.FirstOrDefault(item => item.Id == id && !item.RemovedFromUnrelated);
    }

    /// <summary>
    /// Keeps the user's answer about who a member is, or about their own relation or preference, as a confirmed card of
    /// that group, seen and edited with the other knowledge. An answer about taking part in one activity is the
    /// schedule's, and stays with its question only.
    /// </summary>
    internal void SaveAnswerKnowledge(string questionId, IReadOnlySet<string> visibleGroups, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(visibleGroups);
        lock (_sync)
        {
            if (ReadClarifications(visibleGroups).FirstOrDefault(question => question.Id == questionId) is not { } question) return;
            var cards = KnowledgeCards.ToList();
            if (WriteAnswerKnowledge(cards, question, now)) PersistKnowledge(cards);
        }
    }

    internal static string AnswerKnowledgeId(string questionId) =>
        "answer-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(questionId)))[..24];

    private static bool WriteAnswerKnowledge(List<AcademicKnowledgeCard> cards, AcademicClarificationQuestion question, DateTimeOffset now)
    {
        AcademicKnowledgeKind? kind = question.Topic switch
        {
            "member_role" => AcademicKnowledgeKind.Person,
            "my_relation" or "preference" => AcademicKnowledgeKind.MyRelation,
            _ => null
        };
        if (kind is null || question.Status != AcademicClarificationStatus.Answered || string.IsNullOrWhiteSpace(question.Answer)) return false;
        var answer = MemoryDisplayText.Clean(question.Answer).Trim();
        var subject = MemoryDisplayText.Clean(question.SubjectLabel).Trim();
        var text = question.Topic switch
        {
            "member_role" => subject + "：" + answer,
            "preference" => "关于" + subject + "：" + answer,
            _ => answer
        };
        if (text.Length > AcademicKnowledgeCard.MaximumUserTextLength) text = text[..AcademicKnowledgeCard.MaximumUserTextLength];
        var id = AnswerKnowledgeId(question.Id);
        var index = cards.FindIndex(card => card.Id == id);
        var card = new AcademicKnowledgeCard(id, kind.Value, text, question.Source.GroupId, AcademicKnowledgeOrigin.Answer,
            AcademicKnowledgeStatus.UserConfirmed, index >= 0 ? cards[index].CreatedAtUtc : now.ToUniversalTime(), now.ToUniversalTime())
        {
            Key = question.Topic == "member_role" && AcademicKnowledgeText.ValidText(subject, AcademicKnowledgeCard.MaximumKeyLength) &&
                !subject.Contains('\n') ? subject : null,
            Citations = AcademicKnowledgeText.ValidText(question.Quote, 1600)
                ? [new AcademicKnowledgeCitation(question.Source.GroupId, question.Source.MessageId, question.Quote, question.Source.SentAtUtc)]
                : []
        };
        if (!card.IsValid) return false;
        if (index >= 0) cards[index] = card;
        else cards.Add(card);
        // The user's answer is their word: another reading of the same subject the model proposed gives way to it.
        for (var other = 0; other < cards.Count; other++)
            if (cards[other].Id != id && cards[other].Status is AcademicKnowledgeStatus.ModelProposed or AcademicKnowledgeStatus.Pending &&
                SameKnowledgeSubject(cards[other], card) && !SameKnowledgeText(cards[other], card))
                cards[other] = cards[other] with
                    { Status = AcademicKnowledgeStatus.Replaced, ReplacedById = id, ReplacedAtUtc = now.ToUniversalTime() };
        return true;
    }

    /// <summary>Whether the user's answer to a question is kept as a card in use, so the prompt need not repeat it.</summary>
    private bool AnswerIsKnowledge(string questionId)
    {
        var id = AnswerKnowledgeId(questionId);
        return KnowledgeCards.Any(card => card.Id == id && card.IsInUse);
    }

    /// <summary>
    /// When the user corrects an item's place from a phrase that names no place by itself (老地方, 那间教室) to a concrete
    /// place, proposes that reading as a card of the item's group. One correction is a single case, so the card waits
    /// for the user whatever 新规则生效方式 says.
    /// </summary>
    internal bool ProposeLocationKnowledge(AcademicItem before, string? location, IReadOnlySet<string> groups, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(groups);
        var phrase = MemoryDisplayText.Clean(before.Value.Location ?? "").Trim();
        var place = MemoryDisplayText.Clean(location ?? "").Trim();
        if (phrase.Length is 0 or > 12 || place.Length is 0 or > 60 || phrase.Contains('\n') || place.Contains('\n') ||
            phrase.Any(char.IsDigit) || AcademicKnowledgeText.Normalize(phrase).Length == 0 ||
            AcademicKnowledgeText.Mentions(place, phrase) || AcademicKnowledgeText.Mentions(phrase, place)) return false;
        if (before.Sources.FirstOrDefault(source => groups.Contains(source.GroupId)) is not { } origin) return false;
        var evidence = before.Value.Evidence;
        var card = new AcademicKnowledgeCard(NewId(), AcademicKnowledgeKind.Place, phrase + "指" + place, origin.GroupId,
            AcademicKnowledgeOrigin.Correction, AcademicKnowledgeStatus.Pending, now.ToUniversalTime(), now.ToUniversalTime())
        {
            Key = phrase,
            Citations = AcademicKnowledgeText.ValidText(evidence, 1600) && AcademicKnowledgeText.Mentions(evidence, phrase)
                ? [new AcademicKnowledgeCitation(origin.GroupId, origin.MessageId, evidence, origin.SentAtUtc)]
                : []
        };
        if (!card.IsValid) return false;
        lock (_sync)
        {
            var cards = KnowledgeCards.ToList();
            IntegrateKnowledge(cards, card, autoApply: false, now);
            PersistKnowledge(cards);
            return true;
        }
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
            if (previous is null || previous.RevisionVersion != input.Stamp.RevisionVersion)
                ReplaceMigratedUserCard(cards, input.GroupId, "revision", input.Revision?.Text, input.Revision?.UpdatedAtUtc ?? now);
            if (previous is null || previous.NoteFingerprint != input.Stamp.NoteFingerprint)
                ReplaceMigratedUserCard(cards, input.GroupId, "note", input.Note, now);
            // Answers given before cards existed join as cards the first time, unless the user's text already holds them.
            if (previous is null)
                foreach (var question in ReadClarifications(new HashSet<string>(StringComparer.Ordinal) { input.GroupId })
                             .Where(question => input.Revision?.IncludedAnswers?.GetValueOrDefault(GroupMemoryAnswerEntryId(question.Id)) !=
                                 question.UpdatedAtUtc))
                    WriteAnswerKnowledge(cards, question, now);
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
        var id = "migration-" + part + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(groupId)))[..24];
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

    private void PersistKnowledge(List<AcademicKnowledgeCard> cards, AcademicKnowledgeMigration[]? migrations = null)
    {
        // Past the limit, the oldest replaced cards go first; cards in use are never dropped here.
        if (cards.Count > MaximumKnowledgeCards)
        {
            var excess = cards.Count - MaximumKnowledgeCards;
            var drop = cards.Where(card => card.Status == AcademicKnowledgeStatus.Replaced)
                .OrderBy(card => card.ReplacedAtUtc ?? card.CreatedAtUtc).Take(excess).Select(card => card.Id)
                .ToHashSet(StringComparer.Ordinal);
            cards.RemoveAll(card => drop.Contains(card.Id));
            if (cards.Count > MaximumKnowledgeCards) throw new InvalidOperationException("知识卡片已达上限，请先删除不需要的卡片。");
        }
        Persist(_state with { KnowledgeCards = cards.ToArray(), KnowledgeMigrations = migrations ?? _state.KnowledgeMigrations });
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
    private IReadOnlyList<object> KnowledgePromptRows(IReadOnlySet<string> groups, string? matchText, bool includeGenerated)
    {
        var inUse = KnowledgeCards.Where(card => card.IsInUse && (card.GroupId is null || groups.Contains(card.GroupId)) &&
            (includeGenerated || card.IsUsers)).ToList();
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
}
