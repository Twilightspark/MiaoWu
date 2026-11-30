using System;
using System.Runtime.InteropServices;

namespace MiaoWu.Infrastructure.Sandbox
{
    /// <summary>
    /// 受限令牌：<c>DISABLE_MAX_PRIVILEGE | WRITE_RESTRICTED</c>，restricting 列表为
    /// <c>[logon SID, Everyone, 工作区能力 SID]</c>，完整性级别降到 Low。
    /// </summary>
    /// <remarks>
    /// 为什么是这几个 SID：
    /// <list type="bullet">
    /// <item>logon SID：WinSta0 / 桌面等按登录会话保护的对象需要它，缺了子进程初始化会失败；</item>
    /// <item>Everyone：只读访问的“保活”项，缺了 CRT / CNG 初始化会崩；</item>
    /// <item>能力 SID：唯一的写入口，只由工作区目录上的 ACE 授权。</item>
    /// </list>
    /// <c>WRITE_RESTRICTED</c> 只对写类访问做第二遍检查，所以读不受影响，越界写会被拒绝。
    /// 任何一步失败都抛异常——绝不回退成“用完整令牌启动”。
    /// </remarks>
    internal sealed class RestrictedToken : IDisposable
    {
        public RestrictedToken(IntPtr handle, string writeSid)
        {
            Handle = handle;
            WriteSid = writeSid;
        }

        public IntPtr Handle { get; private set; }

