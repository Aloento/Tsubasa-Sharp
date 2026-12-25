using System.Text;

namespace TsubasaSharp.Presentation;

/// <summary>Result category of a user-initiated log file save.</summary>
public enum LogExportOutcome
{
    Ignored,
    Cancelled,
    Saved,
    Failed,
}

/// <summary>Outcome and row count of a log export. The log text and destination path are never exposed.</summary>
public readonly record struct LogExportResult(LogExportOutcome Outcome, int RowCount)
{
    public bool HasFeedback => Outcome is LogExportOutcome.Saved or LogExportOutcome.Failed;
}

/// <summary>
/// Owns the user-initiated log snapshot, single-flight guard and failure handling independently of the
/// platform file picker. The caller supplies the picker through <c>openDestination</c>, which returns a
/// writable stream or null when the user cancels. Feedback never contains the chosen path or log text.
/// </summary>
public sealed class LogExportWorkflow
{
    private readonly LogsViewModel _logs;
    private readonly Func<string, string, CancellationToken, Task<Stream?>> _openDestination;
    private int _busy;

    public LogExportWorkflow(LogsViewModel logs, Func<string, string, CancellationToken, Task<Stream?>> openDestination)
    {
        ArgumentNullException.ThrowIfNull(logs);
        ArgumentNullException.ThrowIfNull(openDestination);
        _logs = logs;
        _openDestination = openDestination;
    }

    public bool IsBusy => Volatile.Read(ref _busy) != 0;

    /// <summary>Saves the currently filtered rows as BOM-free UTF-8 text. Failures are reported on the view model, never thrown.</summary>
    public async Task<LogExportResult> SaveAsync(string title, DateTimeOffset timestamp, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return new LogExportResult(LogExportOutcome.Ignored, 0);
        try
        {
            if (cancellationToken.IsCancellationRequested)
                return new LogExportResult(LogExportOutcome.Cancelled, 0);
            int count = _logs.FilteredLogs.Count;
            if (count == 0)
                return new LogExportResult(LogExportOutcome.Ignored, 0);
            string text = _logs.BuildCopyText();

            Stream? destination;
            try
            {
                destination = await _openDestination(title, LogsViewModel.BuildExportFileName(timestamp), cancellationToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new LogExportResult(LogExportOutcome.Cancelled, count);
            }
            catch (Exception)
            {
                _logs.ReportExportResult(false, count);
                return new LogExportResult(LogExportOutcome.Failed, count);
            }

            if (destination is null)
                return new LogExportResult(LogExportOutcome.Cancelled, count);

            try
            {
                await using (destination.ConfigureAwait(false))
                    await WriteAsync(destination, text, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new LogExportResult(LogExportOutcome.Cancelled, count);
            }
            catch (Exception)
            {
                _logs.ReportExportResult(false, count);
                return new LogExportResult(LogExportOutcome.Failed, count);
            }

            _logs.ReportExportResult(true, count);
            return new LogExportResult(LogExportOutcome.Saved, count);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    /// <summary>Opens a user-chosen local path for a complete overwrite using asynchronous, non-shared writes.</summary>
    public static Stream OpenFileForOverwrite(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    /// <summary>Writes the text as UTF-8 without a byte-order mark and flushes the destination.</summary>
    public static async Task WriteAsync(Stream destination, string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(text);
        byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
        await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
