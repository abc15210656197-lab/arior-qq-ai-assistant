using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool _resetScopeAppendAfterQuestion;

    private void ResetScopeAppendForSettingsChange()
    {
        if (_aiBusy) _resetScopeAppendAfterQuestion = true;
        else ResetScopeAppendSession();
    }

    private void OnScopeAppendTimeRangePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
    {
        // Turning off the moving endpoint can leave the displayed timestamps unchanged.
        if (change.PropertyName == nameof(TimeRangeViewModel.FollowNow)) ResetScopeAppendForSettingsChange();
    }

    private void OnScopeAppendQuestionStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
    {
        if (change.PropertyName != nameof(IsAiBusy) || _aiBusy || !_resetScopeAppendAfterQuestion) return;
        _resetScopeAppendAfterQuestion = false;
        ResetScopeAppendSession();
    }

    private static string CreateScopeAppendKey(FullReadPlan plan, QueryScope scope, bool followNow,
        string provider, string model, string? effort, bool questionAfterMaterial,
        IReadOnlySet<string> attachmentIds, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(provider);
        Add(provider == QwenProvider ? ApiConnection.Current?.BaseUri.AbsoluteUri : null);
        Add(model);
        Add(effort);
        Add(questionAfterMaterial.ToString());
        Add(scope.StartUtcInclusive.UtcTicks.ToString(CultureInfo.InvariantCulture));
        Add(followNow ? null : scope.EndUtcExclusive.UtcTicks.ToString(CultureInfo.InvariantCulture));
        Add(scope.AllowContext.ToString());
        Add(plan.WorkspaceMemory);
        Add(plan.DynamicContextMemory);
        foreach (var id in scope.ConversationIds.Order(StringComparer.Ordinal)) Add(id);
        Add(null);
        foreach (var id in attachmentIds.Order(StringComparer.Ordinal)) Add(id);
        Add(null);
        foreach (var source in plan.Sources.Values.OrderBy(item => item.MessageId, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            Add(source.MessageId);
            Add(source.Text);
            Add(source.SourceLabel);
            Add(source.Metadata?.GroupId);
            Add(source.Metadata?.GroupDisplayName);
            Add(source.Metadata?.SenderDisplayName);
            Add(source.Metadata?.ServerTimestampUtc.UtcTicks.ToString(CultureInfo.InvariantCulture));
            foreach (var id in source.ReplyToMessageIds) Add(id);
            Add(null);
        }
        token.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash.GetHashAndReset());

        void Add(string? value)
        {
            Span<byte> length = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(length, value?.Length ?? -1);
            hash.AppendData(length);
            if (value is not null) hash.AppendData(MemoryMarshal.AsBytes(value.AsSpan()));
        }
    }
}
