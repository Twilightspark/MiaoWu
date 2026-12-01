using System;
using System.Globalization;
using System.IO;
using System.Text;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Logging;

namespace MiaoWu.Infrastructure.Versions
{
    /// <summary>
    /// 版本操作的审计写入：手动保存、回退、删除、GC 记进 <c>audit-yyyyMMdd.jsonl</c>；
    /// 自动快照只记应用日志，避免每天几百条噪声。
    /// </summary>
    internal sealed class VersionAuditLog
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string _logsDirectory;
        private readonly object _gate = new object();

        public VersionAuditLog(string logsDirectory)
        {
            _logsDirectory = logsDirectory;
        }

        public void Write(DateTimeOffset timestamp, string eventName, JsonValue payload)
        {
            if (string.IsNullOrWhiteSpace(_logsDirectory) || string.IsNullOrEmpty(eventName))
            {
                return;
            }

            JsonValue root = JsonValue.NewObject();
            root["ts"] = JsonValue.From(
                timestamp.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
            root["event"] = JsonValue.From(eventName);
            if (payload != null && payload.Kind == JsonKind.Object)
            {
                foreach (var member in payload.Members)
                {
                    root[member.Key] = member.Value;
                }
            }

            string line = LogSanitizer.Sanitize(JsonWriter.Write(root));
            string path = Path.Combine(
                _logsDirectory,
                "audit-"
                + timestamp.ToLocalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                + ".jsonl");

            lock (_gate)
            {
                try
                {
                    Directory.CreateDirectory(_logsDirectory);
                    var bytes = Utf8NoBom.GetBytes(line + "\n");
                    using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                    {
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush(true);
                    }
                }
                catch (Exception)
                {
                    // 审计写失败不能影响版本操作本身。
                }
            }
        }
    }
}
