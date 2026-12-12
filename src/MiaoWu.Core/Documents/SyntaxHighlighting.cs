using System;
using System.Collections.Generic;
using System.IO;

namespace MiaoWu.Core.Documents
{
    /// <summary>编辑器支持的语法着色语言。检测不出来时用 <see cref="Plain"/>（单色）。</summary>
    public enum CodeLanguage
    {
        Plain,
        Json,
        Python,
        CSharp,
        JavaScript,
        TypeScript,
        Css,
        Sql,
        Xml,
        Html,
        PowerShell,
        Shell,
        Markdown,
        Yaml,
        Batch
    }

    /// <summary>一个着色片段；索引按 UTF-16 字符计，与 <see cref="string"/> 一致。</summary>
    public enum SyntaxTokenKind
    {
        Plain,
        Keyword,
        String,
        Number,
        Comment,
        Type,
        Tag,
        Attribute,
        Property,
        Operator,
        Meta,
        Heading,
        Emphasis,
        Link
    }

    /// <summary>着色片段：Start + Length 覆盖一行里的连续字符。</summary>
    public struct SyntaxToken
    {
        public SyntaxToken(int start, int length, SyntaxTokenKind kind)
        {
            Start = start;
            Length = length;
            Kind = kind;
        }

        public int Start { get; }

        public int Length { get; }

        public int End
        {
            get { return Start + Length; }
        }

        public SyntaxTokenKind Kind { get; }
    }

    /// <summary>
    /// 逐行着色的跨行状态：块注释、多行字符串、Markdown 围栏。
    /// 结构简单，编辑器按行增量重算时从上一行的状态继续。
    /// </summary>
    public sealed class SyntaxState
    {
        public const int ModeNormal = 0;
        public const int ModeBlockComment = 1;
        public const int ModeMultilineString = 2;
        public const int ModeMarkdownFence = 3;

        public SyntaxState()
        {
            Mode = ModeNormal;
            CloseToken = string.Empty;
            AllowNestedEnd = false;
        }

        /// <summary>0 普通 / 1 块注释 / 2 多行字符串 / 3 Markdown 围栏。</summary>
        public int Mode { get; set; }

        /// <summary>结束标记，例如 <c>*/</c>、<c>&quot;&quot;&quot;</c>、<c>&lt;/script&gt;</c>。</summary>
        public string CloseToken { get; set; }

        /// <summary>字符串状态里是否允许反斜杠转义（C# 普通字符串、Python 单行字符串）。</summary>
        public bool AllowNestedEnd { get; set; }

        public bool IsNormal
        {
            get { return Mode == ModeNormal; }
        }

        public bool Equals(SyntaxState other)
        {
            if (other == null)
            {
                return false;
            }

            return Mode == other.Mode
                && AllowNestedEnd == other.AllowNestedEnd
                && string.Equals(CloseToken, other.CloseToken, StringComparison.Ordinal);
        }

        public SyntaxState Clone()
        {
            return new SyntaxState
            {
                Mode = Mode,
                CloseToken = CloseToken,
                AllowNestedEnd = AllowNestedEnd
            };
        }
    }

    /// <summary>按扩展名判断语言，并给出下拉里显示的名字。</summary>
    public static class CodeLanguageDetector
    {
        public static CodeLanguage Detect(string filePath)
        {
            string extension = string.Empty;
            try
            {
                extension = Path.GetExtension(filePath ?? string.Empty);
            }
            catch (Exception)
            {
                extension = string.Empty;
            }

            switch (extension.ToLowerInvariant())
            {
                case ".json":
                case ".jsonc":
                case ".json5":
                    return CodeLanguage.Json;
                case ".py":
                case ".pyw":
                case ".pyi":
                    return CodeLanguage.Python;
                case ".cs":
                    return CodeLanguage.CSharp;
                case ".js":
                case ".mjs":
                case ".cjs":
                case ".jsx":
                    return CodeLanguage.JavaScript;
                case ".ts":
                case ".tsx":
                case ".mts":
                case ".cts":
                    return CodeLanguage.TypeScript;
                case ".css":
                case ".scss":
                case ".less":
                    return CodeLanguage.Css;
                case ".sql":
                    return CodeLanguage.Sql;
                case ".xml":
                case ".xaml":
                case ".csproj":
                case ".props":
                case ".targets":
                case ".config":
                case ".resx":
                case ".svg":
                case ".plist":
                    return CodeLanguage.Xml;
                case ".html":
                case ".htm":
                case ".xhtml":
                    return CodeLanguage.Html;
                case ".ps1":
                case ".psm1":
                case ".psd1":
                    return CodeLanguage.PowerShell;
                case ".sh":
                case ".bash":
                case ".zsh":
                case ".command":
                    return CodeLanguage.Shell;
                case ".md":
                case ".markdown":
                case ".mdown":
                    return CodeLanguage.Markdown;
                case ".yml":
                case ".yaml":
                    return CodeLanguage.Yaml;
                case ".bat":
                case ".cmd":
                    return CodeLanguage.Batch;
                default:
                    return CodeLanguage.Plain;
            }
        }

        public static string GetDisplayName(CodeLanguage language)
        {
            switch (language)
            {
                case CodeLanguage.Json:
                    return "JSON";
                case CodeLanguage.Python:
                    return "Python";
                case CodeLanguage.CSharp:
                    return "C#";
                case CodeLanguage.JavaScript:
                    return "JavaScript";
                case CodeLanguage.TypeScript:
                    return "TypeScript";
                case CodeLanguage.Css:
                    return "CSS";
                case CodeLanguage.Sql:
                    return "SQL";
                case CodeLanguage.Xml:
                    return "XML";
                case CodeLanguage.Html:
                    return "HTML";
                case CodeLanguage.PowerShell:
                    return "PowerShell";
                case CodeLanguage.Shell:
                    return "Shell";
                case CodeLanguage.Markdown:
                    return "Markdown";
                case CodeLanguage.Yaml:
                    return "YAML";
                case CodeLanguage.Batch:
                    return "Batch";
                default:
                    return "纯文本";
            }
        }
    }

