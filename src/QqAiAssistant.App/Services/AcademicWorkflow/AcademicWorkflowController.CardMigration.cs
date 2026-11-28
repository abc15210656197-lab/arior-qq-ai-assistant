using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private const int CardFingerprintBatchSize = 24;
    private Task? _cardMigrationTask;
    private CancellationTokenSource? _cardMigrationOperation;
    private AcademicWorkflowStore? _cardMigrationStore;
    private string? _cardMigrationStatus;

    public Task StartCardMigrationAsync()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cardMigrationOperation is not null) return Task.CompletedTask;
            if (_store is not { } store || _account is not { } account)
                throw new InvalidOperationException("本机学业归档暂未连接。");
            var scope = CurrentCardMigrationScope(store);
            var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _cardMigrationStore = store;
            _cardMigrationOperation = operation;
            _cardMigrationStatus = "正在本机核对旧卡片的来源。";
            var context = _readingRulesContext;
            _cardMigrationTask = Task.Run(() => RunCardMigrationAsync(store, account, context, scope, operation));
        }
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task PauseCardMigrationAsync()
    {
        lock (_gate)
        {
            if (_cardMigrationOperation is null) return Task.CompletedTask;
            _cardMigrationStatus = "正在暂停旧卡片整理，已保存的进度可继续。";
            _cardMigrationOperation.Cancel();
        }
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    private AcademicCardMigrationProgress? ReadCardMigrationProgress()
    {
        if (_store is not { } store) return null;
        var progress = store.ReadCardMigrationProgress(CurrentCardMigrationScope(store), DateTimeOffset.UtcNow);
        var current = ReferenceEquals(_cardMigrationStore, store);
        return progress with
        {
            Status = current ? _cardMigrationStatus : null,
            IsRunning = current && _cardMigrationOperation is not null,
            Provider = EffectiveProviderLabel
        };
    }

    private AcademicCardMigrationScope CurrentCardMigrationScope(AcademicWorkflowStore store) =>
        store.ReadCardMigrationScope(_groups.Select(group => group.Id), _communityGroups.Select(group => group.Id));

    private async Task RunCardMigrationAsync(AcademicWorkflowStore store, string account, string context,
        AcademicCardMigrationScope scope, CancellationTokenSource operation)
    {
        var token = operation.Token;
        string? status = null;
        try
        {
            lock (_gate)
            {
                EnsureCurrent();
                store.StartCardMigration();
            }
            var cache = new Dictionary<(string Group, string Message, DateTimeOffset SentAtUtc, bool IsCommunity), AcademicMessageFingerprint?>();
            foreach (var batch in store.ReadCardFingerprintWork().Chunk(CardFingerprintBatchSize))
            {
                EnsureCurrent();
                var results = new List<(AcademicCardMigrationInput, ImmutableArray<AcademicMessageFingerprint?>)>(batch.Length);
                foreach (var input in batch)
                {
                    var fingerprints = ImmutableArray.CreateBuilder<AcademicMessageFingerprint?>(input.Sources.Length);
                    foreach (var source in input.Sources)
                    {
                        token.ThrowIfCancellationRequested();
                        var key = AcademicCardMigration.SourceKey(source);
                        if (!cache.TryGetValue(key, out var fingerprint))
                        {
                            fingerprint = await _session.ReadAcademicExactFingerprintAsync(account, source, token).ConfigureAwait(false);
                            cache.Add(key, fingerprint);
                        }
                        fingerprints.Add(fingerprint);
                    }
                    results.Add((input, fingerprints.MoveToImmutable()));
                }
                lock (_gate)
                {
                    EnsureCurrent();
                    store.SaveCardFingerprintBatch(results);
                }
                Changed?.Invoke();
            }

            var pending = store.ReadCardLayerWork(scope, DateTimeOffset.UtcNow);
            if (pending.Length == 0) return;
            if (store.ReadAcademicServiceHoldUtc(DateTimeOffset.UtcNow) is not null)
            {
                status = "当前模型额度暂不可用，恢复后可继续。";
                return;
            }
            AcademicSummaryModel model;
            lock (_gate)
            {
                EnsureCurrent();
                model = SummaryModel(store.ReadLearningSnapshot().Settings, CaptureProviderOverride());
                _cardMigrationStatus = "正在后台补写未结束卡片的展示文字。";
            }
            Changed?.Invoke();
            var prepared = false;
            foreach (var input in pending)
            {
                await WaitForTurnAsync().ConfigureAwait(false);
                if (!store.CanWriteCardLayers(scope, input, DateTimeOffset.UtcNow)) continue;
                if (store.ReadAcademicServiceHoldUtc(DateTimeOffset.UtcNow) is not null)
                {
                    status = "当前模型额度暂不可用，恢复后可继续。";
                    return;
                }
                var modelSources = AcademicCardMigration.ModelSources(input);
                var originals = new List<AcademicNotice>(modelSources.Length);
                foreach (var source in modelSources)
                {
                    EnsureCurrent();
                    var original = _session.ReadAcademicExactSource(account, source);
                    var text = AcademicNoticeContextSelector.PlainText(original);
                    if (string.IsNullOrWhiteSpace(text)) break;
                    originals.Add(new(source, text, ""));
                }
                if (originals.Count != modelSources.Length)
                {
                    Commit(input, AcademicCardLayerOutcome.SourceUnavailable);
                    continue;
                }

                var modelRequest = AcademicCardMigration.CreateRequest(input, originals, model.ModelId, model.ReasoningEffort);
                var inputBytes = model.Client is ILocalAiRequestInputSizer sizer
                    ? sizer.GetInputUtf8ByteUpperBound(modelRequest.Request)
                    : LocalAiRequestSizer.GetInputUtf8ByteUpperBound(modelRequest.Request);
                var inputLimit = model.Client is ILocalAiRequestInputLimit limit
                    ? Math.Min(AcademicCardMigration.MaximumRequestBytes, limit.GetInputUtf8ByteLimit(modelRequest.Request))
                    : AcademicCardMigration.MaximumRequestBytes;
                if (inputBytes > inputLimit)
                {
                    Commit(input, AcademicCardLayerOutcome.InputTooLarge);
                    continue;
                }
                if (!prepared)
                {
                    EnsureCurrent();
                    prepared = await PrepareModelAsync(model, token).ConfigureAwait(false);
                    if (!prepared)
                    {
                        status = "当前模型暂时不可用，可继续整理。";
                        return;
                    }
                }
                string? dispatchedAccount = null;
                try
                {
                    var response = await BackgroundLocalAiClient.OnDispatchAsync(model.Client, () =>
                    {
                        // The configured model can wait for foreground chat. Authorize again at actual dispatch.
                        lock (_gate)
                        {
                            EnsureCurrent();
                            var now = DateTimeOffset.UtcNow;
                            if (!store.CanWriteCardLayers(scope, input, now)) throw new StaleCardMigrationTargetException();
                            if (store.ReadAcademicServiceHoldUtc(now) is not null)
                                throw new LocalAiException("rate_limited", "Academic model quota is on hold.");
                            dispatchedAccount = store.CaptureAcademicAccount();
                        }
                    }, () => model.Client.CompleteAsync(modelRequest.Request, token)).ConfigureAwait(false);
                    var patch = AcademicCardMigration.Validate(modelRequest, response);
                    Commit(input, AcademicCardLayerOutcome.Completed, patch);
                }
                catch (StaleCardMigrationTargetException)
                {
                    continue;
                }
                catch (Exception error) when (error is InvalidDataException or JsonException)
                {
                    Commit(input, AcademicCardLayerOutcome.ResponseInvalid);
                }
                catch (LocalAiException error) when (error.IsAccountQuota || error.Code is "rate_limited" or "provider_rate_limited")
                {
                    if (error.IsAccountQuota)
                        await ObserveServiceQuotaAsync(store, error, token, dispatchedAccount).ConfigureAwait(false);
                    status = "模型额度或请求频率暂时受限，可稍后继续。";
                    return;
                }
                catch (LocalAiException error) when (error.Code is "invalid_response" or "empty_response" or "response_too_large" or "unsupported_response")
                {
                    Commit(input, AcademicCardLayerOutcome.ResponseInvalid);
                }
                catch (LocalAiException error) when (error.Code == "input_too_large")
                {
                    Commit(input, AcademicCardLayerOutcome.InputTooLarge);
                }
                catch (LocalAiException)
                {
                    Commit(input, AcademicCardLayerOutcome.RequestFailed);
                    status = "模型请求暂未完成，已保存进度，可继续。";
                    return;
                }
            }
            var progress = store.ReadCardMigrationProgress(scope, DateTimeOffset.UtcNow);
            if (!progress.HasWork) status = "旧卡片整理完成。";
        }
        catch (OperationCanceledException)
        {
            status = "旧卡片整理已暂停，可继续。";
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or LocalAiException)
        {
            status = "旧卡片整理暂未完成，已保存进度，可继续。";
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_cardMigrationOperation, operation))
                {
                    _cardMigrationOperation = null;
                    _cardMigrationStatus = status;
                }
                operation.Dispose();
            }
            Changed?.Invoke();
        }

        void EnsureCurrent()
        {
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_disposed || !ReferenceEquals(_store, store) || _account != account || _readingRulesContext != context)
                    throw new OperationCanceledException(token);
                var current = CurrentCardMigrationScope(store);
                if (current.OfficialAuthorization != scope.OfficialAuthorization ||
                    current.CommunityAuthorization != scope.CommunityAuthorization ||
                    current.AuthorizedFromUtc != scope.AuthorizedFromUtc ||
                    !current.OfficialGroups.SetEquals(scope.OfficialGroups) || !current.CommunityGroups.SetEquals(scope.CommunityGroups))
                    throw new OperationCanceledException(token);
            }
        }

        async Task WaitForTurnAsync()
        {
            while (true)
            {
                lock (_gate)
                {
                    EnsureCurrent();
                    if (!_busy && _groupBackgroundRun is null && _communityRun is null && _itemRecheckRun is null) return;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            }
        }

        void Commit(AcademicCardMigrationInput input, AcademicCardLayerOutcome outcome, AcademicCardPresentationPatch? patch = null)
        {
            lock (_gate)
            {
                EnsureCurrent();
                store.SaveCardLayerResult(scope, input, outcome, patch, DateTimeOffset.UtcNow);
            }
            Changed?.Invoke();
        }
    }

    private sealed class StaleCardMigrationTargetException : Exception { }
}
