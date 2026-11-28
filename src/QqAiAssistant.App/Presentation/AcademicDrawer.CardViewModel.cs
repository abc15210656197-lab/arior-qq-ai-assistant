using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal enum AcademicCardAttachmentKind
{
    Link,
    Image,
    Pdf,
    Word,
    Excel,
    PowerPoint,
    File
}

internal sealed class AcademicCardAttachment
{
    internal AcademicCardAttachment(
        AcademicCardAttachmentKind kind,
        string title,
        string subtitle,
        Uri? webUri = null,
        AcademicSource? source = null,
        string? toolTip = null,
        int? imagePosition = null)
    {
        Kind = kind;
        Title = title;
        Subtitle = subtitle;
        WebUri = webUri;
        Source = source;
        ImagePosition = imagePosition;
        ToolTip = toolTip ?? $"{title}\n{subtitle}";
    }

    public AcademicCardAttachmentKind Kind { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public Uri? WebUri { get; }
    public AcademicSource? Source { get; }
    internal int? ImagePosition { get; }
    public string ToolTip { get; }
    public bool OpensWeb => WebUri is not null;
    public bool IsImage => Kind == AcademicCardAttachmentKind.Image;

    public string BadgeText => Kind switch
    {
        AcademicCardAttachmentKind.Pdf => "PDF",
        AcademicCardAttachmentKind.Word => "DOC",
        AcademicCardAttachmentKind.Excel => "XLS",
        AcademicCardAttachmentKind.PowerPoint => "PPT",
        AcademicCardAttachmentKind.Link => "↗",
        AcademicCardAttachmentKind.Image => "图",
        _ => "文"
    };
}

internal sealed record AcademicCardContextPill(string Text, bool IsWarn = false, bool IsCancel = false);

internal sealed class AcademicCardAttachmentsModel : INotifyPropertyChanged
{
    private readonly HashSet<string> _seenKeys = new(StringComparer.OrdinalIgnoreCase);

    internal AcademicCardAttachmentsModel(AcademicSource? mediaSource, IEnumerable<AcademicCardAttachment> initial)
    {
        MediaSource = mediaSource;
        Items = new ObservableCollection<AcademicCardAttachment>();
        foreach (var item in initial)
            TryAdd(item);
        Items.CollectionChanged += OnCollectionChanged;
    }

    internal AcademicSource? MediaSource { get; }
    internal bool MediaRequested { get; set; }
    public ObservableCollection<AcademicCardAttachment> Items { get; }
    public bool HasItems => Items.Count > 0;
    public bool IsEmpty => Items.Count == 0;
    public IEnumerable<AcademicCardAttachment> ArchivedImages => Items.Where(item => item.ImagePosition.HasValue);
    public bool HasArchivedImages => ArchivedImages.Any();
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void MergeArchiveMedia(IReadOnlyList<AcademicEvidenceMediaItem> media)
    {
        if (media.Count == 0) return;
        var imageIndex = 0;
        var totalImages = media.Count(item => item.Kind == AcademicMediaKind.Image);
        foreach (var item in media)
        {
            if (item.Kind == AcademicMediaKind.Image)
            {
                imageIndex++;
                var title = totalImages > 1 ? $"QQ 原图 {imageIndex}" : "QQ 原图";
                var subtitle = "用默认图片查看器打开";
                TryAdd(new AcademicCardAttachment(
                    AcademicCardAttachmentKind.Image,
                    title,
                    subtitle,
                    source: item.Source,
                        toolTip: $"用系统默认图片查看器打开{title}",
                    imagePosition: item.Position),
                    dedupeKey: $"img:{item.Source.GroupId}:{item.Source.MessageId}:{item.Position}");
            }
            else
            {
                var name = string.IsNullOrWhiteSpace(item.FileName) ? "群文件" : item.FileName.Trim();
                var kind = ClassifyFile(name);
                var extLabel = kind switch
                {
                    AcademicCardAttachmentKind.Pdf => "PDF",
                    AcademicCardAttachmentKind.Word => "DOCX",
                    AcademicCardAttachmentKind.Excel => "XLSX",
                    AcademicCardAttachmentKind.PowerPoint => "PPTX",
                    _ => Path.GetExtension(name).TrimStart('.').ToUpperInvariant() is { Length: > 0 } ext ? ext : "文件"
                };
                var sizeText = FormatFileSize(item.SizeBytes);
                var subtitle = sizeText is null ? $"群文件 · {extLabel}" : $"{extLabel} · {sizeText}";
                TryAdd(new AcademicCardAttachment(
                    kind,
                    name,
                    subtitle,
                    source: item.Source,
                    toolTip: $"{name}\n{subtitle}（点击打开 QQ 原消息）"),
                    dedupeKey: $"file:{item.Source.GroupId}:{item.Source.MessageId}:{item.Position}:{name}");
            }
        }
    }

