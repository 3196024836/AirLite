using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AirLite.Gui.Cloud;

/// <summary>
/// 用 Windows DPAPI（当前用户范围，附加熵 "AirLite.GitHub/1"）把 token 加密存到文件。
/// 换用户或换电脑解不开；文件损坏时返回 null 并删除。token 不写日志。
/// </summary>
public static class TokenStore
{
    /// <summary>附加熵（防止别的程序用同样方式解开）。</summary>
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AirLite.GitHub/1"); // 附加熵

    /// <summary>不弹任何界面。</summary>
    private const int UiForbidden = 0x1; // CRYPTPROTECT_UI_FORBIDDEN

    /// <summary>DPAPI 的数据块结构。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        /// <summary>字节数。</summary>
        public int cbData; // 字节数

        /// <summary>数据指针。</summary>
        public IntPtr pbData; // 数据指针
    }

    /// <summary>加密。</summary>
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn, string? description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    /// <summary>解密。</summary>
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn, IntPtr description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    /// <summary>释放系统分配的内存。</summary>
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    /// <summary>加密并保存 token（先写临时文件再替换，避免写一半损坏）。</summary>
    /// <param name="path">保存路径。</param>
    /// <param name="accessToken">要保存的 token。</param>
    public static void Save(string path, string accessToken)
    {
        byte[] encrypted = Transform(Encoding.UTF8.GetBytes(accessToken), true) ?? throw new CloudException("无法加密保存登录凭据，请重试。"); // 密文
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path)); // 目录
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string temp = path + ".tmp"; // 临时文件
        File.WriteAllBytes(temp, encrypted);
        File.Move(temp, path, true);
    }

    /// <summary>读取并解密 token。</summary>
    /// <param name="path">保存路径。</param>
    /// <returns>token；文件不存在返回 null；文件损坏或解不开返回 null 并删除文件。</returns>
    public static string? Load(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        byte[]? plain = null; // 明文字节
        try
        {
            plain = Transform(File.ReadAllBytes(path), false);
        }
        catch (IOException)
        {
            return null; // 读不了（被占用等）：不删，下次再试
        }

        if (plain == null || plain.Length == 0)
        {
            Delete(path);
            return null;
        }

        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>删除保存的 token 文件（不存在也不报错）。</summary>
    /// <param name="path">保存路径。</param>
    public static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // 删不掉就算了
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }

    /// <summary>调用 DPAPI 加密或解密。</summary>
    /// <param name="input">输入字节。</param>
    /// <param name="protect">true 加密，false 解密。</param>
    /// <returns>输出字节；失败返回 null。</returns>
    private static byte[]? Transform(byte[] input, bool protect)
    {
        IntPtr inPtr = Marshal.AllocHGlobal(Math.Max(input.Length, 1)); // 输入缓冲
        IntPtr entPtr = Marshal.AllocHGlobal(Entropy.Length); // 熵缓冲
        DataBlob output = default; // 输出块
        try
        {
            Marshal.Copy(input, 0, inPtr, input.Length);
            Marshal.Copy(Entropy, 0, entPtr, Entropy.Length);
            DataBlob inBlob = new() { cbData = input.Length, pbData = inPtr }; // 输入块
            DataBlob entBlob = new() { cbData = Entropy.Length, pbData = entPtr }; // 熵块
            bool ok = protect
                ? CryptProtectData(ref inBlob, "AirLite", ref entBlob, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output); // 是否成功
            if (!ok)
            {
                return null;
            }

            byte[] result = new byte[output.cbData]; // 结果
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            return result;
        }
        finally
        {
            if (output.pbData != IntPtr.Zero)
            {
                LocalFree(output.pbData);
            }

            Marshal.FreeHGlobal(inPtr);
            Marshal.FreeHGlobal(entPtr);
        }
    }
}
