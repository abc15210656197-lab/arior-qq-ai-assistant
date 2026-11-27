using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicRegistrationActionsTests
{
    private static readonly AcademicSource Source = new("m1", "g1", "活动群", DateTimeOffset.UnixEpoch);
    private static readonly HashSet<string> Groups = ["g1"];
    private const string Text = "已提交报名表的同学，请领票。";

    private static AcademicItem Card() => new("item", new AcademicCandidate("活动", AcademicItemKind.Task, Text)
        { Registration = new("活动") }, AcademicItemStatus.Active, [Source]);

    [Fact]
    public void ParticipationControlsReflectFolderDecisionAndCompletion()
    {
        var item = Card();
        Assert.Equal("我要报名/不参加", AcademicRegistrationActions.Describe(item, false, Groups));
        Assert.Equal("我要参加/不参加", AcademicRegistrationActions.Describe(item with
            { Value = item.Value with { Kind = AcademicItemKind.Event } }, false, Groups));
        Assert.Equal("未表态；无参与或选场按钮", AcademicRegistrationActions.Describe(item, true, Groups));
        Assert.Equal("未表态；无参与或选场按钮", AcademicRegistrationActions.Describe(item with { IsCompleted = true }, false, Groups));
        Assert.Equal("已选不参加；无参与或选场按钮", AcademicRegistrationActions.Describe(item with
            { Participation = AcademicParticipationDecision.Declined, Disposition = AcademicItemDisposition.Read }, false, Groups));
        Assert.Null(AcademicRegistrationActions.Describe(item with { Value = item.Value with { Registration = null } }, false, Groups));
    }

    [Fact]
    public void ExpandedCardDescribesOnlyUniqueAuthorizedSelectableSessions()
    {
        var item = Card();
        var slot = new AcademicRegistrationSession(new(2026, 11, 28), new(9, 0), null, null, null, new(Source, Text));
        var other = slot with { Time = new(13, 0) };
        var hidden = slot with { Time = new(15, 0), Evidence = new(Source with { GroupId = "hidden" }, Text) };
        var ambiguous = slot with { Time = new(16, 0) };
        item = item with { Disposition = AcademicItemDisposition.Held, Participation = AcademicParticipationDecision.Participating,
            Value = item.Value with { Registration = new("活动") { Sessions = [slot, other, hidden, ambiguous, ambiguous] } } };
        item = item with { ConfirmedRegistrationSessionIds = [item.RegistrationSessionId(slot)] };
        var notice = new AcademicNotice(Source, Text);
        var detail = AcademicWorkflowStore.BuildSavedItemDetail(item, notice, Groups, null);
        Assert.Equal("已选参加；加入周历×1、移出周历×1", detail!.RegistrationActions);
        Assert.Equal("已选参加；无参与或选场按钮", AcademicRegistrationActions.Describe(item, false, new HashSet<string>()));
    }

    [Fact]
    public void SameSubjectRegistrationDoesNotVetoAnEvidenceBackedQuestionAboutAnExistingFact()
    {
        var properties = new[] { new { topic = "participation", subject = "活动", question = "你已提交活动报名表吗？",
            reason = "已提交报名表才需要领票。", evidence = Text } };
        var notice = new AcademicNotice(Source, Text);
        var proposal = Assert.Single(AcademicNoticeExtractor.ReadClarifications(JsonSerializer.SerializeToElement(properties), notice, [Card().Value]));
        Assert.Equal("participation", proposal.Topic);
        Assert.Equal(Source, proposal.Source);
    }
}
