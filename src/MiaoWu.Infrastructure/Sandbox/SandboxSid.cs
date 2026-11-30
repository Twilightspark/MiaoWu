using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MiaoWu.Infrastructure.Sandbox
{
    /// <summary>
    /// 工作区的写能力 SID：由工作区规范化路径派生出的确定性 <c>S-1-4-x-y</c>。
    /// 同一个工作区（跨会话、跨重启）永远得到同一个 SID，目录上的 ACE 只需写一次。
    /// </summary>
    /// <remarks>
    /// SID 本身不是秘密：它的权力只来自“哪些对象为它写了 ACE”。只有为这个工作区
    /// 生成的受限令牌会把它放进 restricting 列表，所以别的进程即使知道 SID 也拿不到令牌。
    /// 子授权值取 SHA-256 前 8 字节并压到 30 位，与 DSH 的 workspace-write 能力 SID 同形。
    /// </remarks>
    public static class WorkspaceCapabilitySid
    {
        private const uint MaxSubAuthority = (1u << 30) - 1;

        /// <summary>按工作区根目录派生写能力 SID（S-1-4-a-b）。</summary>
        public static string FromWorkspaceRoot(string workspaceRoot)
        {
            string canonical = NormalizeRoot(workspaceRoot);
            if (canonical.Length == 0)
            {
                throw new ArgumentException("工作区路径不能为空。", nameof(workspaceRoot));
            }

            byte[] digest = ComputeDigest(canonical);
            uint first = (BitConverter.ToUInt32(digest, 0) % MaxSubAuthority) + 1;
            uint second = (BitConverter.ToUInt32(digest, 4) % MaxSubAuthority) + 1;
            return "S-1-4-" + first.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "-" + second.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 规范化工作区路径：绝对路径、去掉末尾分隔符、统一大写。
        /// Windows 路径大小写不敏感，统一大写才能让同一个目录的不同写法得到同一个 SID。
        /// </summary>
        public static string NormalizeRoot(string workspaceRoot)
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                return string.Empty;
            }

            string full;
            try
            {
                full = Path.GetFullPath(workspaceRoot.Trim());
            }
            catch (Exception)
            {
                return string.Empty;
            }

            while (full.Length > 3
                && (full[full.Length - 1] == Path.DirectorySeparatorChar
                    || full[full.Length - 1] == Path.AltDirectorySeparatorChar))
            {
                full = full.Substring(0, full.Length - 1);
            }

            return full.ToUpperInvariant();
        }

        private static byte[] ComputeDigest(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            }
        }
    }

    /// <summary>一个由非托管内存持有的 SID；释放方式取决于它是 API 分配还是我们自己的缓冲区。</summary>
    internal sealed class SandboxSid : IDisposable
    {
        private readonly bool _localAlloc;
        private bool _disposed;

        private SandboxSid(IntPtr pointer, bool localAlloc)
        {
            Pointer = pointer;
            _localAlloc = localAlloc;
        }

        public IntPtr Pointer { get; private set; }

        /// <summary>创建一个众所周知 SID（<c>WinWorldSid</c> / <c>WinLowLabelSid</c>）。</summary>
        public static SandboxSid WellKnown(int wellKnownType)
        {
            IntPtr buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(
                SandboxNative.SecurityMaxSidSize);
            uint size = SandboxNative.SecurityMaxSidSize;
            if (!NativeMethods.CreateWellKnownSid(wellKnownType, IntPtr.Zero, buffer, ref size))
            {
                int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
                throw new SandboxNativeException("CreateWellKnownSid", error, "创建众所周知 SID");
            }

            return new SandboxSid(buffer, false);
        }

        /// <summary>解析 SDDL 字符串（例如 <c>S-1-4-…</c>）。</summary>
        public static SandboxSid FromString(string sid)
        {
            IntPtr pointer;
            if (!NativeMethods.ConvertStringSidToSidW(sid, out pointer) || pointer == IntPtr.Zero)
            {
                int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                throw new SandboxNativeException("ConvertStringSidToSidW", error, "解析 SID " + sid);
            }

            return new SandboxSid(pointer, true);
        }

        /// <summary>复制一个外部 SID（例如令牌里的 logon SID）。</summary>
        public static SandboxSid CopyOf(IntPtr sid)
        {
            int length = NativeMethods.GetLengthSid(sid);
            if (length <= 0)
            {
                throw new SandboxNativeException(
                    "GetLengthSid",
                    System.Runtime.InteropServices.Marshal.GetLastWin32Error(),
                    "读取 SID 长度");
            }

            IntPtr buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(length);
            if (!NativeMethods.CopySid(length, buffer, sid))
            {
                int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
                throw new SandboxNativeException("CopySid", error, "复制 SID");
            }

            return new SandboxSid(buffer, false);
        }

        public string ToSidString()
        {
            IntPtr text;
            if (!NativeMethods.ConvertSidToStringSidW(Pointer, out text) || text == IntPtr.Zero)
            {
                int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                throw new SandboxNativeException("ConvertSidToStringSidW", error, "输出 SID 文本");
            }

            try
            {
                return System.Runtime.InteropServices.Marshal.PtrToStringUni(text) ?? string.Empty;
            }
            finally
            {
                NativeMethods.LocalFree(text);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (Pointer == IntPtr.Zero)
            {
                return;
            }

            if (_localAlloc)
            {
                NativeMethods.LocalFree(Pointer);
            }
            else
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(Pointer);
            }

            Pointer = IntPtr.Zero;
        }
    }
}