    /// <summary>
    /// 手写语法着色：按行产出 <see cref="SyntaxToken"/>，跨行状态放在 <see cref="SyntaxState"/>。
    /// 只做“看起来像代码”的着色，不做语法校验；任何异常都回落成整行 Plain。
    /// </summary>
    public static class SyntaxHighlighter
    {
        private static readonly HashSet<string> CSharpKeywords = Set(
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
            "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
            "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
            "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
            "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
            "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
            "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
            "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
            "void", "volatile", "while", "var", "async", "await", "dynamic", "nameof", "when", "yield",
            "get", "set", "init", "partial", "record", "with", "required", "global");

        private static readonly HashSet<string> JavaScriptKeywords = Set(
            "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete",
            "do", "else", "export", "extends", "finally", "for", "function", "if", "import", "in",
            "instanceof", "new", "return", "super", "switch", "this", "throw", "try", "typeof", "var",
            "void", "while", "with", "yield", "let", "static", "async", "await", "of", "from", "as",
            "true", "false", "null", "undefined", "get", "set");

        private static readonly HashSet<string> TypeScriptKeywords = Set(
            "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete",
            "do", "else", "export", "extends", "finally", "for", "function", "if", "import", "in",
            "instanceof", "new", "return", "super", "switch", "this", "throw", "try", "typeof", "var",
            "void", "while", "with", "yield", "let", "static", "async", "await", "of", "from", "as",
            "true", "false", "null", "undefined", "interface", "type", "enum", "implements", "readonly",
            "public", "private", "protected", "namespace", "declare", "abstract", "keyof", "infer",
            "is", "never", "unknown", "any", "string", "number", "boolean", "void");

        private static readonly HashSet<string> PythonKeywords = Set(
            "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del",
            "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is",
            "lambda", "nonlocal", "not", "or", "pass", "raise", "return", "try", "while", "with",
            "yield", "True", "False", "None", "self", "cls", "match", "case");

        private static readonly HashSet<string> PythonBuiltins = Set(
            "print", "len", "range", "str", "int", "float", "list", "dict", "set", "tuple", "open",
            "super", "isinstance", "enumerate", "zip", "map", "filter", "sorted", "reversed", "sum",
            "min", "max", "abs", "round", "type", "repr", "format", "any", "all", "getattr", "setattr",
            "hasattr", "id", "iter", "next", "Exception", "ValueError", "TypeError", "KeyError");

        private static readonly HashSet<string> PowerShellKeywords = Set(
            "begin", "break", "catch", "class", "continue", "data", "do", "dynamicparam", "else",
            "elseif", "end", "exit", "filter", "finally", "for", "foreach", "from", "function", "if",
            "in", "param", "process", "return", "switch", "throw", "trap", "try", "until", "using",
            "var", "while", "workflow", "foreach-object", "where-object", "select-object", "write-host",
            "write-output", "write-error", "get-childitem", "get-content", "set-content", "test-path",
            "join-path", "split-path", "new-item", "remove-item", "copy-item", "move-item");

        private static readonly HashSet<string> ShellKeywords = Set(
            "if", "then", "else", "elif", "fi", "for", "while", "until", "do", "done", "case", "esac",
            "function", "in", "return", "exit", "local", "export", "readonly", "shift", "source",
            "echo", "printf", "cd", "read", "set", "unset", "trap", "eval", "exec");

        private static readonly HashSet<string> SqlKeywords = Set(
            "select", "from", "where", "insert", "into", "values", "update", "set", "delete", "create",
            "table", "alter", "drop", "index", "view", "join", "inner", "left", "right", "outer",
            "full", "on", "group", "by", "order", "having", "limit", "offset", "union", "all",
            "distinct", "as", "and", "or", "not", "null", "is", "in", "exists", "between", "like",
            "case", "when", "then", "else", "end", "begin", "commit", "rollback", "transaction",
            "primary", "key", "foreign", "references", "default", "constraint", "unique", "check",
            "if", "declare", "procedure", "function", "return", "exec", "execute", "with", "top");

        private static readonly HashSet<string> SqlTypes = Set(
            "int", "bigint", "smallint", "tinyint", "bit", "decimal", "numeric", "money", "float",
            "real", "datetime", "datetime2", "date", "time", "char", "varchar", "nchar", "nvarchar",
            "text", "ntext", "binary", "varbinary", "image", "uniqueidentifier", "xml", "json");

        private static readonly HashSet<string> CssProperties = Set(
            "color", "background", "background-color", "margin", "padding", "border", "display",
            "position", "top", "left", "right", "bottom", "width", "height", "font", "font-size",
            "font-family", "font-weight", "line-height", "text-align", "flex", "grid", "gap", "opacity",
            "transform", "transition", "overflow", "z-index", "box-shadow", "border-radius", "cursor");

        private static readonly HashSet<string> YamlKeywords = Set(
            "true", "false", "null", "yes", "no", "on", "off", "~");

        private static readonly HashSet<string> BatchKeywords = Set(
            "echo", "set", "if", "else", "for", "in", "do", "goto", "call", "exit", "rem", "shift",
            "start", "cd", "pushd", "popd", "setlocal", "endlocal", "pause", "type", "copy", "move",
            "del", "mkdir", "rmdir", "not", "exist", "defined", "errorlevel");

