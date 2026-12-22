using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Scheduler;
using NodePilot.Scheduler.Sources;
using Xunit;

namespace NodePilot.Engine.Tests.Triggers;

public sealed class FileWatcherSnapshotDeadlineTests
{
    [Fact]
    public async Task BlockedReconciliationScan_DoesNotBlockDisposalOrPublishLateSnapshot()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nodepilot-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var lateFile = Path.Combine(directory, "late.txt");
        await File.WriteAllTextAsync(lateFile, "late result");
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fires = 0;
        var checkpointWrites = 0;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Trigger:FileWatcher:AllowedRoots:0"] = directory,
            ["Trigger:FileWatcher:HealthProbeSeconds"] = "1",
            ["Trigger:FileWatcher:PathTimeoutSeconds"] = "30",
        }).Build();
        var source = new FileWatcherTriggerSource(NullLogger<FileWatcherTriggerSource>.Instance, configuration);
        Task? disposal = null;
        try
        {
            await source.StartAsync(new TriggerContext
            {
                WorkflowId = Guid.NewGuid(), NodeId = "files",
                Config = JsonSerializer.SerializeToElement(new { directory, filter = "*.watched", watchType = "created" }),
                OnFire = _ => { Interlocked.Increment(ref fires); return Task.CompletedTask; },
                SaveCheckpoint = _ => { Interlocked.Increment(ref checkpointWrites); return Task.FromResult(true); },
            }, CancellationToken.None);
            source.SnapshotFiles = (_, _, _, _) =>
            {
                entered.TrySetResult();
                release.Wait(); // Models an SMB enumeration that ignores managed cancellation.
                returned.TrySetResult();
                return [lateFile];
            };
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            disposal = source.DisposeAsync().AsTask();
            await disposal.WaitAsync(TimeSpan.FromSeconds(2));
            source.SnapshotPathsForTests().Should().BeEmpty();
            Volatile.Read(ref fires).Should().Be(0);
            Volatile.Read(ref checkpointWrites).Should().Be(0);
            release.Set();
            await returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Disposal drained the mutable reconciliation; the abandoned worker owns only a local snapshot.
            source.SnapshotPathsForTests().Should().BeEmpty();
            Volatile.Read(ref fires).Should().Be(0);
            Volatile.Read(ref checkpointWrites).Should().Be(0);
        }
        finally
        {
            release.Set();
            if (disposal is not null) await disposal.WaitAsync(TimeSpan.FromSeconds(10));
            else await source.DisposeAsync();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SlowReconciliationScan_OfReachableDirectory_KeepsTheWatcherDelivering()
    {
        using var fixture = new Fixture();
        await using var source = fixture.Source;
        await source.StartAsync(fixture.Context(), TestContext.Current.CancellationToken);
        source.IsStarting.Should().BeFalse();

        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SnapshotFiles = (_, _, _, _) => { scanStarted.TrySetResult(); fixture.Release.Wait(); return []; };
        await scanStarted.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);

        // Three more probes at 1 s each: the scan now runs well past the 1 s path timeout.
        using var probes = new SemaphoreSlim(0);
        source.DirectoryProbe = _ => { probes.Release(); return true; };
        for (var i = 0; i < 3; i++)
            (await probes.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue();

        source.Health.IsHealthy.Should().BeTrue("the directory answers, only its inventory is slow");
        var path = await fixture.CreateFileAsync("during-scan.watched");
        (await fixture.NextFireAsync()).Should().Be(path);

        // The scan read the directory before the file existed. Its result must not undo the event.
        fixture.Release.Set();
        source.SnapshotFiles = NodePilot.Engine.Security.FileWatcherPathGuard.EnumerateFilesReparseFree;
        for (var i = 0; i < 2; i++)
            (await probes.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue();
        fixture.Fires.Should().BeEmpty("the file was already delivered and was never deleted");
        source.SnapshotPathsForTests().Should().Contain(path);
    }

    [Fact]
    public async Task SlowReconciliationScan_WhenDirectoryStopsAnswering_StillFaults()
    {
        using var fixture = new Fixture();
        await using var source = fixture.Source;
        await source.StartAsync(fixture.Context(), TestContext.Current.CancellationToken);
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SnapshotFiles = (_, _, _, _) => { scanStarted.TrySetResult(); fixture.Release.Wait(); return []; };
        await scanStarted.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);

        source.DirectoryProbe = _ => false;

        await WaitForAsync(() => !source.Health.IsHealthy);
        source.Health.Reason.Should().Contain("unreachable");
    }

    [Fact]
    public async Task SlowFirstScan_RegistersAndDeliversEventsOnceItHasFinished()
    {
        using var fixture = new Fixture();
        await using var source = fixture.Source;
        source.SnapshotFiles = (directory, filter, recurse, ct) =>
        {
            fixture.Release.Wait(ct);
            return NodePilot.Engine.Security.FileWatcherPathGuard.EnumerateFilesReparseFree(directory, filter, recurse, ct);
        };

        await source.StartAsync(fixture.Context(), TestContext.Current.CancellationToken);

        source.IsStarting.Should().BeTrue();
        source.Health.IsHealthy.Should().BeTrue();
        var path = await fixture.CreateFileAsync("during-first-scan.watched");
        fixture.Fires.Should().BeEmpty();

        fixture.Release.Set();
        (await fixture.NextFireAsync()).Should().Be(path);
        source.IsStarting.Should().BeFalse();
        source.SnapshotPathsForTests().Should().Equal(path);
        fixture.Fires.Should().BeEmpty("the file is part of the scan and reported by the watcher, but arrived once");
    }

    [Fact]
    public async Task SlowFirstScan_ThatFails_FaultsTheSourceAndDropsWaitingEvents()
    {
        using var fixture = new Fixture();
        await using var source = fixture.Source;
        source.SnapshotFiles = (_, _, _, ct) =>
        {
            fixture.Release.Wait(ct);
            throw new InvalidOperationException("watched tree contains reparse point");
        };
        await source.StartAsync(fixture.Context(), TestContext.Current.CancellationToken);
        await fixture.CreateFileAsync("never-delivered.watched");

        fixture.Release.Set();

        await WaitForAsync(() => !source.Health.IsHealthy);
        source.Health.Reason.Should().Contain("reparse point");
        source.IsStarting.Should().BeTrue("a failed first scan counts as a failed registration");
        await source.DisposeAsync();
        fixture.Fires.Should().BeEmpty();
    }

    [Theory]
    [InlineData("created")]
    [InlineData("any")]
    public async Task LostCreation_OfAFileStillWrittenDuringTheScan_IsDelivered(string watchType)
    {
        using var fixture = new Fixture(probeSeconds: 0);
        await using var source = fixture.Source;
        var lost = await fixture.CreateFileAsync("lost.watched");
        source.SnapshotFiles = (_, _, _, _) => [];
        await source.StartAsync(fixture.Context(watchType), TestContext.Current.CancellationToken);

        await fixture.StartBlockedScanAsync(lost);
        await File.AppendAllTextAsync(lost, "more", TestContext.Current.CancellationToken);
        await fixture.PassMarkerAsync();
        fixture.Release.Set();

        (await fixture.NextFireAsync()).Should().Be(lost);
        source.SnapshotPathsForTests().Should().Contain(lost);
        fixture.Fires.Should().BeEmpty();
    }

    [Fact]
    public async Task LostRename_OfAFileStillWrittenDuringTheScan_IsDelivered()
    {
        using var fixture = new Fixture(probeSeconds: 0);
        await using var source = fixture.Source;
        // The subdirectory is not watched, so removing the old file raises no event.
        var oldPath = await fixture.CreateFileAsync("unwatched/old.watched");
        var newPath = await fixture.CreateFileAsync("new.watched");
        File.SetLastWriteTimeUtc(newPath, File.GetLastWriteTimeUtc(oldPath));
        source.SnapshotFiles = (_, _, _, _) => [oldPath];
        await source.StartAsync(fixture.Context("renamed"), TestContext.Current.CancellationToken);
        File.Delete(oldPath);

        await fixture.StartBlockedScanAsync(newPath);
        await File.AppendAllTextAsync(newPath, "more", TestContext.Current.CancellationToken);
        await fixture.PassMarkerAsync(renamed: true);
        fixture.Release.Set();

        (await fixture.NextFireAsync()).Should().Be(newPath);
        source.SnapshotPathsForTests().Should().Contain(newPath).And.NotContain(oldPath);
    }

    [Fact]
    public async Task LostCreation_WhileAnotherScanIsRunning_IsDeliveredByTheNextOne()
    {
        using var fixture = new Fixture(probeSeconds: 0);
        await using var source = fixture.Source;
        var lost = await fixture.CreateFileAsync("lost.watched");
        source.SnapshotFiles = (_, _, _, _) => [];
        await source.StartAsync(fixture.Context("created"), TestContext.Current.CancellationToken);

        // This scan passed the place before the file was there.
        await fixture.StartBlockedScanAsync();
        source.SnapshotFiles = NodePilot.Engine.Security.FileWatcherPathGuard.EnumerateFilesReparseFree;
        fixture.ReportOverflow();
        await File.AppendAllTextAsync(lost, "more", TestContext.Current.CancellationToken);
        await fixture.PassMarkerAsync();
        fixture.Release.Set();

        (await fixture.NextFireAsync()).Should().Be(lost);
        source.SnapshotPathsForTests().Should().Contain(lost);
        fixture.Fires.Should().BeEmpty();
    }

    [Fact]
    public async Task UnwatchedEventDuringAScan_ReachesTheBaselineAfterwards()
    {
        using var fixture = new Fixture(probeSeconds: 0);
        await using var source = fixture.Source;
        var file = await fixture.CreateFileAsync("deleted-during-scan.watched");
        await source.StartAsync(fixture.Context("created"), TestContext.Current.CancellationToken);

        await fixture.StartBlockedScanAsync(file);
        File.Delete(file);
        await fixture.PassMarkerAsync();
        fixture.Release.Set();

        await WaitForAsync(() => !source.SnapshotPathsForTests().Contains(file));
        fixture.Fires.Should().BeEmpty();
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Limit;
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        condition().Should().BeTrue();
    }

    /// <summary>A watched temp directory with a 1 s path timeout.</summary>
    private sealed class Fixture : IDisposable
    {
        private readonly string _directory =
            Path.Combine(Path.GetTempPath(), "nodepilot-slowscan-" + Guid.NewGuid().ToString("N"));
        private readonly SemaphoreSlim _fired = new(0);

        public Fixture(int probeSeconds = 1)
        {
            Directory.CreateDirectory(_directory);
            Source = new FileWatcherTriggerSource(
                NullLogger<FileWatcherTriggerSource>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Trigger:FileWatcher:HealthProbeSeconds"] = probeSeconds.ToString(),
                    ["Trigger:FileWatcher:PathTimeoutSeconds"] = "1",
                }).Build());
        }

        public FileWatcherTriggerSource Source { get; }

        /// <summary>Ends the scans a test blocks.</summary>
        public ManualResetEventSlim Release { get; } = new();

        /// <summary>Deliveries not yet taken by <see cref="NextFireAsync"/>.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> Fires { get; } = new();

        public TriggerContext Context(string watchType = "any") => new()
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "files",
            Config = JsonSerializer.SerializeToElement(
                new { directory = _directory, filter = "*.watched", watchType }),
            OnFire = parameters =>
            {
                // A new file can raise "changed" after "created", depending on the file system.
                if (parameters["fileAction"] == "changed") return Task.CompletedTask;
                Fires.Enqueue(parameters["filePath"]);
                _fired.Release();
                return Task.CompletedTask;
            },
        };

        public async Task<string> CreateFileAsync(string name)
        {
            var path = Path.Combine(_directory, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "x", TestContext.Current.CancellationToken);
            return path;
        }

        public async Task<string> NextFireAsync()
        {
            (await _fired.WaitAsync(Limit, TestContext.Current.CancellationToken)).Should().BeTrue();
            Fires.TryDequeue(out var path).Should().BeTrue();
            return path!;
        }

        /// <summary>Asks for a recovery scan, as a buffer overflow does.</summary>
        public void ReportOverflow() =>
            Source.OnWatcherError(Source, new ErrorEventArgs(new InternalBufferOverflowException("full")));

        /// <summary>Starts a scan that has read <paramref name="seen"/> and then waits for <see cref="Release"/>.</summary>
        public async Task StartBlockedScanAsync(params string[] seen)
        {
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            IEnumerable<string> Scan()
            {
                foreach (var path in seen) yield return path;
                read.TrySetResult();
                Release.Wait();
            }
            Source.SnapshotFiles = (_, _, _, _) => Scan();
            ReportOverflow();
            await read.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        }

        /// <summary>
        /// Raises one watched event and takes its delivery. Events are delivered in order, so
        /// everything the test did before has been handled then.
        /// </summary>
        public async Task PassMarkerAsync(bool renamed = false)
        {
            var marker = Path.Combine(_directory, "marker.watched");
            if (renamed) File.Move(await CreateFileAsync("marker.tmp"), marker);
            else await CreateFileAsync("marker.watched");
            (await NextFireAsync()).Should().Be(marker);
        }

        // The source is disposed first, so nothing uses the directory or the event any more.
        public void Dispose()
        {
            Release.Set();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
