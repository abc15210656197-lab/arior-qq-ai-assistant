#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$ProgressDirectory = 'D:\QQ-AI-Assistant\Data\ReviewWindow',
    [switch]$SelfTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or [Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    throw '请在 Windows 上用 PowerShell 7 的 -STA 参数打开复盘窗口。'
}

Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
if (-not ('AriorAcademicReviewPipe' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public static class AriorAcademicReviewPipe
{
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

    public static async Task<string> SendAsync(string name, string json)
    {
        var request = Utf8.GetBytes(json + "\n");
        if (request.Length > 16 * 1024) throw new InvalidDataException("Invalid request size.");
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Anonymous);
        using (var connecting = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            await pipe.ConnectAsync(connecting.Token).ConfigureAwait(false);

        using var timing = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await pipe.WriteAsync(request.AsMemory(), timing.Token).ConfigureAwait(false);
        await pipe.FlushAsync(timing.Token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await pipe.ReadAsync(buffer.AsMemory(), timing.Token).ConfigureAwait(false);
            if (read == 0) throw new InvalidDataException("Incomplete review frame.");
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            var length = newline < 0 ? read : newline;
            if (output.Length + length > 2 * 1024 * 1024) throw new InvalidDataException("Review frame exceeds its limit.");
            output.Write(buffer, 0, length);
            if (newline < 0) continue;
            if (newline != read - 1) throw new InvalidDataException("Unexpected data after the review frame.");
            return Utf8.GetString(output.GetBuffer(), 0, checked((int)output.Length));
        }
    }
}
'@
}

function Get-HashText([string]$Value) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Value))).ToLowerInvariant()
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try { $userHash = Get-HashText $identity.User.Value }
finally { $identity.Dispose() }
$script:pipeName = 'arior-control-v1-' + $userHash
$script:progressDirectoryPath = [IO.Path]::GetFullPath($ProgressDirectory)
$script:scope = ''
$script:items = @()
$script:progress = @{}
$script:current = $null
$script:index = -1
$script:learningEnabled = $true
$script:loaded = $false
$script:request = $null
$script:changingSelection = $false
$script:editingFeedback = $false
$script:lastReceipt = ''

function Get-ReviewProgressPath([string]$Context) {
    if ($Context -cnotmatch '^[0-9a-f]{64}$') { throw '复盘范围无效。' }
    Join-Path $script:progressDirectoryPath ("progress-" + (Get-HashText ($userHash + $Context)) + ".json")
}

function Read-ReviewProgress([string]$Path) {
    if (-not [IO.File]::Exists($Path)) { return @{} }
    $file = Get-Item -LiteralPath $Path
    if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or $file.Length -gt 1MB) {
        throw '复盘进度文件不可读取。'
    }
    $state = [IO.File]::ReadAllText($Path) | ConvertFrom-Json -AsHashtable -Depth 12
    if ($state -isnot [System.Collections.IDictionary] -or $state.version -ne 1 -or
        $state.choices -isnot [System.Collections.IDictionary]) { throw '复盘进度文件格式不正确。' }
    return $state.choices
}

