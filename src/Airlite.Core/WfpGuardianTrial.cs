using System.Runtime.InteropServices;

namespace Airlite.Core;

public sealed partial class WfpConnectBlock
{
    /// <summary>监管崩溃专用 WFP 验收：固定键便于精确盘点、卸载；不用于正式工作区。</summary>
    public sealed class GuardianRules : IDisposable
    {
        // 只允许 Downloads 里的单次验收副本，绝不匹配 CLI、WebView2 或共享运行时。
        public const string ImageName = "Airlite.GuardTrial.exe";
        public const string DirectoryPrefix = "airlite-guardian-";

        // 以下键专属于此验收，崩溃后不依赖日志或临时目录即可清理。
        private static readonly Guid LayerKey = new("aa4fee35-4a6b-4637-bc5e-75d1aa4e8eac");
        private static readonly Guid DenyV4 = new("2cca9517-e64a-4716-b472-b155125e2047");
        private static readonly Guid DenyV6 = new("81b7dad6-b1eb-423b-a5f8-9bf42ad49656");
        private static readonly Guid Permit = new("b6859943-ec04-4d39-bbe2-403c75bc0ecc");
        private const uint FilterNotFound = 0x80320003; // FWP_E_FILTER_NOT_FOUND
        private const uint SublayerNotFound = 0x80320007; // FWP_E_SUBLAYER_NOT_FOUND

        private readonly EngineHandle reader = Open(dynamicSession: false); // 不拥有例外，观察进程与监管分离。

        /// <summary>按固定键观察的对象集合。</summary>
        [Flags]
        public enum Rules { None = 0, Sublayer = 1, Ipv4Deny = 2, Ipv6Deny = 4, Permit = 8 }

        /// <summary>查询所有本试验对象，不枚举或修改其他规则。</summary>
        /// <returns>当前找到的固定键集合。</returns>
        public Rules Status()
        {
            // 查询失败与对象不存在必须区分。
            var status = FwpmSubLayerGetByKey0(reader, in LayerKey, out var value);
            var result = Found(status, ref value, SublayerNotFound) ? Rules.Sublayer : Rules.None;
            return result | (FilterExists(DenyV4) ? Rules.Ipv4Deny : Rules.None) |
                (FilterExists(DenyV6) ? Rules.Ipv6Deny : Rules.None) | (HasPermit() ? Rules.Permit : Rules.None);
        }

        /// <summary>从监管之外观察临时例外是否仍存在。</summary>
        /// <returns>该固定键存在时为 true。</returns>
        public bool HasPermit() => FilterExists(Permit);

        /// <summary>读取持久拒绝的运行时过滤器 ID，用于和 WFP 丢包事件里的 filterId 对照。</summary>
        /// <returns>IPv4 与 IPv6 拒绝规则的 ID。</returns>
        public (ulong V4, ulong V6) DenyFilterIds() => (FilterId(DenyV4), FilterId(DenyV6));

        /// <summary>在普通会话中原子创建持久子层和双栈默认拒绝；普通会话关闭不删除对象。</summary>
        /// <param name="executable">唯一待测专用副本。</param>
        public void InstallDefaults(string executable)
        {
            // 不接管或覆盖上轮异常留下的任何对象。
            if (Status() != Rules.None)
            {
                throw new InvalidOperationException("发现上次监管验收的对象；先执行 --guardian-wfp-cleanup。");
            }

            var path = RequireTrialImage(executable);
            using var writer = Open(dynamicSession: false);
            RequireAppIdField(writer, ConnectV4, "IPv4");
            RequireAppIdField(writer, ConnectV6, "IPv6");
            Check(FwpmGetAppIdFromFileName0(path, out var blob), "计算验收副本标识");
            try
            {
                var sublayer = new SubLayer
                {
                    Key = LayerKey, Display = new("airlite 监管验收：持久拒绝", null), Flags = 1, Weight = ushort.MaxValue
                };
                var app = Equal(AppId, AppIdDataType, blob);
                Check(FwpmTransactionBegin0(writer, 0), "开启持久拒绝事务");
                Check(FwpmSubLayerAdd0(writer, in sublayer, IntPtr.Zero), "安装验收专属持久子层");
                AddFilter(writer, LayerKey, ConnectV4, false, [app], DenyV4, persistent: true);
                AddFilter(writer, LayerKey, ConnectV6, false, [app], DenyV6, persistent: true);
                Check(FwpmTransactionCommit0(writer), "提交持久拒绝");
            }
            finally
            {
                FwpmFreeMemory0(ref blob);
            }
        }

