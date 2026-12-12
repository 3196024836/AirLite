using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Airlite.Guard;

/// <summary>
/// 受保护存储的公共工具：只有 SYSTEM（开发模式再加当前用户）能访问的目录、原子写文件、DPAPI 本机加解密。
/// 保管库（vault）和节点库（nodes.bin）都用它。
/// </summary>
internal static class SecureStore
{
    private const uint CryptProtectLocalMachine = 0x4; // CRYPTPROTECT_LOCAL_MACHINE
    private const uint CryptProtectUiForbidden = 0x1; // CRYPTPROTECT_UI_FORBIDDEN

    /// <summary>
    /// 创建目录并把 DACL 设成“不继承，只给 SYSTEM 和 Guard 自身身份完全控制”。
    /// 私有目录常在用户可写的 Data 下：同用户程序可以抢先建好同名目录（自己当所有者，之后能改回 DACL）
    /// 或放一个指向别处的联接点。所以已存在的目录要先核对：不是联接点、所有者是 SYSTEM / Administrators / Guard 自身，
    /// 不合格就整个挪开（改名为 *.untrusted-时间）再新建；新建时 ACL 随创建一次给上，中间没有继承 Data 权限的空档。
    /// </summary>
    /// <param name="path">目录。</param>
    /// <param name="userSid">额外给完全控制的用户 SID（反代运行目录给安装用户，CPA 以它的身份跑）；null = 不给。</param>
    public static void EnsurePrivateDirectory(string path, string? userSid = null)
    {
        SecurityIdentifier self = WindowsIdentity.GetCurrent().User!; // Guard 自身身份（服务时就是 SYSTEM）
        DirectoryInfo existing = new(path); // 可能已存在
        if ((existing.Exists || existing.LinkTarget is not null) && !IsTrustedDirectory(existing, self))
        {
            string aside = $"{path.TrimEnd('\\')}.untrusted-{DateTime.Now:yyyyMMdd-HHmmss-fff}"; // 挪开的位置
            Log.Write($"私有目录不可信（联接点或所有者不是 SYSTEM/Administrators/Guard），挪开后新建：{path} → {aside}");
            existing.MoveTo(aside); // 联接点挪的是链接本身，不碰它指向的目录
        }

        DirectorySecurity security = new(); // 新 DACL
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit; // 子项继承
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(self, FileSystemRights.FullControl, inherit,
            PropagationFlags.None, AccessControlType.Allow));
        if (userSid is not null)
        {
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(userSid), FileSystemRights.FullControl,
                inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        DirectoryInfo directory = security.CreateDirectory(path); // 新建时带上 DACL；已存在（已核对可信）则不动
        directory.SetAccessControl(security); // 已存在的也重新收紧
    }

    /// <summary>已存在的目录是否可信：真目录（不是联接点/符号链接），所有者是 SYSTEM、Administrators 或 Guard 自身。</summary>
    /// <param name="directory">目录。</param>
    /// <param name="self">Guard 自身身份。</param>
    /// <returns>可信返回 true；读不到所有者也算不可信。</returns>
    private static bool IsTrustedDirectory(DirectoryInfo directory, SecurityIdentifier self)
    {
        if (directory.LinkTarget is not null || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return false;
        }

        try
        {
            SecurityIdentifier? owner = directory.GetAccessControl(AccessControlSections.Owner)
                .GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier; // 所有者
            return IsTrustedOwner(owner, self);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>所有者是否可信：SYSTEM、Administrators 组或 Guard 自身（开发模式就是当前用户）。</summary>
    /// <param name="owner">所有者（读不到为 null）。</param>
    /// <param name="self">Guard 自身身份。</param>
    /// <returns>可信返回 true。</returns>
    internal static bool IsTrustedOwner(SecurityIdentifier? owner, SecurityIdentifier self) =>
        owner is not null && (owner.IsWellKnown(WellKnownSidType.LocalSystemSid)
            || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner == self);

    /// <summary>
    /// 原子写：先写同目录临时文件再替换，断电不会留下半个文件。
    /// 杀毒、索引这类程序会在文件刚写完时短暂只读打开它（不给删除共享），这时替换会报"被占用"或 Access denied；
    /// 这是别的进程造成的短暂冲突，按递增间隔重试，约 3 秒内仍不放手才把原错误抛出去。
    /// </summary>
    /// <param name="path">目标文件。</param>
    /// <param name="bytes">内容。</param>
    public static void WriteAtomic(string path, byte[] bytes)
    {
        string temp = path + ".tmp"; // 临时文件
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using (FileStream stream = new(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temp, path, overwrite: true);
                ChangeFeed.Bump(); // 落盘的状态变了（账号、节点检测结果、设置、反代账号……）
                return;
            }
            catch (Exception e) when (attempt < AtomicAttempts && e is UnauthorizedAccessException or IOException and not FileNotFoundException and not DirectoryNotFoundException)
            {
                Thread.Sleep(attempt * 25);
            }
        }
    }

    /// <summary>原子写最多试几次（间隔 25、50、75…ms，合计约 3 秒）。</summary>
    private const int AtomicAttempts = 16;

    /// <summary>DPAPI 本机范围加密（附加熵）。</summary>
    /// <param name="plain">明文。</param>
    /// <param name="entropy">附加熵。</param>
    /// <returns>密文。</returns>
    public static byte[] Protect(byte[] plain, byte[] entropy) => Transform(plain, entropy, protect: true);

    /// <summary>DPAPI 解密。</summary>
    /// <param name="cipher">密文。</param>
    /// <param name="entropy">附加熵。</param>
    /// <returns>明文。</returns>
    public static byte[] Unprotect(byte[] cipher, byte[] entropy) => Transform(cipher, entropy, protect: false);

    /// <summary>调用 CryptProtectData / CryptUnprotectData。</summary>
    /// <param name="input">输入。</param>
    /// <param name="entropy">附加熵。</param>
    /// <param name="protect">true 加密。</param>
    /// <returns>输出。</returns>
    private static byte[] Transform(byte[] input, byte[] entropy, bool protect)
    {
        GCHandle inputPin = GCHandle.Alloc(input, GCHandleType.Pinned); // 固定输入
        GCHandle entropyPin = GCHandle.Alloc(entropy, GCHandleType.Pinned); // 固定熵
        DataBlob output = default; // 输出
        try
        {
            DataBlob inBlob = new() { Size = input.Length, Data = inputPin.AddrOfPinnedObject() }; // 输入块
            DataBlob entropyBlob = new() { Size = entropy.Length, Data = entropyPin.AddrOfPinnedObject() }; // 熵块
            uint flags = CryptProtectUiForbidden | (protect ? CryptProtectLocalMachine : 0); // 标志
            bool ok = protect
                ? CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, flags, out output)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, flags, out output);
            if (!ok)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), protect ? "CryptProtectData" : "CryptUnprotectData");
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

            inputPin.Free();
            entropyPin.Free();
        }
    }

    /// <summary>DATA_BLOB。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size; // 字节数
        public IntPtr Data; // 数据
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
