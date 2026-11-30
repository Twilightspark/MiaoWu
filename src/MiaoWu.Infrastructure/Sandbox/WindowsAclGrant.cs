using System;
using System.Runtime.InteropServices;

namespace MiaoWu.Infrastructure.Sandbox
{
    /// <summary>
    /// 工作区目录的 ACL 授权：给能力 SID 一条可继承的写 ACE，给 Everyone 一条
    /// 可继承的“禁止删除子项”DENY ACE，并把目录的完整性标签降到 Low。
    /// </summary>
    /// <remarks>
    /// 三件事必须一起做才有意义：
    /// <list type="bullet">
    /// <item>写 ACE 让受限令牌（restricting SID 里带能力 SID）能写工作区；</item>
    /// <item>Low 标签让 Low 完整性级别的子进程不会被“向上写”挡住；</item>
    /// <item>Everyone 的 FILE_DELETE_CHILD 拒绝项堵掉“靠父目录的 ambient 删除权删掉工作区本身”的逃逸。</item>
    /// </list>
    /// 授权是幂等的：ACE 与标签都已存在时直接返回，不做整棵树的重写。
    /// </remarks>
    internal static class WindowsAclGrant
    {
        /// <summary>确保 <paramref name="directory"/> 带有沙箱写授权；失败抛 <see cref="SandboxNativeException"/>。</summary>
        public static void EnsureGrant(
            string directory,
            SandboxSid capability,
            SandboxSid world,
            SandboxSid lowLabel)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                throw new ArgumentException("目录不能为空。", nameof(directory));
            }

            IntPtr descriptor;
            IntPtr dacl;
            IntPtr labelAcl;
            IntPtr owner;
            IntPtr group;
            uint readResult = NativeMethods.GetNamedSecurityInfoW(
                directory,
                SandboxNative.SeFileObject,
                SandboxNative.DaclSecurityInformation | SandboxNative.LabelSecurityInformation,
                out owner,
                out group,
                out dacl,
                out labelAcl,
                out descriptor);

            if (readResult != SandboxNative.ErrorSuccess)
            {
                throw new SandboxNativeException(
                    "GetNamedSecurityInfoW",
                    unchecked((int)readResult),
                    "读取工作区安全描述符");
            }

            try
            {
                if (HasGrant(dacl, capability)
                    && HasDeleteChildDeny(dacl, world)
                    && HasLowLabel(labelAcl, lowLabel))
                {
                    return;
                }

                IntPtr newDacl = MergeDacl(dacl, capability, world);
                try
                {
                    IntPtr newLabel = BuildLowLabelAcl(lowLabel);
                    try
                    {
                        uint writeResult = NativeMethods.SetNamedSecurityInfoW(
                            directory,
                            SandboxNative.SeFileObject,
                            SandboxNative.DaclSecurityInformation | SandboxNative.LabelSecurityInformation,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            newDacl,
                            newLabel);

                        if (writeResult != SandboxNative.ErrorSuccess)
                        {
                            string detail = "写入工作区 ACL 与完整性标签";
                            if (writeResult == SandboxNative.ErrorAccessDenied)
                            {
                                // 目录属主本应有隐式 WRITE_DAC；拒绝访问通常意味着应用已在受限令牌里运行。
                                detail += "（当前进程可能已在受限沙箱里运行，改不动目录安全描述符）";
                            }

                            throw new SandboxNativeException(
                                "SetNamedSecurityInfoW",
                                unchecked((int)writeResult),
                                detail);
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(newLabel);
                    }
                }
                finally
                {
                    NativeMethods.LocalFree(newDacl);
                }
            }
            finally
            {
                if (descriptor != IntPtr.Zero)
                {
                    NativeMethods.LocalFree(descriptor);
                }
            }
        }

