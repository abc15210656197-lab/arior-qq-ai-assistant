using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private const string GroupingDragFormat = "Arior.GroupingAssignment";
    private (ConversationGroupingAssignmentViewModel Assignment, Point Start)? _groupingDragCandidate;
    private GroupingDragSession? _groupingDrag;

    private void GroupingCreateToggle_OnClick(object sender, RoutedEventArgs args)
    {
        if (GroupingCreateEditor.Visibility == Visibility.Visible)
        {
            GroupingCreate_OnClick(sender, args);
            return;
        }
        if (DataContext is not MainWindowViewModel viewModel) return;
        viewModel.NewCategoryName = string.Empty;
        GroupingCreateEditor.Visibility = Visibility.Visible;
        GroupingCreateToggle.Content = "取消新建";
        GroupingCreateName.Focus();
    }

    private void GroupingCreate_OnClick(object sender, RoutedEventArgs args)
    {
        GroupingCreateEditor.Visibility = Visibility.Collapsed;
        GroupingCreateToggle.Content = "新建分组";
        GroupingCreateToggle.Focus();
    }

    private void GroupingMoveMenu_OnOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu
            { PlacementTarget: FrameworkElement { DataContext: ConversationGroupingAssignmentViewModel assignment } } menu ||
            DataContext is not MainWindowViewModel viewModel) return;
        menu.Items.Clear();
        foreach (var category in viewModel.ConversationCategoryChoices.Where(category => !ReferenceEquals(category, assignment.SelectedCategory)))
        {
            var label = $"移到“{category.Name}”";
            var item = new MenuItem { Header = new TextBlock { Text = label }, Command = new RelayCommand(() => assignment.SelectedCategory = category) };
            AutomationProperties.SetName(item, label);
            menu.Items.Add(item);
        }
    }

    private void GroupingAssignment_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs args)
    {
        if (_groupingDrag is null && sender is FrameworkElement { DataContext: ConversationGroupingAssignmentViewModel assignment })
            _groupingDragCandidate = (assignment, args.GetPosition(GroupingAssignmentList));
    }

    private void GroupingAssignments_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs args) =>
        _groupingDragCandidate = null;

    private void GroupingAssignments_OnPreviewMouseMove(object sender, MouseEventArgs args)
    {
        if (args.LeftButton != MouseButtonState.Pressed)
        {
            _groupingDragCandidate = null;
            return;
        }
        if (_groupingDrag is not null || _groupingDragCandidate is not { } candidate ||
            DataContext is not MainWindowViewModel viewModel) return;
        var point = args.GetPosition(GroupingAssignmentList);
        if (Math.Abs(point.X - candidate.Start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - candidate.Start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _groupingDragCandidate = null;
        if (!viewModel.BeginGroupingDrag(candidate.Assignment)) return;

        // The grouping cards scroll with the 群组规则 page, so dragging near its edge scrolls that page.
        var drag = new GroupingDragSession(viewModel, candidate.Assignment, AcademicSettingsScroll);
        _groupingDrag = drag;
        args.Handled = true;
        var effect = DragDropEffects.None;
        try
        {
            var data = new DataObject();
            data.SetData(GroupingDragFormat, drag.Token, autoConvert: false);
            // The same drag can also land on a rule group above, which adds the chat to it.
            data.SetData(AcademicReadingRulesView.ExternalDragFormat,
                AcademicReadingRulesView.ExternalGroupToken(candidate.Assignment.Conversation.GroupId), autoConvert: false);
            effect = DragDrop.DoDragDrop(GroupingAssignmentList, data, DragDropEffects.Move);
        }
        finally
        {
            HighlightGroupingTarget(drag, null);
            _groupingDrag = null;
            viewModel.FinishGroupingDrag(candidate.Assignment,
                effect == DragDropEffects.Move && ReferenceEquals(DataContext, viewModel) ? drag.Target : null);
        }
    }

    // A grouping card's title drags the whole category onto a rule group (it does not move between categories).
    private (ConversationGroupingSettingsRow Row, Point Start, FrameworkElement Source)? _categoryDragCandidate;

    private void GroupingCategoryHeader_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: ConversationGroupingSettingsRow row } source)
            _categoryDragCandidate = (row, args.GetPosition(source), source);
    }

    private void GroupingCategoryHeader_OnPreviewMouseMove(object sender, MouseEventArgs args)
    {
        if (args.LeftButton != MouseButtonState.Pressed) { _categoryDragCandidate = null; return; }
        if (_categoryDragCandidate is not { } candidate || _groupingDrag is not null) return;
        var point = args.GetPosition(candidate.Source);
        if (Math.Abs(point.X - candidate.Start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - candidate.Start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _categoryDragCandidate = null;
        args.Handled = true;
        var data = new DataObject();
        data.SetData(AcademicReadingRulesView.ExternalDragFormat,
            AcademicReadingRulesView.ExternalCategoryToken(candidate.Row.Category.Id), autoConvert: false);
        DragDrop.DoDragDrop(candidate.Source, data, DragDropEffects.Move);
    }

    private void GroupingCategory_OnPreviewDragOver(object sender, DragEventArgs args)
    {
        var drag = MatchingGroupingDrag(args.Data);
        var header = sender as Border;
        var target = drag is null ? null : GroupingDropCategory(header, drag);
        if (drag is not null)
            HighlightGroupingTarget(drag, target is null ? null : header);
        args.Effects = target is null ? DragDropEffects.None : DragDropEffects.Move;
        args.Handled = true;
    }

    private void GroupingAssignments_OnPreviewDragOver(object sender, DragEventArgs args)
    {
        if (MatchingGroupingDrag(args.Data) is { } drag) ScrollGroupingTargets(drag, args);
    }

    private void GroupingCategory_OnDragLeave(object sender, DragEventArgs args)
    {
        if (_groupingDrag is { } drag && ReferenceEquals(drag.Highlight, sender))
            HighlightGroupingTarget(drag, null);
    }

    private void GroupingCategory_OnPreviewDrop(object sender, DragEventArgs args)
    {
        var drag = MatchingGroupingDrag(args.Data);
        var target = drag is null ? null : GroupingDropCategory(sender as Border, drag);
        if (drag is not null) drag.Target = target;
        args.Effects = target is null ? DragDropEffects.None : DragDropEffects.Move;
        args.Handled = true;
    }

    private GroupingDragSession? MatchingGroupingDrag(IDataObject data) =>
        _groupingDrag is { } drag && data.GetDataPresent(GroupingDragFormat, autoConvert: false) &&
        data.GetData(GroupingDragFormat, autoConvert: false) is string token && token == drag.Token ? drag : null;

    private static ConversationCategoryViewModel? GroupingDropCategory(Border? header, GroupingDragSession drag) =>
        header?.DataContext is ConversationGroupingSettingsRow row &&
        drag.ViewModel.CanDropGroupingAssignment(drag.Assignment, row.Category) ? row.Category : null;

    private static void HighlightGroupingTarget(GroupingDragSession drag, Border? header)
    {
        if (ReferenceEquals(drag.Highlight, header)) return;
        drag.Highlight?.ClearValue(Border.BorderBrushProperty);
        drag.Highlight?.ClearValue(Border.BackgroundProperty);
        drag.Highlight = header;
        header?.SetResourceReference(Border.BorderBrushProperty, "AcademicGoldFrame");
        header?.SetResourceReference(Border.BackgroundProperty, "AcademicGoldTint");
    }

    private static void ScrollGroupingTargets(GroupingDragSession drag, DragEventArgs args)
    {
        if (drag.ScrollHost is not { ScrollableHeight: > 0 } scroll ||
            Environment.TickCount64 - drag.LastScrollTick < 40) return;
        var y = args.GetPosition(scroll).Y;
        var shift = y < 24 ? -22 : y > scroll.ActualHeight - 24 ? 22 : 0;
        if (shift == 0) return;
        drag.LastScrollTick = Environment.TickCount64;
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + shift);
    }

    private static ScrollViewer? FindGroupingScrollHost(DependencyObject visual)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(visual); index++)
        {
            var child = VisualTreeHelper.GetChild(visual, index);
            if (child is ScrollViewer scroll) return scroll;
            if (FindGroupingScrollHost(child) is { } descendant) return descendant;
        }
        return null;
    }

    private sealed class GroupingDragSession(MainWindowViewModel viewModel,
        ConversationGroupingAssignmentViewModel assignment, ScrollViewer? scrollHost)
    {
        internal MainWindowViewModel ViewModel { get; } = viewModel;
        internal ConversationGroupingAssignmentViewModel Assignment { get; } = assignment;
        internal ScrollViewer? ScrollHost { get; } = scrollHost;
        internal string Token { get; } = Guid.NewGuid().ToString("N");
        internal long LastScrollTick { get; set; }
        internal Border? Highlight { get; set; }
        internal ConversationCategoryViewModel? Target { get; set; }
    }
}
