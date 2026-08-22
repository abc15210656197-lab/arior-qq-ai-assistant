namespace QqAiAssistant.Contracts.Messages;

public static class MessageContractLimits
{
    public const int IdentifierMaximumLength = 160;
}

internal static class OpaqueIdentifierRules
{
    internal static string Require(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        var normalized = value.Trim();
        if (normalized.Length > MessageContractLimits.IdentifierMaximumLength ||
            normalized.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) ||
                  character is '.' or '_' or ':' or '@' or '/' or '-')))
        {
            throw new ArgumentException(
                $"Identifier must be an opaque token of at most " +
                $"{MessageContractLimits.IdentifierMaximumLength} characters.",
                parameterName);
        }

        return normalized;
    }
}
