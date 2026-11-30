using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace MiaoWu.Infrastructure.Sandbox
{
    /// <summary>沙箱用到的 Win32 声明与常量。全部集中在 <see cref="NativeMethods"/>，不散落到业务代码。</summary>
    internal static class SandboxNative
    {
        // ---- 令牌权限 ----
        public const uint TokenAssignPrimary = 0x0001;
        public const uint TokenDuplicate = 0x0002;
        public const uint TokenQuery = 0x0008;
        public const uint TokenAdjustDefault = 0x0080;

        // ---- TOKEN_INFORMATION_CLASS ----
        public const int TokenGroups = 2;
        public const int TokenDefaultDacl = 6;
        public const int TokenIntegrityLevel = 25;

        // ---- 组属性 ----
        public const uint SeGroupLogonId = 0xC0000000;
        public const uint SeGroupIntegrity = 0x00000020;

        // ---- CreateRestrictedToken 标志 ----
        public const uint DisableMaxPrivilege = 0x0001;
        public const uint WriteRestricted = 0x0008;

        // ---- WELL_KNOWN_SID_TYPE ----
        public const int WinWorldSid = 1;
        public const int WinLowLabelSid = 66;

        // ---- 安全信息 ----
        public const uint DaclSecurityInformation = 0x00000004;
        public const uint LabelSecurityInformation = 0x00000010;
        public const int SeFileObject = 1;

        // ---- ACL ----
        public const int AclRevision = 2;
        public const int AccessAllowedAceType = 0;
        public const int AccessDeniedAceType = 1;
        public const int SystemMandatoryLabelAceType = 0x11;
        public const uint SystemMandatoryLabelNoWriteUp = 0x00000001;
        public const uint FileDeleteChild = 0x0040;
        public const uint FileGenericWrite = 0x00120116;
        public const uint Delete = 0x00010000;
        public const uint StandardRightsWrite = 0x00020000;
        public const uint FileAllAccess = 0x001F01FF;

        /// <summary>
        /// 能力 SID 的写授权掩码：可写、可删、可删子项，但不含 WRITE_DAC / WRITE_OWNER，
        /// 沙箱内的进程不能改 DACL 或拿所有权来扩大自己的权限。
        /// </summary>
        public const uint GrantMask = (FileGenericWrite | Delete | FileDeleteChild) & ~StandardRightsWrite;

        public const int TrusteeIsSid = 0;
        public const int TrusteeIsWellKnownGroup = 5;
        public const int GrantAccess = 1;
        public const int DenyAccess = 3;
        public const int RevokeAccess = 4;
        public const int SubContainersAndObjectsInherit = 0x3;
        public const int ContainerInheritAce = 0x2;
        public const int NoInheritance = 0;

        // ---- 进程创建 ----
        public const uint CreateNoWindow = 0x08000000;
        public const uint CreateUnicodeEnvironment = 0x00000400;
        public const uint StartfUseStdHandles = 0x00000100;
        public const uint HandleFlagInherit = 0x00000001;
        public const uint Infinite = 0xFFFFFFFF;

        // ---- Job 对象 ----
        public const int JobObjectExtendedLimitInformation = 9;
        public const uint JobObjectLimitKillOnJobClose = 0x00002000;

        // ---- 通用 ----
        public const uint ErrorSuccess = 0;
        public const uint ErrorInsufficientBuffer = 122;
        public const uint ErrorAccessDenied = 5;

        public const int SecurityMaxSidSize = 68;
    }

    /// <summary>一次 Win32 调用的失败：带 API 名与原始错误码，便于诊断。</summary>
    internal sealed class SandboxNativeException : Exception
    {
        public SandboxNativeException(string api, int errorCode, string detail)
            : base(BuildMessage(api, errorCode, detail))
        {
            Api = api;
            ErrorCode = errorCode;
        }

        public string Api { get; }

        public int ErrorCode { get; }

        private static string BuildMessage(string api, int errorCode, string detail)
        {
            string message = string.IsNullOrWhiteSpace(detail)
                ? api + " 失败（Win32 " + errorCode + "）"
                : detail + "：" + api + " 失败（Win32 " + errorCode + "）";
            try
            {
                string text = new Win32Exception(errorCode).Message;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    message += " " + text;
                }
            }
            catch (Exception)
            {
            }

            return message;
        }
    }

    internal static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct SecurityAttributes
        {
            public int Length;
            public int InheritHandle;
            public IntPtr SecurityDescriptor;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct StartupInfo
        {
            public int Size;
            public string Reserved;
            public string Desktop;
            public string Title;
            public int X;
            public int Y;
            public int XSize;
            public int YSize;
            public int XCountChars;
            public int YCountChars;
            public int FillAttribute;
            public int Flags;
            public short ShowWindow;
            public short Reserved2Size;
            public IntPtr Reserved2;
            public IntPtr StdInput;
            public IntPtr StdOutput;
            public IntPtr StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ProcessInformation
        {
            public IntPtr Process;
            public IntPtr Thread;
            public int ProcessId;
            public int ThreadId;
        }

        /// <summary>
        /// TRUSTEE_W 的字段顺序按 Win32 原样排列：MultipleTrustee、操作码、Form、Type、名字。
        /// 顺序写错会让 SetEntriesInAclW 直接返回 ERROR_INVALID_PARAMETER（87）。
        /// </summary>
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct Trustee
        {
            public IntPtr MultipleTrustee;
            public int MultipleTrusteeOperation;
            public int Form;
            public int Type;
            public IntPtr Name;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct ExplicitAccess
        {
            public uint AccessPermissions;
            public int AccessMode;
            public int Inheritance;
            public Trustee Trustee;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SidAndAttributes
        {
            public IntPtr Sid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JobBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JobExtendedLimitInformation
        {
            public JobBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool GetTokenInformation(
            IntPtr token,
            int informationClass,
            IntPtr information,
            int length,
            out int returnedLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool SetTokenInformation(
            IntPtr token,
            int informationClass,
            IntPtr information,
            int length);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool CreateRestrictedToken(
            IntPtr existingToken,
            uint flags,
            uint disableSidCount,
            IntPtr sidsToDisable,
            uint deletePrivilegeCount,
            IntPtr privilegesToDelete,
            uint restrictedSidCount,
            IntPtr sidsToRestrict,
            out IntPtr newToken);

        [DllImport("advapi32.dll")]
        public static extern int GetLengthSid(IntPtr sid);

        [DllImport("advapi32.dll")]
        public static extern bool CopySid(int length, IntPtr destination, IntPtr source);

        [DllImport("advapi32.dll")]
        public static extern bool IsValidSid(IntPtr sid);

        [DllImport("advapi32.dll")]
        public static extern bool EqualSid(IntPtr sid1, IntPtr sid2);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool CreateWellKnownSid(
            int wellKnownSidType,
            IntPtr domainSid,
            IntPtr sid,
            ref uint size);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool ConvertStringSidToSidW(string stringSid, out IntPtr sid);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern uint GetNamedSecurityInfoW(
            string objectName,
            int objectType,
            uint securityInfo,
            out IntPtr owner,
            out IntPtr group,
            out IntPtr dacl,
            out IntPtr sacl,
            out IntPtr securityDescriptor);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern uint SetNamedSecurityInfoW(
            string objectName,
            int objectType,
            uint securityInfo,
            IntPtr owner,
            IntPtr group,
            IntPtr dacl,
            IntPtr sacl);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern uint SetEntriesInAclW(
            int count,
            ExplicitAccess[] entries,
            IntPtr oldAcl,
            out IntPtr newAcl);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool InitializeAcl(IntPtr acl, int size, int revision);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool AddMandatoryAce(
            IntPtr acl,
            int revision,
            int aceFlags,
            uint mandatoryPolicy,
            IntPtr labelSid);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr LocalFree(IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CreatePipe(
            out IntPtr readPipe,
            out IntPtr writePipe,
            ref SecurityAttributes attributes,
            uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateFileW(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            ref SecurityAttributes attributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CreateProcessAsUserW(
            IntPtr token,
            string applicationName,
            StringBuilder commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            bool inheritHandles,
            uint creationFlags,
            IntPtr environment,
            string currentDirectory,
            ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateProcess(IntPtr process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateJobObjectW(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(
            IntPtr job,
            int informationClass,
            IntPtr information,
            uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateJobObject(IntPtr job, uint exitCode);
    }
}
