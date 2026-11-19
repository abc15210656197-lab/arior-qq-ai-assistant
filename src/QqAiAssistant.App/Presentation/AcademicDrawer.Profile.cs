using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private readonly ObservableCollection<ProfileCourseRow> _profileCourses = [];
    private readonly ObservableCollection<ProfileSuggestionRow> _profileSuggestions = [];
    private bool _profileFormInitialized;

    private void RefreshProfileAvailability()
    {
        if (_snapshot.Workflow is null)
        {
            ProfileForm.IsEnabled = false;
            if (_profileFormInitialized)
            {
                WriteProfileForm(null);
                _profileSuggestions.Clear();
                ProfileSuggestionsPanel.Visibility = Visibility.Collapsed;
                _profileFormInitialized = false;
            }
            ProfileStatus.Text = "连接 QQ 并打开本机归档后，即可编辑档案。";
            return;
        }

        ProfileForm.IsEnabled = !_busy;
        if (_profileFormInitialized || _page != DrawerPage.Profile) return;
        ProfileCourseRows.ItemsSource = _profileCourses;
        ProfileSuggestions.ItemsSource = _profileSuggestions;
        WriteProfileForm(_snapshot.Profile);
        ProfileStatus.Text = "";
        _profileFormInitialized = true;
    }

    private void WriteProfileForm(AcademicProfile? profile)
    {
        ProfileNameInput.Text = profile?.DisplayName ?? "";
        ProfileUniversityInput.Text = profile?.University ?? "";
        ProfileCollegeInput.Text = profile?.College ?? "";
        ProfileMajorInput.Text = profile?.MajorOrTrack ?? "";
        ProfileCohortInput.Text = profile?.Cohort ?? "";
        ProfileClassInput.Text = profile?.ClassName ?? "";
        ProfileGenderInput.SelectedIndex = profile?.Gender switch { "男" => 1, "女" => 2, _ => 0 };
        ProfileMembershipInput.Text = string.Join("、", profile?.AudienceMemberships ?? []);
        ProfileExcludedInput.Text = string.Join("、", profile?.ExcludedAudiences ?? []);
        ProfileCompleteInput.IsChecked = profile?.IsCourseListComplete ?? false;
        _profileCourses.Clear();
        foreach (var course in profile?.Courses ?? []) _profileCourses.Add(new(course));
    }

    private AcademicProfile ReadProfileForm() => new(NullIfBlank(ProfileNameInput.Text), NullIfBlank(ProfileUniversityInput.Text),
        NullIfBlank(ProfileCollegeInput.Text), NullIfBlank(ProfileCohortInput.Text), NullIfBlank(ProfileClassInput.Text),
        _profileCourses.Where(row => !string.IsNullOrWhiteSpace(row.Name)).Select(row => row.ToCourse()).ToArray(),
        MajorOrTrack: NullIfBlank(ProfileMajorInput.Text),
        Gender: ProfileGenderInput.SelectedIndex switch { 1 => "男", 2 => "女", _ => null },
        AudienceMemberships: ReadAudienceList(ProfileMembershipInput.Text),
        IsCourseListComplete: ProfileCompleteInput.IsChecked == true,
        ExcludedAudiences: ReadAudienceList(ProfileExcludedInput.Text));

    private async void SaveProfile_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        var profile = ReadProfileForm();
        if (_profileCourses.Any(row => string.IsNullOrWhiteSpace(row.Name) &&
                (!string.IsNullOrWhiteSpace(row.Section) || !string.IsNullOrWhiteSpace(row.Teacher))))
        {
            ProfileStatus.Text = "请给填写了教学班或老师的那一行补上课程名。";
            return;
        }
        if (profile.Courses.GroupBy(course => (course.Name.ToUpperInvariant(), course.Section?.ToUpperInvariant())).Any(group => group.Count() > 1))
        {
            ProfileStatus.Text = "请合并重复的课程和教学班。";
            return;
        }
        if (profile.AudienceMemberships!.Intersect(profile.ExcludedAudiences!, StringComparer.Ordinal).Any())
        {
            ProfileStatus.Text = "同一团队或活动只能填在一处，请核对参加情况。";
            return;
        }
        if (profile.IsCourseListComplete && profile.Courses.Count == 0)
        {
            ProfileStatus.Text = "请先填写本学期课程，再确认已核对完整。";
            return;
        }
        if (await RunAsync(() => _source.SaveProfileAsync(profile), "学业档案未能保存，请检查填写内容后重试。"))
        {
            if (_snapshot.Workflow is null) return;
            WriteProfileForm(_snapshot.Profile ?? profile);
            ProfileStatus.Text = "已保存，学业事项的筛选已更新。";
        }
        else ProfileStatus.Text = ActionError.Text;
    }

    private async void DiscoverProfile_OnClick(object sender, RoutedEventArgs args) => await DiscoverProfileAsync(populate: false);

    private async Task DiscoverProfileAsync(bool populate)
    {
        if (_busy) return;
        ProfileStatus.Text = "正在检查本机课表和归档线索…";
        AcademicProfileDiscovery? discovery = null;
        var done = await RunAsync(async () => { discovery = await _source.DiscoverProfileAsync(); },
            "暂时无法读取本机学业线索，请重试。");
        if (_snapshot.Workflow is null) return;
        if (!done || discovery is null)
        {
            ProfileStatus.Text = done ? "本机归档暂不可用，可手动填写档案。" : ActionError.Text;
            return;
        }

        if (populate) WriteProfileForm(discovery.Profile);
        var current = ReadProfileForm();
        var suggestions = discovery.Suggestions.Concat(discovery.Profile.Courses
            .Where(course => !current.Courses.Any(confirmed => SameCourse(confirmed, course)))
            .Select(course => new AcademicProfileSuggestion(nameof(AcademicProfile.Courses), course.Name, "本机资料", Course: course)))
            .DistinctBy(suggestion => (suggestion.Field, suggestion.Value, suggestion.Course?.Section)).ToArray();
        _profileSuggestions.Clear();
        foreach (var suggestion in suggestions) _profileSuggestions.Add(new(suggestion));
        ProfileSuggestionsPanel.Visibility = Visible(suggestions.Length > 0);
        ProfileStatus.Text = suggestions.Length > 0 ? $"找到 {suggestions.Length} 条待核对线索。填入后，点「保存档案」确认。" :
            populate ? "已填入本机资料，核对后即可保存。" : "暂时没有新的本机学业线索。";
    }

    private void AddProfileCourse_OnClick(object sender, RoutedEventArgs args) =>
        _profileCourses.Add(new(new AcademicProfileCourse("")));

    private void RemoveProfileCourse_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: ProfileCourseRow row }) _profileCourses.Remove(row);
    }

    private void UseProfileSuggestion_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ProfileSuggestionRow row }) return;
        var suggestion = row.Suggestion;
        switch (suggestion.Field)
        {
            case nameof(AcademicProfile.DisplayName): ProfileNameInput.Text = suggestion.Value; break;
            case nameof(AcademicProfile.University): ProfileUniversityInput.Text = suggestion.Value; break;
            case nameof(AcademicProfile.College): ProfileCollegeInput.Text = suggestion.Value; break;
            case nameof(AcademicProfile.MajorOrTrack): ProfileMajorInput.Text = suggestion.Value; break;
            case nameof(AcademicProfile.Cohort): ProfileCohortInput.Text = suggestion.Value; break;
            case nameof(AcademicProfile.ClassName): ProfileClassInput.Text = suggestion.Value; break;
            case nameof(AcademicProfile.Courses):
                ApplySuggestedCourse(suggestion.Course ?? new(suggestion.Value));
                break;
            default: return;
        }
        _profileSuggestions.Remove(row);
        ProfileSuggestionsPanel.Visibility = Visible(_profileSuggestions.Count > 0);
        ProfileStatus.Text = "已填入，保存档案后用于筛选。";
    }

    private void ApplySuggestedCourse(AcademicProfileCourse course)
    {
        var exact = _profileCourses.FirstOrDefault(draft => SameCourse(draft.ToCourse(), course));
        if (exact is not null)
        {
            _profileCourses[_profileCourses.IndexOf(exact)] = new(course with { Teacher = course.Teacher ?? NullIfBlank(exact.Teacher) });
            return;
        }
        if (course.Section is null && _profileCourses.Any(draft =>
                string.Equals(draft.Name.Trim(), course.Name, StringComparison.OrdinalIgnoreCase))) return;
        // The timetable suggests another section of a course already in the profile: replace it rather than keep both.
        if (course.Section is not null && _profileCourses.FirstOrDefault(draft =>
                string.Equals(draft.Name.Trim(), course.Name, StringComparison.OrdinalIgnoreCase)) is { } sameName)
        {
            _profileCourses[_profileCourses.IndexOf(sameName)] = new(course with { Teacher = course.Teacher ?? NullIfBlank(sameName.Teacher) });
            return;
        }
        _profileCourses.Add(new(course));
    }

    private static string[] ReadAudienceList(string text) => text.Split(['、', '，', ',', '；', ';', '\n'],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();

    private static bool SameCourse(AcademicProfileCourse first, AcademicProfileCourse second) =>
        first.Name.Equals(second.Name, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(first.Section, second.Section, StringComparison.OrdinalIgnoreCase);

    private sealed class ProfileCourseRow(AcademicProfileCourse course)
    {
        public string Name { get; set; } = course.Name;
        public string Section { get; set; } = course.Section ?? "";
        public string Teacher { get; set; } = course.Teacher ?? "";

        public AcademicProfileCourse ToCourse() => new(Name.Trim(), NullIfBlank(Section), NullIfBlank(Teacher));
    }

    private sealed record ProfileSuggestionRow(AcademicProfileSuggestion Suggestion)
    {
        public string Source => Suggestion.Source;
        public bool HasSource => Suggestion.Message is not null;
        public string Label => Suggestion.Field switch
        {
            nameof(AcademicProfile.DisplayName) => "称呼 · " + Suggestion.Value,
            nameof(AcademicProfile.University) => "学校 · " + Suggestion.Value,
            nameof(AcademicProfile.College) => "书院或院系 · " + Suggestion.Value,
            nameof(AcademicProfile.MajorOrTrack) => "专业或方向 · " + Suggestion.Value,
            nameof(AcademicProfile.Cohort) => "年级 · " + Suggestion.Value,
            nameof(AcademicProfile.ClassName) => "行政班 · " + Suggestion.Value,
            nameof(AcademicProfile.Courses) when Suggestion.Course is { } course => string.Join(" · ",
                new[] { course.Name, course.Section, course.Teacher }.OfType<string>()),
            _ => Suggestion.Value
        };
    }
}