    private void TryAdd(AcademicCardAttachment item, string? dedupeKey = null)
    {
        var key = dedupeKey ?? (item.WebUri is { } uri ? $"url:{uri.AbsoluteUri}" : $"{item.Kind}:{item.Title}:{item.Subtitle}");
        if (_seenKeys.Add(key))
            Items.Add(item);
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        PropertyChanged?.Invoke(this, new(nameof(HasItems)));
        PropertyChanged?.Invoke(this, new(nameof(IsEmpty)));
        PropertyChanged?.Invoke(this, new(nameof(ArchivedImages)));
        PropertyChanged?.Invoke(this, new(nameof(HasArchivedImages)));
    }

    private static AcademicCardAttachmentKind ClassifyFile(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".pdf" => AcademicCardAttachmentKind.Pdf,
            ".doc" or ".docx" => AcademicCardAttachmentKind.Word,
            ".xls" or ".xlsx" or ".csv" => AcademicCardAttachmentKind.Excel,
            ".ppt" or ".pptx" => AcademicCardAttachmentKind.PowerPoint,
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" => AcademicCardAttachmentKind.Image,
            _ => AcademicCardAttachmentKind.File
        };

    private static string? FormatFileSize(long? bytes)
    {
        if (bytes is not > 0) return null;
        var value = bytes.Value;
        if (value < 1024) return $"{value} B";
        if (value < 1024 * 1024) return $"{value / 1024.0:0.#} KB";
        return $"{value / (1024.0 * 1024.0):0.#} MB";
    }
}

internal partial class AcademicDrawer
{
    private readonly Dictionary<(string Group, string Message), Task<IReadOnlyList<AcademicEvidenceMediaItem>>> _evidenceAttachments = [];

    private async void CardSurface_OnLoadedOrContextChanged(object sender, EventArgs args)
    {
        if (_detached || sender is not FrameworkElement { DataContext: var context }) return;
        var model = context switch
        {
            AcademicDrawerRow row => row.CardAttachments,
            ProposalRow proposal => proposal.CardAttachments,
            _ => null
        };
        if (model is null || model.MediaRequested || model.MediaSource is not { } source) return;
        model.MediaRequested = true;
        IReadOnlyList<AcademicEvidenceMediaItem> media;
        try
        {
            media = await ReadEvidenceAttachmentsCachedAsync(source);
        }
        catch (Exception)
        {
            model.MediaRequested = false;
            return;
        }
        if (_detached || media.Count == 0) return;
        model.MergeArchiveMedia(media);
        if (media.Any(item => item.Kind == AcademicMediaKind.Image && item.ImageOnlyMessage))
        {
            var pictures = context is AcademicDrawerRow row ? row.Pictures : (context as ProposalRow)?.Pictures;
            pictures?.MarkImageOnlyAttachment();
        }
    }

    private void CardSurface_OnLoaded(object sender, RoutedEventArgs args) => CardSurface_OnLoadedOrContextChanged(sender, args);
    private void CardSurface_OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args) => CardSurface_OnLoadedOrContextChanged(sender, EventArgs.Empty);

