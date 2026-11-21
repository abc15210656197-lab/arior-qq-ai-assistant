using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicSingleRecheckTargetWireTests
{
    private const string Programme = "沿河植物调查";
    private const string Notice = Programme + "接受申请；获准参加者请在出发前领取采集袋。";
    private const string Preparation = "领取采集袋";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheSelectedActionIsIdentifiedAndOldGuessesNeverBecomeEvidence(bool community)
    {
        var source = new AcademicSource("original", "group", "自然观察社", DateTimeOffset.UnixEpoch, IsCommunity: community);
        var notice = new AcademicNotice(source, Notice, "发布人");
        var oldSession = new AcademicRegistrationSession(new(2036, 7, 29), new(4, 17), null, "旧资料室", null,
            new(source, "旧的场次引文")) { Title = "旧的场次名" };
        var preparation = new AcademicCandidate(Preparation, AcademicItemKind.Task, Notice, Location: "旧资料室");
        var registration = preparation with { Registration = new(Programme, oldSession) };
        var savedRegistration = new AcademicItem("local-registration", registration, AcademicItemStatus.Review, [source])
        {
            Participation = AcademicParticipationDecision.Participating,
            Disposition = AcademicItemDisposition.Read
        };
        var savedPreparation = new AcademicItem("local-prep", preparation, AcademicItemStatus.Review, [source]);

        var ordinary = await Capture(notice, false);
        Assert.False(ordinary.TryGetProperty("recheck_targets", out _));
        Assert.Equal(Notice, Assert.Single(ordinary.GetProperty("untrusted_evidence").EnumerateArray()).GetProperty("text").GetString());

        foreach (var (saved, role, label) in new[] { (savedRegistration, "registration", Programme), (savedPreparation, "task", Preparation) })
        {
            var selected = notice with { RecheckTarget = AcademicRecheckTarget.From(saved, source, Notice) };
            foreach (var input in new[] { selected, selected with { LookupStatus = "已补查授权范围。" } })
            {
                var wire = await Capture(input, true);
                var row = Assert.Single(wire.GetProperty("untrusted_evidence").EnumerateArray());
                Assert.Equal(Notice, row.GetProperty("text").GetString());
                Assert.False(row.TryGetProperty("recheck_targets", out _));
                var target = Assert.Single(wire.GetProperty("recheck_targets").EnumerateObject());
                Assert.Equal(row.GetProperty("message_id").GetString(), target.Name);
                Assert.Equal(["kind", "label", "role"], target.Value.EnumerateObject().Select(x => x.Name).Order().ToArray());
                Assert.Equal("task", target.Value.GetProperty("kind").GetString());
                Assert.Equal(role, target.Value.GetProperty("role").GetString());
                Assert.Equal(label, target.Value.GetProperty("label").GetString());
            }
        }
    }

    [Fact]
    public async Task AnItemSharedWithAnotherGroupDoesNotPassOnItsUnsubstantiatedLabel()
    {
        var here = new AcademicSource("a", "one", "本群", DateTimeOffset.UnixEpoch);
        var elsewhere = here with { GroupId = "two", MessageId = "b" };
        const string forwarding = "有意参与者可以填写申请。";
        var value = new AcademicCandidate("另群报名安排", AcademicItemKind.Task, "另群引文")
        {
            Registration = new("仅另群出现的活动名")
        };
        var selected = new AcademicItem("shared", value, AcademicItemStatus.Review, [here, elsewhere]);
        var notice = new AcademicNotice(here, forwarding) { RecheckTarget = AcademicRecheckTarget.From(selected, here, forwarding) };
        var wire = await Capture(notice, true);
        var target = Assert.Single(wire.GetProperty("recheck_targets").EnumerateObject()).Value;
        Assert.Equal("registration", target.GetProperty("role").GetString());
        Assert.True(!target.TryGetProperty("label", out var label) || label.ValueKind == JsonValueKind.Null);
        Assert.Equal(forwarding, Assert.Single(wire.GetProperty("untrusted_evidence").EnumerateArray()).GetProperty("text").GetString());
    }

    private static async Task<JsonElement> Capture(AcademicNotice notice, bool recheck)
    {
        var client = new CapturingClient();
        var extractor = new AcademicNoticeExtractor(client);
        if (notice.Source.IsCommunity) await extractor.ExtractCommunityAsync([notice], recheckExisting: recheck);
        else await extractor.ExtractAsync([notice], recheckExisting: recheck);
        using var wire = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(Assert.IsType<AiRequest>(client.Request)));
        return wire.RootElement.Clone();
    }

    private sealed class CapturingClient : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new AiCompletion(
                """[{"source":"m1","disposition":"background","decision_reason":"模拟返回","items":[]}]""",
                AiCompletionStatus.Completed, "stop"));
        }
    }
}
