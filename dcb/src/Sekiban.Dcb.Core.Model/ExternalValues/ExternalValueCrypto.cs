using System.Security.Cryptography;
namespace Sekiban.Dcb.ExternalValues;

public sealed record EncryptedExternalValue(string KeyId, byte[] Nonce, byte[] Ciphertext, byte[] Tag);

/// <summary>
/// AES-256-GCM encryption for crypto shredding. KeyIds are immutable and never reused after deletion.
/// Deleting a subject's keys makes its values unreadable. AesGcm is unsupported on browser/WASM;
/// these operations throw PlatformNotSupportedException when AesGcm.IsSupported is false.
/// </summary>
public static class ExternalValueCrypto
{
    public static EncryptedExternalValue Encrypt(string keyId, ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext)
    {
        ArgumentException.ThrowIfNullOrEmpty(keyId);
        ValidateKey(key);
        EnsureSupported();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);
        return new(keyId, nonce, ciphertext, tag);
    }

    public static ExternalValueRef KeyRef(string keyProviderName, EncryptedExternalValue value) => new(keyProviderName, value.KeyId);

    public static bool TryDecrypt(IExternalValueAccessor accessor, string keyProviderName, EncryptedExternalValue value, out byte[] plaintext)
    {
        EnsureSupported();
        var key = accessor.Get(KeyRef(keyProviderName, value));
        plaintext = [];
        if (!key.IsPresent) return false;
        ValidateKey(key.Bytes.Span);
        var decrypted = new byte[value.Ciphertext.Length];
        using var aes = new AesGcm(key.Bytes.Span, 16);
        aes.Decrypt(value.Nonce, value.Ciphertext, value.Tag, decrypted);
        plaintext = decrypted;
        return true;
    }

    private static void ValidateKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != 32) throw new ArgumentException("AES-256-GCM requires a 32-byte key.", nameof(key));
    }

    private static void EnsureSupported()
    {
        if (!AesGcm.IsSupported)
            throw new PlatformNotSupportedException("External value encryption requires AES-GCM, which is not supported on browser/WASM.");
    }
}