    private async Task<IReadOnlyList<AcademicEvidenceMediaItem>> ReadEvidenceAttachmentsCachedAsync(AcademicSource source)
    {
        var key = (source.GroupId, source.MessageId);
        if (!_evidenceAttachments.TryGetValue(key, out var read))
        {
            if (_evidenceAttachments.Count >= 160) _evidenceAttachments.Clear();
            read = _evidenceAttachments[key] = Task.Run(() => _source.ReadEvidenceAttachmentsAsync(source));
        }
        try { return await read; }
        catch (Exception)
        {
            if (_evidenceAttachments.TryGetValue(key, out var held) && ReferenceEquals(held, read))
                _evidenceAttachments.Remove(key);
            throw;
        }
    }

    private async void CardAttachment_OnClick(object sender, RoutedEventArgs args)
    {
        if (args is not AcademicAttachmentClickEventArgs { Attachment: { } attachment }) return;
        args.Handled = true;

        if (attachment.WebUri is { } webUri)
        {
            LinkDisplayFormatter.OpenSafeWebUri(webUri);
            return;
        }

        if (attachment.Source is { } imageSource && attachment.ImagePosition is int position)
        {
            SetActionError(null);
            var notice = await OpenArchivedImageAsync(imageSource, position);
            if (!_detached) SetActionError(notice);
            return;
        }

        if (attachment.Source is { } source)
            await RunAsync(() => _source.OpenEvidenceAsync(source), "暂时无法打开原消息，请重试。");
    }

    internal async Task<string?> OpenArchivedImageAsync(AcademicSource source, int position,
        CancellationToken cancellationToken = default)
    {
        if (_detached || cancellationToken.IsCancellationRequested) return null;
        try
        {
            return await Task.Run(() => _source.OpenEvidenceImageAsync(source, position, cancellationToken), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception) { return AcademicOriginalImage.Unavailable; }
    }

    internal static string FormatCompactCardDay(DateOnly date)
    {
        var nowYear = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow).Today.Year;
        var dayPart = date.Year == nowYear
            ? date.ToString("MM-dd", CultureInfo.InvariantCulture)
            : date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return dayPart + " " + BeijingTime.Weekday(date.DayOfWeek);
    }

    private static IReadOnlyList<AcademicCardAttachment> CollectStaticAttachments(
        string? primaryQuote,
        string? secondaryQuote,
        IEnumerable<AcademicLinkedScheduleMaterial?> linkedMaterials)
    {
        var list = new List<AcademicCardAttachment>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var material in linkedMaterials)
        {
            if (material is null || !AnswerLinkPolicy.TryGetWebUri(material.Url, out var uri) || uri is null) continue;
            if (!seen.Add(uri.AbsoluteUri)) continue;
            var title = LinkDisplayFormatter.FormatCardTitle(material.Title, uri, maxLength: 24);
            var host = LinkDisplayFormatter.ShortHost(uri);
            var subtitle = (material.IsImage ? "活动海报" : host) + (material.IsImage && host.Length > 0 ? $" · {host}" : " ↗");
            list.Add(new AcademicCardAttachment(
                material.IsImage ? AcademicCardAttachmentKind.Image : AcademicCardAttachmentKind.Link,
                title,
                subtitle,
                webUri: uri,
                toolTip: $"{title}\n{uri.AbsoluteUri}"));
        }

        foreach (var rawText in new[] { primaryQuote, secondaryQuote })
        {
            if (string.IsNullOrWhiteSpace(rawText)) continue;
            foreach (var link in LinkDisplayFormatter.ExtractCompactLinks(rawText, maxLinks: 8))
            {
                if (!seen.Add(link.Uri.AbsoluteUri)) continue;
                list.Add(new AcademicCardAttachment(
                    AcademicCardAttachmentKind.Link,
                    link.Title,
                    link.Host + " ↗",
                    webUri: link.Uri,
                    toolTip: $"{link.Title}\n{link.Uri.AbsoluteUri}"));
            }
        }

