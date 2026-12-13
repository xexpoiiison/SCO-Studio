using System.Security.Cryptography;

namespace ScoStudio.Core;

/// <summary>Finds the archive key inside the user's own GTAIV.exe. The key itself is never stored in this project.</summary>
public static class GameKey
{
    private static readonly byte[] KeySha1 = Convert.FromHexString("DEA375EF1E6EF2223A1221C2C575C47BF17EFA5E");

    public static byte[] FromExe(string exePath) =>
        Find(File.ReadAllBytes(exePath))
        ?? throw new InvalidDataException($"No archive key found in '{exePath}'. Is this a GTA IV / EFLC executable?");

    public static byte[]? Find(byte[] image)
    {
        Span<byte> hash = stackalloc byte[20];
        // Aligned positions first: that is where every known build keeps it.
        foreach (int start in new[] { 0, 1, 2, 3 })
        {
            for (int i = start; i + 32 <= image.Length; i += 4)
            {
                SHA1.HashData(image.AsSpan(i, 32), hash);
                if (hash.SequenceEqual(KeySha1)) return image.AsSpan(i, 32).ToArray();
            }
        }
        return null;
    }
}

public static class RageCrypto
{
    /// <summary>AES-256 ECB applied 16 times. Trailing bytes that do not fill a block are left as they are.</summary>
    public static byte[] Decrypt(byte[] data, byte[] key) => Run(data, key, encrypt: false);
    public static byte[] Encrypt(byte[] data, byte[] key) => Run(data, key, encrypt: true);

    private static byte[] Run(byte[] data, byte[] key, bool encrypt)
    {
        var result = (byte[])data.Clone();
        int length = data.Length & ~15;
        if (length == 0) return result;

        using var aes = Aes.Create();
        aes.Key = key;
        var block = result.AsSpan(0, length);
        for (int i = 0; i < 16; i++)
        {
            if (encrypt) aes.EncryptEcb(block, block, PaddingMode.None);
            else aes.DecryptEcb(block, block, PaddingMode.None);
        }
        return result;
    }
}
