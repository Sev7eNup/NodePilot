using System.Security.Cryptography;
using System.Text;
using NodePilot.Core.Interfaces;

namespace NodePilot.Data.Security;

/// <summary>
/// Passphrase-derived <see cref="ISecretProtector"/> used only by the system-backup feature
/// (ADR 0001, the disaster-recovery <c>.npbackup</c> snapshot format). Unlike the at-rest
/// protectors (DPAPI / AES-GCM master key), this one derives its keys from an operator-supplied
/// passphrase plus a random per-file salt, so a <c>.npbackup</c> archive is portable to any host
/// with the right passphrase.
///
/// <para>
/// Key separation (ADR 0001 item K14): the passphrase goes through PBKDF2-SHA256 into a single
/// 256-bit master secret, then splits via HKDF-Expand into two independent subkeys:
/// <c>encKey</c> (AES-256-GCM for the payload, the <c>$enc</c> fields and the
/// <c>$encDefinition</c> envelopes) and <c>verifierKey</c> (encrypts a known token so a wrong
/// passphrase is detected before any write). Each PBKDF2 output serves only one purpose.
/// </para>
///
/// <para>
/// The <see cref="ISecretProtector"/> surface (<see cref="Protect"/> / <see cref="Unprotect"/>)
/// covers only encryption with <c>encKey</c>; the verifier is exposed as concrete members since
/// it has no meaning for the generic at-rest abstraction. Wire format
/// of a field blob matches <see cref="AesGcmSecretProtector"/>:
/// <c>[1 byte version=0x01] [12 byte nonce] [N byte ciphertext] [16 byte tag]</c>.
/// </para>
/// </summary>
public sealed class PassphraseSecretProtector : ISecretProtector
{
    public const string KdfName = "PBKDF2-SHA256";
    public const int DefaultIterations = 600_000;
    public const int SaltSize = 16;

    private const int KeySize = 32;     // 256-bit subkeys

    // Distinct HKDF info labels keep the derived subkeys cryptographically independent.
    private static readonly byte[] EncInfo = "nodepilot-backup/v1/enc"u8.ToArray();
    private static readonly byte[] VerifierInfo = "nodepilot-backup/v1/verifier"u8.ToArray();

    // A fixed token encrypted under verifierKey. Restore decrypts it before touching the DB;
    // failure means "wrong passphrase" rather than a half-applied restore.
    private static readonly byte[] VerifierToken = "nodepilot-system-backup/v1/verifier-ok"u8.ToArray();

    private readonly byte[] _encKey;
    private readonly byte[] _verifierKey;

    public string ProviderName => "PassphraseAesGcm";

    private PassphraseSecretProtector(byte[] encKey, byte[] verifierKey)
    {
        _encKey = encKey;
        _verifierKey = verifierKey;
    }

    /// <summary>Generates a fresh random salt for a new backup file.</summary>
    public static byte[] GenerateSalt() => RandomNumberGenerator.GetBytes(SaltSize);

    /// <summary>
    /// Derives the subkeys from <paramref name="passphrase"/> + <paramref name="salt"/>.
    /// Both export (fresh salt) and restore (salt read from the file header) call this.
    /// </summary>
    public static PassphraseSecretProtector Derive(string passphrase, byte[] salt, int iterations = DefaultIterations)
    {
        if (string.IsNullOrEmpty(passphrase))
            throw new ArgumentException("Passphrase must not be empty.", nameof(passphrase));
        ArgumentNullException.ThrowIfNull(salt);
        if (salt.Length < SaltSize)
            throw new ArgumentException($"Salt must be at least {SaltSize} bytes.", nameof(salt));
        if (iterations < 1)
            throw new ArgumentOutOfRangeException(nameof(iterations));

        var master = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase), salt, iterations, HashAlgorithmName.SHA256, KeySize);
        try
        {
            // master is already random, so HKDF-Expand (no extract salt) suffices.
            var enc = HKDF.Expand(HashAlgorithmName.SHA256, master, KeySize, EncInfo);
            var ver = HKDF.Expand(HashAlgorithmName.SHA256, master, KeySize, VerifierInfo);
            return new PassphraseSecretProtector(enc, ver);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(master);
        }
    }

    public byte[] Protect(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        return EncryptGcm(_encKey, Encoding.UTF8.GetBytes(plaintext));
    }

    public string Unprotect(byte[] blob)
    {
        var plain = DecryptGcm(_encKey, blob);
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>
    /// Produces the verifier blob stored in the file header (<c>crypto.verifier</c>).
    /// </summary>
    public byte[] CreateVerifier() => EncryptGcm(_verifierKey, VerifierToken);

    /// <summary>
    /// Validates that this protector (i.e. this passphrase + salt) can decrypt the stored
    /// verifier. Returns false for a wrong passphrase or a tampered verifier — never throws.
    /// </summary>
    public bool VerifyPassphrase(byte[] verifierBlob)
    {
        ArgumentNullException.ThrowIfNull(verifierBlob);
        try
        {
            var decrypted = DecryptGcm(_verifierKey, verifierBlob);
            return CryptographicOperations.FixedTimeEquals(decrypted, VerifierToken);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static byte[] EncryptGcm(byte[] key, byte[] plain) => SecretEnvelope.Seal(plain, key);

    private static byte[] DecryptGcm(byte[] key, byte[] blob) => SecretEnvelope.Open(
        blob, key,
        "Backup secret blob is shorter than the minimum envelope.",
        actual => $"Unknown backup secret envelope version 0x{actual:X2}.");
}
