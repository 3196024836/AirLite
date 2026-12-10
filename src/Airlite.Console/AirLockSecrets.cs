// AirLockSecrets.cs — 读 AirLock 的 secrets.xml（PowerShell Export-Clixml 的哈希表，值是 ConvertFrom-SecureString 的 DPAPI 十六进制）。
// 只有 AirLock 所在的 Windows 用户能解开，所以放在控制台（以用户身份运行）里做，解出的值只在内存里交给 Guard（05 §6.1）。

using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace AirLite.Gui;

/// <summary>AirLock secrets.xml 读取。</summary>
internal static class AirLockSecrets
{
    /// <summary>读出一项机密的明文。</summary>
    /// <param name="airLockDir">AirLock 数据目录。</param>
    /// <param name="name">键名，如 cpa_api_key。</param>
    /// <returns>明文；没有这一项返回 null。</returns>
    public static string? Read(string airLockDir, string name)
    {
        string path = Path.Combine(airLockDir, "secrets.xml"); // 文件
        if (!File.Exists(path))
        {
            return null;
        }

        XDocument document = XDocument.Load(path); // Clixml（只读）
        XNamespace ns = document.Root?.Name.Namespace ?? XNamespace.None; // PowerShell 命名空间
        foreach (XElement entry in document.Descendants(ns + "En"))
        {
            bool match = entry.Elements(ns + "S").Any(e => (string?)e.Attribute("N") == "Key" && e.Value == name); // 是要的键
            XElement? secure = entry.Elements(ns + "SS").FirstOrDefault(e => (string?)e.Attribute("N") == "Value"); // 加密值
            if (match && secure is not null)
            {
                return Decrypt(secure.Value.Trim());
            }
        }

        return null;
    }

    /// <summary>解开 ConvertFrom-SecureString 的输出（当前用户 DPAPI，无附加熵，明文是 UTF-16）。</summary>
    /// <param name="hex">十六进制密文。</param>
    /// <returns>明文。</returns>
    private static string Decrypt(string hex)
    {
        byte[] cipher = Convert.FromHexString(hex); // 密文
        byte[] plain = Unprotect(cipher); // 明文字节
        try
        {
            return Encoding.Unicode.GetString(plain);
        }
        finally
        {
            Array.Clear(plain);
        }
    }

    /// <summary>调用 CryptUnprotectData（当前用户）。</summary>
    /// <param name="cipher">密文。</param>
    /// <returns>明文字节。</returns>
    private static byte[] Unprotect(byte[] cipher)
    {
        GCHandle pin = GCHandle.Alloc(cipher, GCHandleType.Pinned); // 固定输入
        DataBlob output = default; // 输出
        try
        {
            DataBlob input = new() { Size = cipher.Length, Data = pin.AddrOfPinnedObject() }; // 输入块
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "解不开 AirLock 的 secrets.xml（要用 AirLock 所在的 Windows 用户运行）");
            }

            byte[] result = new byte[output.Size]; // 结果
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            if (output.Data != IntPtr.Zero)
            {
                for (int i = 0; i < output.Size; i++)
                {
                    Marshal.WriteByte(output.Data, i, 0);
                }

                LocalFree(output.Data);
            }

            pin.Free();
        }
    }

    private const uint CryptProtectUiForbidden = 0x1; // 不弹界面

    /// <summary>DATA_BLOB。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size; // 字节数
        public IntPtr Data; // 数据
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
