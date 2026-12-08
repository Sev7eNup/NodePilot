using FluentAssertions;
using NodePilot.Cli.Commands.Backup;
using Xunit;

namespace NodePilot.Cli.Tests.Commands;

public sealed class AtomicFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "np-atomic-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task WriteAsync_NewTarget_CreatesFileWithoutLeavingTempFiles()
    {
        var target = Path.Combine(_dir, "backup.npbackup");

        await AtomicFile.WriteAsync(target, (s, ct) => s.WriteAsync(new byte[] { 1, 2, 3 }, ct).AsTask(), CancellationToken.None);

        File.ReadAllBytes(target).Should().Equal(1, 2, 3);
        Directory.GetFiles(_dir).Should().ContainSingle().Which.Should().Be(target);
    }

    [Fact]
    public async Task WriteAsync_ExistingTarget_ReplacesItWithTheNewContent()
    {
        var target = Path.Combine(_dir, "backup.npbackup");
        File.WriteAllBytes(target, new byte[] { 9, 9, 9, 9, 9 });

        await AtomicFile.WriteAsync(target, (s, ct) => s.WriteAsync(new byte[] { 1, 2 }, ct).AsTask(), CancellationToken.None);

        File.ReadAllBytes(target).Should().Equal(1, 2);
        Directory.GetFiles(_dir).Should().ContainSingle();
    }

    [Fact]
    public async Task WriteAsync_FailureMidWrite_KeepsThePreviousFileAndRemovesTheTempFile()
    {
        var target = Path.Combine(_dir, "backup.npbackup");
        File.WriteAllBytes(target, new byte[] { 9, 9, 9, 9, 9 });

        var act = () => AtomicFile.WriteAsync(target, async (s, ct) =>
        {
            await s.WriteAsync(new byte[] { 1, 2 }, ct);
            throw new IOException("disk full");
        }, CancellationToken.None);

        await act.Should().ThrowAsync<IOException>();
        File.ReadAllBytes(target).Should().Equal(9, 9, 9, 9, 9);
        Directory.GetFiles(_dir).Should().ContainSingle().Which.Should().Be(target);
    }
}