        /// <summary>仅在监管进程的动态会话中创建同一子层的高权重 TCP 回环例外。</summary>
        /// <param name="executable">验收专用副本。</param>
        /// <param name="port">唯一获准端口。</param>
        /// <returns>必须由监管进程独占的会话。</returns>
        public static IDisposable InstallPermit(string executable, ushort port)
        {
            ArgumentOutOfRangeException.ThrowIfZero(port);
            var path = RequireTrialImage(executable);
            using var status = new GuardianRules();
            if (status.Status() != (Rules.Sublayer | Rules.Ipv4Deny | Rules.Ipv6Deny))
            {
                throw new InvalidOperationException("持久拒绝不完整或已有例外，拒绝启动验收流。");
            }

            var session = Open(dynamicSession: true); // 不传给测试流或控制进程。
            try
            {
                Check(FwpmGetAppIdFromFileName0(path, out var blob), "计算验收副本标识");
                try
                {
                    AddFilter(session, LayerKey, ConnectV4, true,
                        [Equal(AppId, AppIdDataType, blob), Equal(RemoteAddress, 3, new IntPtr(0x7F000001)),
                         Equal(RemotePort, 2, new IntPtr(port)), Equal(IpProtocol, 1, new IntPtr(6))], Permit);
                }
                finally
                {
                    FwpmFreeMemory0(ref blob);
                }

                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        /// <summary>仅删除已知持久键；例外仍在时拒绝卸载，且不接管其他动态会话。</summary>
        public void RemoveDefaults()
        {
            if (HasPermit())
            {
                throw new InvalidOperationException("例外仍存在；保留默认拒绝，等监管会话退出后重试。");
            }

            using var writer = Open(dynamicSession: false);
            Check(FwpmTransactionBegin0(writer, 0), "开启精确卸载事务");
            DeleteOrMissing(FwpmFilterDeleteByKey0(writer, in DenyV4), FilterNotFound);
            DeleteOrMissing(FwpmFilterDeleteByKey0(writer, in DenyV6), FilterNotFound);
            DeleteOrMissing(FwpmSubLayerDeleteByKey0(writer, in LayerKey), SublayerNotFound);
            Check(FwpmTransactionCommit0(writer), "提交精确卸载");
            if (Status() != Rules.None)
            {
                throw new InvalidOperationException("卸载后二次查询仍发现验收对象。");
            }
        }

        /// <summary>关闭观察会话，不移除持久规则。</summary>
        public void Dispose() => reader.Dispose();

        /// <summary>打开仅本机使用的普通或动态 WFP 会话。</summary>
        /// <param name="dynamicSession">是否让规则随会话结束而删除。</param>
        /// <returns>调用方拥有的引擎句柄。</returns>
        private static EngineHandle Open(bool dynamicSession)
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            {
                throw new PlatformNotSupportedException("监管验收仅支持 64 位 Windows。");
            }

            var config = new Session
            {
                Display = new("airlite 监管验收", null), Flags = dynamicSession ? 1u : 0u, TransactionWait = 3000
            };
            var status = FwpmEngineOpen0(null, 10, IntPtr.Zero, in config, out var engine);
            if (status != 0)
            {
                engine?.Dispose();
                Check(status, "打开监管验收的 WFP 会话");
            }

            return engine!;
        }

        /// <summary>拒绝链接、备用数据流和验收目录之外的任何可执行路径。</summary>
        /// <param name="executable">待检查的文件。</param>
        /// <returns>通过核验的绝对路径。</returns>
        private static string RequireTrialImage(string executable)
        {
            var path = Path.GetFullPath(executable);
            var root = Path.GetPathRoot(path)!;
            var directory = new FileInfo(path).Directory!;
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (path.AsSpan(root.Length).Contains(':') || new DriveInfo(root).DriveType != DriveType.Fixed ||
                !Path.GetFileName(path).Equals(ImageName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(directory.Parent?.FullName, downloads, StringComparison.OrdinalIgnoreCase) ||
                !directory.Name.StartsWith(DirectoryPrefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(directory.Name.AsSpan(DirectoryPrefix.Length), "N", out _))
            {
                throw new ArgumentException("规则只允许绑到 Downloads 内本轮监管验收副本。", nameof(executable));
            }

            ProfileStore.EnsureNoReparseAncestors(path);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("监管验收副本不存在。");
            }

            return path;
        }

        /// <summary>按已知键独立查询过滤器。</summary>
        /// <param name="key">验收固定键。</param>
        /// <returns>仅该过滤器存在时为 true。</returns>
        private bool FilterExists(Guid key)
        {
            var status = FwpmFilterGetByKey0(reader, in key, out var value);
            return Found(status, ref value, FilterNotFound);
        }

        /// <summary>按已知键读出过滤器的运行时 ID；对象不存在即报错。</summary>
        /// <param name="key">验收固定键。</param>
        /// <returns>BFE 分配的 filterId。</returns>
        private ulong FilterId(Guid key)
        {
            var status = FwpmFilterGetByKey0(reader, in key, out var value);
            try
            {
                Check(status, "读取验收过滤器 ID");
                return Marshal.PtrToStructure<Filter>(value).FilterId;
            }
            finally
            {
                if (value != IntPtr.Zero)
                {
                    FwpmFreeMemory0(ref value);
                }
            }
        }

        /// <summary>释放 WFP 查询缓冲区，只把规定的未找到状态解释为不存在。</summary>
        /// <param name="status">WFP 状态。</param>
        /// <param name="value">原生缓冲区。</param>
        /// <param name="missing">预期未找到状态。</param>
        /// <returns>对象存在则为 true。</returns>
        private static bool Found(uint status, ref IntPtr value, uint missing)
        {
            if (value != IntPtr.Zero)
            {
                FwpmFreeMemory0(ref value);
            }

            if (status == missing)
            {
                return false;
            }

            Check(status, "查询监管验收对象");
            return true;
        }

        /// <summary>删除操作允许对象已不存在，其余错误必须中止事务。</summary>
        /// <param name="status">WFP 状态。</param>
        /// <param name="missing">预期未找到状态。</param>
        private static void DeleteOrMissing(uint status, uint missing)
        {
            if (status != missing)
            {
                Check(status, "删除监管验收对象");
            }
        }
    }

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmFilterGetByKey0(EngineHandle engine, in Guid key, out IntPtr filter);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmSubLayerGetByKey0(EngineHandle engine, in Guid key, out IntPtr sublayer);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmFilterDeleteByKey0(EngineHandle engine, in Guid key);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmSubLayerDeleteByKey0(EngineHandle engine, in Guid key);
}