        /// <summary>撤掉能力 SID 的所有 ACE（目录级 REVOKE）。标签保留：别的授权可能还在用。</summary>
        public static void Revoke(string directory, SandboxSid capability)
        {
            IntPtr descriptor;
            IntPtr dacl;
            IntPtr labelAcl;
            IntPtr owner;
            IntPtr group;
            uint readResult = NativeMethods.GetNamedSecurityInfoW(
                directory,
                SandboxNative.SeFileObject,
                SandboxNative.DaclSecurityInformation,
                out owner,
                out group,
                out dacl,
                out labelAcl,
                out descriptor);

            if (readResult != SandboxNative.ErrorSuccess)
            {
                throw new SandboxNativeException(
                    "GetNamedSecurityInfoW",
                    unchecked((int)readResult),
                    "读取工作区安全描述符");
            }

            try
            {
                if (dacl == IntPtr.Zero)
                {
                    return;
                }

                var entry = new NativeMethods.ExplicitAccess
                {
                    AccessPermissions = 0,
                    AccessMode = SandboxNative.RevokeAccess,
                    Inheritance = SandboxNative.NoInheritance,
                    Trustee = BuildTrustee(capability, SandboxNative.TrusteeIsSid)
                };

                IntPtr newDacl;
                uint mergeResult = NativeMethods.SetEntriesInAclW(1, new[] { entry }, dacl, out newDacl);
                if (mergeResult != SandboxNative.ErrorSuccess)
                {
                    throw new SandboxNativeException(
                        "SetEntriesInAclW",
                        unchecked((int)mergeResult),
                        "撤销工作区写授权");
                }

                try
                {
                    uint writeResult = NativeMethods.SetNamedSecurityInfoW(
                        directory,
                        SandboxNative.SeFileObject,
                        SandboxNative.DaclSecurityInformation,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        newDacl,
                        IntPtr.Zero);

                    if (writeResult != SandboxNative.ErrorSuccess)
                    {
                        throw new SandboxNativeException(
                            "SetNamedSecurityInfoW",
                            unchecked((int)writeResult),
                            "撤销工作区写授权");
                    }
                }
                finally
                {
                    NativeMethods.LocalFree(newDacl);
                }
            }
            finally
            {
                if (descriptor != IntPtr.Zero)
                {
                    NativeMethods.LocalFree(descriptor);
                }
            }
        }

        /// <summary>目录上是否已经有完整的写授权（写 ACE + 删除子项拒绝 + Low 标签）。</summary>
        public static bool IsGranted(
            string directory,
            SandboxSid capability,
            SandboxSid world,
            SandboxSid lowLabel)
        {
            IntPtr descriptor;
            IntPtr dacl;
            IntPtr labelAcl;
            IntPtr owner;
            IntPtr group;
            uint readResult = NativeMethods.GetNamedSecurityInfoW(
                directory,
                SandboxNative.SeFileObject,
                SandboxNative.DaclSecurityInformation | SandboxNative.LabelSecurityInformation,
                out owner,
                out group,
                out dacl,
                out labelAcl,
                out descriptor);

            if (readResult != SandboxNative.ErrorSuccess)
            {
                return false;
            }

            try
            {
                return HasGrant(dacl, capability)
                    && HasDeleteChildDeny(dacl, world)
                    && HasLowLabel(labelAcl, lowLabel);
            }
            finally
            {
                if (descriptor != IntPtr.Zero)
                {
                    NativeMethods.LocalFree(descriptor);
                }
            }
        }

        private static IntPtr MergeDacl(IntPtr oldDacl, SandboxSid capability, SandboxSid world)
        {
            var entries = new[]
            {
                // 先 DENY：Everyone 不能借父目录的 ambient 删除权删掉工作区的子项。
                new NativeMethods.ExplicitAccess
                {
                    AccessPermissions = SandboxNative.FileDeleteChild,
                    AccessMode = SandboxNative.DenyAccess,
                    Inheritance = SandboxNative.ContainerInheritAce,
                    Trustee = BuildTrustee(world, SandboxNative.TrusteeIsWellKnownGroup)
                },
                new NativeMethods.ExplicitAccess
                {
                    AccessPermissions = SandboxNative.GrantMask,
                    AccessMode = SandboxNative.GrantAccess,
                    Inheritance = SandboxNative.SubContainersAndObjectsInherit,
                    Trustee = BuildTrustee(capability, SandboxNative.TrusteeIsSid)
                }
            };

            IntPtr newDacl;
            uint result = NativeMethods.SetEntriesInAclW(
                entries.Length,
                entries,
                oldDacl,
                out newDacl);

            if (result != SandboxNative.ErrorSuccess)
            {
                throw new SandboxNativeException(
                    "SetEntriesInAclW",
                    unchecked((int)result),
                    "合并工作区写授权");
            }

            return newDacl;
        }