        /// <summary>把整段文本按行着色；末尾的空串行也返回一个空 token 列表。</summary>
        public static IReadOnlyList<SyntaxToken[]> TokenizeAll(string[] lines, CodeLanguage language)
        {
            var result = new List<SyntaxToken[]>(lines == null ? 0 : lines.Length);
            if (lines == null)
            {
                return result;
            }

            var state = new SyntaxState();
            foreach (string line in lines)
            {
                IReadOnlyList<SyntaxToken> tokens = Tokenize(line, language, state);
                var array = new SyntaxToken[tokens.Count];
                for (int index = 0; index < tokens.Count; index++)
                {
                    array[index] = tokens[index];
                }

                result.Add(array);
            }

            return result;
        }

        /// <summary>
        /// 着色一行；<paramref name="state"/> 在调用间共享，承载块注释 / 多行字符串状态。
        /// 返回的 token 覆盖除了 Plain 之外的片段，未覆盖的字符按正文色显示。
        /// </summary>
        public static IReadOnlyList<SyntaxToken> Tokenize(string line, CodeLanguage language, SyntaxState state)
        {
            var tokens = new List<SyntaxToken>();
            if (line == null || line.Length == 0)
            {
                return tokens;
            }

            if (state == null)
            {
                state = new SyntaxState();
            }

            try
            {
                switch (language)
                {
                    case CodeLanguage.Json:
                        TokenizeJson(line, tokens);
                        break;
                    case CodeLanguage.Python:
                        TokenizePython(line, tokens, state);
                        break;
                    case CodeLanguage.CSharp:
                        TokenizeCLike(line, tokens, state, CSharpKeywords, true);
                        break;
                    case CodeLanguage.JavaScript:
                        TokenizeCLike(line, tokens, state, JavaScriptKeywords, false);
                        break;
                    case CodeLanguage.TypeScript:
                        TokenizeCLike(line, tokens, state, TypeScriptKeywords, false);
                        break;
                    case CodeLanguage.Css:
                        TokenizeCss(line, tokens, state);
                        break;
                    case CodeLanguage.Sql:
                        TokenizeSql(line, tokens, state);
                        break;
                    case CodeLanguage.Xml:
                    case CodeLanguage.Html:
                        TokenizeMarkup(line, tokens, state);
                        break;
                    case CodeLanguage.PowerShell:
                        TokenizePowerShell(line, tokens, state);
                        break;
                    case CodeLanguage.Shell:
                        TokenizeShell(line, tokens, state);
                        break;
                    case CodeLanguage.Markdown:
                        TokenizeMarkdown(line, tokens, state);
                        break;
                    case CodeLanguage.Yaml:
                        TokenizeYaml(line, tokens, state);
                        break;
                    case CodeLanguage.Batch:
                        TokenizeBatch(line, tokens, state);
                        break;
                    default:
                        break;
                }
            }
            catch (Exception)
            {
                tokens.Clear();
                state.Mode = SyntaxState.ModeNormal;
                state.CloseToken = string.Empty;
            }

            return tokens;
        }

        // ---- 各语言 ----

        private static void TokenizeJson(string line, List<SyntaxToken> tokens)
        {
            int index = 0;
            while (index < line.Length)
            {
                char current = line[index];
                if (current == '"')
                {
                    int start = index;
                    index++;
                    while (index < line.Length)
                    {
                        if (line[index] == '\\')
                        {
                            index += 2;
                            continue;
                        }

                        if (line[index] == '"')
                        {
                            index++;
                            break;
                        }

                        index++;
                    }

                    int end = Math.Min(index, line.Length);
                    int probe = end;
                    while (probe < line.Length && char.IsWhiteSpace(line[probe]))
                    {
                        probe++;
                    }

                    bool isKey = probe < line.Length && line[probe] == ':';
                    tokens.Add(new SyntaxToken(start, end - start, isKey ? SyntaxTokenKind.Property : SyntaxTokenKind.String));
                    continue;
                }

                if (current == '-' || char.IsDigit(current))
                {
                    int start = index;
                    index++;
                    while (index < line.Length && (char.IsDigit(line[index]) || line[index] == '.' || line[index] == 'e' || line[index] == 'E' || line[index] == '+' || line[index] == '-'))
                    {
                        index++;
                    }

                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Number));
                    continue;
                }

