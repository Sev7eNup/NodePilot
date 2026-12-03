using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using FluentAssertions;
using Xunit;

namespace NodePilot.Api.Tests.Security;

/// <summary>
/// Verifies that secret files receive an owner-only ACL before content is written, preventing
/// another process from reading the JWT key or bootstrap token during creation.
/// </summary>
public sealed class RestrictedFileWriterTests : IDisposable
{
    private readonly string _tempDir;
    // RestrictedFileWriter is internal; reach in via reflection so we don't have to widen
    // the visibility just for tests. InternalsVisibleTo NodePilot.Api.Tests is set, so a
    // simple internal-static call would also work — reflection is just more explicit about
    // "this is a test boundary".
    private static readonly MethodInfo WriteText = typeof(NodePilot.Api.Security.JwtKeyResolver).Assembly
        .GetType("NodePilot.Api.Security.RestrictedFileWriter", throwOnError: true)!
        .GetMethod("WriteText", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;

    public RestrictedFileWriterTests()
    {
        var basePath = OperatingSystem.IsWindows()
            ? Path.GetPathRoot(Path.GetTempPath())
                ?? throw new InvalidOperationException("Temporary path has no drive root.")
            : Path.GetTempPath();
        _tempDir = Path.Combine(basePath, "RestrictedFileWriterTests-" + Guid.NewGuid());
        Directory.CreateDirectory(_tempDir);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_tempDir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return;
        }

        var owner = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Current Windows identity has no SID.");
        var acl = new DirectorySecurity();
        acl.SetOwner(owner);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(
            owner,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        new DirectoryInfo(_tempDir).SetAccessControl(acl);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static bool Invoke(string path, string content, bool failClosed)
        => (bool)WriteText.Invoke(null, new object[] { path, content, failClosed, false })!;

    [Fact]
    public void WriteText_FreshPath_WritesContent()
    {
        var path = Path.Combine(_tempDir, "secret.txt");

        var ok = Invoke(path, "abc123", failClosed: true);

        ok.Should().BeTrue();
        File.Exists(path).Should().BeTrue();
        File.ReadAllText(path).Should().Be("abc123");
    }

    [Fact]
    public void WriteText_FailsClosed_OnExistingFile()
    {
        // The helper uses FileMode.CreateNew so it never silently overwrites a leftover
        // file from a previous run. Callers are expected to delete-then-write or check
        // File.Exists first; if they don't, the failure is loud (failClosed=true throws).
        var path = Path.Combine(_tempDir, "preexisting.txt");
        File.WriteAllText(path, "leftover");

        Action act = () => Invoke(path, "new", failClosed: true);

        act.Should().Throw<TargetInvocationException>()
            .WithInnerException<IOException>(); // CreateNew on an existing file
    }

    [Fact]
    public void WriteText_BestEffort_OnExistingFile_ReturnsFalseAndCleansUp()
    {
        // failClosed=false matches the bootstrap-token contract: a failure should not
        // brick recovery on weird filesystems. The partial file is removed on the way
        // out so a retry doesn't reuse a half-secured artifact.
        var path = Path.Combine(_tempDir, "preexisting.txt");
        File.WriteAllText(path, "leftover");

        var ok = Invoke(path, "new", failClosed: false);

        ok.Should().BeFalse();
        // Pre-existing content is preserved (we never opened the file at all).
        File.ReadAllText(path).Should().Be("leftover");
    }

    [Fact]
    public void WriteText_OwnerCanReadOwnFile()
    {
        // Sanity check that the ACL helper doesn't lock OURSELVES out. The ACL strips
        // every inherited rule and adds owner-FullControl, so the same process must still
        // be able to read what it just wrote.
        var path = Path.Combine(_tempDir, "selfread.txt");
        Invoke(path, "alpha", failClosed: true);

        var roundtrip = File.ReadAllText(path);

        roundtrip.Should().Be("alpha");
    }

    [Fact]
    public void WriteText_DoesNotLeavePartialFile_OnFailure()
    {
        // Close the only valid path to write into the temp dir, then verify failClosed=true
        // doesn't leave a phantom file. We simulate the "ACL apply failed" path by passing
        // an absurdly-long path that hits Windows' MAX_PATH limit on the create — the
        // helper should clean up on its way out.
        var longName = new string('x', 260) + ".txt";
        var path = Path.Combine(_tempDir, longName);

        Action act = () => Invoke(path, "abc", failClosed: true);

        // Either CreateNew or the ACL apply throws — either way the file must not exist.
        try { act(); } catch { }
        File.Exists(path).Should().BeFalse(
            "the writer must delete its partial file when anything in the create-then-acl-then-write " +
            "sequence fails, so a retry never reuses a half-secured artifact");
    }

    [Fact]
    public void ValidateParentDirectory_ForeignMutationAce_NamesTheOffendingPrincipal()
    {
        if (!OperatingSystem.IsWindows()) return;

        // The diagnostic identifies the untrusted principal so operators can locate and
        // remove the offending directory ACE.
        var dir = new DirectoryInfo(_tempDir);
        var acl = dir.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        dir.SetAccessControl(acl);

        var reason = ValidateParentDirectoryReason(Path.Combine(_tempDir, "jwt.key"));

        reason.Should().Contain("mutation rights");
        // The SID, not the display name: "Everyone" is localised (German Windows says "Jeder"),
        // and the SID is the form icacls takes to remove the entry.
        reason.Should().Contain("S-1-1-0",
            "the operator needs to know WHICH principal to remove, and the SID is what does it");
    }

    [Fact]
    public void ValidateParentDirectory_UsersListOnlyAce_IsAccepted()
    {
        if (!OperatingSystem.IsWindows()) return;

        // The installer grants this ACE on the data root so Explorer opens it without offering
        // "Continue". The service must keep accepting the JWT key's parent with it in place.
        var dir = new DirectoryInfo(_tempDir);
        var acl = dir.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes | FileSystemRights.Synchronize,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
        dir.SetAccessControl(acl);

        var reason = ValidateParentDirectoryReason(Path.Combine(_tempDir, "jwt.key"));

        // Ancestors of the temp directory belong to the test machine, so only the verdict on
        // the immediate parent is asserted.
        reason.Should().NotContain($"'{_tempDir}'");
    }

    /// <summary>
    /// Calls the internal <c>ValidateParentDirectory</c> and returns its <c>Reason</c>. Same
    /// reflection boundary as <see cref="WriteText"/> — the type is internal on purpose.
    /// </summary>
    private static string ValidateParentDirectoryReason(string path)
    {
        var writerType = typeof(NodePilot.Api.Security.JwtKeyResolver).Assembly
            .GetType("NodePilot.Api.Security.RestrictedFileWriter", throwOnError: true)!;
        var validate = writerType.GetMethod(
            "ValidateParentDirectory", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = validate.Invoke(null, new object[] { path })!;
        var reason = result.GetType().GetProperty("Reason")!.GetValue(result) as string;
        return reason ?? "";
    }
}
