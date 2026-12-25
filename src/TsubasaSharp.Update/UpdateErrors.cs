namespace TsubasaSharp.Update;

/// <summary>Stable failure categories for update feed parsing, signature checks and schema validation.</summary>
public enum UpdateFeedError
{
    Malformed,
    TooLarge,
    MissingProperty,
    UnknownProperty,
    DuplicateProperty,
    UnsupportedSchema,
    UnsupportedAlgorithm,
    UnknownKey,
    InvalidSignature,
    InvalidField,
    InsecureUri,
}

/// <summary>Raised when a signed update feed is malformed, fails signature verification or violates the schema.</summary>
public sealed class UpdateFeedException : Exception
{
    public UpdateFeedException(UpdateFeedError error, string message)
        : base(message)
    {
        Error = error;
    }

    public UpdateFeedException(UpdateFeedError error, string message, Exception innerException)
        : base(message, innerException)
    {
        Error = error;
    }

    public UpdateFeedError Error { get; }
}
