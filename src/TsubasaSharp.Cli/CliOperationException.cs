namespace TsubasaSharp.Cli;

/// <summary>An operational (not usage) failure with a stable, secret-free code and message.</summary>
internal sealed class CliOperationException : Exception
{
    public CliOperationException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}