function Save-ReviewSkip([string]$ItemId, [string]$Revision) {
    $path = Get-ReviewProgressPath $script:scope
    $key = Get-HashText ($ItemId + ':' + $Revision)
    [void][IO.Directory]::CreateDirectory($script:progressDirectoryPath)
    $mutex = [Threading.Mutex]::new($false, 'Local\AriorReview-' + [IO.Path]::GetFileNameWithoutExtension($path))
    $locked = $false
    $temporary = $null
    try {
        try { $locked = $mutex.WaitOne(1000) }
        catch [Threading.AbandonedMutexException] { $locked = $true }
        if (-not $locked) { throw '复盘进度正在由另一个窗口保存。' }
        $latest = Read-ReviewProgress $path
        $latest[$key] = $true
        $temporary = Join-Path $script:progressDirectoryPath ([Guid]::NewGuid().ToString('N') + '.tmp')
        [IO.File]::WriteAllText($temporary, (@{ version = 1; choices = $latest } | ConvertTo-Json -Depth 6 -Compress),
            [Text.UTF8Encoding]::new($false))
        [IO.File]::Move($temporary, $path, $true)
        $script:progress = $latest
    }
    finally {
        if ($null -ne $temporary -and [IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
        if ($locked) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}

function Get-ReviewChoice($Item) {
    if ($null -eq $Item) { return '' }
    if ([string]$Item['decision'] -cin @('read', 'hold', 'ignore')) { return [string]$Item['decision'] }
    if ($script:progress[(Get-HashText ([string]$Item.item_id + ':' + [string]$Item.revision))]) { return 'skip' }
    return ''
}

function Format-Choice([string]$Choice) {
    switch ($Choice) {
        read { '已读' }
        hold { '挂起' }
        ignore { '与我无关' }
        skip { '已跳过' }
        default { '' }
    }
}

function Format-ReviewValue($Value) {
    if ($null -eq $Value) { return '' }
    if ($Value -is [System.Array]) { return ($Value -join "`n`n").Trim() }
    return ([string]$Value).Trim()
}

$layout = @'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="Arior · 已读事项复盘" Width="1000" Height="720" MinWidth="740" MinHeight="540"
        WindowStartupLocation="CenterScreen" Background="#FAF8F5" Foreground="#251E25"
        FontFamily="Noto Serif SC, Microsoft YaHei UI, Segoe UI" FontSize="14"
        UseLayoutRounding="True" SnapsToDevicePixels="True">
  <Window.Resources>
    <SolidColorBrush x:Key="Ink" Color="#251E25"/>
    <SolidColorBrush x:Key="Muted" Color="#6D626B"/>
    <SolidColorBrush x:Key="Plum" Color="#69005D"/>
    <SolidColorBrush x:Key="Lavender" Color="#F2E7F1"/>
    <SolidColorBrush x:Key="GoldInk" Color="#695135"/>
    <SolidColorBrush x:Key="GoldLine" Color="#DDCCB0"/>
    <SolidColorBrush x:Key="Line" Color="#E8DEE4"/>
    <Style x:Key="FocusOutline" TargetType="Control">
      <Setter Property="Template"><Setter.Value><ControlTemplate>
        <Border BorderBrush="#A8834A" BorderThickness="1" CornerRadius="6" Margin="1" IsHitTestVisible="False"/>
      </ControlTemplate></Setter.Value></Setter>
    </Style>
    <Style TargetType="Button">
      <Setter Property="MinHeight" Value="36"/>
      <Setter Property="Padding" Value="13,6"/>
      <Setter Property="Foreground" Value="{StaticResource Plum}"/>
      <Setter Property="Background" Value="White"/>
      <Setter Property="BorderBrush" Value="{StaticResource Line}"/>
      <Setter Property="BorderThickness" Value="1"/>
      <Setter Property="FocusVisualStyle" Value="{StaticResource FocusOutline}"/>
      <Setter Property="Cursor" Value="Hand"/>
      <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="Button">
        <Border x:Name="Chrome" CornerRadius="7" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                BorderThickness="{TemplateBinding BorderThickness}" Padding="{TemplateBinding Padding}">
          <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Chrome" Property="BorderBrush" Value="#AB76A2"/></Trigger>
          <Trigger Property="IsPressed" Value="True"><Setter TargetName="Chrome" Property="Opacity" Value=".78"/></Trigger>
          <Trigger Property="IsEnabled" Value="False"><Setter TargetName="Chrome" Property="Opacity" Value=".5"/></Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate></Setter.Value></Setter>
    </Style>
    <Style x:Key="Caption" TargetType="TextBlock">
      <Setter Property="Foreground" Value="{StaticResource Muted}"/>
      <Setter Property="FontSize" Value="12"/>
      <Setter Property="TextWrapping" Value="Wrap"/>
    </Style>
    <Style TargetType="ListBoxItem">
      <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
      <Setter Property="FocusVisualStyle" Value="{StaticResource FocusOutline}"/>
      <Setter Property="Padding" Value="8,7"/>
      <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="ListBoxItem">
        <Border x:Name="Entry" Background="Transparent" CornerRadius="6" Padding="{TemplateBinding Padding}">
          <ContentPresenter/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Entry" Property="Background" Value="#F7F0F6"/></Trigger>
          <Trigger Property="IsSelected" Value="True"><Setter TargetName="Entry" Property="Background" Value="{StaticResource Lavender}"/>
            <Setter Property="Foreground" Value="{StaticResource Plum}"/></Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate></Setter.Value></Setter>
    </Style>
  </Window.Resources>
  <Grid>
    <Grid.RowDefinitions><RowDefinition Height="Auto"/><RowDefinition Height="*"/></Grid.RowDefinitions>
    <Border Background="{StaticResource Plum}" Padding="22,15">
      <DockPanel>
        <Button x:Name="ReconnectButton" DockPanel.Dock="Right" Content="重连" Background="{StaticResource Lavender}"
                BorderThickness="0" Margin="10,0,0,0" VerticalAlignment="Center"/>
        <StackPanel>
          <TextBlock Text="已读事项复盘" Foreground="White" FontSize="25" FontWeight="SemiBold"/>
          <TextBlock Text="选择用于学习反馈，原事项留在已读。新规则按 Arior 设置自动应用或待确认。"
                     Foreground="#F1DFED" FontSize="12" TextWrapping="Wrap" Margin="0,4,0,0"/>
        </StackPanel>
      </DockPanel>
    </Border>
    <Grid Grid.Row="1" Margin="18,16,18,18">
      <Grid.ColumnDefinitions><ColumnDefinition Width="223"/><ColumnDefinition Width="13"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
      <Border Background="#F7F0F6" BorderBrush="{StaticResource Line}" BorderThickness="1" CornerRadius="11" Padding="11">
        <DockPanel LastChildFill="True">
          <StackPanel DockPanel.Dock="Top" Margin="3,0,3,8">
            <TextBlock x:Name="ProgressText" Text="正在读取已读事项…" Style="{StaticResource Caption}" AutomationProperties.LiveSetting="Polite"/>
            <ProgressBar x:Name="ProgressIndicator" Height="5" Maximum="1" Foreground="{StaticResource Plum}"
                         Background="#EBDDEA" BorderThickness="0" Margin="0,7,0,0" AutomationProperties.Name="已反馈进度"/>
          </StackPanel>
          <ListBox x:Name="ItemList" Background="Transparent" BorderThickness="0" Foreground="{StaticResource Ink}"
                   FocusVisualStyle="{x:Null}" ScrollViewer.HorizontalScrollBarVisibility="Disabled" ScrollViewer.VerticalScrollBarVisibility="Auto"
                   VirtualizingPanel.IsVirtualizing="True" VirtualizingPanel.VirtualizationMode="Recycling" AutomationProperties.Name="已读事项列表">
            <ListBox.ItemTemplate><DataTemplate>
              <StackPanel>
                <TextBlock Text="{Binding Label}" TextTrimming="CharacterEllipsis" ToolTip="{Binding Label}"/>
                <TextBlock Text="{Binding Status}" Style="{StaticResource Caption}" Margin="0,3,0,0"/>
              </StackPanel>
            </DataTemplate></ListBox.ItemTemplate>
          </ListBox>
        </DockPanel>
      </Border>
      <Border Grid.Column="2" Background="White" BorderBrush="{StaticResource Line}" BorderThickness="1" CornerRadius="11">
        <Grid>
          <Grid.RowDefinitions><RowDefinition Height="*"/><RowDefinition Height="Auto"/></Grid.RowDefinitions>
          <ScrollViewer x:Name="DetailScroll" Focusable="False" VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Disabled">
            <StackPanel Margin="20,17,17,13">
              <TextBlock x:Name="PositionText" Style="{StaticResource Caption}" Foreground="{StaticResource GoldInk}"/>
              <TextBlock x:Name="ItemTitle" Text="正在加载…" FontSize="21" FontWeight="SemiBold" TextWrapping="Wrap" Margin="0,5,0,0"/>
              <TextBlock x:Name="ItemGroup" Style="{StaticResource Caption}" Foreground="{StaticResource GoldInk}" Margin="0,7,0,0"/>
              <TextBlock x:Name="ItemSchedule" Style="{StaticResource Caption}" Margin="0,4,0,0"/>
              <TextBlock x:Name="ItemMetadata" Style="{StaticResource Caption}" Margin="0,4,0,0"/>
              <TextBlock x:Name="ItemDetails" TextWrapping="Wrap" LineHeight="23" Margin="0,10,0,0"/>
              <TextBlock x:Name="ReviewReason" Style="{StaticResource Caption}" Margin="0,8,0,0"/>
              <Border x:Name="QuoteCard" Background="#FAF6EE" BorderBrush="{StaticResource GoldLine}" BorderThickness="1" CornerRadius="8"
                      Padding="12,9" Margin="0,13,0,0" Visibility="Collapsed">
                <StackPanel>
                  <TextBlock Text="QQ 原文" Foreground="{StaticResource GoldInk}" FontWeight="SemiBold"/>
                  <TextBlock x:Name="ItemQuote" TextWrapping="Wrap" LineHeight="22" Margin="0,5,0,0"/>
                  <TextBlock x:Name="SourceTime" Style="{StaticResource Caption}" Margin="0,6,0,0"/>
                </StackPanel>
              </Border>
              <Expander x:Name="ReasonPanel" Header="补充原因（可选）" Foreground="{StaticResource GoldInk}"
                        FocusVisualStyle="{StaticResource FocusOutline}" Margin="0,13,0,0" Visibility="Collapsed">
                <TextBox x:Name="ReasonBox" MaxLength="160" MinHeight="33" AcceptsReturn="False" TextWrapping="Wrap"
                         Padding="7,6" Margin="0,6,0,0" BorderBrush="{StaticResource GoldLine}"
                         FocusVisualStyle="{StaticResource FocusOutline}" AutomationProperties.Name="补充原因"/>
              </Expander>
            </StackPanel>
          </ScrollViewer>
          <Border Grid.Row="1" BorderBrush="{StaticResource Line}" BorderThickness="0,1,0,0" Padding="16,10">
            <StackPanel>
              <TextBlock x:Name="StatusText" Style="{StaticResource Caption}" Text="正在与 Arior 连接…" Margin="0,0,0,7"
                         AutomationProperties.LiveSetting="Polite"/>
              <WrapPanel>
                <Button x:Name="ReadButton" Content="已读" Margin="0,0,5,0" ToolTip="看过即可，无需继续跟进。"/>
                <Button x:Name="HoldButton" Content="挂起" Margin="0,0,5,0" ToolTip="这条对你有用，想留在手边跟进。"/>
                <Button x:Name="IgnoreButton" Content="与我无关" Background="{StaticResource Lavender}" Margin="0,0,5,0"
                        ToolTip="内容本身与你无关；只是过期或已经处理的事项可以选已读。"/>
                <Button x:Name="SkipButton" Content="跳过" BorderThickness="0" Foreground="{StaticResource Muted}" Margin="0,0,6,0"
                        ToolTip="暂不提交该条学习反馈。"/>
                <Button x:Name="EditButton" Content="修改反馈" BorderThickness="0" Margin="0,0,6,0" Visibility="Collapsed"/>
                <Button x:Name="PreviousButton" Content="上一条" BorderThickness="0" Foreground="{StaticResource Muted}"/>
                <Button x:Name="NextButton" Content="下一条" BorderThickness="0" Foreground="{StaticResource Muted}"/>
              </WrapPanel>
            </StackPanel>
          </Border>
        </Grid>
      </Border>
    </Grid>
  </Grid>
</Window>
'@

$window = [Windows.Markup.XamlReader]::Parse($layout)
$ui = @{}
foreach ($name in @('ReconnectButton', 'ProgressText', 'ProgressIndicator', 'ItemList', 'DetailScroll', 'PositionText', 'ItemTitle',
        'ItemGroup', 'ItemSchedule', 'ItemMetadata', 'ItemDetails', 'ReviewReason', 'QuoteCard', 'ItemQuote', 'SourceTime', 'ReasonPanel',
        'ReasonBox', 'StatusText', 'ReadButton', 'HoldButton', 'IgnoreButton', 'SkipButton', 'EditButton', 'PreviousButton', 'NextButton')) {
    $ui[$name] = $window.FindName($name)
    if ($null -eq $ui[$name]) { throw "缺少复盘窗口控件：$name" }
}

function Update-ReviewControls {
    $busy = $null -ne $script:request
    $choice = Get-ReviewChoice $script:current
    $alreadyRecorded = $choice -cin @('read', 'hold', 'ignore')
    $canRecord = -not $busy -and $script:loaded -and (-not $alreadyRecorded -or $script:editingFeedback)
    $ui.ReconnectButton.IsEnabled = -not $busy
    $ui.ItemList.IsEnabled = -not $busy
    $ui.ReadButton.IsEnabled = $canRecord
    $ui.HoldButton.IsEnabled = $canRecord
    $ui.IgnoreButton.IsEnabled = $canRecord
    $ui.ReasonPanel.IsEnabled = $canRecord
    $ui.SkipButton.IsEnabled = -not $busy -and $null -ne $script:current -and -not $alreadyRecorded
    $ui.SkipButton.Visibility = if ($alreadyRecorded) { 'Collapsed' } else { 'Visible' }
    $ui.EditButton.Visibility = if ($alreadyRecorded) { 'Visible' } else { 'Collapsed' }
    $ui.EditButton.IsEnabled = -not $busy -and $script:loaded
    $ui.EditButton.Content = if ($script:editingFeedback) { '取消修改' } else { '修改反馈' }
    $ui.PreviousButton.IsEnabled = -not $busy -and $script:index -gt 0
    $ui.NextButton.IsEnabled = -not $busy -and $script:index -ge 0 -and $script:index -lt $script:items.Count - 1
}

function Update-ReviewList {
    $skipped = 0
    $recorded = 0
    $entries = @(foreach ($item in $script:items) {
        $choice = Get-ReviewChoice $item
        $status = switch ($choice) {
            '' { '未作答' }
            skip { $skipped++; '已跳过' }
            default { $recorded++; '已反馈 · ' + (Format-Choice $choice) }
        }
        [pscustomobject]@{ Label = [string]$item.title; Status = $status }
    })
    $script:changingSelection = $true
    try {
        $ui.ItemList.ItemsSource = [object[]]@($entries)
        $ui.ItemList.SelectedIndex = $script:index
    }
    finally { $script:changingSelection = $false }
    $ui.ProgressText.Text = "已反馈 $recorded / $($script:items.Count) 条" + $(if ($skipped -gt 0) { " · 跳过 $skipped" })
    $ui.ProgressIndicator.Maximum = [Math]::Max($script:items.Count, 1)
    $ui.ProgressIndicator.Value = $recorded
}

function Set-ReviewStatus([string]$Status) {
    $ui.StatusText.Text = $Status
}

function Start-ReviewRequest([string]$Tool, [hashtable]$Arguments, [scriptblock]$Completed) {
    if ($null -ne $script:request) { return }
    $json = @{ tool = $Tool; arguments = $Arguments } | ConvertTo-Json -Depth 10 -Compress
    $script:request = @{
        tool = $Tool
        completed = $Completed
        task = [AriorAcademicReviewPipe]::SendAsync($script:pipeName, $json)
    }
    Update-ReviewControls
    $timer.Start()
}

function Set-ReviewDetail($Detail) {
    $ui.ItemTitle.Text = [string]$Detail.title
    $group = Format-ReviewValue $Detail['group_name']
    $groupKind = switch ([string]$Detail['group_kind']) {
        official { '官方通知群' }
        community { '其他群聊' }
        default { '' }
    }
    $ui.ItemGroup.Text = if ($group) { (@($groupKind, $group) | Where-Object { $_ }) -join ' · ' } else { '群聊名称暂不可用' }
    $date = Format-ReviewValue $Detail['date']
    $time = Format-ReviewValue $Detail['schedule']
    $ui.ItemSchedule.Text = if ($date -or $time) { (@($date, $time) | Where-Object { $_ } | Select-Object -Unique) -join ' · ' } else { '时间未明确' }
    $metadata = @(
        foreach ($field in @('course', 'location', 'audience')) {
            $value = Format-ReviewValue $Detail[$field]
            if ($value -and $value -ne $group) { $value }
        }
    )
    $ui.ItemMetadata.Text = ($metadata | Select-Object -Unique) -join ' · '
    $ui.ItemMetadata.Visibility = if ($metadata.Count -eq 0) { 'Collapsed' } else { 'Visible' }
    $ui.ItemDetails.Text = Format-ReviewValue $Detail['details']
    $reason = Format-ReviewValue $Detail['review_reason']
    $ui.ReviewReason.Text = if ($reason) { "原整理提示 · $reason" } else { '' }
    $quote = (@((Format-ReviewValue $Detail['evidence']), (Format-ReviewValue $Detail['schedule_evidence'])) |
        Where-Object { $_ } | Select-Object -Unique) -join "`n`n"
    $sourceTime = $Detail['source_time']
    if ($sourceTime -is [DateTime] -or $sourceTime -is [DateTimeOffset]) {
        $sourceTime = $sourceTime.ToLocalTime().ToString('yyyy-MM-dd HH:mm')
    }
    $ui.ItemQuote.Text = $quote
    $ui.SourceTime.Text = Format-ReviewValue $sourceTime
    $ui.ReasonBox.Text = Format-ReviewValue $Detail['reason']
    $ui.QuoteCard.Visibility = if ($quote) { 'Visible' } else { 'Collapsed' }
    $ui.ReasonPanel.Visibility = 'Visible'
    $script:loaded = $true
    $choice = Get-ReviewChoice $script:current
    if ($choice -cin @('read', 'hold', 'ignore')) {
        Set-ReviewStatus ("本条已反馈 · " + (Format-Choice $choice))
    }
    elseif (-not $script:learningEnabled) {
        Set-ReviewStatus '自动学习已关闭，选择会保存为复盘反馈。'
    }
    else {
        Set-ReviewStatus '这条原先已读。可以按你的实际处理方式重新反馈。'
    }
    if ($script:lastReceipt) {
        Set-ReviewStatus ($script:lastReceipt + '。' + $ui.StatusText.Text)
        $script:lastReceipt = ''
    }
}

function Open-ReviewItem([int]$Index, [string]$Receipt = '') {
    if ($null -ne $script:request -or $Index -lt 0 -or $Index -ge $script:items.Count) { return }
    # The receipt belongs only to this load; a failed load must not carry it to a later item.
    $script:lastReceipt = $Receipt
    $script:index = $Index
    $script:current = $script:items[$Index]
    $script:loaded = $false
    $script:editingFeedback = $false
    $script:changingSelection = $true
    try {
        $ui.ItemList.SelectedIndex = $Index
        $ui.ItemList.ScrollIntoView($ui.ItemList.SelectedItem)
    }
    finally { $script:changingSelection = $false }
    $ui.PositionText.Text = "第 $($Index + 1) / $($script:items.Count) 条"
    $ui.ItemTitle.Text = [string]$script:current.title
    $ui.ItemGroup.Text = Format-ReviewValue $script:current['group_name']
    $ui.ItemSchedule.Text = Format-ReviewValue $script:current['date']
    $ui.ItemMetadata.Text = $ui.ItemDetails.Text = $ui.ReviewReason.Text = $ui.ItemQuote.Text = $ui.SourceTime.Text = $ui.ReasonBox.Text = ''
    $ui.ItemMetadata.Visibility = 'Collapsed'
    $ui.QuoteCard.Visibility = $ui.ReasonPanel.Visibility = 'Collapsed'
    $ui.ReasonPanel.IsExpanded = $false
    $ui.DetailScroll.ScrollToTop()
    Set-ReviewStatus '正在读取此条的详情与原文…'
    Start-ReviewRequest 'arior_get_review_item' @{
        review_context = $script:scope
        item_id = [string]$script:current.item_id
        revision = [string]$script:current.revision
    } {
        param($result)
        if ([string]$result.item_id -cne [string]$script:current.item_id) { throw '复盘事项已经变化。' }
        Set-ReviewDetail $result
    }
}

function Connect-Review {
    Set-ReviewStatus '正在读取已读事项…'
    Start-ReviewRequest 'arior_list_review_items' @{} {
        param($result)
        $context = [string]$result.review_context
        $path = Get-ReviewProgressPath $context
        $items = @($result.items | Where-Object { $null -ne $_ })
        foreach ($item in $items) {
            if ($item -isnot [System.Collections.IDictionary] -or
                [string]::IsNullOrWhiteSpace([string]$item.item_id) -or [string]$item.revision -cnotmatch '^[0-9a-f]{64}$') {
                throw '已读事项列表格式无效。'
            }
        }
        $oldId = if ($script:scope -eq $context -and $null -ne $script:current) { [string]$script:current.item_id } else { '' }
        $script:scope = $context
        $script:items = $items
        $script:learningEnabled = $result['learning_enabled'] -ne $false
        try { $script:progress = Read-ReviewProgress $path }
        catch { $script:progress = @{} }
        $script:index = -1
        $script:current = $null
        $script:loaded = $false
        Update-ReviewList
        if ($items.Count -eq 0) {
            $ui.PositionText.Text = $ui.ItemGroup.Text = $ui.ItemSchedule.Text = $ui.ItemMetadata.Text = $ui.ItemDetails.Text = $ui.ReviewReason.Text = ''
            $ui.ItemQuote.Text = $ui.SourceTime.Text = $ui.ReasonBox.Text = ''
            $ui.QuoteCard.Visibility = $ui.ReasonPanel.Visibility = 'Collapsed'
            $ui.ItemTitle.Text = '暂无已读事项'
            Set-ReviewStatus 'Arior 当前的已读列表为空。'
            return
        }
        $next = 0
        for ($index = 0; $index -lt $items.Count; $index++) {
            if ($oldId -and [string]$items[$index].item_id -ceq $oldId) { $next = $index; break }
            if (!$oldId -and (Get-ReviewChoice $items[$index]) -eq '') { $next = $index; break }
        }
        Open-ReviewItem $next
    }
}

function Advance-Review([string]$Status) {
    Update-ReviewList
    if ($script:index -lt $script:items.Count - 1) {
        Open-ReviewItem ($script:index + 1) $Status
    }
    else { Set-ReviewStatus ($Status + ' · 已到最后一条') }
}

function Send-ReviewChoice([string]$Decision) {
    if ($null -ne $script:request -or -not $script:loaded -or $null -eq $script:current -or
        (-not $script:editingFeedback -and (Get-ReviewChoice $script:current) -cin @('read', 'hold', 'ignore'))) { return }
    $arguments = @{
        review_context = $script:scope
        item_id = [string]$script:current.item_id
        revision = [string]$script:current.revision
        decision = $Decision
    }
    $reason = $ui.ReasonBox.Text.Trim()
    if ($reason) { $arguments.reason = $reason }
    $script:submittingDecision = $Decision
    Set-ReviewStatus '正在记录反馈…'
    Start-ReviewRequest 'arior_submit_review_choice' $arguments {
        param($result)
        if ($result.recorded -ne $true -or [string]$result['item_id'] -cne [string]$script:current.item_id -or
            [string]$result['decision'] -cne $script:submittingDecision) { throw '未收到对应反馈的回执。' }
        $script:current['decision'] = [string]$result['decision']
        $script:editingFeedback = $false
        $action = Format-Choice $script:submittingDecision
        $status = if ($result['learning_evidence'] -eq $true) { "已反馈 · $action，已计入学习依据" } else { "已反馈 · $action，仅记录处理方式" }
        Advance-Review $status
    }
}

function Skip-ReviewItem {
    if ($null -ne $script:request -or $null -eq $script:current) { return }
    try {
        Save-ReviewSkip $script:current.item_id $script:current.revision
        Advance-Review '已跳过'
    }
    catch { Set-ReviewStatus '无法保存跳过进度，可用「下一条」继续。' }
}

$timer = [Windows.Threading.DispatcherTimer]::new()
$timer.Interval = [TimeSpan]::FromMilliseconds(45)
$timer.add_Tick({
    if ($null -eq $script:request -or -not $script:request.task.IsCompleted) { return }
    $timer.Stop()
    $request = $script:request
    $script:request = $null
    try {
        $result = $request.task.GetAwaiter().GetResult() | ConvertFrom-Json -AsHashtable -Depth 32
        if ($result -isnot [System.Collections.IDictionary] -or $result.structuredContent -isnot [System.Collections.IDictionary] -or
            $result.isError -isnot [bool]) { throw 'Arior 的响应格式无效。' }
        if (-not $result.isError) { & $request.completed $result.structuredContent }
        elseif ($request.tool -eq 'arior_list_review_items' -and $result.structuredContent['error_code'] -in @(
                'invalid_arguments', 'operation_failed', 'arior_operation_failed')) {
            Set-ReviewStatus '当前 Arior 版本暂不支持复盘。请重新打开 Arior，再点「重连」。'
        }
        elseif ($result.structuredContent['error_code'] -eq 'not_connected') {
            Set-ReviewStatus '请在 Arior 中连接当前 QQ 账号，再点「重连」。'
        }
        elseif ($result.structuredContent['error_code'] -in @('review_item_changed', 'review_changed')) {
            $script:loaded = $false
            Set-ReviewStatus '账号、可读范围或这条事项已经变化。请点「重连」刷新列表。'
        }
        else {
            Set-ReviewStatus 'Arior 暂时无法处理此条。请点「重连」后继续。'
        }
    }
    catch {
        Set-ReviewStatus '未能连接或收到回执。请确认 Arior 已打开，再点「重连」。'
    }
    finally { Update-ReviewControls }
})

$ui.ReconnectButton.add_Click({ Connect-Review })
$ui.ItemList.add_SelectionChanged({
    if (-not $script:changingSelection) { Open-ReviewItem $ui.ItemList.SelectedIndex }
})
$ui.ReadButton.add_Click({ Send-ReviewChoice 'read' })
$ui.HoldButton.add_Click({ Send-ReviewChoice 'hold' })
$ui.IgnoreButton.add_Click({ Send-ReviewChoice 'ignore' })
$ui.SkipButton.add_Click({ Skip-ReviewItem })
$ui.EditButton.add_Click({
    $script:editingFeedback = -not $script:editingFeedback
    if ($script:editingFeedback) { Set-ReviewStatus '请选择新的处理方式。提交后会更新此条复盘反馈。' }
    else { Set-ReviewStatus ("本条已反馈 · " + (Format-Choice (Get-ReviewChoice $script:current))) }
    Update-ReviewControls
})
$ui.PreviousButton.add_Click({ Open-ReviewItem ($script:index - 1) })
$ui.NextButton.add_Click({ Open-ReviewItem ($script:index + 1) })
$window.add_Closed({ $timer.Stop() })

if ($SelfTest) {
    $script:scope = 'a' * 64
    $script:items = @(@{ item_id = 'demo-1'; revision = 'b' * 64; title = '合成待复盘事项'; group_name = '合成群'; date = '11-14 18:00' })
    $script:index = 0
    $script:current = $script:items[0]
    Update-ReviewList
    Set-ReviewDetail @{ title = '合成待复盘事项'; group_name = '合成群'; date = '11-14'; schedule = '18:00–20:00';
        details = '仅用于合成测试。'; evidence = '合成原文。'; review_reason = '日期已整理。'; source_time = '11-13 14:00' }
    Update-ReviewControls
    $window.Content.Measure([Windows.Size]::new(740, 540))
    $window.Content.Arrange([Windows.Rect]::new(0, 0, 740, 540))
    $window.Content.UpdateLayout()
    if ($ui.ItemList.Items.Count -ne 1 -or $ui.QuoteCard.Visibility -ne 'Visible' -or -not $ui.IgnoreButton.IsEnabled -or
        $ui.ProgressText.Text -ne '已反馈 0 / 1 条') { throw '复盘窗口的合成渲染检查失败。' }
    $script:current['decision'] = 'hold'
    Update-ReviewList
    Update-ReviewControls
    if ($ui.HoldButton.IsEnabled -or $ui.EditButton.Visibility -ne 'Visible' -or
        $ui.ProgressText.Text -ne '已反馈 1 / 1 条') { throw '已反馈状态检查失败。' }
    $script:editingFeedback = $true
    Update-ReviewControls
    if (-not $ui.IgnoreButton.IsEnabled) { throw '修改反馈状态检查失败。' }

    $temporaryFolder = Join-Path ([IO.Path]::GetTempPath()) ("AriorReviewTest-" + [Guid]::NewGuid().ToString('N'))
    $script:progressDirectoryPath = $temporaryFolder
    $syntheticProgress = Get-ReviewProgressPath $script:scope
    try {
        Save-ReviewSkip 'demo-1' ('b' * 64)
        $saved = Read-ReviewProgress $syntheticProgress
        if ($saved.Count -ne 1 -or $saved.Keys -cnotmatch '^[0-9a-f]{64}$' -or $saved.Values -notcontains $true) {
            throw '跳过进度的合成校验失败。'
        }
    }
    finally {
        if ([IO.File]::Exists($syntheticProgress)) { [IO.File]::Delete($syntheticProgress) }
        if ([IO.Directory]::Exists($temporaryFolder)) { [IO.Directory]::Delete($temporaryFolder) }
    }

    $mockPipe = 'arior-review-test-' + [Guid]::NewGuid().ToString('N')
    $server = [IO.Pipes.NamedPipeServerStream]::new($mockPipe, [IO.Pipes.PipeDirection]::InOut, 1,
        [IO.Pipes.PipeTransmissionMode]::Byte, [IO.Pipes.PipeOptions]::Asynchronous -bor [IO.Pipes.PipeOptions]::CurrentUserOnly)
    $testTimeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(5))
    try {
        $connected = $server.WaitForConnectionAsync($testTimeout.Token)
        $reply = [AriorAcademicReviewPipe]::SendAsync($mockPipe, '{"tool":"arior_list_review_items","arguments":{}}')
        $connected.GetAwaiter().GetResult()
        $reader = [IO.StreamReader]::new($server, [Text.UTF8Encoding]::new($false, $true), $false, 4096, $true)
        try {
            $requestJson = $reader.ReadLineAsync($testTimeout.Token).AsTask().GetAwaiter().GetResult() | ConvertFrom-Json -AsHashtable
            if ($requestJson.tool -cne 'arior_list_review_items' -or $requestJson.arguments.Count -ne 0) { throw '复盘管道请求格式无效。' }
            $syntheticReply = "{`"isError`":false,`"structuredContent`":{`"title`":`"合成群聊`"}}`n"
            $bytes = [Text.Encoding]::UTF8.GetBytes($syntheticReply)
            $server.Write($bytes, 0, $bytes.Length)
            $server.Flush()
            $response = $reply.GetAwaiter().GetResult() | ConvertFrom-Json -AsHashtable
            if ($response.isError -or $response.structuredContent.title -cne '合成群聊') { throw '复盘管道响应格式无效。' }
        }
        finally { $reader.Dispose() }
    }
    finally { $testTimeout.Dispose(); $server.Dispose() }

    [pscustomobject]@{ passed = $true; layoutWidth = $window.Content.ActualWidth; layoutHeight = $window.Content.ActualHeight; verifiedPipe = $true }
    return
}

$window.add_ContentRendered({ if ($null -eq $script:request -and $script:scope -eq '') { Connect-Review } })
Update-ReviewControls
[void]$window.ShowDialog()
