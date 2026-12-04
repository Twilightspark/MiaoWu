using System.Collections.Generic;

namespace MiaoWu.Core.Text
{
    /// <summary>
    /// 文本行处理：diff 构建 / 解析、工具参数里的行统计与 grep 共用同一份拆行规则，
    /// 避免三处逐字重复实现各自漂移。
    /// </summary>
    public static class TextLines
    {
        /// <summary>
        /// 按 CRLF / LF / CR 拆行；末尾换行不产生额外的空行；空输入返回空列表。
        /// </summary>
        public static List<string> Split(string text)
        {
            var lines = new List<string>();
            if (string.IsNullOrEmpty(text))
            {
                return lines;
            }

            int start = 0;
            int index = 0;
            while (index < text.Length)
            {
                char current = text[index];
                if (current == '\r' || current == '\n')
                {
                    lines.Add(text.Substring(start, index - start));
                    if (current == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
                    {
                        index++;
                    }

                    index++;
                    start = index;
                }
                else
                {
                    index++;
                }
            }

            if (start < text.Length)
            {
                lines.Add(text.Substring(start));
            }

            return lines;
        }

        /// <summary>
        /// 数「行数」用于展示摘要：空输入是 0，否则按换行符个数 +1（CRLF 只算一次，
        /// 单独的 CR 不算新行）。工具摘要与技能正文统计共用这一份，口径不会漂移。
        /// </summary>
        public static int Count(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }

            int lines = 1;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n')
                {
                    lines++;
                }
            }

            return lines;
        }
    }
}
