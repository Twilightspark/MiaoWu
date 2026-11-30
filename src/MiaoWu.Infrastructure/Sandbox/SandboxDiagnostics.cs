using System;
using System.IO;
using System.Runtime.InteropServices;

namespace MiaoWu.Infrastructure.Sandbox
{
    /// <summary>一次命令沙箱自检的结果。</summary>
    public sealed class SandboxProbeResult
    {
        /// <summary>被检查的工作区。</summary>
        public string WorkspaceRoot { get; set; }

        /// <summary>由工作区路径派生的写能力 SID。</summary>
        public string CapabilitySid { get; set; }

        /// <summary>工作区目录上是否已经带完整的写授权（ACE + 删除子项拒绝 + Low 标签）。</summary>
        public bool AclGranted { get; set; }

        /// <summary>受限令牌能否创建成功。</summary>
        public bool TokenAvailable { get; set; }

        /// <summary>令牌创建失败的原因；成功时为空。</summary>
        public string TokenDetail { get; set; }

        /// <summary>当前进程的完整性级别（Low / Medium / High / 未知）。</summary>
        public string IntegrityLevel { get; set; }

        /// <summary>一句人话结论。</summary>
        public string Summary { get; set; }

        public override string ToString()
        {
            return "工作区：" + WorkspaceRoot + Environment.NewLine
                + "能力 SID：" + CapabilitySid + Environment.NewLine
                + "ACL 授权：" + (AclGranted ? "已就绪" : "缺失") + Environment.NewLine
                + "受限令牌：" + (TokenAvailable ? "可用" : "不可用：" + TokenDetail) + Environment.NewLine
                + "进程完整性：" + IntegrityLevel + Environment.NewLine
                + "结论：" + Summary;
        }
    }

    /// <summary>
    /// 命令沙箱自检：把“为什么不可用”拆成 ACL、令牌、完整性三段，方便在真机上定位。
    /// 只在被显式调用时执行，不参与日常会话路径。
    /// </summary>
    public static class SandboxDiagnostics
    {
        /// <summary>
        /// 检查一个工作区能否启用命令沙箱。
        /// </summary>
        /// <param name="workspaceRoot">工作区根目录。</param>
        /// <param name="grant">
        /// 为 <c>true</c> 时先把写授权写到目录上（会修改目录 ACL 与完整性标签），
        /// 只用于自检脚本与测试；应用运行期由 <see cref="WindowsCommandSandbox"/> 自己授权。
        /// </param>
        public static SandboxProbeResult Probe(string workspaceRoot, bool grant)
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                throw new ArgumentException("工作区路径不能为空。", nameof(workspaceRoot));
            }

            var result = new SandboxProbeResult
            {
                WorkspaceRoot = workspaceRoot,
                IntegrityLevel = DescribeIntegrity()
            };

            try
            {
                result.CapabilitySid = WorkspaceCapabilitySid.FromWorkspaceRoot(workspaceRoot);
            }
            catch (Exception exception)
            {
                result.Summary = "无法派生能力 SID：" + exception.Message;
                return result;
            }

            try
            {
                using (SandboxSid capability = SandboxSid.FromString(result.CapabilitySid))
                using (SandboxSid world = SandboxSid.WellKnown(SandboxNative.WinWorldSid))
                using (SandboxSid lowLabel = SandboxSid.WellKnown(SandboxNative.WinLowLabelSid))
                {
                    if (grant)
                    {
                        WindowsAclGrant.EnsureGrant(workspaceRoot, capability, world, lowLabel);
                    }

                    result.AclGranted = WindowsAclGrant.IsGranted(workspaceRoot, capability, world, lowLabel);
                }
            }
            catch (Exception exception)
            {
                result.AclGranted = false;
                result.Summary = "ACL 授权失败：" + exception.Message;
                return result;
            }

            try
            {
                using (RestrictedToken token = RestrictedTokenFactory.Create(result.CapabilitySid))
                {
                    result.TokenAvailable = token.Handle != IntPtr.Zero;
                }
            }
            catch (Exception exception)
            {
                result.TokenAvailable = false;
                result.TokenDetail = exception.Message;
            }

            if (result.AclGranted && result.TokenAvailable)
            {
                result.Summary = "可用：命令会在受限令牌下执行，只能写工作区。";
            }
            else if (!result.AclGranted)
            {
                result.Summary = "不可用：工作区缺少写授权（ACL / Low 完整性标签）。";
            }
            else
            {
                result.Summary = "不可用：受限令牌创建失败（常见原因是当前进程已在另一个受限令牌下运行）。";
            }

            return result;
        }

        /// <summary>
        /// 预览沙箱子进程的环境块（排序后的 <c>KEY=VALUE</c> 行）。自检与测试用：
        /// 沙箱子进程必须把 TEMP / TMP 指到工作区内的临时目录，否则写不了用户目录下的 %TEMP%。
        /// </summary>
        public static System.Collections.Generic.IReadOnlyList<string> PreviewEnvironment(string tempDirectory)
        {
            return SandboxEnvironment.BuildEntries(tempDirectory);
        }

        /// <summary>当前进程的完整性级别：只用于解释自检失败的原因。</summary>
        public static string DescribeIntegrity()
        {
            IntPtr token = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), SandboxNative.TokenQuery, out token))
                {
                    return "未知";
                }

                int size;
                NativeMethods.GetTokenInformation(token, SandboxNative.TokenIntegrityLevel, IntPtr.Zero, 0, out size);
                if (size <= 0)
                {
                    return "未知";
                }

                buffer = Marshal.AllocHGlobal(size);
                if (!NativeMethods.GetTokenInformation(token, SandboxNative.TokenIntegrityLevel, buffer, size, out size))
                {
                    return "未知";
                }

                IntPtr sid = Marshal.ReadIntPtr(buffer);
                if (sid == IntPtr.Zero)
                {
                    return "未知";
                }

                using (SandboxSid copy = SandboxSid.CopyOf(sid))
                {
                    string text = copy.ToSidString();
                    if (text.EndsWith("-4096", StringComparison.Ordinal))
                    {
                        return "Low";
                    }

                    if (text.EndsWith("-8192", StringComparison.Ordinal))
                    {
                        return "Medium";
                    }

                    if (text.EndsWith("-12288", StringComparison.Ordinal))
                    {
                        return "High";
                    }

                    if (text.EndsWith("-16384", StringComparison.Ordinal))
                    {
                        return "System";
                    }

                    return text;
                }
            }
            catch (Exception)
            {
                return "未知";
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                }

                if (token != IntPtr.Zero)
                {
                    NativeMethods.CloseHandle(token);
                }
            }
        }
    }
}
