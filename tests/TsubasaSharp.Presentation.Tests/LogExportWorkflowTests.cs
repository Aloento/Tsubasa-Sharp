using System.Text;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class LogExportWorkflowTests
{
    private static (LogsViewModel Vm, FakeSession Session, LocalizationService Loc) Create()
    {
        var loc = TestData.Loc();
        var session = new FakeSession();
        return (new LogsViewModel(session, loc), session, loc);
    }

    private static ClientSessionLogEntry[] Sample() =>
    [
        TestData.Log(ClientSessionLogLevel.Info, "SOCKS5 listening on 127.0.0.1:1080", 0),
        TestData.Log(ClientSessionLogLevel.Warning, "handshake retry #2", 1),
    ];

    private static readonly DateTimeOffset SampleTime = new(2026, 12, 25, 22, 7, 9, TimeSpan.FromHours(1));

    [Fact]
    public async Task SaveAsync_WritesFilteredRowsAsBomFreeUtf8AndTruncatesExistingFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"tsubasa-log-export-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(path, new string('x', 4096));
            (LogsViewModel vm, FakeSession session, LocalizationService loc) = Create();
            session.ReplaceLogs(Sample());
            vm.SelectedLevelOption = vm.LevelOptions.Single(o => o.Level == ClientSessionLogLevel.Warning);
            vm.SearchText = "retry";
            string? seenTitle = null;
            string? seenFileName = null;
            var workflow = new LogExportWorkflow(vm, (title, fileName, _) =>
            {
                seenTitle = title;
                seenFileName = fileName;
                return Task.FromResult<Stream?>(LogExportWorkflow.OpenFileForOverwrite(path));
            });

            LogExportResult result = await workflow.SaveAsync("Save logs…", SampleTime);

            Assert.Equal(LogExportOutcome.Saved, result.Outcome);
            Assert.Equal(1, result.RowCount);
            Assert.True(result.HasFeedback);
            Assert.Equal("Save logs…", seenTitle);
            Assert.Equal("tsubasa-sharp-logs-20261225-220709.txt", seenFileName);
            byte[] actual = await File.ReadAllBytesAsync(path);
            byte[] expected = new UTF8Encoding(false).GetBytes(vm.BuildCopyText());
            Assert.Equal(expected, actual);
            Assert.True(actual.Length < 4096);
            Assert.False(actual.Length >= 3 && actual[0] == 0xEF && actual[1] == 0xBB && actual[2] == 0xBF);
            Assert.DoesNotContain("SOCKS5", Encoding.UTF8.GetString(actual));
            Assert.True(vm.HasExportFeedback);
            Assert.Equal(loc.Format(LocKeys.LogsExportSuccess, 1), vm.ExportFeedback);
            Assert.DoesNotContain(path, vm.ExportFeedback, StringComparison.OrdinalIgnoreCase);
            Assert.False(workflow.IsBusy);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SaveAsync_Cancel_ReportsNothing_AndReleasesBusyForNextSave()
    {
        (LogsViewModel vm, FakeSession session, _) = Create();
        session.ReplaceLogs(Sample());
        bool cancelled = true;
        MemoryStream? sink = null;
        var workflow = new LogExportWorkflow(vm, (_, _, _) =>
        {
            if (cancelled)
                return Task.FromResult<Stream?>(null);
            sink = new MemoryStream();
            return Task.FromResult<Stream?>(sink);
        });

        LogExportResult first = await workflow.SaveAsync("Save logs…", SampleTime);

        Assert.Equal(LogExportOutcome.Cancelled, first.Outcome);
        Assert.False(first.HasFeedback);
        Assert.False(vm.HasExportFeedback);
        Assert.False(workflow.IsBusy);

        cancelled = false;
        LogExportResult second = await workflow.SaveAsync("Save logs…", SampleTime);
        Assert.Equal(LogExportOutcome.Saved, second.Outcome);
        Assert.NotNull(sink);
        Assert.Equal(new UTF8Encoding(false).GetBytes(vm.BuildCopyText()), sink.ToArray());
    }

    [Fact]
    public async Task SaveAsync_OpenFailure_ReportsFailureAndAllowsRetry()
    {
        (LogsViewModel vm, FakeSession session, LocalizationService loc) = Create();
        session.ReplaceLogs(Sample());
        int opens = 0;
        var workflow = new LogExportWorkflow(vm, (_, _, _) =>
        {
            opens++;
            if (opens == 1)
                throw new IOException("simulated open failure");
            return Task.FromResult<Stream?>(new MemoryStream());
        });

        LogExportResult first = await workflow.SaveAsync("Save logs…", SampleTime);

        Assert.Equal(LogExportOutcome.Failed, first.Outcome);
        Assert.Equal(2, first.RowCount);
        Assert.True(first.HasFeedback);
        Assert.True(vm.HasExportFeedback);
        Assert.Equal(loc[LocKeys.LogsExportFailure], vm.ExportFeedback);
        Assert.DoesNotContain("simulated", vm.ExportFeedback, StringComparison.OrdinalIgnoreCase);
        Assert.False(workflow.IsBusy);

        LogExportResult second = await workflow.SaveAsync("Save logs…", SampleTime);
        Assert.Equal(LogExportOutcome.Saved, second.Outcome);
        Assert.Equal(2, opens);
        Assert.Equal(loc.Format(LocKeys.LogsExportSuccess, 2), vm.ExportFeedback);
    }

    [Fact]
    public async Task SaveAsync_WriteFailure_DisposesDestinationAndReportsFailure()
    {
        (LogsViewModel vm, FakeSession session, LocalizationService loc) = Create();
        session.ReplaceLogs(Sample());
        var destination = new FailingWriteStream();
        var workflow = new LogExportWorkflow(vm, (_, _, _) => Task.FromResult<Stream?>(destination));

        LogExportResult result = await workflow.SaveAsync("Save logs…", SampleTime);

        Assert.Equal(LogExportOutcome.Failed, result.Outcome);
        Assert.True(destination.Disposed);
        Assert.True(vm.HasExportFeedback);
        Assert.Equal(loc[LocKeys.LogsExportFailure], vm.ExportFeedback);
        Assert.False(workflow.IsBusy);
    }

    [Fact]
    public async Task SaveAsync_ConcurrentCall_IsIgnoredAndOnlyOnePickerRuns()
    {
        (LogsViewModel vm, FakeSession session, _) = Create();
        session.ReplaceLogs(Sample());
        var gate = new TaskCompletionSource<Stream?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int opens = 0;
        var workflow = new LogExportWorkflow(vm, (_, _, _) =>
        {
            Interlocked.Increment(ref opens);
            return gate.Task;
        });

        Task<LogExportResult> first = workflow.SaveAsync("Save logs…", SampleTime);
        Assert.True(workflow.IsBusy);
        LogExportResult second = await workflow.SaveAsync("Save logs…", SampleTime);
        Assert.Equal(LogExportOutcome.Ignored, second.Outcome);
        Assert.Equal(1, Volatile.Read(ref opens));
        Assert.True(workflow.IsBusy);
        Assert.False(vm.HasExportFeedback);

        gate.SetResult(new MemoryStream());
        LogExportResult firstResult = await first;
        Assert.Equal(LogExportOutcome.Saved, firstResult.Outcome);
        Assert.Equal(1, Volatile.Read(ref opens));
        Assert.False(workflow.IsBusy);
        Assert.True(vm.HasExportFeedback);
    }

    [Fact]
    public async Task SaveAsync_WithoutVisibleRows_DoesNotOpenPicker()
    {
        (LogsViewModel vm, FakeSession session, _) = Create();
        session.ReplaceLogs(Sample());
        vm.SearchText = "no-match";
        bool opened = false;
        var workflow = new LogExportWorkflow(vm, (_, _, _) =>
        {
            opened = true;
            return Task.FromResult<Stream?>(new MemoryStream());
        });

        LogExportResult result = await workflow.SaveAsync("Save logs…", SampleTime);

        Assert.Equal(LogExportOutcome.Ignored, result.Outcome);
        Assert.False(opened);
        Assert.False(vm.HasExportFeedback);
        Assert.False(workflow.IsBusy);
    }

    [Fact]
    public async Task SaveAsync_PreCancelled_DoesNotOpenPicker()
    {
        (LogsViewModel vm, FakeSession session, _) = Create();
        session.ReplaceLogs(Sample());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool opened = false;
        var workflow = new LogExportWorkflow(vm, (_, _, _) =>
        {
            opened = true;
            return Task.FromResult<Stream?>(new MemoryStream());
        });

        LogExportResult result = await workflow.SaveAsync("Save logs…", SampleTime, cts.Token);

        Assert.Equal(LogExportOutcome.Cancelled, result.Outcome);
        Assert.False(opened);
        Assert.False(vm.HasExportFeedback);
        Assert.False(workflow.IsBusy);
    }

    private sealed class FailingWriteStream : Stream
    {
        public bool Disposed { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("simulated write failure"));
        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            GC.SuppressFinalize(this);
            return default;
        }
    }
}
