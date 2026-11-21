using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicRegistrationRecheckMatchingTests
{
    private const string Programme = "第三期野外测绘实习";
    private const string PreparationQuote = "请大家提前阅读地形测绘手册并自备记录本。";
    private static readonly AcademicSource Source = new("field-school-notice", "1088", "实习通知",
        new DateTimeOffset(2026, 11, 16, 9, 0, 0, TimeSpan.FromHours(8)));
    private static readonly AcademicCandidate Preparation = new("阅读测绘手册", AcademicItemKind.Task, PreparationQuote);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void StoredRegistrationAndPreparationFindTheirOwnCandidatesRegardlessOfOrder(bool reverse, bool damagedTitle)
    {
        var saved = Registration(Programme);
        if (damagedTitle)
            saved = saved with { Title = Preparation.Title, DisplayTitle = Preparation.Title, Evidence = PreparationQuote };
        var refreshed = Registration(Programme) with { Title = "提交申请表", Evidence = "有意参加实习的同学须在本周内提交申请表。" };
        var inputs = reverse ? new[] { refreshed, Preparation } : [Preparation, refreshed];
        var matches = AcademicWorkflowController.MatchItemRecheckCandidates(Batch(saved, Preparation), inputs);

        Assert.Same(refreshed, matches[0].Candidate);
        Assert.Same(Preparation, matches[1].Candidate);
    }

    [Fact]
    public void SolePreparationCandidateCannotOverwriteAStoredRegistration()
    {
        var saved = Registration(Programme) with { DisplayTitle = Preparation.Title, Evidence = PreparationQuote };
        var match = Assert.Single(AcademicWorkflowController.MatchItemRecheckCandidates(Batch(saved), [Preparation]));
        Assert.Null(match.Candidate);
    }

    [Theory]
    [InlineData("第三期矿物采样实习")]
    [InlineData("第三期野外测绘实习·第二站")]
    [InlineData("第四期野外测绘实习")]
    public void SharedTaskCaptionAndSourceCannotJoinDifferentRegistrations(string differentProgramme)
    {
        var saved = Registration(Programme);
        var other = Registration(differentProgramme);
        var match = Assert.Single(AcademicWorkflowController.MatchItemRecheckCandidates(Batch(saved), [other]));
        Assert.Null(match.Candidate);
    }

    [Fact]
    public void MultipleIndistinguishableRegistrationsRemainUnmatched()
    {
        var saved = Registration(Programme);
        var east = Registration(Programme) with { Location = "东区" };
        var west = Registration(Programme) with { Location = "西区" };
        var match = Assert.Single(AcademicWorkflowController.MatchItemRecheckCandidates(Batch(saved), [east, west]));
        Assert.Null(match.Candidate);
    }

    private static AcademicCandidate Registration(string programme) =>
        new("报名参加实习", AcademicItemKind.Task, "有意参加的同学请在本周内提交申请表。") { Registration = new(programme) };

    private static AcademicItemRecheckBatch Batch(params AcademicCandidate[] stored) =>
        new(Source, stored.Select((candidate, index) => new AcademicResummaryTarget(
            new($"item-{index}", candidate, AcademicItemStatus.Review, [Source]), Source, stored.Length == 1)).ToArray(), 1, 0);
}
