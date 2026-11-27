using System.IO;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicReplayDrawerSourceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopenedReplayUsesSavedSourceRolesBeforeApplyingAProposal(bool capturedBothRoles)
    {
        var directory = Path.Combine(FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        var official = new AcademicSource("announcement", "12003", "通知", DateTimeOffset.UnixEpoch);
        var community = official with { MessageId = "discussion", IsCommunity = true };
        var suggestion = new AcademicScheduleProposal(false, "晚间交流", new DateOnly(2026, 11, 16), new TimeOnly(19, 0),
            null, null, new AcademicScheduleEvidence(community, "交流安排在周一晚上"), "尚需确认时间");
        var candidate = new AcademicCandidate("晚间交流", AcademicItemKind.Event, "交流安排在周一晚上")
            { ScheduleProposals = [suggestion] };
        var item = new AcademicItem("replay-event", candidate, AcademicItemStatus.Review,
            capturedBothRoles ? [official, community] : [official]);
        try
        {
            using (AcademicReplayDrawerSource.Open(directory, [item], [])) { }
            // The import now has the opposite role set. Only the original saved capture can confer access.
            var changed = item with { Sources = capturedBothRoles ? [official] : [official, community] };
            using var source = AcademicReplayDrawerSource.Open(directory, [changed], []);
            if (capturedBothRoles)
            {
                await source.ResolveScheduleProposalAsync(item.Id, suggestion.Id, accept: false);
                Assert.Contains(suggestion.Id, Assert.Single(source.GetSnapshot().Workflow!.Items).ReviewedScheduleProposalIds!.Value);
            }
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => source.ResolveScheduleProposalAsync(item.Id, suggestion.Id, accept: false));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ReplayUsesSavedFolderDecisionsAndProjectsVerifiedCalendarCardsAfterReopening()
    {
        var directory = Path.Combine(FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        var sent = new DateTimeOffset(2026, 11, 10, 4, 0, 0, TimeSpan.Zero);
        var source = new AcademicSource("activity-message", "10002", "校园活动", sent);
        var candidate = new AcademicCandidate("报名实验室开放日", AcademicItemKind.Task,
            "实验室开放日报名11月12日17:00截止。", Date: new(2026, 11, 12), Time: new(17, 0), DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("实验室开放日", new(new(2026, 11, 14), new(14, 30), new(16, 0), "工程实验中心", null,
                new(source, "开放日时间11月14日14:30至16:00，地点工程实验中心。")))
        };
        var relevant = new AcademicItem("registration", candidate, AcademicItemStatus.Review, [source]);
        var other = new AcademicItem("different-event", new("参观展馆", AcademicItemKind.Event, "11月13日参观展馆。"),
            AcademicItemStatus.Active, [source]);
        var asked = DateTimeOffset.UtcNow.AddMinutes(-1);
        var question = new AcademicClarificationQuestion("old-account-clarification", "个人角色", "实验室开放日", "实验室开放日",
            "请确认你是否担任本次开放日志愿者。", "志愿者需要提前到场。", source, "志愿者请提前到场。",
            AcademicClarificationStatus.Pending, null, asked, asked);
        IReadOnlyDictionary<string, string> reasons = new Dictionary<string, string> { [other.Id] = "限指定年级参加" };
        try
        {
            using (var review = AcademicReplayDrawerSource.Open(directory, [relevant, other], [question], reasons))
            {
                var initial = review.GetSnapshot();
                Assert.Equal("限指定年级参加", initial.UnrelatedReason(other));
                Assert.Empty(AcademicDrawer.PlacedCalendarItems(initial));
                var visibleQuestion = Assert.Single(AcademicDrawer.VisibleClarifications(initial));
                Assert.NotEqual(question.Id, visibleQuestion.Id);

                await review.SetParticipationAsync(relevant.Id, participate: false);
                Assert.Empty(AcademicDrawer.PlacedCalendarItems(review.GetSnapshot()));
                Assert.Equal(AcademicItemDisposition.Unrelated,
                    review.GetSnapshot().Workflow!.Items.Single(item => item.Id == relevant.Id).GetDisposition());
                await review.KeepItemAsync(relevant.Id);
                await review.SetParticipationAsync(relevant.Id, participate: true);
                var registered = review.GetSnapshot();
                Assert.Equal(relevant.Id, Assert.Single(AcademicDrawer.PlacedCalendarItems(registered)).Id);
                var session = Assert.Single(relevant.GetRegistrationSessions());
                await review.SetRegistrationSessionAsync(relevant.Id, session, selected: true);
                await review.AnswerClarificationAsync(visibleQuestion.Id, "我不担任本次开放日志愿者。");
                await review.SetItemDispositionAsync(other.Id, AcademicItemDisposition.Pending);
                Assert.Null(review.GetSnapshot().UnrelatedReason(other));
                await review.SetItemDispositionAsync(other.Id, AcademicItemDisposition.Held);
                await review.PlaceHeldItemAsync(other.Id, new(2026, 11, 13), new(10, 0));
            }

            using var reopened = AcademicReplayDrawerSource.Open(directory, [relevant, other], [question], reasons);
            var snapshot = reopened.GetSnapshot();
            var calendar = AcademicDrawer.PlacedCalendarItems(snapshot).ToArray();
            Assert.Equal(3, calendar.Length);
            Assert.Equal(new TimeOnly(17, 0), Assert.Single(calendar, item => item.Id == relevant.Id).Value.Time);
            Assert.Equal(new TimeOnly(14, 30), Assert.Single(calendar, item => item.RegistrationItemId == relevant.Id).Value.Time);
            Assert.Equal(new TimeOnly(10, 0), Assert.Single(calendar, item => item.Id == other.Id).Value.Time);
            var savedRegistration = Assert.Single(snapshot.Workflow!.Items, item => item.Id == relevant.Id);
            var savedSession = Assert.Single(savedRegistration.GetRegistrationSessions());
            Assert.True(savedRegistration.IsRegistrationSessionSelected(savedSession));
            await reopened.SetRegistrationSessionAsync(relevant.Id, savedSession, selected: false);
            Assert.DoesNotContain(AcademicDrawer.PlacedCalendarItems(reopened.GetSnapshot()), item => item.RegistrationItemId == relevant.Id);
            var answered = Assert.Single(AcademicDrawer.VisibleClarifications(snapshot));
            Assert.Equal(AcademicClarificationStatus.Answered, answered.Status);
            Assert.Equal("我不担任本次开放日志愿者。", answered.Answer);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ReplayArchiveRejectsLiveDatabaseDirectory() =>
        Assert.Throws<ArgumentException>(() => EncryptedMessageArchive.OpenAcademicReplay(
            Path.Combine(FixedRuntimeLayout.ProductionRoot, "Data", "Database")));
}
