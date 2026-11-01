namespace QqAiAssistant.Contracts.Sources;

// Closed metadata only: these values never contain source text, identifiers or URLs.
public enum SourceReadPhase { None, InitialPage, CursorProbe }
public enum SourceValidationStage { None, Envelope, Timestamp, Segment, ElementConstruction }
public enum SourceValidationField
{
    None, AccountId, ConversationId, SenderId, MessageId, Time, Message,
    SegmentType, SegmentData, Text, File, Url, ReplyId, DisplayName, Attribute
}
public enum SourceValidationReason
{
    None, Missing, WrongType, InvalidIdentifier, OutOfRange, TooManySegments,
    TextTooLong, AttributeTooLong, UnsupportedControl, InvalidLink, ConstraintViolation
}
