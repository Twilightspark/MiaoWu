using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace MiaoWu.Infrastructure.Sandbox
{
    /// <summary>子进程环境块：继承当前进程的环境变量，但把 TEMP / TMP 指到工作区内的沙箱临时目录。</summary>
    /// <remarks>
    /// 沙箱子进程是 Low 完整性，写不了用户目录下的 %TEMP%；不换临时目录的话，
    /// 编译器、包管理器这类会写临时文件的命令会直接失败。
    /// </remarks>
    internal static class SandboxEnvironment
    {
        /// <summary>生成排序后的 <c>KEY=VALUE</c> 行；Windows 要求环境块按不区分大小写排序。</summary>
        public static List<string> BuildEntries(string tempDirectory)
        {
            var entries = new List<string>();
            IDictionary variables = Environment.GetEnvironmentVariables();
            foreach (DictionaryEntry entry in variables)
            {
                string key = entry.Key as string;
                if (string.IsNullOrEmpty(key) || key.IndexOf('=') >= 0)
                {
                    continue;
                }

                entries.Add(key + "=" + (entry.Value as string ?? string.Empty));
            }

            if (!string.IsNullOrWhiteSpace(tempDirectory))
            {
                entries.RemoveAll(line => IsKey(line, "TEMP") || IsKey(line, "TMP"));
                entries.Add("TEMP=" + tempDirectory);
                entries.Add("TMP=" + tempDirectory);
            }

            entries.Sort(StringComparer.OrdinalIgnoreCase);
            return entries;
        }

        /// <summary>把 <see cref="BuildEntries"/> 的结果封成 CreateProcess 需要的双 \0 结尾 UTF-16 块。</summary>
        public static IntPtr AllocateBlock(IList<string> entries)
        {
            var builder = new StringBuilder();
            for (int i = 0; i < entries.Count; i++)
            {
                builder.Append(entries[i]).Append('\0');
            }

            builder.Append('\0');
            string block = builder.ToString();
            IntPtr memory = Marshal.AllocHGlobal(block.Length * 2);
            for (int i = 0; i < block.Length; i++)
            {
                Marshal.WriteInt16(memory, i * 2, (short)block[i]);
            }

            return memory;
        }

        private static bool IsKey(string line, string key)
        {
            return line.Length > key.Length
                && line[key.Length] == '='
                && string.Equals(line.Substring(0, key.Length), key, StringComparison.OrdinalIgnoreCase);
        }
    }
}
