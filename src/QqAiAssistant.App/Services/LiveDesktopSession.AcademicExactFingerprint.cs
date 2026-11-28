using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    /// <summary>Checks the complete original within the caller's authorized scope, using only available local bytes.</summary>
    internal async Task<AcademicMessageFingerprint?> ReadAcademicExactFingerprintAsync(string accountId,
        AcademicSource source, CancellationToken token)
    {
        var original = ReadAcademicExactSource(accountId, source);
        if (original is null || AcademicMessageFingerprint.NormalizedText(original) is not { } text) return null;
        return await FingerprintAcademicExactSourceAsync(original, text, token).ConfigureAwait(false);
    }

    internal CanonicalMessage? ReadAcademicExactSource(string accountId, AcademicSource source)
    {
        if (source.SentAtUtc == DateTimeOffset.MaxValue || source.GroupId.StartsWith("qqdm:", StringComparison.Ordinal)) return null;
        try
        {
            var original = ReadAcademicSource(accountId, source);
            return original is not null && original.MessageId == source.MessageId && original.GroupId == source.GroupId &&
                original.ServerTimestampUtc == source.SentAtUtc &&
                (original.Conversation is null || original.Conversation is { Kind: ConversationKind.Group } scope &&
                    scope.AccountId == accountId) ? original : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    internal Task<AcademicMessageFingerprint?> FingerprintAcademicExactSourceAsync(CanonicalMessage original, string normalizedText,
        CancellationToken token) => AcademicMessageFingerprint.CreateAsync(original, normalizedText, async (element, read) =>
        {
            try
            {
                using var bytes = TryOpenAutomaticallyRetainedQqAttachment(original, element, read);
                if (bytes is null || !bytes.CanSeek || bytes.Length is <= 0 or > AcademicMaximumFileBytes) return null;
                return Convert.ToHexString(await SHA256.HashDataAsync(bytes, read).ConfigureAwait(false));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
                UnauthorizedAccessException or CryptographicException)
            {
                return null;
            }
        }, token);
}