        public string WriteSid { get; }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(Handle);
                Handle = IntPtr.Zero;
            }
        }
    }

    internal static class RestrictedTokenFactory
    {
        /// <summary>为指定工作区能力 SID 创建一个受限令牌。</summary>
        public static RestrictedToken Create(string capabilitySidText)
        {
            if (string.IsNullOrWhiteSpace(capabilitySidText))
            {
                throw new ArgumentException("能力 SID 不能为空。", nameof(capabilitySidText));
            }

            IntPtr processToken = IntPtr.Zero;
            try
            {
                if (!NativeMethods.OpenProcessToken(
                    NativeMethods.GetCurrentProcess(),
                    SandboxNative.TokenAssignPrimary
                        | SandboxNative.TokenDuplicate
                        | SandboxNative.TokenQuery
                        | SandboxNative.TokenAdjustDefault,
                    out processToken))
                {
                    throw new SandboxNativeException(
                        "OpenProcessToken",
                        Marshal.GetLastWin32Error(),
                        "打开当前进程令牌");
                }

                using (SandboxSid logonSid = FindLogonSid(processToken))
                using (SandboxSid worldSid = SandboxSid.WellKnown(SandboxNative.WinWorldSid))
                using (SandboxSid lowLabel = SandboxSid.WellKnown(SandboxNative.WinLowLabelSid))
                using (SandboxSid capability = SandboxSid.FromString(capabilitySidText))
                {
                    IntPtr restricted = CreateRestricted(processToken, logonSid, worldSid, capability);
                    var token = new RestrictedToken(restricted, capabilitySidText);
                    try
                    {
                        ApplyLowIntegrity(restricted, lowLabel);
                        GrantDefaultDacl(restricted, capability);
                        return token;
                    }
                    catch (Exception)
                    {
                        token.Dispose();
                        throw;
                    }
                }
            }
            finally
            {
                if (processToken != IntPtr.Zero)
                {
                    NativeMethods.CloseHandle(processToken);
                }
            }
        }

        private static IntPtr CreateRestricted(
            IntPtr processToken,
            SandboxSid logonSid,
            SandboxSid worldSid,
            SandboxSid capability)
        {
            var restricting = new[]
            {
                new NativeMethods.SidAndAttributes { Sid = logonSid.Pointer, Attributes = 0 },
                new NativeMethods.SidAndAttributes { Sid = worldSid.Pointer, Attributes = 0 },
                new NativeMethods.SidAndAttributes { Sid = capability.Pointer, Attributes = 0 }
            };

            GCHandle pinned = GCHandle.Alloc(restricting, GCHandleType.Pinned);
            try
            {
                IntPtr newToken;
                bool created = NativeMethods.CreateRestrictedToken(
                    processToken,
                    SandboxNative.DisableMaxPrivilege | SandboxNative.WriteRestricted,
                    0,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero,
                    (uint)restricting.Length,
                    pinned.AddrOfPinnedObject(),
                    out newToken);

                if (!created || newToken == IntPtr.Zero)
                {
                    int error = Marshal.GetLastWin32Error();
                    string detail = "创建受限令牌（restricting SID 3 个）";
                    if (error == 87 || error == 1314)
                    {
                        // 常见于应用本身已在别的沙箱（例如受限终端 / 另一个受限令牌）里运行。
                        detail += "；当前进程可能已在受限令牌下运行";
                    }

                    throw new SandboxNativeException("CreateRestrictedToken", error, detail);
                }

                return newToken;
            }
            finally
            {
                pinned.Free();
            }
        }

        private static void ApplyLowIntegrity(IntPtr token, SandboxSid lowLabel)
        {
            var label = new NativeMethods.SidAndAttributes
            {
                Sid = lowLabel.Pointer,
                Attributes = SandboxNative.SeGroupIntegrity
            };

            int size = Marshal.SizeOf(typeof(NativeMethods.SidAndAttributes));
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(label, buffer, false);
                if (!NativeMethods.SetTokenInformation(
                    token,
                    SandboxNative.TokenIntegrityLevel,
                    buffer,
                    size))
                {
                    throw new SandboxNativeException(
                        "SetTokenInformation",
                        Marshal.GetLastWin32Error(),
                        "把令牌完整性级别降到 Low");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>
        /// 给令牌的默认 DACL 补一条能力 SID 的完全访问 ACE：子进程自己新建对象
        /// （管道、临时文件）时，对象默认 DACL 必须能通过写检查的第二遍。
        /// </summary>
        private static void GrantDefaultDacl(IntPtr token, SandboxSid capability)
        {
            int needed;
            NativeMethods.GetTokenInformation(token, SandboxNative.TokenDefaultDacl, IntPtr.Zero, 0, out needed);
            if (needed <= 0)
            {
                throw new SandboxNativeException(
                    "GetTokenInformation",
                    Marshal.GetLastWin32Error(),
                    "读取令牌默认 DACL 长度");
            }

            IntPtr buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (!NativeMethods.GetTokenInformation(
                    token,
                    SandboxNative.TokenDefaultDacl,
                    buffer,
                    needed,
                    out needed))
                {
                    throw new SandboxNativeException(
                        "GetTokenInformation",
                        Marshal.GetLastWin32Error(),
                        "读取令牌默认 DACL");
                }

                IntPtr currentDacl = Marshal.ReadIntPtr(buffer);
                var entry = new NativeMethods.ExplicitAccess
                {
                    AccessPermissions = SandboxNative.FileAllAccess,
                    AccessMode = SandboxNative.GrantAccess,
                    Inheritance = SandboxNative.SubContainersAndObjectsInherit,
                    Trustee = new NativeMethods.Trustee
                    {
                        Form = SandboxNative.TrusteeIsSid,
                        Type = SandboxNative.TrusteeIsSid,
                        Name = capability.Pointer,
                        MultipleTrustee = IntPtr.Zero,
                        MultipleTrusteeOperation = 0
                    }
                };

                IntPtr newDacl;
                uint mergeResult = NativeMethods.SetEntriesInAclW(1, new[] { entry }, currentDacl, out newDacl);
                if (mergeResult != SandboxNative.ErrorSuccess)
                {
                    throw new SandboxNativeException(
                        "SetEntriesInAclW",
                        unchecked((int)mergeResult),
                        "合并令牌默认 DACL");
                }

                try
                {
                    IntPtr info = Marshal.AllocHGlobal(IntPtr.Size);
                    try
                    {
                        Marshal.WriteIntPtr(info, 0, newDacl);
                        if (!NativeMethods.SetTokenInformation(
                            token,
                            SandboxNative.TokenDefaultDacl,
                            info,
                            IntPtr.Size))
                        {
                            throw new SandboxNativeException(
                                "SetTokenInformation",
                                Marshal.GetLastWin32Error(),
                                "写回令牌默认 DACL");
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(info);
                    }
                }
                finally
                {
                    NativeMethods.LocalFree(newDacl);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>从令牌的组里找出登录会话 SID（属性带 <c>SE_GROUP_LOGON_ID</c>）。</summary>
        private static SandboxSid FindLogonSid(IntPtr token)
        {
            int needed;
            NativeMethods.GetTokenInformation(token, SandboxNative.TokenGroups, IntPtr.Zero, 0, out needed);
            if (needed <= 0)
            {
                throw new SandboxNativeException(
                    "GetTokenInformation",
                    Marshal.GetLastWin32Error(),
                    "读取令牌组长度");
            }

            IntPtr buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (!NativeMethods.GetTokenInformation(
                    token,
                    SandboxNative.TokenGroups,
                    buffer,
                    needed,
                    out needed))
                {
                    throw new SandboxNativeException(
                        "GetTokenInformation",
                        Marshal.GetLastWin32Error(),
                        "读取令牌组");
                }

                int groupCount = Marshal.ReadInt32(buffer);
                // TOKEN_GROUPS 的数组起点：x64 按 8 字节对齐是 8，x86 是 4。
                int offset = IntPtr.Size == 8 ? 8 : 4;
                int stride = Marshal.SizeOf(typeof(NativeMethods.SidAndAttributes));
                for (int i = 0; i < groupCount; i++)
                {
                    IntPtr entry = new IntPtr(buffer.ToInt64() + offset + (long)i * stride);
                    IntPtr sid = Marshal.ReadIntPtr(entry);
                    uint attributes = unchecked((uint)Marshal.ReadInt32(entry, IntPtr.Size));
                    if (sid != IntPtr.Zero && (attributes & SandboxNative.SeGroupLogonId) == SandboxNative.SeGroupLogonId)
                    {
                        return SandboxSid.CopyOf(sid);
                    }
                }

                throw new SandboxNativeException(
                    "GetTokenInformation",
                    0,
                    "令牌里没有登录会话 SID，无法创建受限令牌");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
}
