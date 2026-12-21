using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NodePilot.Engine.Security;
using NodePilot.Engine.Tests.Helpers;
using NodePilot.Scheduler;
using NodePilot.Scheduler.Sources;
using Xunit;

namespace NodePilot.Engine.Tests.Triggers;

/// <summary>
/// Black-box tests for <see cref="FileWatcherTriggerSource"/>. Validation paths are pure
/// (no FS interaction) and covered fully. The happy-path uses a real temp directory so
/// FileSystemWatcher actually fires — no good way to mock that without rewriting the source.
///
/// The liveness tests below do not need a real native-handle failure: the exception-to-verdict
/// decision lives in the pure <c>ClassifyWatcherError</c>, and <c>OnWatcherError</c> is internal
/// so the Error event can be driven directly. Likewise the start deadline is tested through
/// <c>RunBoundedAsync</c> rather than against a genuinely unreachable share, which would make the
/// suite depend on how the CI runner's network stack fails.
/// </summary>
public class FileWatcherTriggerSourceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconcile_AfterLinkAdded_RejectsEscapeAndPreservesSnapshot(bool directoryLink)
    {
        using var watched = new TempDirectory();
        using var outside = new TempDirectory();
        var externalFile = Path.Combine(outside.Path, "external.txt");
        await File.WriteAllTextAsync(externalFile, "private");
        var link = Path.Combine(watched.Path, directoryLink ? "link" : "link.txt");
        var fires = new System.Collections.Concurrent.ConcurrentBag<string>();
        await using var source = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance, WithAllowedRoots(watched.Path));
        await source.StartAsync(Ctx(JsonSerializer.Serialize(new
        {
            directory = watched.Path, filter = "*.txt", watchType = "created", includeSubdirectories = true,
        }), parameters => { fires.Add(parameters["filePath"]); return Task.CompletedTask; }), CancellationToken.None);
        try
        {
            if (directoryLink) Directory.CreateSymbolicLink(link, outside.Path);
            else File.CreateSymbolicLink(link, externalFile);
            var reconcile = typeof(FileWatcherTriggerSource).GetMethod("ReconcileAsync",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var run = () => (Task)reconcile.Invoke(source, [CancellationToken.None])!;

            await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reparse point*");
            source.SnapshotPathsForTests().Should().BeEmpty();
            fires.Should().BeEmpty();
        }
        finally
        {
            await source.DisposeAsync();
            if (directoryLink) Directory.Delete(link); else File.Delete(link);
        }
    }

    private static JsonElement Cfg(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>Escapes a Windows path for embedding in a JSON string literal.</summary>
    private static string Esc(string path) => path.Replace("\\", "\\\\");

    private static IConfiguration EmptyConfig() =>
        new ConfigurationBuilder().AddInMemoryCollection().Build();

    private static IConfiguration ConfigWith(params (string key, string val)[] entries)
    {
        var dict = entries.ToDictionary(e => e.key, e => (string?)e.val);
        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    private static IConfiguration WithAllowedRoots(params string[] roots)
    {
        var dict = new Dictionary<string, string?>();
        for (var i = 0; i < roots.Length; i++)
            dict[$"Trigger:FileWatcher:AllowedRoots:{i}"] = roots[i];
        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    private static TriggerContext Ctx(string configJson, Func<Dictionary<string, string>, Task>? onFire = null) => new()
    {
        WorkflowId = Guid.NewGuid(),
        NodeId = "trg",
        Config = Cfg(configJson),
        OnFire = onFire ?? (_ => Task.CompletedTask),
    };

    [Fact]
    public async Task StartAsync_Throws_WhenDirectoryMissing()
    {
        var src = new FileWatcherTriggerSource(NullLogger<FileWatcherTriggerSource>.Instance, EmptyConfig());

        var act = () => src.StartAsync(Ctx("""{}"""), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*'directory' is required*");
    }

    [Fact]
    public async Task StartAsync_Throws_WhenDirectoryIsHardBlockedSystemPath()
    {
        // The hard-blocklist (C:\Windows etc.) prevents a workflow author from pointing the
        // process-identity FSW at sensitive system paths. Default behavior — no opt-in.
        if (!OperatingSystem.IsWindows())
            return; // hard-blocklist is Windows-only

        var src = new FileWatcherTriggerSource(NullLogger<FileWatcherTriggerSource>.Instance, EmptyConfig());

        var act = () => src.StartAsync(Ctx("""{"directory":"C:\\Windows\\System32"}"""), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*system path*");
    }

    [Theory]
    [InlineData(@"C:\PROGRA~1")]
    [InlineData(@"C:\PROGRA~2")]
    public async Task StartAsync_Throws_WhenHardBlockedPathUsesExistingDosShortName(string directory)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(directory)) return;

        // On supported Windows/.NET, GetFullPath expands the existing 8.3 alias before the
        // hard-block comparison. Pin that behavior because FileSystemWatcher itself accepts
        // these aliases and a lexical-only comparison would be bypassable.
        Path.GetFullPath(directory).Should().NotContain("~");
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            EmptyConfig());
        var act = () => src.StartAsync(
            Ctx(JsonSerializer.Serialize(new { directory })),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*system path*");
    }

    [Theory]
    [InlineData(@"\\?\C:\Windows\System32")]
    [InlineData(@"//?/C:/Windows/System32")]
    [InlineData(@"\\.\C:\Windows\System32")]
    [InlineData(@"\??\C:\Windows\System32")]
    public async Task StartAsync_Throws_WhenDirectoryUsesWindowsDeviceNamespace(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;

        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            EmptyConfig());
        var act = () => src.StartAsync(
            Ctx(JsonSerializer.Serialize(new { directory })),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*device namespace*");
    }

    [WindowsFact]
    public async Task StartAsync_Throws_WhenSystemPathUsesLocalAdministrativeShareAliases()
    {
        var systemDirectory = Path.GetFullPath(Environment.SystemDirectory);
        var driveRoot = Path.GetPathRoot(systemDirectory);
        if (string.IsNullOrWhiteSpace(driveRoot) || driveRoot.Length < 2 || driveRoot[1] != ':')
            return;
        var relative = Path.GetRelativePath(driveRoot, systemDirectory);
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "localhost",
            "127.0.0.1",
            "127.0.0.2",
            "[::1]",
            "--1.ipv6-literal.net",
            "0--1.ipv6-literal.net",
            "0-0-0-0-0-0-0-1.ipv6-literal.net",
            "--ffff-127.0.0.1.ipv6-literal.net",
            "0-0-0-0-0-ffff-127.0.0.1.ipv6-literal.net",
            Environment.MachineName,
            Dns.GetHostName(),
        };
        var properties = IPGlobalProperties.GetIPGlobalProperties();
        if (!string.IsNullOrWhiteSpace(properties.HostName) &&
            !string.IsNullOrWhiteSpace(properties.DomainName))
            aliases.Add($"{properties.HostName}.{properties.DomainName}");

        foreach (var alias in aliases.Where(alias => !string.IsNullOrWhiteSpace(alias)))
        {
            var directory = $@"\\{alias}\{char.ToLowerInvariant(driveRoot[0])}$\{relative}";
            FileWatcherPathGuard.CanonicalizeLocalAdministrativeShareForPolicy(
                    directory,
                    rejectUnmappedLocalShare: true)
                .Should().Be(systemDirectory);

            var src = new FileWatcherTriggerSource(
                NullLogger<FileWatcherTriggerSource>.Instance,
                EmptyConfig());
            var act = () => src.StartAsync(
                Ctx(JsonSerializer.Serialize(new { directory })),
                CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*system path*", $"alias '{alias}' names the local system drive");
        }
    }

    [WindowsFact]
    public async Task StartAsync_Throws_WhenActualSystemDirectoryUsesLocalDriveAdminShare()
    {
        var systemDirectory = Path.GetFullPath(Environment.SystemDirectory);
        var driveRoot = Path.GetPathRoot(systemDirectory);
        if (string.IsNullOrWhiteSpace(driveRoot) || driveRoot.Length < 2 || driveRoot[1] != ':')
            return;

        var relative = Path.GetRelativePath(driveRoot, systemDirectory);
        var directory = $@"\\localhost\{char.ToLowerInvariant(driveRoot[0])}$\{relative}";
        FileWatcherPathGuard.CanonicalizeLocalAdministrativeShareForPolicy(
                directory,
                rejectUnmappedLocalShare: true)
            .Should().Be(systemDirectory);

        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            EmptyConfig());
        var act = () => src.StartAsync(
            Ctx(JsonSerializer.Serialize(new { directory })),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*system path*");
    }

    [Theory]
    [InlineData(@"\\localhost\ADMIN$\..\System32")]
    [InlineData(@"\\localhost\ADMIN$\..\..\System32")]
    public async Task StartAsync_Throws_WhenAdminShareParentSegmentsClampAtShareRoot(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;

        FileWatcherPathGuard.CanonicalizeLocalAdministrativeShareForPolicy(
                directory,
                rejectUnmappedLocalShare: true)
            .Should().BeEquivalentTo(Path.GetFullPath(Environment.SystemDirectory));

        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            EmptyConfig());
        var act = () => src.StartAsync(
            Ctx(JsonSerializer.Serialize(new { directory })),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*system path*");
    }

    [WindowsFact]
    public async Task StartAsync_Throws_WhenDriveShareParentSegmentClampsAtShareRoot()
    {
        var systemDirectory = Path.GetFullPath(Environment.SystemDirectory);
        var driveRoot = Path.GetPathRoot(systemDirectory);
        if (string.IsNullOrWhiteSpace(driveRoot) || driveRoot.Length < 2 || driveRoot[1] != ':')
            return;

        var relative = Path.GetRelativePath(driveRoot, systemDirectory);
        var directory = $@"\\localhost\{char.ToLowerInvariant(driveRoot[0])}$\..\{relative}";
        FileWatcherPathGuard.CanonicalizeLocalAdministrativeShareForPolicy(
                directory,
                rejectUnmappedLocalShare: true)
            .Should().Be(systemDirectory);

        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            EmptyConfig());
        var act = () => src.StartAsync(
            Ctx(JsonSerializer.Serialize(new { directory })),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*system path*");
    }

    [Theory]
    [InlineData(@"\\localhost\ADMIN$.")]
    [InlineData(@"\\localhost\ADMIN$ ")]
    public async Task StartAsync_Throws_WhenAdminShareRootHasAcceptedTrailingAlias(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;

        var expectedSystemRoot = Path.GetDirectoryName(Environment.SystemDirectory)!;
        FileWatcherPathGuard.CanonicalizeLocalAdministrativeShareForPolicy(
                directory,
                rejectUnmappedLocalShare: true)
            .Should().Be(Path.GetFullPath(expectedSystemRoot));

        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            EmptyConfig());
        var act = () => src.StartAsync(
            Ctx(JsonSerializer.Serialize(new { directory })),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*system path*");
    }

    [Theory]
    [InlineData(@"\\localhost\c$.")]
    [InlineData(@"\\localhost\c$ ")]
    public void LocalDriveAdminShareRoot_NormalizesAcceptedTrailingAlias(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;

        FileWatcherPathGuard.CanonicalizeLocalAdministrativeShareForPolicy(
                directory,
                rejectUnmappedLocalShare: true)
            .Should().Be(Path.GetFullPath(@"C:\"));
    }

    [WindowsFact]
    public async Task StartAsync_RejectsUnmappedLocalNamedShareEvenWhenConfiguredAsAllowedRoot()
    {
        const string directory = @"\\localhost\Logs";
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            WithAllowedRoots(directory));
        var act = () => src.StartAsync(
            Ctx(JsonSerializer.Serialize(new { directory })),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*local UNC share*cannot be mapped safely*");
    }

    [WindowsFact]
    public async Task StartAsync_RejectsDriveRootThatContainsProtectedSystemTrees()
    {
        var driveRoot = Path.GetPathRoot(Environment.SystemDirectory);
        if (string.IsNullOrWhiteSpace(driveRoot)) return;

        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            EmptyConfig());
        var act = () => src.StartAsync(
            Ctx(JsonSerializer.Serialize(new
            {
                directory = driveRoot,
                includeSubdirectories = true,
            })),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*intersects a system path*");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void LocalAdminShare_WithRepeatedServerShareSeparators_MapsForPolicy(int separators)
    {
        if (!OperatingSystem.IsWindows()) return;

        var systemDirectory = Path.GetFullPath(Environment.SystemDirectory);
        var driveRoot = Path.GetPathRoot(systemDirectory);
        if (string.IsNullOrWhiteSpace(driveRoot) || driveRoot.Length < 2 || driveRoot[1] != ':')
            return;
        var relative = Path.GetRelativePath(driveRoot, systemDirectory);
        var directory = $@"\\localhost{new string('\\', separators)}{char.ToLowerInvariant(driveRoot[0])}$\{relative}";

        FileWatcherPathGuard.CanonicalizeLocalAdministrativeShareForPolicy(
                directory,
                rejectUnmappedLocalShare: true)
            .Should().Be(systemDirectory);
    }

    [WindowsFact]
    public void LocalAdminShare_MapsToWindowsDirectoryForPolicy()
    {
        FileWatcherPathGuard.CanonicalizeLocalAdministrativeShareForPolicy(
                @"\\localhost\ADMIN$\System32",
                rejectUnmappedLocalShare: true)
            .Should().BeEquivalentTo(Path.GetFullPath(Environment.SystemDirectory));
    }

    [WindowsFact]
    public void RemoteAdministrativeUncShare_RemainsRemoteForPolicy()
    {
        const string remote = @"\\nodepilot-remote.example.invalid\c$\Windows\System32";

        FileWatcherPathGuard.CanonicalizeLocalAdministrativeShareForPolicy(
                remote,
                rejectUnmappedLocalShare: true)
            .Should().Be(remote, "remote UNC shares remain a supported FileWatcher target");
    }

    [Fact]
    public async Task StartAsync_AllowsSystemPath_WhenAllowSystemPathsConfigSet()
    {
        // Admin override: AllowSystemPaths=true bypasses the hard-blocklist. We don't want
        // to actually open a watcher on C:\Windows in tests, so we expect a different failure
        // (the directory might not exist for a path we choose, or AllowedRoots check fails).
        // What we're pinning: the hard-blocklist throw does NOT fire when the flag is set.
        if (!OperatingSystem.IsWindows())
            return;

        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            ConfigWith(("Trigger:FileWatcher:AllowSystemPaths", "true")));

        // C:\Windows exists, so we can't rely on DirectoryNotFoundException. Instead, use
        // a plausibly-non-existent system path that gets past the system-path check (because
        // AllowSystemPaths=true) and then trips on the does-not-exist check.
        var nonExistent = @"C:\Windows\NodePilot-Test-DoesNotExist-" + Guid.NewGuid().ToString("N");

        var act = () => src.StartAsync(Ctx($$"""{"directory":"{{nonExistent.Replace("\\", "\\\\")}}"}"""),
            CancellationToken.None);

        // Asserts: not the system-path message — a downstream check fired first.
        await act.Should().ThrowAsync<Exception>()
            .Where(ex => !ex.Message.Contains("system path"));
    }

    [Fact]
    public async Task StartAsync_Throws_WhenDirectoryNotInAllowedRoots()
    {
        // Once AllowedRoots is configured, anything outside is rejected — even directories
        // that exist on disk. Tests this by pointing at the temp folder while AllowedRoots
        // contains only an unrelated directory.
        using var tempDir = new TempDirectory();
        var unrelatedRoot = Path.Combine(Path.GetTempPath(), "nodepilot-allow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(unrelatedRoot);
        try
        {
            var src = new FileWatcherTriggerSource(
                NullLogger<FileWatcherTriggerSource>.Instance,
                WithAllowedRoots(unrelatedRoot));

            var configJson = $$"""{"directory":"{{tempDir.Path.Replace("\\", "\\\\")}}"}""";
            var act = () => src.StartAsync(Ctx(configJson), CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*not within any configured Trigger:FileWatcher:AllowedRoots*");
        }
        finally
        {
            try { Directory.Delete(unrelatedRoot, recursive: true); } catch { }
        }
    }

    [WindowsFact]
    public async Task StartAsync_Throws_WhenAllowedPathResolvesThroughJunctionOutsideRoot()
    {
        var stage = Path.Combine(Path.GetTempPath(), "nodepilot-fw-junction-" + Guid.NewGuid().ToString("N"));
        var allowed = Path.Combine(stage, "allowed");
        var outside = Path.Combine(stage, "outside");
        var link = Path.Combine(allowed, "link");
        Directory.CreateDirectory(allowed);
        Directory.CreateDirectory(outside);
        try
        {
            try
            {
                Directory.CreateSymbolicLink(link, outside);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return; // Windows host without the symlink-development privilege.
            }

            var src = new FileWatcherTriggerSource(
                NullLogger<FileWatcherTriggerSource>.Instance,
                WithAllowedRoots(allowed));
            var act = () => src.StartAsync(
                Ctx($$"""{"directory":"{{Esc(link)}}"}"""),
                CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*reparse point*");
        }
        finally
        {
            try
            {
                if ((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(link);
            }
            catch { }
            try { Directory.Delete(stage, recursive: true); } catch { }
        }
    }

    [WindowsFact]
    public async Task StartAsync_WithRecursiveWatchRejectsNestedJunction()
    {
        var stage = Path.Combine(Path.GetTempPath(), "nodepilot-fw-subtree-link-" + Guid.NewGuid().ToString("N"));
        var watched = Path.Combine(stage, "watched");
        var outside = Path.Combine(stage, "outside");
        var link = Path.Combine(watched, "nested-link");
        Directory.CreateDirectory(watched);
        Directory.CreateDirectory(outside);
        try
        {
            try { Directory.CreateSymbolicLink(link, outside); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return;
            }

            var src = new FileWatcherTriggerSource(
                NullLogger<FileWatcherTriggerSource>.Instance,
                EmptyConfig());
            var act = () => src.StartAsync(
                Ctx($$"""{"directory":"{{Esc(watched)}}","includeSubdirectories":true}"""),
                CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*watched tree contains reparse point*");
        }
        finally
        {
            try
            {
                if ((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(link);
            }
            catch { }
            try { Directory.Delete(stage, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AllowedRoots_HigherPriorityProviderRevokesLowerArrayEntry()
    {
        using var allowed = new TempDirectory();
        using var revoked = new TempDirectory();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Trigger:FileWatcher:AllowedRoots:0"] = allowed.Path,
                ["Trigger:FileWatcher:AllowedRoots:1"] = revoked.Path,
            })
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Trigger:FileWatcher:AllowedRoots:0"] = allowed.Path,
            })
            .Build();
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            config);

        var act = () => src.StartAsync(
            Ctx($$"""{"directory":"{{Esc(revoked.Path)}}"}"""),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not within any configured Trigger:FileWatcher:AllowedRoots*");
    }

    [Fact]
    public async Task StartAsync_Throws_WhenDirectoryDoesNotExist()
    {
        var nonExistent = Path.Combine(Path.GetTempPath(), "nodepilot-missing-" + Guid.NewGuid().ToString("N"));
        var src = new FileWatcherTriggerSource(NullLogger<FileWatcherTriggerSource>.Instance, EmptyConfig());

        var configJson = $$"""{"directory":"{{nonExistent.Replace("\\", "\\\\")}}"}""";
        var act = () => src.StartAsync(Ctx(configJson), CancellationToken.None);

        await act.Should().ThrowAsync<DirectoryNotFoundException>()
            .WithMessage("*does not exist*");
    }

    [Fact]
    public async Task StartAsync_FiresOnFire_WhenFileCreatedInWatchedDirectory()
    {
        // Smoke test: spin up the watcher on a real temp dir, drop a file, expect OnFire
        // to land within a few seconds. This is the "trigger source actually integrates with
        // FileSystemWatcher" check — the validation tests above don't exercise the
        // subscription wiring at all.
        using var tempDir = new TempDirectory();

        var fired = new TaskCompletionSource<Dictionary<string, string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var src = new FileWatcherTriggerSource(NullLogger<FileWatcherTriggerSource>.Instance, EmptyConfig());
        var ctx = Ctx(
            $$"""{"directory":"{{tempDir.Path.Replace("\\", "\\\\")}}","filter":"*.txt","watchType":"created"}""",
            onFire: parameters =>
            {
                fired.TrySetResult(parameters);
                return Task.CompletedTask;
            });

        try
        {
            await src.StartAsync(ctx, CancellationToken.None);

            // Brief delay for the watcher to fully arm; FSW occasionally drops the very first
            // event if a file is written immediately on Windows.
            await Task.Delay(150);
            await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "hello.txt"), "hi");

            var result = await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));

            result.Should().ContainKey("filePath");
            result.Should().ContainKey("fileAction");
            result["fileAction"].Should().Be("created");
            result["filePath"].Should().EndWith("hello.txt");
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task StartAsync_DoesNotDeliverAFileCreatedWhileTheSourceWasOffline()
    {
        // Was the opposite assertion until missed windows stopped being replayed: a restart after
        // a long outage turned every file that had landed meanwhile into a run, all at once.
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "offline.txt");
        await File.WriteAllTextAsync(path, "arrived during downtime");
        var delivered = 0;
        var context = Ctx(
            $$"""{"directory":"{{Esc(tempDir.Path)}}","filter":"*.txt","watchType":"created"}""");
        context = new TriggerContext
        {
            WorkflowId = context.WorkflowId,
            NodeId = context.NodeId,
            Config = context.Config,
            OnFire = context.OnFire,
            ReadCheckpoint = () => Task.FromResult<TriggerCheckpoint?>(new TriggerCheckpoint("{}", "seed")),
            SaveCheckpoint = _ => Task.FromResult(true),
            OnDurableFire = _ => { Interlocked.Increment(ref delivered); return Task.FromResult(true); },
        };
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            ConfigWith(("Trigger:FileWatcher:HealthProbeSeconds", "0")));

        try
        {
            await src.StartAsync(context, CancellationToken.None);
            await Task.Delay(TimeSpan.FromSeconds(1));

            Volatile.Read(ref delivered).Should().Be(0);
            src.SnapshotPathsForTests().Should().Contain(path,
                "the file belongs to the new baseline instead of becoming a run");
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_IsSafe_WhenStartAsyncWasNeverCalled()
    {
        var src = new FileWatcherTriggerSource(NullLogger<FileWatcherTriggerSource>.Instance, EmptyConfig());

        await src.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_StopsFurtherEvents()
    {
        // After Dispose, the FSW must be torn down so a subsequent file create doesn't
        // sneak through into OnFire — would leak goroutines into later tests.
        using var tempDir = new TempDirectory();
        var fireCount = 0;

        var src = new FileWatcherTriggerSource(NullLogger<FileWatcherTriggerSource>.Instance, EmptyConfig());
        var ctx = Ctx(
            $$"""{"directory":"{{tempDir.Path.Replace("\\", "\\\\")}}","filter":"*.txt"}""",
            onFire: _ =>
            {
                Interlocked.Increment(ref fireCount);
                return Task.CompletedTask;
            });

        await src.StartAsync(ctx, CancellationToken.None);
        await src.DisposeAsync();

        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "after-dispose.txt"), "x");
        await Task.Delay(750); // longer than the 500ms debounce; if the watcher is alive we'd see at least one fire.

        fireCount.Should().Be(0);
    }

    // ---- liveness: a watcher whose path died must report itself unhealthy ----

    [Fact]
    public void ClassifyWatcherError_ReturnsNull_ForInternalBufferOverflow()
    {
        // Overflow is survivable: the runtime re-issues ReadDirectoryChangesW, so the watcher
        // keeps running. Faulting here would make the orchestrator dispose and re-create the
        // source in a loop under sustained churn — losing more events than the overflow did.
        FileWatcherTriggerSource.ClassifyWatcherError(new InternalBufferOverflowException("full"))
            .Should().BeNull();
    }

    [Fact]
    public void ClassifyWatcherError_ReturnsReason_ForNativeHandleFailure()
    {
        // ERROR_NETNAME_DELETED (64) — what Windows reports when a watched UNC share vanishes.
        var reason = FileWatcherTriggerSource.ClassifyWatcherError(new Win32Exception(64));

        reason.Should().NotBeNull();
        reason.Should().Contain(nameof(Win32Exception));
    }

    [Fact]
    public async Task Health_IsHealthy_AfterSuccessfulStart()
    {
        using var tempDir = new TempDirectory();
        var src = new FileWatcherTriggerSource(NullLogger<FileWatcherTriggerSource>.Instance, EmptyConfig());

        try
        {
            await src.StartAsync(Ctx($$"""{"directory":"{{Esc(tempDir.Path)}}"}"""), CancellationToken.None);

            src.Health.IsHealthy.Should().BeTrue();
            src.Health.Reason.Should().BeNull();
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task OnWatcherError_MarksUnhealthy_ForNativeHandleFailure()
    {
        // The scenario this whole mechanism exists for: the share disappears at runtime, FSW
        // raises Error, the watcher is dead. Without the fault flag the orchestrator would keep
        // the corpse registered forever and never notice the share coming back.
        using var tempDir = new TempDirectory();
        var src = new FileWatcherTriggerSource(NullLogger<FileWatcherTriggerSource>.Instance, EmptyConfig());

        try
        {
            await src.StartAsync(Ctx($$"""{"directory":"{{Esc(tempDir.Path)}}"}"""), CancellationToken.None);

            src.OnWatcherError(this, new ErrorEventArgs(new Win32Exception(64)));

            src.Health.IsHealthy.Should().BeFalse();
            src.Health.Reason.Should().Contain(nameof(Win32Exception));
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task OnWatcherError_StaysHealthy_ForBufferOverflow()
    {
        // Anti-flap pin: an overflow must never cost the source its registration.
        using var tempDir = new TempDirectory();
        var src = new FileWatcherTriggerSource(NullLogger<FileWatcherTriggerSource>.Instance, EmptyConfig());

        try
        {
            await src.StartAsync(Ctx($$"""{"directory":"{{Esc(tempDir.Path)}}"}"""), CancellationToken.None);

            src.OnWatcherError(this, new ErrorEventArgs(new InternalBufferOverflowException("full")));

            src.Health.IsHealthy.Should().BeTrue();
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task OnWatcherError_KeepsFirstFaultReason_WhenErrorsRepeat()
    {
        // The first fault is the diagnostic one. Later noise on the way down must not overwrite
        // what the operator sees in the eviction log line.
        using var tempDir = new TempDirectory();
        var src = new FileWatcherTriggerSource(NullLogger<FileWatcherTriggerSource>.Instance, EmptyConfig());

        try
        {
            await src.StartAsync(Ctx($$"""{"directory":"{{Esc(tempDir.Path)}}"}"""), CancellationToken.None);

            src.OnWatcherError(this, new ErrorEventArgs(new Win32Exception(64)));
            var first = src.Health.Reason;
            src.OnWatcherError(this, new ErrorEventArgs(new IOException("later noise")));

            src.Health.Reason.Should().Be(first);
            src.Health.Reason.Should().NotContain("later noise");
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    // ---- bounded start: an unreachable share must not stall trigger reconciliation ----

    [Fact]
    public async Task RunBoundedAsync_ReturnsResult_WhenWorkCompletesInTime()
    {
        var result = await FileWatcherTriggerSource.RunBoundedAsync(
            () => 42, TimeSpan.FromSeconds(30), disposeAbandoned: null, CancellationToken.None);

        result.Should().Be(42);
    }

    [Fact]
    public async Task RunBoundedAsync_RunsWorkOffTheThreadPool()
    {
        var onPoolThread = await FileWatcherTriggerSource.RunBoundedAsync(
            () => Thread.CurrentThread.IsThreadPoolThread, TimeSpan.FromSeconds(30),
            disposeAbandoned: null, CancellationToken.None);

        onPoolThread.Should().BeFalse(
            "the deadline must not include the wait for a pool thread, and a hung call must not hold one");
    }

    [Fact]
    public async Task RunBoundedAsync_CancellationDisposesLateResultExactlyOnce()
    {
        using var release = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCount = 0;
        var pending = FileWatcherTriggerSource.RunBoundedAsync(
            () => { started.SetResult(); release.Wait(TimeSpan.FromSeconds(30)); return new object(); },
            TimeSpan.FromSeconds(30),
            _ => { Interlocked.Increment(ref disposeCount); disposed.SetResult(); }, cts.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cts.Cancel();
            var act = async () => await pending;
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally { release.Set(); }
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        disposeCount.Should().Be(1);
    }

    [Fact]
    public async Task RunBoundedAsync_Throws_AndDisposesAbandonedResult_WhenWorkExceedsDeadline()
    {
        // Stands in for a Directory.Exists / CreateFile hanging on a dead SMB redirector: the
        // orchestrator registers triggers sequentially, so this must fail fast rather than block
        // every other workflow's triggers. And whatever the abandoned work eventually produces
        // has to be released — an armed watcher nobody owns would keep firing forever.
        using var release = new ManualResetEventSlim(false);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var act = () => FileWatcherTriggerSource.RunBoundedAsync(
            () => { release.Wait(TimeSpan.FromSeconds(30)); return new object(); },
            TimeSpan.FromMilliseconds(50),
            _ => disposed.TrySetResult(),
            CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();

        release.Set();
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // ---- health probe: catches a path that vanished without the watcher raising Error ----

    /// <summary>Polls <see cref="FileWatcherTriggerSource.Health"/> until it faults or time runs
    /// out.</summary>
    private static async Task<TriggerHealth> WaitForFaultAsync(FileWatcherTriggerSource src, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!src.Health.IsHealthy) return src.Health;
            await Task.Delay(25);
        }
        return src.Health;
    }

    /// <summary>
    /// Starts a source whose reachability check is driven by <paramref name="reachable"/> instead
    /// of the real filesystem. The scenario the probe covers — a host gone so hard the pending
    /// change notification is never completed — cannot be staged locally: deleting the watched
    /// directory raises an FSW Error, so the primary fault path fires first and hides the probe.
    ///
    /// The registration check goes through the same seam, so this absorbs that first call and
    /// answers it reachable. <paramref name="reachable"/> therefore only ever sees probe calls,
    /// and a test can express "healthy at start, gone afterwards" as a plain constant.
    /// </summary>
    private static async Task<FileWatcherTriggerSource> StartWithProbeAsync(
        TempDirectory tempDir, int probeSeconds, Func<string, bool> reachable)
    {
        var startupCheckDone = 0;
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            ConfigWith(("Trigger:FileWatcher:HealthProbeSeconds", probeSeconds.ToString())))
        {
            DirectoryProbe = dir =>
                Interlocked.Exchange(ref startupCheckDone, 1) == 0 || reachable(dir),
        };
        await src.StartAsync(Ctx($$"""{"directory":"{{Esc(tempDir.Path)}}"}"""), CancellationToken.None);
        return src;
    }

    [Fact]
    public async Task Health_BecomesUnhealthy_WhenWatchedDirectoryDisappears_WithoutTheProbe()
    {
        // End-to-end pin of the real mechanism against an actual FileSystemWatcher: pulling the
        // watched directory out from under it raises Error, which must fault the source. The probe
        // is off, so only the Error path can produce this — the same path a vanishing UNC share
        // takes, without needing a network in the test suite.
        var tempDir = new TempDirectory();
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            ConfigWith(("Trigger:FileWatcher:HealthProbeSeconds", "0")));

        try
        {
            await src.StartAsync(Ctx($$"""{"directory":"{{Esc(tempDir.Path)}}"}"""), CancellationToken.None);
            src.Health.IsHealthy.Should().BeTrue();

            tempDir.Dispose();

            var health = await WaitForFaultAsync(src, TimeSpan.FromSeconds(10));

            health.IsHealthy.Should().BeFalse();
            health.Reason.Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            await src.DisposeAsync();
            tempDir.Dispose();
        }
    }

    [Fact]
    public async Task HealthProbe_MarksUnhealthy_AfterPathBecomesUnreachable()
    {
        // Without this backstop, a watcher that went deaf without raising Error would report
        // healthy forever while nothing watches the drop folder any more.
        using var tempDir = new TempDirectory();
        var src = await StartWithProbeAsync(tempDir, probeSeconds: 1, reachable: _ => false);

        try
        {
            var health = await WaitForFaultAsync(src, TimeSpan.FromSeconds(20));

            health.IsHealthy.Should().BeFalse();
            health.Reason.Should().Contain("unreachable");
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task StartAsync_Throws_WhenReachabilityCheckExceedsDeadline()
    {
        // A path that hangs instead of answering — an unreachable SMB host does not send a reset,
        // so the redirector just blocks. Registration must give up rather than hold the
        // orchestrator's sequential sync pass hostage on behalf of one workflow.
        using var tempDir = new TempDirectory();
        using var release = new ManualResetEventSlim(false);
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            ConfigWith(("Trigger:FileWatcher:PathTimeoutSeconds", "1")))
        {
            DirectoryProbe = _ => { release.Wait(TimeSpan.FromSeconds(30)); return true; },
        };

        try
        {
            var act = () => src.StartAsync(Ctx($$"""{"directory":"{{Esc(tempDir.Path)}}"}"""), CancellationToken.None);

            await act.Should().ThrowAsync<TimeoutException>().WithMessage("*did not respond within*");
        }
        finally
        {
            release.Set(); // let the abandoned thread unwind before the test process moves on
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task HealthProbe_TreatsATimedOutCheckAsUnreachable()
    {
        // Same hang, but after the watcher is already running: the probe must not sit there
        // forever, and a check that never answers is exactly as bad as one that answers "gone".
        using var tempDir = new TempDirectory();
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            ConfigWith(
                ("Trigger:FileWatcher:HealthProbeSeconds", "1"),
                ("Trigger:FileWatcher:PathTimeoutSeconds", "1")))
        {
            // First call is the registration check; every probe afterwards hangs.
            DirectoryProbe = _ =>
            {
                if (Interlocked.Increment(ref calls) > 1) release.Wait(TimeSpan.FromSeconds(30));
                return true;
            },
        };

        try
        {
            await src.StartAsync(Ctx($$"""{"directory":"{{Esc(tempDir.Path)}}"}"""), CancellationToken.None);

            var health = await WaitForFaultAsync(src, TimeSpan.FromSeconds(25));

            health.IsHealthy.Should().BeFalse();
            health.Reason.Should().Contain("unreachable");
        }
        finally
        {
            release.Set();
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task HealthProbe_StaysHealthy_ForSingleTransientFailure()
    {
        // One failed probe must not evict a healthy watcher — that would cause exactly the event
        // loss the probe exists to prevent. Only ProbeFailuresBeforeFault in a row counts.
        using var tempDir = new TempDirectory();
        var probes = 0;
        var src = await StartWithProbeAsync(tempDir, probeSeconds: 1,
            reachable: _ => Interlocked.Increment(ref probes) != 1); // only the first probe fails

        try
        {
            // Wait for the ticks instead of assuming a wall-clock span produces them: a loaded
            // runner delays a 1 s timer enough that four seconds yield only two probes, which
            // reads as an eviction bug when it is just scheduling.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (Volatile.Read(ref probes) <= 2 && DateTime.UtcNow < deadline)
                await Task.Delay(100);

            probes.Should().BeGreaterThan(2, "the probe should have run past the single failure");
            src.Health.IsHealthy.Should().BeTrue();
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_StopsHealthProbe()
    {
        // A probe surviving disposal would keep a timer alive per re-created source and keep
        // touching a path the orchestrator has long moved on from.
        using var tempDir = new TempDirectory();
        var probes = 0;
        var src = await StartWithProbeAsync(tempDir, probeSeconds: 1,
            reachable: _ => { Interlocked.Increment(ref probes); return true; });

        await Task.Delay(TimeSpan.FromSeconds(1.5));
        await src.DisposeAsync();
        var afterDispose = Volatile.Read(ref probes);

        await Task.Delay(TimeSpan.FromSeconds(2.5));

        Volatile.Read(ref probes).Should().Be(afterDispose);
    }

    [Fact]
    public async Task StartAsync_SkipsHealthProbe_WhenIntervalIsZero()
    {
        using var tempDir = new TempDirectory();
        var probes = 0;
        var src = await StartWithProbeAsync(tempDir, probeSeconds: 0,
            reachable: _ => { Interlocked.Increment(ref probes); return false; });

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2));

            Volatile.Read(ref probes).Should().Be(0);
            src.Health.IsHealthy.Should().BeTrue();
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    /// <summary>
    /// Disposable temp directory wrapper. Cleans up the directory tree on Dispose, even
    /// when the test threw mid-way — important because per-test temp dirs accumulate
    /// quickly on a CI runner if leftover.
    /// </summary>
    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "nodepilot-fw-test-" + Guid.NewGuid().ToString("N"));

        public TempDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { /* best-effort */ }
        }
    }

    // ------------------------------------- changes made while down are skipped, never replayed

    [Fact]
    public async Task StartAsync_WithStaleSnapshot_DeliversNothingAndRebaselines()
    {
        // Files created while the source was not running used to be replayed from the stored
        // snapshot on the next start. They are now folded into a fresh baseline instead.
        using var tempDir = new TempDirectory();
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "arrived-while-down.txt"), "x");

        var delivered = 0;
        var saved = new List<TriggerCheckpoint>();
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = Cfg($$"""{"directory":"{{Esc(tempDir.Path)}}","watchType":"created"}"""),
            OnFire = _ => Task.CompletedTask,
            OnDurableFire = _ => { delivered++; return Task.FromResult(true); },
            // An empty snapshot: from the cursor's point of view the file did not exist.
            ReadCheckpoint = () => Task.FromResult<TriggerCheckpoint?>(
                new TriggerCheckpoint("{}", "prev")),
            SaveCheckpoint = cp => { saved.Add(cp); return Task.FromResult(true); },
        };
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance, EmptyConfig());

        await src.StartAsync(ctx, CancellationToken.None);
        await src.DisposeAsync();

        delivered.Should().Be(0, "changes from the downtime window are skipped");
        saved.Should().ContainSingle();
        saved[0].Position.Should().Contain("arrived-while-down.txt",
            "the fresh snapshot becomes the baseline, or the next start diffs against a stale one");
    }

    [Fact]
    public async Task StartAsync_WhenSnapshotCannotBeAdvanced_DoesNotGoLive()
    {
        using var tempDir = new TempDirectory();
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = Cfg($$"""{"directory":"{{Esc(tempDir.Path)}}"}"""),
            OnFire = _ => Task.CompletedTask,
            ReadCheckpoint = () => Task.FromResult<TriggerCheckpoint?>(
                new TriggerCheckpoint("{}", "prev")),
            SaveCheckpoint = _ => Task.FromResult(false),
        };
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance, EmptyConfig());

        var act = () => src.StartAsync(ctx, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*could not be advanced*");
        await src.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_FileCreatedAfterStart_IsDeliveredAndNotPartOfTheBaseline()
    {
        // Asserted on the delivery rather
        // than on the snapshot: an accepted delivery folds the path into the snapshot too, so
        // reading the snapshot races the watcher.
        using var tempDir = new TempDirectory();
        var delivered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = Cfg($$"""{"directory":"{{Esc(tempDir.Path)}}","filter":"*.txt","watchType":"created"}"""),
            OnFire = _ => Task.CompletedTask,
            OnDurableFire = signal =>
            {
                delivered.TrySetResult(signal.Parameters.GetValueOrDefault("filePath", ""));
                return Task.FromResult(true);
            },
            ReadCheckpoint = () => Task.FromResult<TriggerCheckpoint?>(null),
            InitializeCheckpoint = _ => Task.FromResult(true),
            SaveCheckpoint = _ => Task.FromResult(true),
        };
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            ConfigWith(("Trigger:FileWatcher:HealthProbeSeconds", "0")));

        try
        {
            await src.StartAsync(ctx, CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "after-start.txt"), "x");

            var path = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            path.Should().EndWith("after-start.txt",
                "a file created after arming is a real change, not part of the baseline");
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    // ------------------------------------- non-firing events stay in memory until a fire/reconcile

    [Fact]
    public async Task NonFiringEvents_DoNotSaveCheckpointPerEvent_NextFirePersistsThem()
    {
        using var tempDir = new TempDirectory();
        var dataPath = Path.Combine(tempDir.Path, "data.txt");
        await File.WriteAllTextAsync(dataPath, "start");
        var saves = 0;
        var sentinel = new TaskCompletionSource<TriggerSignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = Cfg($$"""{"directory":"{{Esc(tempDir.Path)}}","filter":"*.txt","watchType":"created"}"""),
            OnFire = _ => Task.CompletedTask,
            OnDurableFire = signal =>
            {
                if (signal.Parameters.GetValueOrDefault("filePath", "").EndsWith("sentinel.txt", StringComparison.OrdinalIgnoreCase))
                    sentinel.TrySetResult(signal);
                return Task.FromResult(true);
            },
            ReadCheckpoint = () => Task.FromResult<TriggerCheckpoint?>(null),
            InitializeCheckpoint = _ => Task.FromResult(true),
            SaveCheckpoint = _ => { Interlocked.Increment(ref saves); return Task.FromResult(true); },
        };
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            ConfigWith(("Trigger:FileWatcher:HealthProbeSeconds", "0")));

        try
        {
            await src.StartAsync(ctx, CancellationToken.None);
            for (var i = 0; i < 40; i++) await File.AppendAllTextAsync(dataPath, "x");
            var finalLength = new FileInfo(dataPath).Length;
            // Deliveries run one at a time in event order, so the sentinel's fire comes after
            // every Changed event above.
            await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "sentinel.txt"), "s");

            var signal = await sentinel.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Volatile.Read(ref saves).Should().Be(0,
                "Changed events do not fire for watchType=created and must not each write the checkpoint");
            StampLength(signal.Position, "data.txt").Should().Be(finalLength,
                "the fire's position carries the in-memory baseline including the earlier changes");
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task Reconcile_WithUnsavedNonFiringChange_SavesBaselineOnce()
    {
        using var tempDir = new TempDirectory();
        var dataPath = Path.Combine(tempDir.Path, "data.txt");
        await File.WriteAllTextAsync(dataPath, "start");
        var saved = new System.Collections.Concurrent.ConcurrentQueue<TriggerCheckpoint>();
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = Cfg($$"""{"directory":"{{Esc(tempDir.Path)}}","filter":"*.txt","watchType":"created"}"""),
            OnFire = _ => Task.CompletedTask,
            OnDurableFire = _ => Task.FromResult(true),
            ReadCheckpoint = () => Task.FromResult<TriggerCheckpoint?>(null),
            InitializeCheckpoint = _ => Task.FromResult(true),
            SaveCheckpoint = cp => { saved.Enqueue(cp); return Task.FromResult(true); },
        };
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            ConfigWith(("Trigger:FileWatcher:HealthProbeSeconds", "0")));

        try
        {
            await src.StartAsync(ctx, CancellationToken.None);
            await File.AppendAllTextAsync(dataPath, "changed");
            var finalLength = new FileInfo(dataPath).Length;
            // Apply the change the way a raw Changed event does. Afterwards the baseline matches
            // the disk, so only the pending-change flag can make the reconcile pass write.
            await InvokePrivateAsync(src, "DeliverObservedAsync",
                "changed", dataPath, null, false, 1L, "test-change", new Dictionary<string, string>());
            saved.Should().BeEmpty("a non-firing event only updates the in-memory baseline");

            await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);
            await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

            saved.Should().ContainSingle("the first pass writes the pending change, the second has nothing to write");
            StampLength(saved.Single().Position, "data.txt").Should().Be(finalLength);
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task DebouncedChange_UpdatesSnapshot_SoReconcileDoesNotDeliverTheWriteAgain()
    {
        using var tempDir = new TempDirectory();
        var dataPath = Path.Combine(tempDir.Path, "data.txt");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = Cfg($$"""{"directory":"{{Esc(tempDir.Path)}}","filter":"*.txt","watchType":"any"}"""),
            OnFire = _ => Task.CompletedTask,
            OnDurableFire = signal => { deliveries.Enqueue(signal); return Task.FromResult(true); },
            ReadCheckpoint = () => Task.FromResult<TriggerCheckpoint?>(null),
            InitializeCheckpoint = _ => Task.FromResult(true),
            SaveCheckpoint = _ => Task.FromResult(true),
        };
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            ConfigWith(("Trigger:FileWatcher:HealthProbeSeconds", "0")));

        try
        {
            await src.StartAsync(ctx, CancellationToken.None);
            // Raise the events by hand so the native watcher's own timing cannot add or drop any.
            var watcher = (FileSystemWatcher)typeof(FileWatcherTriggerSource)
                .GetField("_watcher", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(src)!;
            watcher.EnableRaisingEvents = false;
            void Raise(string method, WatcherChangeTypes kind) => typeof(FileSystemWatcher)
                .GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(watcher, [new FileSystemEventArgs(kind, tempDir.Path, "data.txt")]);

            await File.WriteAllTextAsync(dataPath, "1");
            Raise("OnCreated", WatcherChangeTypes.Created);
            await WaitUntilAsync(() => deliveries.Count == 1);

            // Pin the change inside the 500 ms debounce window regardless of how long the
            // first delivery took on this machine.
            var lastFire = (System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)typeof(FileWatcherTriggerSource)
                .GetField("_lastFirePerPath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(src)!;
            lastFire[dataPath] = DateTime.UtcNow.AddMinutes(5);
            await File.AppendAllTextAsync(dataPath, "2222");
            Raise("OnChanged", WatcherChangeTypes.Changed);

            await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

            deliveries.Should().ContainSingle("one write within the debounce window starts the workflow once");
            deliveries.Single().Parameters["fileAction"].Should().Be("created");
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    // ------------------------------------- one change seen by the watcher and by reconciliation

    [Fact]
    public async Task Reconcile_WhenTheWatcherReportsTheSameArrivalDuringTheScan_DeliversItOnce()
    {
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "arrival.txt");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(tempDir.Path, "created", deliveries);

        try
        {
            await File.WriteAllTextAsync(path, "x");
            ReportDuringNextScan(src, () =>
                RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, tempDir.Path, "arrival.txt"));

            await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);
            // Queues behind the watcher's delivery, so it returns only after that delivery ran.
            await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

            deliveries.Should().ContainSingle("the watcher and the scan observed one arrival");
            deliveries.Single().Parameters["filePath"].Should().Be(path);
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task Reconcile_AfterDedupingAnArrival_StillDeliversTheNextArrivalAtTheSamePath()
    {
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "arrival.txt");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(tempDir.Path, "created", deliveries);

        try
        {
            await File.WriteAllTextAsync(path, "x");
            ReportDuringNextScan(src, () =>
                RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, tempDir.Path, "arrival.txt"));
            await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);
            await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);
            deliveries.Should().ContainSingle();

            // The file is processed and removed, then the same file is dropped again: identical
            // size and timestamp, outside the debounce window.
            var stamp = File.GetLastWriteTimeUtc(path);
            File.Delete(path);
            RaiseWatcherEvent(watcher, "OnDeleted", WatcherChangeTypes.Deleted, tempDir.Path, "arrival.txt");
            await File.WriteAllTextAsync(path, "x");
            File.SetLastWriteTimeUtc(path, stamp);
            LastFirePerPath(src).Clear();
            RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, tempDir.Path, "arrival.txt");
            await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

            deliveries.Should().HaveCount(2, "a second arrival is a new change, even with identical content");
            deliveries.Should().OnlyContain(signal => signal.Parameters["fileAction"] == "created");
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    [Fact]
    public async Task Reconcile_ForAChangeTheWatcherMissed_StillDeliversTheNextReportedChange()
    {
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "data.txt");
        await File.WriteAllTextAsync(path, "start");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(tempDir.Path, "changed", deliveries);

        try
        {
            // No event for this write, as after a buffer overflow: only reconciliation sees it.
            await File.AppendAllTextAsync(path, "1");
            await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);
            deliveries.Should().ContainSingle();

            await File.AppendAllTextAsync(path, "22");
            RaiseWatcherEvent(watcher, "OnChanged", WatcherChangeTypes.Changed, tempDir.Path, "data.txt");
            await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

            deliveries.Should().HaveCount(2, "the later write is reported after the reconciled delivery finished");
            deliveries.Should().OnlyContain(signal => signal.Parameters["fileAction"] == "changed");
        }
        finally
        {
            await src.DisposeAsync();
        }
    }

    // ------------------------------------------------------------- one file, one delivery

    [Theory]
    [InlineData("created")]
    [InlineData("changed")]
    public async Task ReportArrivingAfterReconciliationDeliveredTheChange_IsNotDeliveredAgain(string watchType)
    {
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "order.txt");
        if (watchType == "changed") await File.WriteAllTextAsync(path, "start");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(tempDir.Path, watchType, deliveries);
        await using var _ = src;

        await File.AppendAllTextAsync(path, "order");
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);
        deliveries.Should().ContainSingle();

        if (watchType == "created")
        {
            // Still being written when the late report arrives.
            await File.AppendAllTextAsync(path, "more");
            RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, tempDir.Path, "order.txt");
        }
        else RaiseWatcherEvent(watcher, "OnChanged", WatcherChangeTypes.Changed, tempDir.Path, "order.txt");
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

        deliveries.Should().ContainSingle("the watcher reported the same change late");
    }

    [Fact]
    public async Task FileNotReadableWhenReported_IsNotDeliveredAgainByReconciliation()
    {
        using var tempDir = new TempDirectory();
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(tempDir.Path, "created", deliveries);
        await using var _ = src;

        // A share can still answer "not found" for a moment after it reported the file.
        RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, tempDir.Path, "order.txt");
        await WaitUntilAsync(() => deliveries.Count == 1);
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "order.txt"), "order");
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

        deliveries.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessedFileRenamed_IsNotDeliveredUnderItsNewName(bool reportedDuringScan)
    {
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "order.txt");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(tempDir.Path, "created", deliveries);
        await using var _ = src;
        await File.WriteAllTextAsync(path, "order");
        RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, tempDir.Path, "order.txt");
        await WaitUntilAsync(() => deliveries.Count == 1);

        void Rename() => File.Move(path, Path.Combine(tempDir.Path, "order.done.txt"));
        if (reportedDuringScan)
            ReportDuringNextScan(src, () => { Rename(); RaiseRenamed(watcher, tempDir.Path, "order.done.txt", "order.txt"); });
        else Rename(); // The report is lost, as after a buffer overflow.
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

        deliveries.Should().ContainSingle("the renamed file was already processed");
        src.SnapshotPathsForTests().Should().Equal(Path.Combine(tempDir.Path, "order.done.txt"));
    }

    [Fact]
    public async Task ProcessedFileChangedAndRenamed_WithBothReportsLost_IsNotDeliveredUnderItsNewName()
    {
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "order.txt");
        var renamed = Path.Combine(tempDir.Path, "order.done.txt");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(tempDir.Path, "created", deliveries);
        await using var _ = src;
        await File.WriteAllTextAsync(path, "");
        RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, tempDir.Path, "order.txt");
        await WaitUntilAsync(() => deliveries.Count == 1);

        await File.WriteAllTextAsync(path, "order");
        File.Move(path, renamed);
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);
        // The same once more, now for a name the scan has taken over.
        await File.AppendAllTextAsync(renamed, "more");
        File.Move(renamed, Path.Combine(tempDir.Path, "order.archived.txt"));
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

        deliveries.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessedFileRenamedWhileTheScanReadsBothNames_IsNotDeliveredAgain(bool knownBeforeStart)
    {
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "order.txt");
        var renamed = Path.Combine(tempDir.Path, "order.done.txt");
        if (knownBeforeStart) await File.WriteAllTextAsync(path, "order");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(tempDir.Path, "created", deliveries);
        await using var _ = src;
        if (!knownBeforeStart)
        {
            await File.WriteAllTextAsync(path, "order");
            RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, tempDir.Path, "order.txt");
            await WaitUntilAsync(() => deliveries.Count == 1);
        }
        IEnumerable<string> Scan()
        {
            yield return path;
            File.Move(path, renamed); // The report is lost.
            yield return renamed;
        }
        var scan = src.SnapshotFiles;
        src.SnapshotFiles = (_, _, _, _) => Scan();
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);
        src.SnapshotFiles = scan;
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

        deliveries.Should().HaveCount(knownBeforeStart ? 0 : 1);
        src.SnapshotPathsForTests().Should().Equal(renamed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissedFileRenamedWhileTheScanReadsBothNames_IsDeliveredOnce(bool renameReported)
    {
        using var tempDir = new TempDirectory();
        var oldPath = Path.Combine(tempDir.Path, "order.part.txt");
        var newPath = Path.Combine(tempDir.Path, "order.txt");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(tempDir.Path, "created", deliveries);
        await using var _ = src;
        await File.WriteAllTextAsync(oldPath, "order");
        IEnumerable<string> Scan()
        {
            yield return oldPath;
            File.Move(oldPath, newPath);
            if (renameReported) RaiseRenamed(watcher, tempDir.Path, "order.txt", "order.part.txt");
            yield return newPath;
        }
        var scan = src.SnapshotFiles;
        src.SnapshotFiles = (_, _, _, _) => Scan();
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);
        src.SnapshotFiles = scan;
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

        deliveries.Should().ContainSingle().Which.Parameters["filePath"].Should().Be(newPath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeliveryWithUnknownOutcome_IsRepeatedWithTheSameEventKey(bool watcherReportsItLater)
    {
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "order.txt");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        // The connection breaks while the first run is saved: it may exist, but the answer is lost.
        var (src, watcher) = await StartWithManualEventsAsync(
            tempDir.Path, "created", deliveries, accept: _ => deliveries.Count > 1);
        await using var _ = src;
        await File.WriteAllTextAsync(path, "order");
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

        // Another file moves the checkpoint on.
        await File.WriteAllTextAsync(Path.Combine(tempDir.Path, "other.txt"), "other");
        RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, tempDir.Path, "other.txt");
        if (watcherReportsItLater)
            RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, tempDir.Path, "order.txt");
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

        var attempts = deliveries.Where(signal => signal.Parameters["filePath"] == path).ToList();
        attempts.Should().HaveCount(2);
        attempts[1].EventKey.Should().Be(attempts[0].EventKey, "the receipt of the first run then prevents a second one");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task MissedCopyWithTheStampOfADeletedFile_IsDelivered(int secondsApart)
    {
        using var tempDir = new TempDirectory();
        var first = Path.Combine(tempDir.Path, "first.txt");
        var second = Path.Combine(tempDir.Path, "second.txt");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(tempDir.Path, "created", deliveries);
        await using var _ = src;
        await File.WriteAllTextAsync(first, "order");
        RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, tempDir.Path, "first.txt");
        await WaitUntilAsync(() => deliveries.Count == 1);

        // Copying keeps size and write time, and copies made in one go share the creation time.
        File.Copy(first, second);
        File.SetCreationTimeUtc(second, File.GetCreationTimeUtc(first).AddSeconds(secondsApart));
        File.Delete(first);
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

        deliveries.Select(signal => signal.Parameters["filePath"]).Should().Equal(first, second);
    }

    [Fact]
    public async Task NewFileUnderTheNameOfADeliveredOne_IsDelivered()
    {
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "order.txt");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(tempDir.Path, "created", deliveries);
        await using var _ = src;
        await File.WriteAllTextAsync(path, "first");
        var createdAt = File.GetCreationTimeUtc(path);
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

        // The deletion report is lost. Windows gives a file recreated within seconds the old creation time.
        File.Delete(path);
        await File.WriteAllTextAsync(path, "second");
        File.SetCreationTimeUtc(path, createdAt);
        RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, tempDir.Path, "order.txt");

        await WaitUntilAsync(() => deliveries.Count == 2);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task ProcessedFileFoundInAnotherDirectory_IsDeliveredOnlyIfItWasMovedThere(
        bool directoryRenamed, int expectedDeliveries)
    {
        using var tempDir = new TempDirectory();
        var inbox = Directory.CreateDirectory(Path.Combine(tempDir.Path, "inbox")).FullName;
        var next = Path.Combine(tempDir.Path, "next");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(
            tempDir.Path, "created", deliveries, includeSubdirectories: true);
        await using var _ = src;
        await File.WriteAllTextAsync(Path.Combine(inbox, "order.txt"), "order");
        RaiseWatcherEvent(watcher, "OnCreated", WatcherChangeTypes.Created, inbox, "order.txt");
        await WaitUntilAsync(() => deliveries.Count == 1);

        if (directoryRenamed) Directory.Move(inbox, next);
        else
        {
            Directory.CreateDirectory(next);
            File.Move(Path.Combine(inbox, "order.txt"), Path.Combine(next, "order.txt"));
        }
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);

        deliveries.Should().HaveCount(expectedDeliveries, "the watcher itself reports a move as a new file too");
    }

    [Fact]
    public async Task FileDeletedAgainAfterItCameBack_IsDeliveredAgain()
    {
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "order.txt");
        await File.WriteAllTextAsync(path, "first");
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<TriggerSignal>();
        var (src, watcher) = await StartWithManualEventsAsync(tempDir.Path, "deleted", deliveries);
        await using var _ = src;
        File.Delete(path);
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);
        deliveries.Should().ContainSingle();

        // Its return is seen by the scan only.
        await File.WriteAllTextAsync(path, "second");
        await InvokePrivateAsync(src, "ReconcileAsync", CancellationToken.None);
        File.Delete(path);
        RaiseWatcherEvent(watcher, "OnDeleted", WatcherChangeTypes.Deleted, tempDir.Path, "order.txt");

        await WaitUntilAsync(() => deliveries.Count == 2);
    }

    /// <summary>
    /// Starts a source with durable delivery and no health probe, then detaches the native watcher
    /// so a test raises every event itself.
    /// </summary>
    private static async Task<(FileWatcherTriggerSource Source, FileSystemWatcher Watcher)> StartWithManualEventsAsync(
        string directory, string watchType, System.Collections.Concurrent.ConcurrentQueue<TriggerSignal> deliveries,
        Func<TriggerSignal, bool>? accept = null, bool includeSubdirectories = false)
    {
        var ctx = new TriggerContext
        {
            WorkflowId = Guid.NewGuid(),
            NodeId = "trg",
            Config = Cfg($$"""{"directory":"{{Esc(directory)}}","filter":"*.txt","watchType":"{{watchType}}","includeSubdirectories":{{(includeSubdirectories ? "true" : "false")}}}"""),
            OnFire = _ => Task.CompletedTask,
            OnDurableFire = signal =>
            {
                deliveries.Enqueue(signal);
                return Task.FromResult(accept?.Invoke(signal) ?? true);
            },
            ReadCheckpoint = () => Task.FromResult<TriggerCheckpoint?>(null),
            InitializeCheckpoint = _ => Task.FromResult(true),
            SaveCheckpoint = _ => Task.FromResult(true),
        };
        var src = new FileWatcherTriggerSource(
            NullLogger<FileWatcherTriggerSource>.Instance,
            ConfigWith(("Trigger:FileWatcher:HealthProbeSeconds", "0")));
        await src.StartAsync(ctx, CancellationToken.None);
        var watcher = (FileSystemWatcher)typeof(FileWatcherTriggerSource)
            .GetField("_watcher", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(src)!;
        watcher.EnableRaisingEvents = false;
        return (src, watcher);
    }

    /// <summary>
    /// Runs <paramref name="report"/> once inside the next snapshot scan, so the watcher and the
    /// scan both see the change.
    /// </summary>
    private static void ReportDuringNextScan(FileWatcherTriggerSource source, Action report)
    {
        var scan = source.SnapshotFiles;
        var reported = 0;
        source.SnapshotFiles = (directory, filter, includeSubdirectories, ct) =>
        {
            if (Interlocked.Exchange(ref reported, 1) == 0) report();
            return scan(directory, filter, includeSubdirectories, ct);
        };
    }

    private static void RaiseWatcherEvent(
        FileSystemWatcher watcher, string method, WatcherChangeTypes kind, string directory, string name)
        => typeof(FileSystemWatcher)
            .GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(watcher, [new FileSystemEventArgs(kind, directory, name)]);

    private static void RaiseRenamed(FileSystemWatcher watcher, string directory, string name, string oldName)
        => typeof(FileSystemWatcher)
            .GetMethod("OnRenamed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(watcher, [new RenamedEventArgs(WatcherChangeTypes.Renamed, directory, name, oldName)]);

    private static System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> LastFirePerPath(
        FileWatcherTriggerSource source)
        => (System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)typeof(FileWatcherTriggerSource)
            .GetField("_lastFirePerPath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(source)!;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition was not met within 10 seconds.");
            await Task.Delay(10);
        }
    }

    private static Task InvokePrivateAsync(FileWatcherTriggerSource source, string method, params object?[] args)
        => (Task)typeof(FileWatcherTriggerSource)
            .GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(source, args)!;

    private static long StampLength(string position, string fileName)
    {
        using var doc = JsonDocument.Parse(position);
        return doc.RootElement.EnumerateObject()
            .Single(entry => entry.Name.EndsWith(fileName, StringComparison.OrdinalIgnoreCase))
            .Value.GetProperty("Length").GetInt64();
    }
}
