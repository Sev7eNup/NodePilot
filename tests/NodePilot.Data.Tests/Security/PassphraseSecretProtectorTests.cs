using System.Security.Cryptography;
using FluentAssertions;
using NodePilot.Data.Security;
using Xunit;

namespace NodePilot.Data.Tests.Security;

/// <summary>
/// Crypto-level guarantees of <see cref="PassphraseSecretProtector"/> (the passphrase-based secret
/// encryption used by the system-configuration backup/restore feature, ADR 0001): per-field
/// round-trip, wrong-passphrase rejection, verifier check, key derivation stability, and the
/// subkey-separation invariant (encKey and verifierKey must differ).
/// </summary>
public class PassphraseSecretProtectorTests
{
    private const string Pass = "correct horse battery staple";
    // Low iteration count keeps the test fast; production uses DefaultIterations.
    private const int FastIters = 1000;

    private static PassphraseSecretProtector Derive(string passphrase, byte[] salt) =>
        PassphraseSecretProtector.Derive(passphrase, salt, FastIters);

    [Fact]
    public void Field_RoundTrip_RecoversPlaintext()
    {
        var salt = PassphraseSecretProtector.GenerateSalt();
        var p = Derive(Pass, salt);

        var blob = p.Protect("s3cr3t-value");
        p.Unprotect(blob).Should().Be("s3cr3t-value");
    }

    [Fact]
    public void SamePassphrase_DifferentSalt_ProducesDifferentKeys()
    {
        var a = Derive(Pass, PassphraseSecretProtector.GenerateSalt());
        var b = Derive(Pass, PassphraseSecretProtector.GenerateSalt());

        var blob = a.Protect("x");
        var act = () => b.Unprotect(blob);
        act.Should().Throw<CryptographicException>(
            "a different per-file salt must yield independent keys even for the same passphrase");
    }

    [Fact]
    public void WrongPassphrase_FailsToDecryptField()
    {
        var salt = PassphraseSecretProtector.GenerateSalt();
        var good = Derive(Pass, salt);
        var blob = good.Protect("x");

        var bad = Derive("wrong passphrase", salt);
        var act = () => bad.Unprotect(blob);
        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void Verifier_AcceptsCorrectPassphrase_RejectsWrongOne()
    {
        var salt = PassphraseSecretProtector.GenerateSalt();
        var verifier = Derive(Pass, salt).CreateVerifier();

        Derive(Pass, salt).VerifyPassphrase(verifier).Should().BeTrue();
        Derive("nope", salt).VerifyPassphrase(verifier).Should().BeFalse();
    }

    [Fact]
    public void VerifyPassphrase_OnTamperedVerifier_ReturnsFalse_DoesNotThrow()
    {
        var salt = PassphraseSecretProtector.GenerateSalt();
        var p = Derive(Pass, salt);
        var verifier = p.CreateVerifier();
        verifier[^1] ^= 0xFF; // flip a tag byte

        p.VerifyPassphrase(verifier).Should().BeFalse();
    }

    [Fact]
    public void Derive_PinnedBlobs_StillOpen()
    {
        // Blobs produced with a fixed salt. Existing .npbackup files stay readable only while
        // the derivation of encKey and verifierKey does not change.
        var salt = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var p = Derive(Pass, salt);

        p.Unprotect(Convert.FromBase64String(
                "AQdFgRMOxWxq4YJMv/at5ris6fYxmLam2sHHULoTscazJgHySn9lzKQTdln5KcA="))
            .Should().Be("pinned-field-value");
        p.VerifyPassphrase(Convert.FromBase64String(
                "AbhYJGuJrN3c7hnDpWMjkcGPOeGjMsiSmQd8xZ8xE9sPevKppk6+qsDlPdSaz+iIsUfY8+nNheFSpAKQFiPw/U1ZQw=="))
            .Should().BeTrue();
    }

    [Fact]
    public void Subkeys_AreIndependent_EncBlobIsNotAValidVerifier()
    {
        // If encKey and verifierKey were equal, a field blob would validate as a verifier.
        var salt = PassphraseSecretProtector.GenerateSalt();
        var p = Derive(Pass, salt);

        var encBlobOfToken = p.Protect("nodepilot-system-backup/v1/verifier-ok");
        p.VerifyPassphrase(encBlobOfToken).Should().BeFalse(
            "encKey and verifierKey must be independent — an enc-blob must not pass the verifier check");
    }

    [Fact]
    public void EmptyPassphrase_Throws()
    {
        var salt = PassphraseSecretProtector.GenerateSalt();
        var act = () => PassphraseSecretProtector.Derive("", salt, FastIters);
        act.Should().Throw<ArgumentException>();
    }
}