        /// <summary>
        /// 构造一条“Low 完整性 + 禁止向上写”的标签 ACL（可继承）。
        /// ACL 大小 = 头 8 + ACE 头 4 + 策略 4 + SID 长度。
        /// </summary>
        private static IntPtr BuildLowLabelAcl(SandboxSid lowLabel)
        {
            int sidLength = NativeMethods.GetLengthSid(lowLabel.Pointer);
            if (sidLength <= 0)
            {
                throw new SandboxNativeException("GetLengthSid", Marshal.GetLastWin32Error(), "读取 Low 标签 SID");
            }

            int aclSize = 8 + 8 + sidLength;
            IntPtr acl = Marshal.AllocHGlobal(aclSize);
            try
            {
                if (!NativeMethods.InitializeAcl(acl, aclSize, SandboxNative.AclRevision))
                {
                    throw new SandboxNativeException(
                        "InitializeAcl",
                        Marshal.GetLastWin32Error(),
                        "构造完整性标签 ACL");
                }

                if (!NativeMethods.AddMandatoryAce(
                    acl,
                    SandboxNative.AclRevision,
                    SandboxNative.ContainerInheritAce,
                    SandboxNative.SystemMandatoryLabelNoWriteUp,
                    lowLabel.Pointer))
                {
                    throw new SandboxNativeException(
                        "AddMandatoryAce",
                        Marshal.GetLastWin32Error(),
                        "写入完整性标签 ACE");
                }

                return acl;
            }
            catch (Exception)
            {
                Marshal.FreeHGlobal(acl);
                throw;
            }
        }

        private static NativeMethods.Trustee BuildTrustee(SandboxSid sid, int type)
        {
            return new NativeMethods.Trustee
            {
                Form = SandboxNative.TrusteeIsSid,
                Type = type,
                Name = sid.Pointer,
                MultipleTrustee = IntPtr.Zero,
                MultipleTrusteeOperation = 0
            };
        }

        private static bool HasGrant(IntPtr dacl, SandboxSid capability)
        {
            return HasAce(
                dacl,
                SandboxNative.AccessAllowedAceType,
                SandboxNative.GrantMask,
                SandboxNative.SubContainersAndObjectsInherit,
                capability);
        }

        private static bool HasDeleteChildDeny(IntPtr dacl, SandboxSid world)
        {
            return HasAce(
                dacl,
                SandboxNative.AccessDeniedAceType,
                SandboxNative.FileDeleteChild,
                SandboxNative.ContainerInheritAce,
                world);
        }

        private static bool HasLowLabel(IntPtr labelAcl, SandboxSid lowLabel)
        {
            return HasAce(
                labelAcl,
                SandboxNative.SystemMandatoryLabelAceType,
                SandboxNative.SystemMandatoryLabelNoWriteUp,
                SandboxNative.ContainerInheritAce,
                lowLabel);
        }

        /// <summary>遍历 ACL，找一条类型 / 掩码 / 继承标志 / SID 都匹配的 ACE。</summary>
        private static bool HasAce(IntPtr acl, int aceType, uint mask, int inheritance, SandboxSid sid)
        {
            if (acl == IntPtr.Zero || sid == null)
            {
                return false;
            }

            int aceCount = Marshal.ReadInt16(acl, 4) & 0xFFFF;
            long cursor = acl.ToInt64() + 8;
            for (int i = 0; i < aceCount; i++)
            {
                IntPtr ace = new IntPtr(cursor);
                byte type = Marshal.ReadByte(ace, 0);
                byte flags = Marshal.ReadByte(ace, 1);
                int size = Marshal.ReadInt16(ace, 2) & 0xFFFF;
                if (size < 16)
                {
                    return false;
                }

                if (type == aceType)
                {
                    uint aceMask = unchecked((uint)Marshal.ReadInt32(ace, 4));
                    bool flagsMatch = (flags & inheritance) == inheritance;
                    IntPtr aceSid = new IntPtr(ace.ToInt64() + 8);
                    if (flagsMatch && (aceMask & mask) == mask && NativeMethods.EqualSid(aceSid, sid.Pointer))
                    {
                        return true;
                    }
                }

                cursor += size;
            }

            return false;
        }
    }
}