        return list;
    }

    internal sealed partial class AcademicDrawerRow
    {
        private bool? _isDetailsExpanded;
        private AcademicCardAttachmentsModel? _cardAttachments;

        public bool IsDetailsExpanded
        {
            get => _isDetailsExpanded ?? OpenDetails;
            set
            {
                if (IsDetailsExpanded == value) return;
                _isDetailsExpanded = value;
                PropertyChanged?.Invoke(this, new(nameof(IsDetailsExpanded)));
            }
        }

        public IReadOnlyList<ProposalRow> AttachedProposals { get; private set; } = [];
        public bool HasAttachedProposals => AttachedProposals.Count > 0;

        internal void SetAttachedProposals(IReadOnlyList<ProposalRow> proposals)
        {
            AttachedProposals = proposals.Count == 0 ? [] : proposals.ToArray();
            PropertyChanged?.Invoke(this, new(nameof(AttachedProposals)));
            PropertyChanged?.Invoke(this, new(nameof(HasAttachedProposals)));
            PropertyChanged?.Invoke(this, new(nameof(ShowsRegistrationSummary)));
        }

        public AcademicCardTone CardTone
        {
            get
            {
                if (Folder is AcademicItemDisposition.Read or AcademicItemDisposition.Unrelated)
                    return AcademicCardTone.Archive;
                if (HasOfficialSource || Item.IsManual)
                    return AcademicCardTone.Official;
                if (HasCommunitySource)
                    return AcademicCardTone.Community;
                return AcademicCardTone.Neutral;
            }
        }

        public bool IsDarkCardHeader => false;
        public string CardToneKey => CardTone.ToString();

        public string CardEventDateLabel
        {
            get
            {
                // Once registration has closed, the date that matters next is the activity's.
                if (Status.LeadDate is { } lead) return lead;
                if (Item.Value.DateOptions is { IsDefaultOrEmpty: false } options)
                    return FormatDateOptions(options);
                if (Item.Value.Date is { } date)
                    return FormatCompactCardDay(date);
                return TimeLabel;
            }
        }

        public string CardEventSubLabel
        {
            get
            {
                if (Status.LeadTime is { } leadTime) return leadTime;
                var hasDate = Item.Value.Date is not null || Item.Value.DateOptions is { IsDefaultOrEmpty: false };
                var baseTime = hasDate ? ScheduleTimeLabel(Item.Value) : (CanPlaceInWeek ? "可排入周历" : "");
                var suffix = Item.Status == AcademicItemStatus.Cancelled || Item.Value.Change == AcademicChange.Cancel
                    ? "取消"
                    : Item.Value.Change == AcademicChange.Update
                        ? Item.Status == AcademicItemStatus.Review ? "更新待核对" : "已改期"
                        : null;
                if (string.IsNullOrWhiteSpace(baseTime)) return suffix ?? "";
                return suffix is null ? baseTime : $"{baseTime} · {suffix}";
            }
        }

        public bool HasCardEventSubLabel => !string.IsNullOrWhiteSpace(CardEventSubLabel);

        public string CardMessageTimeLabel
        {
            get
            {
                if (PublicationSource(Item) is { } source && source.SentAtUtc != default)
                    return BeijingTime.Of(source.SentAtUtc).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
                if (Item.Timetable is not null) return "教务课表";
                if (Item.IsManual) return "手动添加";
                return "";
            }
        }

        public string CardKindLabel
        {
            get
            {
                if (Item.Status == AcademicItemStatus.Cancelled || Item.Value.Change == AcademicChange.Cancel)
                    return "已取消";
                if (Folder == AcademicItemDisposition.Unrelated)
                    return "与我无关";
                if (Folder == AcademicItemDisposition.Read)
                    return IsCompleted ? "已读 · 已完成" : "已读";
                if (Item.Timetable is not null)
                    return "课程";

                var kind = Item.Value.Kind switch
                {
                    AcademicItemKind.Task => "待办",
                    AcademicItemKind.Notice => "通知",
                    _ => "日程"
                };
                if (Item.Participation == AcademicParticipationDecision.Participating)
                    return IsTask ? "待办 · 已报名" : "日程 · 已参加";
                if (Item.Participation == AcademicParticipationDecision.Declined)
                    return $"{kind} · 不参加";
                if (AsksParticipation)
                    return $"{kind} · 报名";
                if (Item.Value.Change == AcademicChange.Update)
                    return Item.Status == AcademicItemStatus.Review ? kind : $"{kind} · 改期";
                if (IsCompleted)
                    return $"{kind} · 已完成";
                return kind;
            }
        }

        public string CardKindVariant
        {
            get
            {
                if (Item.Status == AcademicItemStatus.Cancelled || Item.Value.Change == AcademicChange.Cancel)
                    return "Cancel";
                if (Folder is AcademicItemDisposition.Read or AcademicItemDisposition.Unrelated ||
                    Item.Participation == AcademicParticipationDecision.Declined)
                    return "Muted";
                if (Item.Timetable is not null)
                    return "Course";
                return Item.Value.Kind switch
                {
                    AcademicItemKind.Task => "Task",
                    AcademicItemKind.Notice => "Notice",
                    _ => "Event"
                };
            }
        }

        public string CardSourceShort
        {
            get
            {
                var location = string.IsNullOrWhiteSpace(Item.Value.Location) ? null : Item.Value.Location.Trim();
                var primaryGroup = PublicationSource(Item)?.GroupName?.Trim();
                if (string.IsNullOrWhiteSpace(primaryGroup))
                    primaryGroup = Item.Timetable is not null ? "南大教务课表" : Item.IsManual ? "手动添加" : null;
                var communitySuffix = HasCommunitySource && !HasOfficialSource ? "（未获官方确认）" : "";
                var parts = new List<string>(2);
                if (!string.IsNullOrWhiteSpace(location)) parts.Add(location);
                if (!string.IsNullOrWhiteSpace(primaryGroup)) parts.Add(primaryGroup + communitySuffix);
                return string.Join(" · ", parts);
            }
        }

        public bool HasCardSourceShort => !string.IsNullOrWhiteSpace(CardSourceShort);
        public string CardExpandLabel => Item.Timetable is not null ? "课程详情" : "依据";

        public AcademicCardAttachmentsModel CardAttachments
        {
            get
            {
                if (_cardAttachments is not null) return _cardAttachments;
                var linked = new List<AcademicLinkedScheduleMaterial?>();
                if (Item.Value.ScheduleEvidence?.LinkedMaterial is { } schedMat) linked.Add(schedMat);
                if (Item.Value.LocationEvidence?.LinkedMaterial is { } locMat) linked.Add(locMat);
                if (Item.Value.Registration is { } reg)
                {
                    foreach (var session in reg.GetSessions())
                    {
                        if (session.Evidence.LinkedMaterial is { } sessionMat) linked.Add(sessionMat);
                        if (session.LocationEvidence?.LinkedMaterial is { } sLocMat) linked.Add(sLocMat);
                    }
                }
                var initial = CollectStaticAttachments(Item.Value.Evidence, Item.Value.ScheduleEvidence?.Quote, linked);
                var primarySource = Item.Sources.OrderBy(source => source.IsCommunity).FirstOrDefault();
                _cardAttachments = new AcademicCardAttachmentsModel(primarySource, initial);
                return _cardAttachments;
            }
        }

        public IReadOnlyList<AcademicCardContextPill> CardContextPills
        {
            get
            {
                var pills = new List<AcademicCardContextPill>();
                if (Item.Status == AcademicItemStatus.Cancelled || Item.Value.Change == AcademicChange.Cancel)
                    pills.Add(new("取消安排", IsCancel: true));
                if (!string.IsNullOrWhiteSpace(Item.Value.Location))
                    pills.Add(new("地点 · " + Item.Value.Location.Trim()));
                if (!string.IsNullOrWhiteSpace(SubjectLabel))
                    pills.Add(new(SubjectLabel));
                if (!string.IsNullOrWhiteSpace(Item.Value.Audience))
                    pills.Add(new("面向 · " + Item.Value.Audience.Trim()));
                if (HasCommunitySource && !HasOfficialSource)
                    pills.Add(new("未获官方确认", IsWarn: true));
                else if (HasCommunitySource && HasOfficialSource)
                    pills.Add(new("有官方通知印证"));
                if (pills.Count == 0)
                    pills.Add(new(Item.Timetable is not null ? "南大教务课表" : "纯文字通知"));
                return pills;
            }
        }
    }

    internal sealed partial class ProposalRow
    {
        private bool _isDetailsExpanded;
        private AcademicCardAttachmentsModel? _cardAttachments;

        public bool IsDetailsExpanded
        {
            get => _isDetailsExpanded;
            set
            {
                if (_isDetailsExpanded == value) return;
                _isDetailsExpanded = value;
                PropertyChanged?.Invoke(this, new(nameof(IsDetailsExpanded)));
            }
        }

        public AcademicCardTone CardTone => Proposal.Evidence.Source.IsCommunity
            ? AcademicCardTone.Community
            : AcademicCardTone.Official;

        public bool IsDarkCardHeader => false;
        public string CardToneKey => CardTone.ToString();

        public string CardEventDateLabel => Proposal.Date is { } day
            ? FormatCompactCardDay(day)
            : "日期待核实";

        public string CardEventSubLabel => TimeLabel;

        public string CardMessageTimeLabel => Proposal.Evidence.Source.SentAtUtc != default
            ? BeijingTime.Of(Proposal.Evidence.Source.SentAtUtc).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
            : "";

        public string CardKindLabel => groupedHeading is not null
            ? (Proposal.IsRegistrationSession ? "建议 · 场次" : Proposal.DateRole == AcademicDateRole.Deadline ? "建议 · 截止" : "模型建议")
            : "模型建议";

        public string QuotedReferenceBadge => Proposal.IsRegistrationSession ? "关联活动场次 · 待核实" : "关联安排 · 待核实";

        public string QuotedScheduleLine => string.Join(" · ", new[]
        {
            CardEventDateLabel,
            CardEventSubLabel,
            Location?.Trim()
        }.Where(part => !string.IsNullOrWhiteSpace(part)));

        public string CardSourceShort
        {
            get
            {
                var parts = new List<string>(2);
                if (!string.IsNullOrWhiteSpace(Location)) parts.Add(Location.Trim());
                if (!string.IsNullOrWhiteSpace(Proposal.Evidence.Source.GroupName)) parts.Add(Proposal.Evidence.Source.GroupName.Trim());
                return string.Join(" · ", parts);
            }
        }

        public AcademicCardAttachmentsModel CardAttachments => _cardAttachments ??= new AcademicCardAttachmentsModel(
            Proposal.Evidence.Source,
            CollectStaticAttachments(EvidenceText, null, [Proposal.Evidence.LinkedMaterial]));
    }

    internal sealed partial class ProposalGroupRow
    {
        public AcademicCardTone CardTone => Rows.Any(row => !row.Proposal.Evidence.Source.IsCommunity)
            ? AcademicCardTone.Official
            : AcademicCardTone.Community;

        public bool IsDarkCardHeader => false;
        public string CardToneKey => CardTone.ToString();

        public string GroupCountLabel => $"模型建议合卡 · {Rows.Length} 项";

        public string CardMessageTimeLabel
        {
            get
            {
                var latest = Rows.Select(row => row.Proposal.Evidence.Source.SentAtUtc)
                    .Where(time => time != default)
                    .DefaultIfEmpty(default)
                    .Max();
                return latest != default
                    ? BeijingTime.Of(latest).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                    : "";
            }
        }
    }

    internal sealed partial class ClarificationRow
    {
        public AcademicCardTone CardTone => IsProcessed
            ? AcademicCardTone.Archive
            : Source.IsCommunity ? AcademicCardTone.Community : AcademicCardTone.Official;

        public bool IsDarkCardHeader => false;
        public string CardToneKey => CardTone.ToString();

        public string CardLeftTitle => IsProcessed ? StatusLabel : "待你补充";
        public string CardLeftSub => IsProcessed ? "补充记录" : "用于过滤群内通知";
        public string CardKindLabel => IsProcessed ? StatusLabel : "补充确认";
        public string CardMessageTimeLabel => Source.SentAtUtc != default
            ? BeijingTime.Of(Source.SentAtUtc).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
            : "";
    }
}
