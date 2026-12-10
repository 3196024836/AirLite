// ProfileBundle.cs — ALP1 加密包（05 §6.2）：AES-256-CBC + HMAC-SHA256，先验 tag 再解密。
// 来宾 PowerShell 5.1 没有 AES-GCM，所以导出脚本和 Guard 都用这个格式。

using System.Security.Cryptography;
using System.Text;

namespace Airlite.Guard;

/// <summary>ALP1 加密包：<c>"ALP1" | iv(16) | 密文 | tag(32)</c>。</summary>
internal static class ProfileBundle
{
    private static readonly byte[] Magic = "ALP1"u8.ToArray(); // 文件头
    private const int IvLength = 16; // CBC 初始向量长度
    private const int TagLength = 32; // HMAC-SHA256 长度
    public const long MaxBytes = 1L << 30; // 包最大 1 GB

    /// <summary>加密。</summary>
    /// <param name="plain">明文（zip）。</param>
    /// <param name="key">32 字节密钥 K。</param>
    /// <returns>密文包。</returns>
    public static byte[] Seal(byte[] plain, byte[] key)
    {
        (byte[] encKey, byte[] macKey) = Derive(key);
        try
        {
            using Aes aes = Aes.Create(); // AES
            aes.Key = encKey;
            byte[] iv = RandomNumberGenerator.GetBytes(IvLength); // 初始向量
            byte[] cipher = aes.EncryptCbc(plain, iv, PaddingMode.PKCS7); // 密文
            byte[] head = [.. Magic, .. iv, .. cipher]; // 被 tag 覆盖的部分
            byte[] tag = HMACSHA256.HashData(macKey, head); // tag
            return [.. head, .. tag];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encKey);
            CryptographicOperations.ZeroMemory(macKey);
        }
    }

    /// <summary>先验 tag 再解密；tag 不对抛 <see cref="CryptographicException"/>。</summary>
    /// <param name="blob">密文包。</param>
    /// <param name="key">32 字节密钥 K。</param>
    /// <returns>明文（调用方用完清零）。</returns>
    public static byte[] Open(byte[] blob, byte[] key)
    {
        if (blob.Length < Magic.Length + IvLength + 16 + TagLength || !blob.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new InvalidDataException("不是 ALP1 资料包");
        }

        (byte[] encKey, byte[] macKey) = Derive(key);
        try
        {
            int headLength = blob.Length - TagLength; // 被 tag 覆盖的长度
            byte[] expected = HMACSHA256.HashData(macKey, blob.AsSpan(0, headLength)); // 应有 tag
            if (!CryptographicOperations.FixedTimeEquals(expected, blob.AsSpan(headLength)))
            {
                throw new CryptographicException("资料包校验失败（密钥不对或文件被改过）");
            }

            using Aes aes = Aes.Create(); // AES
            aes.Key = encKey;
            ReadOnlySpan<byte> iv = blob.AsSpan(Magic.Length, IvLength); // 初始向量
            return aes.DecryptCbc(blob.AsSpan(Magic.Length + IvLength, headLength - Magic.Length - IvLength), iv, PaddingMode.PKCS7);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encKey);
            CryptographicOperations.ZeroMemory(macKey);
        }
    }

    /// <summary>解析 base64 密钥，必须 32 字节。</summary>
    /// <param name="text">base64。</param>
    /// <returns>密钥。</returns>
    public static byte[] ParseKey(string text)
    {
        byte[] key; // 密钥
        try
        {
            key = Convert.FromBase64String(text.Trim());
        }
        catch (FormatException)
        {
            throw new InvalidDataException("密钥不是 base64");
        }

        return key.Length == 32 ? key : throw new InvalidDataException("密钥必须是 32 字节");
    }

    /// <summary>从 K 派生加密密钥和校验密钥。</summary>
    /// <param name="key">K。</param>
    /// <returns>(encKey, macKey)。</returns>
    private static (byte[] Enc, byte[] Mac) Derive(byte[] key)
    {
        if (key.Length != 32)
        {
            throw new InvalidDataException("密钥必须是 32 字节");
        }

        return (HMACSHA256.HashData(key, Encoding.ASCII.GetBytes("airlite-profile/enc")),
            HMACSHA256.HashData(key, Encoding.ASCII.GetBytes("airlite-profile/mac")));
    }
}
