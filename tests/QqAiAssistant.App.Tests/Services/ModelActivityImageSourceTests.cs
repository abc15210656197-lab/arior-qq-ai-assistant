using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ModelActivityImageSourceTests
{
    [Fact]
    public void LocalImageKeepsItsCountWithoutBorrowingTextGroupInLiveOrRecentCall()
    {
        using var local = Image('a');
        var request = new AiRequest(CodexCliAiClient.ModelId, "查看材料",
            [new(local.SourceEvidenceId, "用户附加图片"), QqText()]);
        var hub = new ModelActivityHub();
        using var call = BeginCall(hub, request, [local]);

        var active = Assert.Single(hub.GetSnapshot().ActiveCalls);
        var imageMaterial = FindImages(active);
        Assert.Equal(1, imageMaterial.Count);
        Assert.Empty(imageMaterial.ImageSourceGroups);
        var messages = Assert.Single(active.Materials, item => item.Kind == ModelMaterialKind.QqMessages);
        Assert.Equal("text-group", Assert.Single(messages.QqMessageGroups).GroupId);

        call.CompleteSucceeded(new("完成", AiCompletionStatus.Completed, "stop"));
        var recent = Assert.Single(hub.GetSnapshot().RecentCalls);
        Assert.Empty(FindImages(recent).ImageSourceGroups);
    }

    [Fact]
    public async Task SubmittedQqImageKeepsExactArchiveOriginAlongsideLocalAndUnsentImages()
    {
        using var local = Image('a');
        var generation = Guid.NewGuid();
        var sentAt = DateTimeOffset.UnixEpoch;
        HarnessImageMaterialDescriptor[] descriptors =
        [
            new(new string('b', 64), "photo-message", "图片来源", sentAt, 0),
            new(new string('c', 64), "other-photo-message", "另一张图片", sentAt, 1)
        ];
        var source = new HarnessImageMaterialSource(generation, descriptors, true, (item, _) =>
        {
            var image = Image(item.Id[0]);
            image.QqSource = new(item.Id[0] == 'b' ? "photo-group" : "other-group", "合成图片群", item.SourceMessageId);
            return Task.FromResult(image);
        });
        using var media = await CodexCliScopedMedia.PrepareAsync(generation, source, null, [local],
            [new(local.SourceEvidenceId, "本机图片")], CancellationToken.None);
        var submitted = media.Images.Where(image => image.Id[0] != 'c').ToArray();
        var request = new AiRequest(CodexCliAiClient.ModelId, "查看材料", [QqText(), ..media.Evidence]);
        var hub = new ModelActivityHub();
        using var call = BeginCall(hub, request, submitted);

        var material = FindImages(Assert.Single(hub.GetSnapshot().ActiveCalls));
        Assert.Equal(2, material.Count);
        var group = Assert.Single(material.ImageSourceGroups);
        Assert.Equal("photo-group", group.GroupId);
        Assert.Equal("photo-message", Assert.Single(group.MessageIds));
    }

    [Fact]
    public void AcademicImageUsesItsEvidenceAliasAndExplicitEmptySubmissionOverridesCandidates()
    {
        using var raw = Image('d');
        using var academic = raw.WithAcademicAlias("m1");
        var request = new AiRequest(CodexCliAiClient.ModelId, "提取图片",
            [new("m1", "图片原文") { QqMessageSources = [new("photo-group", "合成图片群", "photo-message")] }])
        {
            IsAcademicExtraction = true,
            AcademicImages = [academic]
        };
        var hub = new ModelActivityHub();
        using (BeginCall(hub, request, null))
        {
            var group = Assert.Single(FindImages(Assert.Single(hub.GetSnapshot().ActiveCalls)).ImageSourceGroups);
            Assert.Equal("photo-message", Assert.Single(group.MessageIds));
        }

        using var textOnly = BeginCall(hub, request, []);
        Assert.DoesNotContain(Assert.Single(hub.GetSnapshot().ActiveCalls).Materials,
            item => item.Kind == ModelMaterialKind.Images);
    }

    [Fact]
    public void LegacyUnresolvedOrAmbiguousEvidenceOffersNoGroupJump()
    {
        using var syntheticId = Image('e');
        using var ambiguous = Image('f');
        var metadata = new AiSourceMetadata("历史群名", "发送者", DateTimeOffset.UnixEpoch,
            [new("图片", null, "image", 0)]) { GroupId = "legacy-group" };
        var request = new AiRequest(CodexCliAiClient.ModelId, "查看旧资料",
            [
                new(syntheticId.SourceEvidenceId, "已丢失原消息 ID", Metadata: metadata),
                new(ambiguous.SourceEvidenceId, "这份摘要合并了多条消息")
                {
                    QqMessageSources = [new("g1", "群一", "m1"), new("g2", "群二", "m2")]
                }
            ]);
        var hub = new ModelActivityHub();
        using var call = BeginCall(hub, request, [syntheticId, ambiguous]);

        var material = FindImages(Assert.Single(hub.GetSnapshot().ActiveCalls));
        Assert.Equal(2, material.Count);
        Assert.Empty(material.ImageSourceGroups);
    }

    private static AiEvidence QqText() => new("text-message", "纯文字消息")
    {
        QqMessageSources = [new("text-group", "纯文字群", "text-message")]
    };

    private static HarnessImageAsset Image(char key)
    {
        var id = new string(key, 64);
        return new(id, $"attachment_{id}_1", "image/png", new byte[64], 100);
    }

    private static ModelActivityLease BeginCall(ModelActivityHub hub, AiRequest request,
        IReadOnlyList<HarnessImageAsset>? images) =>
        hub.BeginCall(TokenAuditProvider.CodexCli, request, request.ModelId, "medium", 10000, 1000, 500,
            images, false, true, default, out _);

    private static ModelActivityMaterial FindImages(ModelActivityCallSnapshot snapshot) =>
        Assert.Single(snapshot.Materials, item => item.Kind == ModelMaterialKind.Images);
}