                if (char.IsLetter(current))
                {
                    int start = index;
                    while (index < line.Length && char.IsLetter(line[index]))
                    {
                        index++;
                    }

                    string word = line.Substring(start, index - start);
                    if (word == "true" || word == "false" || word == "null")
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Keyword));
                    }

                    continue;
                }

                index++;
            }
        }

        private static void TokenizePython(string line, List<SyntaxToken> tokens, SyntaxState state)
        {
            int index = 0;
            if (state.Mode == SyntaxState.ModeMultilineString)
            {
                int close = line.IndexOf(state.CloseToken, StringComparison.Ordinal);
                if (close < 0)
                {
                    tokens.Add(new SyntaxToken(0, line.Length, SyntaxTokenKind.String));
                    return;
                }

                tokens.Add(new SyntaxToken(0, close + state.CloseToken.Length, SyntaxTokenKind.String));
                index = close + state.CloseToken.Length;
                state.Mode = SyntaxState.ModeNormal;
                state.CloseToken = string.Empty;
            }

            while (index < line.Length)
            {
                char current = line[index];
                if (current == '#')
                {
                    tokens.Add(new SyntaxToken(index, line.Length - index, SyntaxTokenKind.Comment));
                    return;
                }

                if (current == '@' && index + 1 < line.Length && IsIdentifierStart(line[index + 1]))
                {
                    int start = index;
                    index++;
                    while (index < line.Length && IsIdentifierPart(line[index]))
                    {
                        index++;
                    }

                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Meta));
                    continue;
                }

                if (current == '"' || current == '\'')
                {
                    string triple = new string(current, 3);
                    if (index + 2 < line.Length && string.CompareOrdinal(line, index, triple, 0, 3) == 0)
                    {
                        int start = index;
                        int close = line.IndexOf(triple, index + 3, StringComparison.Ordinal);
                        if (close < 0)
                        {
                            tokens.Add(new SyntaxToken(start, line.Length - start, SyntaxTokenKind.String));
                            state.Mode = SyntaxState.ModeMultilineString;
                            state.CloseToken = triple;
                            return;
                        }

                        index = close + 3;
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.String));
                        continue;
                    }

                    int stringStart = index;
                    index = ReadQuoted(line, index, current, true);
                    tokens.Add(new SyntaxToken(stringStart, index - stringStart, SyntaxTokenKind.String));
                    continue;
                }

                if (char.IsDigit(current))
                {
                    int start = index;
                    index++;
                    while (index < line.Length && (char.IsDigit(line[index]) || line[index] == '.' || line[index] == 'x' || line[index] == '_' || (line[index] >= 'a' && line[index] <= 'f') || (line[index] >= 'A' && line[index] <= 'F')))
                    {
                        index++;
                    }

                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Number));
                    continue;
                }

                if (IsIdentifierStart(current))
                {
                    int start = index;
                    while (index < line.Length && IsIdentifierPart(line[index]))
                    {
                        index++;
                    }

                    string word = line.Substring(start, index - start);
                    if (PythonKeywords.Contains(word))
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Keyword));
                    }
                    else if (PythonBuiltins.Contains(word))
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Type));
                    }

                    continue;
                }

                index++;
            }
        }

        private static void TokenizeCLike(
            string line,
            List<SyntaxToken> tokens,
            SyntaxState state,
            HashSet<string> keywords,
            bool allowVerbatim)
        {
            int index = 0;
            if (state.Mode == SyntaxState.ModeBlockComment)
            {
                int close = line.IndexOf("*/", StringComparison.Ordinal);
                if (close < 0)
                {
                    tokens.Add(new SyntaxToken(0, line.Length, SyntaxTokenKind.Comment));
                    return;
                }

                tokens.Add(new SyntaxToken(0, close + 2, SyntaxTokenKind.Comment));
                index = close + 2;
                state.Mode = SyntaxState.ModeNormal;
            }
            else if (state.Mode == SyntaxState.ModeMultilineString)
            {
                int close = line.IndexOf(state.CloseToken, StringComparison.Ordinal);
                if (close < 0)
                {
                    tokens.Add(new SyntaxToken(0, line.Length, SyntaxTokenKind.String));
                    return;
                }

                tokens.Add(new SyntaxToken(0, close + state.CloseToken.Length, SyntaxTokenKind.String));
                index = close + state.CloseToken.Length;
                state.Mode = SyntaxState.ModeNormal;
            }

            while (index < line.Length)
            {
                char current = line[index];
                if (current == '/' && index + 1 < line.Length && line[index + 1] == '/')
                {
                    tokens.Add(new SyntaxToken(index, line.Length - index, SyntaxTokenKind.Comment));
                    return;
                }

                if (current == '/' && index + 1 < line.Length && line[index + 1] == '*')
                {
                    int close = line.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        tokens.Add(new SyntaxToken(index, line.Length - index, SyntaxTokenKind.Comment));
                        state.Mode = SyntaxState.ModeBlockComment;
                        return;
                    }

                    tokens.Add(new SyntaxToken(index, close + 2 - index, SyntaxTokenKind.Comment));
                    index = close + 2;
                    continue;
                }

                if (allowVerbatim && current == '@' && index + 1 < line.Length && line[index + 1] == '"')
                {
                    int start = index;
                    index += 2;
                    while (index < line.Length)
                    {
                        if (line[index] == '"')
                        {
                            if (index + 1 < line.Length && line[index + 1] == '"')
                            {
                                index += 2;
                                continue;
                            }

                            index++;
                            break;
                        }

                        index++;
                    }

                    tokens.Add(new SyntaxToken(start, Math.Min(index, line.Length) - start, SyntaxTokenKind.String));
                    continue;
                }

                if (current == '"' || current == '\'')
                {
                    int start = index;
                    index = ReadQuoted(line, index, current, true);
                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.String));
                    continue;
                }

                if (char.IsDigit(current))
                {
                    int start = index;
                    index++;
                    while (index < line.Length && (char.IsDigit(line[index]) || line[index] == '.' || line[index] == 'f' || line[index] == 'd' || line[index] == 'm' || line[index] == 'x' || (line[index] >= 'a' && line[index] <= 'f') || (line[index] >= 'A' && line[index] <= 'F')))
                    {
                        index++;
                    }

                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Number));
                    continue;
                }

                if (IsIdentifierStart(current))
                {
                    int start = index;
                    while (index < line.Length && IsIdentifierPart(line[index]))
                    {
                        index++;
                    }

                    string word = line.Substring(start, index - start);
                    if (keywords.Contains(word))
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Keyword));
                    }
                    else if (word.Length > 0 && char.IsUpper(word[0]))
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Type));
                    }

                    continue;
                }

                index++;
            }
        }

        private static void TokenizeCss(string line, List<SyntaxToken> tokens, SyntaxState state)
        {
            int index = 0;
            if (state.Mode == SyntaxState.ModeBlockComment)
            {
                int close = line.IndexOf("*/", StringComparison.Ordinal);
                if (close < 0)
                {
                    tokens.Add(new SyntaxToken(0, line.Length, SyntaxTokenKind.Comment));
                    return;
                }

                tokens.Add(new SyntaxToken(0, close + 2, SyntaxTokenKind.Comment));
                index = close + 2;
                state.Mode = SyntaxState.ModeNormal;
            }

            while (index < line.Length)
            {
                char current = line[index];
                if (current == '/' && index + 1 < line.Length && line[index + 1] == '*')
                {
                    int close = line.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        tokens.Add(new SyntaxToken(index, line.Length - index, SyntaxTokenKind.Comment));
                        state.Mode = SyntaxState.ModeBlockComment;
                        return;
                    }

                    tokens.Add(new SyntaxToken(index, close + 2 - index, SyntaxTokenKind.Comment));
                    index = close + 2;
                    continue;
                }

                if (current == '"' || current == '\'')
                {
                    int start = index;
                    index = ReadQuoted(line, index, current, true);
                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.String));
                    continue;
                }

                if (current == '@' && index + 1 < line.Length && IsIdentifierStart(line[index + 1]))
                {
                    int start = index;
                    index++;
                    while (index < line.Length && IsIdentifierPart(line[index]))
                    {
                        index++;
                    }

                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Meta));
                    continue;
                }

                if (char.IsDigit(current))
                {
                    int start = index;
                    index++;
                    while (index < line.Length && (char.IsDigit(line[index]) || line[index] == '.' || line[index] == '%'))
                    {
                        index++;
                    }

                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Number));
                    continue;
                }

                if (char.IsLetter(current) || current == '-' || current == '#')
                {
                    int start = index;
                    if (current == '#')
                    {
                        index++;
                    }

                    while (index < line.Length && (IsIdentifierPart(line[index]) || line[index] == '-'))
                    {
                        index++;
                    }

                    string word = line.Substring(start, index - start);
                    int probe = index;
                    while (probe < line.Length && char.IsWhiteSpace(line[probe]))
                    {
                        probe++;
                    }

                    if (CssProperties.Contains(word))
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Property));
                    }
                    else if (probe < line.Length && line[probe] == ':')
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Attribute));
                    }
                    else if (current == '#')
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Number));
                    }

                    continue;
                }

                index++;
            }
        }

        private static void TokenizeSql(string line, List<SyntaxToken> tokens, SyntaxState state)
        {
            int index = 0;
            if (state.Mode == SyntaxState.ModeBlockComment)
            {
                int close = line.IndexOf("*/", StringComparison.Ordinal);
                if (close < 0)
                {
                    tokens.Add(new SyntaxToken(0, line.Length, SyntaxTokenKind.Comment));
                    return;
                }

                tokens.Add(new SyntaxToken(0, close + 2, SyntaxTokenKind.Comment));
                index = close + 2;
                state.Mode = SyntaxState.ModeNormal;
            }

            while (index < line.Length)
            {
                char current = line[index];
                if (current == '-' && index + 1 < line.Length && line[index + 1] == '-')
                {
                    tokens.Add(new SyntaxToken(index, line.Length - index, SyntaxTokenKind.Comment));
                    return;
                }

                if (current == '/' && index + 1 < line.Length && line[index + 1] == '*')
                {
                    int close = line.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        tokens.Add(new SyntaxToken(index, line.Length - index, SyntaxTokenKind.Comment));
                        state.Mode = SyntaxState.ModeBlockComment;
                        return;
                    }

                    tokens.Add(new SyntaxToken(index, close + 2 - index, SyntaxTokenKind.Comment));
                    index = close + 2;
                    continue;
                }

                if (current == '\'' || current == '"' || current == '[')
                {
                    char close = current == '[' ? ']' : current;
                    int start = index;
                    index++;
                    while (index < line.Length)
                    {
                        if (line[index] == close)
                        {
                            index++;
                            break;
                        }

                        index++;
                    }

                    tokens.Add(new SyntaxToken(start, Math.Min(index, line.Length) - start, SyntaxTokenKind.String));
                    continue;
                }

                if (char.IsDigit(current))
                {
                    int start = index;
                    index++;
                    while (index < line.Length && (char.IsDigit(line[index]) || line[index] == '.'))
                    {
                        index++;
                    }

                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Number));
                    continue;
                }

                if (IsIdentifierStart(current) || current == '@')
                {
                    int start = index;
                    if (current == '@')
                    {
                        index++;
                    }

                    while (index < line.Length && IsIdentifierPart(line[index]))
                    {
                        index++;
                    }

                    string word = line.Substring(start, index - start).TrimStart('@');
                    string lower = word.ToLowerInvariant();
                    if (SqlKeywords.Contains(lower))
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Keyword));
                    }
                    else if (SqlTypes.Contains(lower))
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Type));
                    }

                    continue;
                }

                index++;
            }
        }

        private static void TokenizeMarkup(string line, List<SyntaxToken> tokens, SyntaxState state)
        {
            int index = 0;
            if (state.Mode == SyntaxState.ModeBlockComment)
            {
                string closeToken = string.IsNullOrEmpty(state.CloseToken) ? "-->" : state.CloseToken;
                int close = line.IndexOf(closeToken, StringComparison.Ordinal);
                if (close < 0)
                {
                    tokens.Add(new SyntaxToken(0, line.Length, SyntaxTokenKind.Comment));
                    return;
                }

                tokens.Add(new SyntaxToken(0, close + closeToken.Length, SyntaxTokenKind.Comment));
                index = close + closeToken.Length;
                state.Mode = SyntaxState.ModeNormal;
                state.CloseToken = string.Empty;
            }

            while (index < line.Length)
            {
                char current = line[index];
                if (current == '<')
                {
                    if (index + 3 < line.Length && string.CompareOrdinal(line, index, "<!--", 0, 4) == 0)
                    {
                        int close = line.IndexOf("-->", index + 4, StringComparison.Ordinal);
                        if (close < 0)
                        {
                            tokens.Add(new SyntaxToken(index, line.Length - index, SyntaxTokenKind.Comment));
                            state.Mode = SyntaxState.ModeBlockComment;
                            state.CloseToken = "-->";
                            return;
                        }

                        tokens.Add(new SyntaxToken(index, close + 3 - index, SyntaxTokenKind.Comment));
                        index = close + 3;
                        continue;
                    }

                    int tagStart = index;
                    int probe = index + 1;
                    if (probe < line.Length && (line[probe] == '/' || line[probe] == '?' || line[probe] == '!'))
                    {
                        probe++;
                    }

                    int nameStart = probe;
                    while (probe < line.Length && !char.IsWhiteSpace(line[probe]) && line[probe] != '>' && line[probe] != '/')
                    {
                        probe++;
                    }

                    int nameLength = probe - nameStart;
                    tokens.Add(new SyntaxToken(tagStart, 1 + (nameStart - tagStart - 1) + nameLength, SyntaxTokenKind.Tag));
                    bool closing = nameStart > tagStart + 1 && line[tagStart + 1] == '/';
                    if (closing)
                    {
                        index = probe;
                        while (index < line.Length && line[index] != '>')
                        {
                            index++;
                        }

                        if (index < line.Length)
                        {
                            index++;
                        }

                        continue;
                    }

                    index = probe;
                    while (index < line.Length && line[index] != '>')
                    {
                        int beforeAttribute = index;
                        if (char.IsWhiteSpace(line[index]))
                        {
                            index++;
                            continue;
                        }

                        int attributeStart = index;
                        while (index < line.Length && !char.IsWhiteSpace(line[index]) && line[index] != '=' && line[index] != '>' && line[index] != '/')
                        {
                            index++;
                        }

                        if (index > attributeStart)
                        {
                            tokens.Add(new SyntaxToken(attributeStart, index - attributeStart, SyntaxTokenKind.Attribute));
                        }

                        while (index < line.Length && char.IsWhiteSpace(line[index]))
                        {
                            index++;
                        }

                        if (index < line.Length && line[index] == '=')
                        {
                            index++;
                            while (index < line.Length && char.IsWhiteSpace(line[index]))
                            {
                                index++;
                            }

                            if (index < line.Length && (line[index] == '"' || line[index] == '\''))
                            {
                                int quoteStart = index;
                                index = ReadQuoted(line, index, line[index], false);
                                tokens.Add(new SyntaxToken(quoteStart, index - quoteStart, SyntaxTokenKind.String));
                            }
                        }

                        // 自闭合标签的 "/" 不产生属性，但必须吃掉它；否则循环原地打转。
                        if (index == beforeAttribute)
                        {
                            index++;
                        }
                    }

                    if (index < line.Length)
                    {
                        index++;
                    }

                    continue;
                }

                if (current == '&')
                {
                    int semicolon = line.IndexOf(';', index + 1);
                    if (semicolon > index && semicolon - index <= 10)
                    {
                        tokens.Add(new SyntaxToken(index, semicolon + 1 - index, SyntaxTokenKind.Meta));
                        index = semicolon + 1;
                        continue;
                    }
                }

                index++;
            }
        }

        private static void TokenizePowerShell(string line, List<SyntaxToken> tokens, SyntaxState state)
        {
            int index = 0;
            if (state.Mode == SyntaxState.ModeBlockComment)
            {
                int close = line.IndexOf("#>", StringComparison.Ordinal);
                if (close < 0)
                {
                    tokens.Add(new SyntaxToken(0, line.Length, SyntaxTokenKind.Comment));
                    return;
                }

                tokens.Add(new SyntaxToken(0, close + 2, SyntaxTokenKind.Comment));
                index = close + 2;
                state.Mode = SyntaxState.ModeNormal;
            }
            else if (state.Mode == SyntaxState.ModeMultilineString)
            {
                int close = line.IndexOf(state.CloseToken, StringComparison.Ordinal);
                if (close < 0)
                {
                    tokens.Add(new SyntaxToken(0, line.Length, SyntaxTokenKind.String));
                    return;
                }

                tokens.Add(new SyntaxToken(0, close + state.CloseToken.Length, SyntaxTokenKind.String));
                index = close + state.CloseToken.Length;
                state.Mode = SyntaxState.ModeNormal;
            }

            while (index < line.Length)
            {
                char current = line[index];
                if (current == '#')
                {
                    tokens.Add(new SyntaxToken(index, line.Length - index, SyntaxTokenKind.Comment));
                    return;
                }

                if (current == '<' && index + 1 < line.Length && line[index + 1] == '#')
                {
                    int close = line.IndexOf("#>", index + 2, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        tokens.Add(new SyntaxToken(index, line.Length - index, SyntaxTokenKind.Comment));
                        state.Mode = SyntaxState.ModeBlockComment;
                        return;
                    }

                    tokens.Add(new SyntaxToken(index, close + 2 - index, SyntaxTokenKind.Comment));
                    index = close + 2;
                    continue;
                }

                if (current == '@' && index + 1 < line.Length && (line[index + 1] == '"' || line[index + 1] == '\''))
                {
                    // here-string：@" … "@ / @' … '@
                    int start = index;
                    string closeToken = line[index + 1] == '"' ? "\"@" : "'@";
                    int close = line.IndexOf(closeToken, index + 2, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        tokens.Add(new SyntaxToken(start, line.Length - start, SyntaxTokenKind.String));
                        state.Mode = SyntaxState.ModeMultilineString;
                        state.CloseToken = closeToken;
                        return;
                    }

                    index = close + 2;
                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.String));
                    continue;
                }

                if (current == '"' || current == '\'')
                {
                    int start = index;
                    index = ReadQuoted(line, index, current, current == '"');
                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.String));
                    continue;
                }

                if (current == '$')
                {
                    int start = index;
                    index++;
                    if (index < line.Length && line[index] == '{')
                    {
                        int close = line.IndexOf('}', index);
                        index = close < 0 ? line.Length : close + 1;
                    }
                    else
                    {
                        while (index < line.Length && IsIdentifierPart(line[index]))
                        {
                            index++;
                        }
                    }

                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Type));
                    continue;
                }

                if (current == '-')
                {
                    int start = index;
                    index++;
                    while (index < line.Length && IsIdentifierPart(line[index]))
                    {
                        index++;
                    }

                    string word = line.Substring(start, index - start).ToLowerInvariant();
                    if (PowerShellKeywords.Contains(word.TrimStart('-')))
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Keyword));
                    }
                    else if (index - start > 2 && char.IsLetter(line[start + 1]))
                    {
                        // -Parameter 形式统一按参数名着色。
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Attribute));
                    }

                    continue;
                }

                if (char.IsDigit(current))
                {
                    int start = index;
                    index++;
                    while (index < line.Length && (char.IsDigit(line[index]) || line[index] == '.'))
                    {
                        index++;
                    }

                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Number));
                    continue;
                }

                if (IsIdentifierStart(current))
                {
                    int start = index;
                    while (index < line.Length && (IsIdentifierPart(line[index]) || line[index] == '-'))
                    {
                        index++;
                    }

                    string word = line.Substring(start, index - start);
                    string lower = word.ToLowerInvariant();
                    if (PowerShellKeywords.Contains(lower) || PowerShellKeywords.Contains(word))
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Keyword));
                    }
                    else if (lower != word)
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Meta));
                    }

                    continue;
                }

                index++;
            }
        }

        private static void TokenizeShell(string line, List<SyntaxToken> tokens, SyntaxState state)
        {
            int index = 0;
            while (index < line.Length)
            {
                char current = line[index];
                if (current == '#' && (index == 0 || char.IsWhiteSpace(line[index - 1])))
                {
                    tokens.Add(new SyntaxToken(index, line.Length - index, SyntaxTokenKind.Comment));
                    return;
                }

                if (current == '"' || current == '\'')
                {
                    int start = index;
                    index = ReadQuoted(line, index, current, current == '"');
                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.String));
                    continue;
                }

                if (current == '$')
                {
                    int start = index;
                    index++;
                    if (index < line.Length && line[index] == '{')
                    {
                        int close = line.IndexOf('}', index);
                        index = close < 0 ? line.Length : close + 1;
                    }
                    else
                    {
                        while (index < line.Length && IsIdentifierPart(line[index]))
                        {
                            index++;
                        }
                    }

                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Type));
                    continue;
                }

                if (IsIdentifierStart(current))
                {
                    int start = index;
                    while (index < line.Length && IsIdentifierPart(line[index]))
                    {
                        index++;
                    }

                    string word = line.Substring(start, index - start);
                    if (ShellKeywords.Contains(word))
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Keyword));
                    }

                    continue;
                }

                index++;
            }
        }

        private static void TokenizeMarkdown(string line, List<SyntaxToken> tokens, SyntaxState state)
        {
            int index = 0;
            string trimmed = line.TrimStart();
            int indent = line.Length - trimmed.Length;

            if (state.Mode == SyntaxState.ModeMarkdownFence)
            {
                if (trimmed.StartsWith(state.CloseToken, StringComparison.Ordinal))
                {
                    tokens.Add(new SyntaxToken(indent, state.CloseToken.Length, SyntaxTokenKind.Meta));
                    state.Mode = SyntaxState.ModeNormal;
                    state.CloseToken = string.Empty;
                }
                else
                {
                    tokens.Add(new SyntaxToken(0, line.Length, SyntaxTokenKind.String));
                }

                return;
            }

            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                string marker = trimmed.Substring(0, 3);
                int length = 0;
                while (length < trimmed.Length && trimmed[length] == marker[0])
                {
                    length++;
                }

                tokens.Add(new SyntaxToken(indent, length, SyntaxTokenKind.Meta));
                state.Mode = SyntaxState.ModeMarkdownFence;
                state.CloseToken = new string(marker[0], length);
                return;
            }

            if (trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                int hashes = 0;
                while (hashes < trimmed.Length && trimmed[hashes] == '#')
                {
                    hashes++;
                }

                tokens.Add(new SyntaxToken(indent + hashes, line.Length - indent - hashes, SyntaxTokenKind.Heading));
                index = line.Length;
            }
            else if (trimmed.StartsWith(">", StringComparison.Ordinal))
            {
                tokens.Add(new SyntaxToken(indent, 1, SyntaxTokenKind.Meta));
                index = indent + 1;
            }
            else if (trimmed.StartsWith("---", StringComparison.Ordinal)
                || trimmed.StartsWith("***", StringComparison.Ordinal))
            {
                tokens.Add(new SyntaxToken(indent, trimmed.Length, SyntaxTokenKind.Meta));
                return;
            }
            else
            {
                index = 0;
            }

            // 行内：代码片段、链接、粗体 / 斜体、列表符号
            while (index < line.Length)
            {
                char current = line[index];
                if (current == '`')
                {
                    int start = index;
                    int close = line.IndexOf('`', index + 1);
                    index = close < 0 ? line.Length : close + 1;
                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.String));
                    continue;
                }

                if (current == '[')
                {
                    int close = line.IndexOf(']', index + 1);
                    if (close > index)
                    {
                        tokens.Add(new SyntaxToken(index, close + 1 - index, SyntaxTokenKind.Link));
                        index = close + 1;
                        continue;
                    }
                }

                if ((current == '*' || current == '_') && index + 1 < line.Length && line[index + 1] == current)
                {
                    int close = line.IndexOf(new string(current, 2), index + 2, StringComparison.Ordinal);
                    if (close > index)
                    {
                        tokens.Add(new SyntaxToken(index, close + 2 - index, SyntaxTokenKind.Emphasis));
                        index = close + 2;
                        continue;
                    }
                }

                if ((current == '-' || current == '*' || current == '+') && index == indent
                    && index + 1 < line.Length && line[index + 1] == ' ')
                {
                    tokens.Add(new SyntaxToken(index, 1, SyntaxTokenKind.Meta));
                    index++;
                    continue;
                }

                index++;
            }
        }

        private static void TokenizeYaml(string line, List<SyntaxToken> tokens, SyntaxState state)
        {
            int index = 0;
            string trimmed = line.TrimStart();
            int indent = line.Length - trimmed.Length;

            while (index < line.Length)
            {
                char current = line[index];
                if (current == '#' && (index == 0 || char.IsWhiteSpace(line[index - 1])))
                {
                    tokens.Add(new SyntaxToken(index, line.Length - index, SyntaxTokenKind.Comment));
                    return;
                }

                if (current == '"' || current == '\'')
                {
                    int start = index;
                    index = ReadQuoted(line, index, current, current == '"');
                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.String));
                    continue;
                }

                if (char.IsDigit(current) && (index == 0 || char.IsWhiteSpace(line[index - 1]) || line[index - 1] == ':'))
                {
                    int start = index;
                    index++;
                    while (index < line.Length && (char.IsDigit(line[index]) || line[index] == '.' || line[index] == '-'))
                    {
                        index++;
                    }

                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Number));
                    continue;
                }

                if (IsIdentifierStart(current) || current == '-' || current == '.')
                {
                    int start = index;
                    while (index < line.Length && (IsIdentifierPart(line[index]) || line[index] == '-' || line[index] == '.' || line[index] == '/'))
                    {
                        index++;
                    }

                    int probe = index;
                    while (probe < line.Length && char.IsWhiteSpace(line[probe]))
                    {
                        probe++;
                    }

                    string word = line.Substring(start, index - start);
                    if (probe < line.Length && line[probe] == ':' && index == indent + word.Length)
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Property));
                    }
                    else if (YamlKeywords.Contains(word.ToLowerInvariant()))
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Keyword));
                    }

                    continue;
                }

                index++;
            }
        }

        private static void TokenizeBatch(string line, List<SyntaxToken> tokens, SyntaxState state)
        {
            int index = 0;
            int firstNonSpace = 0;
            while (firstNonSpace < line.Length && char.IsWhiteSpace(line[firstNonSpace]))
            {
                firstNonSpace++;
            }

            string trimmed = line.Substring(firstNonSpace);
            if (trimmed.StartsWith("rem ", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "rem", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("::", StringComparison.Ordinal))
            {
                tokens.Add(new SyntaxToken(firstNonSpace, line.Length - firstNonSpace, SyntaxTokenKind.Comment));
                return;
            }

            while (index < line.Length)
            {
                char current = line[index];
                if (current == '%')
                {
                    int start = index;
                    int close = line.IndexOf('%', index + 1);
                    index = close < 0 ? line.Length : close + 1;
                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Type));
                    continue;
                }

                if (current == '"')
                {
                    int start = index;
                    index = ReadQuoted(line, index, current, false);
                    tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.String));
                    continue;
                }

                if (IsIdentifierStart(current))
                {
                    int start = index;
                    while (index < line.Length && IsIdentifierPart(line[index]))
                    {
                        index++;
                    }

                    string word = line.Substring(start, index - start);
                    if (BatchKeywords.Contains(word.ToLowerInvariant()))
                    {
                        tokens.Add(new SyntaxToken(start, index - start, SyntaxTokenKind.Keyword));
                    }

                    continue;
                }

                index++;
            }
        }

        // ---- 工具 ----

        private static int ReadQuoted(string line, int index, char quote, bool allowEscapes)
        {
            int cursor = index + 1;
            while (cursor < line.Length)
            {
                char current = line[cursor];
                if (allowEscapes && current == '\\')
                {
                    cursor += 2;
                    continue;
                }

                if (current == quote)
                {
                    cursor++;
                    break;
                }

                cursor++;
            }

            return Math.Min(cursor, line.Length);
        }

        private static bool IsIdentifierStart(char value)
        {
            return char.IsLetter(value) || value == '_';
        }

        private static bool IsIdentifierPart(char value)
        {
            return char.IsLetterOrDigit(value) || value == '_';
        }

        private static HashSet<string> Set(params string[] values)
        {
            return new HashSet<string>(values, StringComparer.Ordinal);
        }

    }
}
