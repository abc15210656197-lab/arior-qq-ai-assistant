using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Reads URLs present in an authorized notice using the public-only HTTP transport. The extracted
/// poster text remains evidence linked to the notice, distinct from the archived QQ message.</summary>
internal sealed class AcademicNoticeMaterialReader(PublicWebService web, Func<byte[], CancellationToken, Task<string?>> readImageText,
    TimeProvider? timeProvider = null, Func<AttachmentAiReadingOptions>? readAttachmentOptions = null)
{
    private const int MaximumCharactersPerMaterial = 24_000;
    private const int MaximumConcurrentPageReads = 6;
    private const int MaximumCachedEntries = 128;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ImageTimeout = TimeSpan.FromSeconds(22);
    private static readonly TimeSpan LinkedFollowUpWindow = TimeSpan.FromMinutes(2);
    private static readonly Regex TextLink = new("""https?://[^\s<>"'，。！？；、【】《》（）“”‘’]+""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex MaterialReference = new(
        @"(?:参见|参阅|参考|详见|见|附上|附在|请看|可看)(?:\s|下方|后续|下面|上面|上方|相关|以下|上述|这[条篇张个]){0,6}(?:公众号|推送|推文|网页|文章|链接|海报|图片)" +
        @"|(?:网页|文章|链接|海报|图片|推送|推文)(?:见|如下|随后|另发|附后)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex LinkOnlyLabel = new(
        @"^(?:详情|活动详情|通知详情|通知|原文|官方)?(?:请见|请看|见|详见)?(?:公众号)?(?:推送|推文|网页|文章|链接|海报|图片|如下)?[\s：:，,。；;()（）]*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex OcrSpacing = new(
        @"(?<=[\p{IsCJKUnifiedIdeographs}０-９0-9]) +(?=[\p{IsCJKUnifiedIdeographs}０-９0-9])|(?<=[0-9]) +(?=[:：–—~-])|(?<=[:：–—~-]) +(?=[0-9])",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private readonly SemaphoreSlim _imageSlots = new(4);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly RecentReads<PublicWebArticle> _articles = new(timeProvider ?? TimeProvider.System);
    private readonly RecentReads<ImageText> _images = new(timeProvider ?? TimeProvider.System);

    internal static AcademicNoticeMaterialReader Create(Func<AttachmentAiReadingOptions>? readAttachmentOptions = null) =>
        new(PublicWebService.Shared, new WindowsAttachmentOcr().ReadImageLinesAsync, readAttachmentOptions: readAttachmentOptions);

    internal static IReadOnlyList<string> ArchivedUrls(CanonicalMessage? message) => message is null ? [] :
        message.Elements.Where(element => element.Kind == MessageElementKind.Link)
            .Select(element => element.Attributes.GetValueOrDefault("url"))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    internal static bool ContainsPublicUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (Match match in TextLink.Matches(text))
            if (PublicWebService.TryNormalizeUrl(match.Value.TrimEnd('.', ',', ';', '!', ')', ']', '}'), out _)) return true;
        return false;
    }

    internal static bool RefersToSeparateMaterial(string text) => MaterialReference.IsMatch(text);

    internal static bool IsOnlyMaterial(CanonicalMessage message)
    {
        var elements = message.Elements;
        if (elements.Any(element => element.Kind is not (MessageElementKind.Text or MessageElementKind.Link or
                MessageElementKind.Mention or MessageElementKind.ReplyReference) && !IsUnparsedShare(element))) return false;
        var text = string.Concat(elements.Where(element => element.Kind == MessageElementKind.Text).Select(element => element.Text));
        if (elements.All(element => element.Kind != MessageElementKind.Link && !IsUnparsedShare(element)) && !TextLink.IsMatch(text)) return false;
        return LinkOnlyLabel.IsMatch(TextLink.Replace(text, "").Trim());

        static bool IsUnparsedShare(MessageElement element) => element.Kind == MessageElementKind.Unknown &&
            element.Text == "[未解析消息段]" && element.Attributes.GetValueOrDefault("segment_type") is "json" or "xml";
    }

    internal static IEnumerable<AcademicNotice> RelatedSources(AcademicNotice notice, IEnumerable<AcademicNotice> available,
        bool includeUnresolvedCarriers = false)
    {
        var sameGroup = available.Where(row => row.Source.MessageId != notice.Source.MessageId &&
            row.Source.GroupId == notice.Source.GroupId).DistinctBy(row => row.Source.MessageId, StringComparer.Ordinal).ToArray();
        foreach (var source in sameGroup.Where(row => row.IsExplicitReplyContext ||
            notice.ArchiveReplyIds.Contains(row.Source.MessageId, StringComparer.Ordinal) ||
            row.ArchiveReplyIds.Contains(notice.Source.MessageId, StringComparer.Ordinal)))
            if (HasMaterial(source)) yield return source;

        if (notice.Source.PublisherKey is not { Length: > 0 } publisher || !RefersToSeparateMaterial(notice.Text)) yield break;
        // A follow-up run can contain more than one share (for example a poster and a form).
        // A new substantive post by the same publisher ends that run even if it has a URL.
        foreach (var source in sameGroup.Where(row => row.Source.PublisherKey == publisher &&
                row.Source.SentAtUtc > notice.Source.SentAtUtc &&
                row.Source.SentAtUtc - notice.Source.SentAtUtc <= LinkedFollowUpWindow)
            .OrderBy(row => row.Source.SentAtUtc).ThenBy(row => row.Source.MessageId, StringComparer.Ordinal))
        {
            if (!source.IsMaterialOnlyMessage) yield break;
            if (HasMaterial(source)) yield return source;
        }

        bool HasMaterial(AcademicNotice row) => includeUnresolvedCarriers && row.IsMaterialOnlyMessage || URLs(row).Any();
    }

    internal async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>> ReadBatchAsync(
        IEnumerable<AcademicNotice> notices, CancellationToken token, IReadOnlyList<AcademicNotice>? transcript = null)
    {
        var attachmentOptions = readAttachmentOptions?.Invoke() ?? new AttachmentAiReadingOptions();
        var links = notices.Select(notice => (Notice: notice, Links: MaterialLinks(notice, transcript)
                .Where(link => attachmentOptions.ReadGif || !AttachmentReadBudget.IsGif(new Uri(link.Url).AbsolutePath)).ToArray()))
            .Where(row => row.Links.Length != 0).ToArray();
        if (links.Length == 0) return new Dictionary<string, IReadOnlyList<AcademicNotice>>();
        var pages = new ConcurrentDictionary<string, IReadOnlyList<Material>>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(links.SelectMany(row => row.Links).Select(link => link.Url)
            .Distinct(StringComparer.Ordinal), new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = MaximumConcurrentPageReads },
            async (url, ct) => pages[url] = await ReadPageAsync(url, attachmentOptions, ct).ConfigureAwait(false)).ConfigureAwait(false);
        return links.ToDictionary(row => row.Notice.Source.MessageId,
            row => (IReadOnlyList<AcademicNotice>)row.Links.SelectMany(link =>
                (pages.TryGetValue(link.Url, out var material)
                    ? material : [Unread(link.Url, new Uri(link.Url).IdnHost, image: false, "本批未能读取这个网页。")])
                .Select(value => new AcademicNotice(link.Source, value.Text)
                {
                    LinkedMaterial = value.Source,
                    LinkedMaterialAnchorId = row.Notice.Source.MessageId,
                    LinkedMaterialUnread = value.Unread
                })).ToArray(), StringComparer.Ordinal);
    }

    private static (AcademicSource Source, string Url)[] MaterialLinks(AcademicNotice notice,
        IReadOnlyList<AcademicNotice>? transcript)
    {
        // The rule group's 网页链接 option: when off, no page of this notice is requested at all.
        if (!notice.ReadsWebLinks) return [];
        var context = (notice.Context ?? []).Where(row => (!row.IsBackgroundOnlyContext || IsBoundReplyWebSource(notice, row)) &&
            row.Source.GroupId == notice.Source.GroupId && row.LinkedMaterialAnchorId == notice.Source.MessageId);
        if (transcript is not null) context = context.Concat(RelatedSources(notice, transcript));
        return context.Prepend(notice).SelectMany(source => URLs(source).Select(url => (source.Source, Url: url)))
            .DistinctBy(link => link.Url, StringComparer.Ordinal).ToArray();
    }

    internal static bool IsBoundReplyWebSource(AcademicNotice notice, AcademicNotice row)
    {
        if (row.Source.GroupId != notice.Source.GroupId || row.Source.SentAtUtc > notice.Source.SentAtUtc ||
            row.LinkedMaterialAnchorId != notice.Source.MessageId) return false;
        if (row.IsExplicitReplyContext && !row.IsBackgroundOnlyContext) return true;
        return row.IsReplyAncestorContext && (notice.Context ?? []).Any(parent =>
            parent.IsExplicitReplyContext && !parent.IsBackgroundOnlyContext && parent.Source.GroupId == row.Source.GroupId &&
            parent.Source.SentAtUtc >= row.Source.SentAtUtc && parent.Source.SentAtUtc <= notice.Source.SentAtUtc &&
            parent.ArchiveReplyIds.Contains(row.Source.MessageId, StringComparer.Ordinal));
    }

    private static string[] URLs(AcademicNotice notice) =>
        notice.LinkedUrls.Concat(TextLink.Matches(notice.Text).Select(match => match.Value.TrimEnd('.', ',', ';', '!', ')', ']', '}')))
            .Select(value => PublicWebService.TryNormalizeUrl(value, out var uri) ? uri.AbsoluteUri : null)
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    private async Task<IReadOnlyList<Material>> ReadPageAsync(string url, AttachmentAiReadingOptions options, CancellationToken token)
    {
        PublicWebArticle page;
        try
        {
            page = await _articles.ReadAsync(url, web.ReadNoticeArticleAsync,
                static article => !string.IsNullOrWhiteSpace(article.Text), token).ConfigureAwait(false);
        }
        catch (PublicWebException error)
        {
            return [Unread(url, new Uri(url).IdnHost, image: false,
                error.Code == "web_verification_required" ? error.Message : "网页未能读取。")];
        }
        var results = new List<Material>();
        if (!string.IsNullOrWhiteSpace(page.Text)) results.Add(new(new(page.Url, Label(page.Title), false), Bound(page.Text), false));
        else if (page.ImageUrls.Count == 0) results.Add(Unread(page.Url, page.Title, image: false, "网页没有可读的正文或图片。"));

        var imageUrls = page.ImageUrls.Where(image => options.ReadGif || !AttachmentReadBudget.IsGif(image.AbsolutePath)).ToArray();
        var imageResults = (await Task.WhenAll(imageUrls.Take(PublicWebText.MaximumNoticeImages)
            .Select(image => ReadImageAsync(image, page.Title, options, token))).ConfigureAwait(false)).OfType<Material>().ToArray();
        token.ThrowIfCancellationRequested();
        // A poster-only page can be reused once at least one image has yielded evidence.
        // Its failed images are still retried independently on the next read.
        if (string.IsNullOrWhiteSpace(page.Text) && imageResults.Any(image => !image.Unread)) _articles.Remember(url, page);
        results.AddRange(imageResults);
        if (imageUrls.Length > PublicWebText.MaximumNoticeImages)
            results.Add(Unread(page.Url, page.Title, image: true, "网页还有未读取的图片。"));
        return results;
    }

    private async Task<Material?> ReadImageAsync(Uri image, string title, AttachmentAiReadingOptions options, CancellationToken token)
    {
        try
        {
            // Linked web images reach both consumers as text only. Even a page with a body can put its only
            // schedule in a poster, so a cache miss still requires poster OCR to provide quotable evidence.
            // Cache text by normalized image URL and apply the current article's title on each read.
            var key = $"{options.ReadGif}:{image.AbsoluteUri}";
            var recognized = await _images.ReadAsync(key, ReadImageTextAsync,
                static result => result.Ignored || result.Text.Length > 0, token).ConfigureAwait(false);
            if (recognized.Ignored) return null;
            var budget = new AttachmentReadBudget(options.FileTokenLimit);
            var text = budget.TakeText(recognized.Text, token);
            return text.Length == 0
                ? Unread(recognized.Url, title, image: true, "未能从这张图片识别文字。")
                : new(new(recognized.Url, Label(title), true), text, false);
        }
        catch (Exception error) when (error is PublicWebException ||
            error is OperationCanceledException && !token.IsCancellationRequested)
        {
            return Unread(image.AbsoluteUri, title, image: true, "网页图片未能读取。");
        }

        async Task<ImageText> ReadImageTextAsync(string _, CancellationToken requestToken)
        {
            await _imageSlots.WaitAsync(requestToken).ConfigureAwait(false);
            try
            {
                using var timeout = new CancellationTokenSource(ImageTimeout, _clock);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestToken, timeout.Token);
                var (url, bytes) = await web.ReadNoticeImageAsync(image, deadline.Token).ConfigureAwait(false);
                if (!options.ReadGif && (AttachmentReadBudget.IsGif(url.AbsolutePath) ||
                    bytes.AsSpan().StartsWith("GIF87a"u8) || bytes.AsSpan().StartsWith("GIF89a"u8)))
                    return new(url.AbsoluteUri, "", Ignored: true);
                var text = await readImageText(bytes, deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                return new(url.AbsoluteUri, string.IsNullOrWhiteSpace(text) ? "" : Bound(OcrSpacing.Replace(text, "")));
            }
            finally { _imageSlots.Release(); }
        }
    }

    private static Material Unread(string url, string title, bool image, string status) =>
        new(new(url, Label(title), image), status, true);

    private static string Label(string title) => AcademicExtractionWire.CleanName(title, 240) ?? "通知附带资料";

    private static string Bound(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length <= MaximumCharactersPerMaterial) return trimmed;
        var cut = char.IsHighSurrogate(trimmed[MaximumCharactersPerMaterial - 1])
            ? MaximumCharactersPerMaterial - 1 : MaximumCharactersPerMaterial;
        return trimmed[..cut].TrimEnd();
    }

    private sealed record Material(AcademicLinkedScheduleMaterial Source, string Text, bool Unread);
    private sealed record ImageText(string Url, string Text, bool Ignored = false);

    private sealed class RecentReads<T>(TimeProvider clock) where T : class
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, (T Value, DateTimeOffset ExpiresAt)> _entries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TaskCompletionSource> _loading = new(StringComparer.Ordinal);

        public async Task<T> ReadAsync(string url, Func<string, CancellationToken, Task<T>> read,
            Predicate<T> cacheable, CancellationToken token)
        {
            TaskCompletionSource pending;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (_entries.TryGetValue(url, out var entry) && entry.ExpiresAt > clock.GetUtcNow()) return entry.Value;
                    if (!_loading.TryGetValue(url, out pending!))
                    {
                        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        _loading.Add(url, pending);
                        break;
                    }
                }
                // The owner uses its own request token. Other readers can retry if it fails or is canceled.
                await pending.Task.WaitAsync(token).ConfigureAwait(false);
            }

            try
            {
                var result = await read(url, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (cacheable(result)) Remember(url, result);
                return result;
            }
            finally
            {
                lock (_gate) _loading.Remove(url);
                pending.SetResult();
            }
        }

        public void Remember(string url, T result)
        {
            lock (_gate)
            {
                var now = clock.GetUtcNow();
                if (_entries.TryGetValue(url, out var current) && current.ExpiresAt > now) return;
                if (_entries.Count >= MaximumCachedEntries && !_entries.ContainsKey(url))
                    _entries.Remove(_entries.MinBy(entry => entry.Value.ExpiresAt).Key);
                _entries[url] = (result, now + CacheLifetime);
            }
        }
    }
}
