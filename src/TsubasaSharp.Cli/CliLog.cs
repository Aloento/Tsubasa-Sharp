namespace TsubasaSharp.Cli;

internal static class CliLog
{
    private static readonly object Gate = new();

    public static void Info(string scope, string message) => Write(scope, message);
    public static void Error(string scope, string message) => Write(scope, "error: " + message);

    private static void Write(string scope, string message)
    {
        lock (Gate)
        {
            Console.Error.WriteLine($"tsubasa-sharp {scope}: {message}");
            Console.Error.Flush();
        }
    }
}
