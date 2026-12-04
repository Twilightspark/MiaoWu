using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MiaoWu.Infrastructure.Providers
{
    /// <summary>一条 SSE 帧。data 可能由多行 data: 组成，用 \n 连接。</summary>
    public sealed class SseFrame
    {
        public string Event { get; set; }

        public string Data { get; set; }

        public string Id { get; set; }
    }

    /// <summary>
    /// 最小 SSE 解析器：支持 CRLF/LF、注释行、多行 data、event/id 字段，
    /// 收到 data: [DONE] 时停止。不依赖第三方库。
    ///
    /// 读行不用 <see cref="StreamReader.ReadLineAsync()"/>：那个重载不接受取消令牌，
    /// 流停在半行时取消要等到底层超时才返回。这里自己按字节块读、用
    /// <see cref="Decoder"/> 增量解码，读操作可取消，并支持“空闲超时”。
    /// </summary>
    public static class SseReader
    {
        public static Task ReadAsync(
            Stream stream,
            Func<SseFrame, bool> onFrame,
            CancellationToken cancellationToken)
        {
            return ReadAsync(stream, onFrame, cancellationToken, 0);
        }

        /// <summary>
        /// 读取 SSE 流。
        /// </summary>
        /// <param name="idleTimeoutSeconds">
        /// 两次收到数据之间允许的最长间隔；小于等于 0 表示不设空闲超时。
        /// 超时抛 <see cref="TimeoutException"/>，由上层按可重试的网络错误处理。
        /// </param>
        public static async Task ReadAsync(
            Stream stream,
            Func<SseFrame, bool> onFrame,
            CancellationToken cancellationToken,
            int idleTimeoutSeconds)
        {
            if (stream == null)
            {
                throw new ArgumentNullException(nameof(stream));
            }

            if (onFrame == null)
            {
                throw new ArgumentNullException(nameof(onFrame));
            }

            Decoder decoder = new UTF8Encoding(false).GetDecoder();
            byte[] bytes = new byte[8192];
            char[] chars = new char[8192];
            int charPos = 0;
            int charLen = 0;
            bool eof = false;
            bool firstLine = true;
            var line = new StringBuilder();

            Func<CancellationToken, Task<string>> readLine = async token =>
            {
                while (true)
                {
                    for (; charPos < charLen; charPos++)
                    {
                        char current = chars[charPos];
                        if (current == '\n')
                        {
                            charPos++;
                            string text = line.ToString();
                            line.Length = 0;
                            if (text.Length > 0 && text[text.Length - 1] == '\r')
                            {
                                text = text.Substring(0, text.Length - 1);
                            }

                            if (firstLine)
                            {
                                firstLine = false;
                                if (text.Length > 0 && text[0] == '\uFEFF')
                                {
                                    text = text.Substring(1);
                                }
                            }

                            return text;
                        }

                        line.Append(current);
                    }

                    if (eof)
                    {
                        if (line.Length == 0)
                        {
                            return null;
                        }

                        string tail = line.ToString();
                        line.Length = 0;
                        if (tail.Length > 0 && tail[tail.Length - 1] == '\r')
                        {
                            tail = tail.Substring(0, tail.Length - 1);
                        }

                        firstLine = false;
                        return tail;
                    }

                    int read;
                    if (idleTimeoutSeconds > 0)
                    {
                        using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            idle.CancelAfter(TimeSpan.FromSeconds(idleTimeoutSeconds));
                            try
                            {
                                read = await stream
                                    .ReadAsync(bytes, 0, bytes.Length, idle.Token)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested)
                            {
                                throw new TimeoutException(
                                    "等待流式响应超时（" + idleTimeoutSeconds + " 秒没有收到数据）。");
                            }
                        }
                    }
                    else
                    {
                        read = await stream.ReadAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
                    }

                    if (read <= 0)
                    {
                        eof = true;
                        continue;
                    }

                    charLen = decoder.GetChars(bytes, 0, read, chars, 0);
                    charPos = 0;
                }
            };

            string eventName = null;
            string id = null;
            var data = new StringBuilder();
            bool hasData = false;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string text = await readLine(cancellationToken).ConfigureAwait(false);
                if (text == null)
                {
                    break;
                }

                if (text.Length == 0)
                {
                    if (hasData)
                    {
                        string payload = data.ToString();
                        var frame = new SseFrame
                        {
                            Event = eventName,
                            Data = payload,
                            Id = id
                        };

                        eventName = null;
                        id = null;
                        data.Length = 0;
                        hasData = false;

                        if (string.Equals(payload.Trim(), "[DONE]", StringComparison.Ordinal))
                        {
                            return;
                        }

                        if (!onFrame(frame))
                        {
                            return;
                        }
                    }

                    continue;
                }

                if (text[0] == ':')
                {
                    continue;
                }

                int colon = text.IndexOf(':');
                string field = colon < 0 ? text : text.Substring(0, colon);
                string value = colon < 0 ? string.Empty : text.Substring(colon + 1);
                if (value.StartsWith(" ", StringComparison.Ordinal))
                {
                    value = value.Substring(1);
                }

                switch (field)
                {
                    case "event":
                        eventName = value;
                        break;
                    case "data":
                        if (hasData)
                        {
                            data.Append('\n');
                        }

                        data.Append(value);
                        hasData = true;
                        break;
                    case "id":
                        id = value;
                        break;
                }
            }

            if (hasData)
            {
                onFrame(new SseFrame
                {
                    Event = eventName,
                    Data = data.ToString(),
                    Id = id
                });
            }
        }
    }
}
