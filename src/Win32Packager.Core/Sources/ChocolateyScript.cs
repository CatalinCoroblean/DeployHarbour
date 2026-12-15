using System.Text;
using Win32Packager.Core.Common;

namespace Win32Packager.Core.Sources;

/// <summary>What a chocolateyInstall.ps1 says about the installer, read without running it.</summary>
public sealed class ChocolateyScriptInfo
{
    public List<string> Commands { get; } = [];
    public string? Url { get; set; }
    public string? Url64 { get; set; }
    public string? Checksum { get; set; }
    public string? Checksum64 { get; set; }
    public string? ChecksumType { get; set; }
    public string? ChecksumType64 { get; set; }
    public string? SilentArgs { get; set; }
    public string? FileType { get; set; }
    public string? File { get; set; }
    public string? File64 { get; set; }
    public string? SoftwareName { get; set; }
}

/// <summary>
/// A deliberately small reader for the PowerShell found in Chocolatey package scripts. It never executes
/// anything: it understands literals, variables, expandable strings, '+' concatenation, hashtables and the
/// parameters of Install-ChocolateyPackage, Install-ChocolateyInstallPackage and Get-ChocolateyWebFile
/// (named, positional or splatted). Anything it cannot resolve with certainty is treated as unknown.
/// </summary>
public static class ChocolateyScript
{
    private static readonly string[] InstallCommands = ["Install-ChocolateyPackage", "Install-ChocolateyInstallPackage", "Get-ChocolateyWebFile"];
    private static readonly string[] PortableCommands = ["Install-ChocolateyZipPackage", "Install-ChocolateyPortable", "Get-ChocolateyUnzip"];
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "if", "elseif", "while", "foreach", "for", "switch", "until", "catch", "else", "try", "finally", "do", "function", "filter", "param", "return", "throw", "exit", "trap", "begin", "process", "end",
    };

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["url"] = "Url", ["url64bit"] = "Url64", ["url64"] = "Url64", ["checksum"] = "Checksum", ["checksum64"] = "Checksum64",
        ["checksumtype"] = "ChecksumType", ["checksumtype64"] = "ChecksumType64", ["silentargs"] = "SilentArgs",
        ["filetype"] = "FileType", ["installertype"] = "FileType", ["file"] = "File", ["file64"] = "File64",
        ["filefullpath"] = "File", ["softwarename"] = "SoftwareName",
    };

    public static ChocolateyScriptInfo Read(string text, string? toolsDir, string? version, string? packageName)
    {
        var statements = new Parser(Tokenizer.Tokenize(text)).ParseScript();
        var context = new Context(toolsDir)
        {
            Variables =
            {
                ["version"] = version ?? string.Empty, ["packageName"] = packageName ?? string.Empty,
                ["toolsDir"] = toolsDir ?? string.Empty, ["toolsPath"] = toolsDir ?? string.Empty,
            },
            Environment =
            {
                ["ChocolateyPackageVersion"] = version ?? string.Empty, ["ChocolateyPackageName"] = packageName ?? string.Empty,
                ["packageVersion"] = version ?? string.Empty, ["packageName"] = packageName ?? string.Empty,
                ["ChocolateyPackageFolder"] = toolsDir is null ? string.Empty : Path.GetDirectoryName(toolsDir) ?? string.Empty,
                ["TEMP"] = "%TEMP%", ["TMP"] = "%TEMP%", ["ProgramFiles"] = "%ProgramFiles%", ["SystemRoot"] = "%SystemRoot%",
            },
        };
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var info = new ChocolateyScriptInfo();

        void Record(string? name, Node valueNode)
        {
            if (name is null || !Aliases.TryGetValue(name, out var key)) return;
            var value = context.Evaluate(valueNode);
            if (!string.IsNullOrEmpty(value)) fields[key] = value;
        }

        foreach (var statement in statements)
        {
            switch (statement)
            {
                case AssignStatement assign when assign.Value is HashNode hash:
                    context.Tables[assign.Name] = hash;
                    foreach (var (k, v) in hash.Pairs) Record(context.Evaluate(k), v);
                    break;
                case AssignStatement assign:
                    var value = context.Evaluate(assign.Value);
                    if (value is not null) context.Variables[assign.Name] = value;
                    Record(assign.Name, assign.Value);
                    break;
                case CommandStatement { Command: var command }:
                    var known = InstallCommands.FirstOrDefault(c => c.Equals(command.Name, StringComparison.OrdinalIgnoreCase))
                        ?? PortableCommands.FirstOrDefault(c => c.Equals(command.Name, StringComparison.OrdinalIgnoreCase));
                    if (known is null) break;
                    if (!info.Commands.Contains(known)) info.Commands.Add(known);
                    string[] positional = known switch
                    {
                        "Install-ChocolateyPackage" => ["PackageName", "FileType", "SilentArgs", "Url", "Url64bit"],
                        "Install-ChocolateyInstallPackage" => ["PackageName", "FileType", "SilentArgs", "File"],
                        "Get-ChocolateyWebFile" => ["PackageName", "FileFullPath", "Url", "Url64bit"],
                        _ => [],
                    };
                    var index = 0;
                    foreach (var argument in command.Arguments)
                    {
                        if (argument.Splat is { } splatName)
                        {
                            if (context.Tables.TryGetValue(splatName, out var table))
                                foreach (var (k, v) in table.Pairs) Record(context.Evaluate(k), v);
                        }
                        else if (argument.Parameter is { } parameter)
                        {
                            if (argument.Value is { } parameterValue) Record(parameter, parameterValue);
                        }
                        else if (argument.Value is { } positionalValue)
                        {
                            if (index < positional.Length) Record(positional[index], positionalValue);
                            index++;
                        }
                    }
                    break;
            }
        }

        info.Url = fields.GetValueOrDefault("Url");
        info.Url64 = fields.GetValueOrDefault("Url64");
        info.Checksum = fields.GetValueOrDefault("Checksum");
        info.Checksum64 = fields.GetValueOrDefault("Checksum64");
        info.ChecksumType = fields.GetValueOrDefault("ChecksumType");
        info.ChecksumType64 = fields.GetValueOrDefault("ChecksumType64");
        info.SilentArgs = fields.GetValueOrDefault("SilentArgs");
        info.FileType = fields.GetValueOrDefault("FileType");
        info.File = fields.GetValueOrDefault("File");
        info.File64 = fields.GetValueOrDefault("File64");
        info.SoftwareName = fields.GetValueOrDefault("SoftwareName");
        return info;
    }

    /// <summary>Log switches from package scripts point at the packaging machine's temp folder; Intune logs elsewhere.</summary>
    public static string RemoveLogArguments(string? arguments)
    {
        var result = arguments ?? string.Empty;
        result = System.Text.RegularExpressions.Regex.Replace(result, @"(?i)\s*/l\*?[a-z+!]*\s+(""[^""]*""|\S+)", string.Empty);
        result = System.Text.RegularExpressions.Regex.Replace(result, @"(?i)\s*/log[=:]?\s*(""[^""]*""|\S+)", string.Empty);
        result = System.Text.RegularExpressions.Regex.Replace(result, @"(?i)\s*/LOG=""[^""]*""", string.Empty);
        return System.Text.RegularExpressions.Regex.Replace(result, @"\s{2,}", " ").Trim();
    }

    // ---- Evaluation -----------------------------------------------------------------------------------

    private sealed class Context(string? toolsDir)
    {
        public Dictionary<string, string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Environment { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashNode> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? Evaluate(Node? node, int depth = 0)
        {
            if (node is null || depth > 32) return null;
            switch (node)
            {
                case LiteralNode literal: return literal.Value;
                case VariableNode { Env: true } env: return Environment.GetValueOrDefault(env.Name);
                case VariableNode variable: return Variables.GetValueOrDefault(variable.Name);
                case ExpandNode expand:
                    var sb = new StringBuilder();
                    foreach (var part in expand.Parts)
                    {
                        var value = Evaluate(part, depth + 1);
                        if (value is null) return null;
                        sb.Append(value);
                    }
                    return sb.ToString();
                case ConcatNode concat:
                    var left = Evaluate(concat.Left, depth + 1);
                    var right = Evaluate(concat.Right, depth + 1);
                    return left is null || right is null ? null : left + right;
                case CommandNode command: return EvaluateCommand(command, depth);
                default: return null;
            }
        }

        private string? EvaluateCommand(CommandNode command, int depth)
        {
            var name = command.Name.ToLowerInvariant();
            var values = command.Arguments.Where(a => a.Parameter is null && a.Splat is null && a.Value is not null).Select(a => a.Value!).ToList();
            switch (name)
            {
                case "get-item" or "gi" or "get-childitem" or "gci" or "dir" or "ls" or "resolve-path" or "rvpa":
                {
                    if (toolsDir is null) return null;
                    var pattern = Evaluate(Named(command, "Path", "LiteralPath") ?? values.FirstOrDefault(), depth + 1);
                    if (string.IsNullOrEmpty(pattern)) return null;
                    // Wildcards only in the file name, and the folder must be inside the package.
                    string folder;
                    try { folder = Path.GetFullPath(Path.GetDirectoryName(pattern) ?? string.Empty).TrimEnd('\\'); }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
                    var root = Path.GetFullPath(toolsDir).TrimEnd('\\') + "\\";
                    if (!(folder + "\\").StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(folder)) return null;
                    var leaf = Path.GetFileName(pattern);
                    if (string.IsNullOrEmpty(leaf)) return null;
                    try { return Directory.GetFiles(folder, leaf).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault(); }
                    catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
                }
                case "split-path":
                    return toolsDir; // the usual $toolsDir = Split-Path $MyInvocation.MyCommand.Definition
                case "join-path":
                {
                    var a = Named(command, "Path") ?? values.ElementAtOrDefault(0);
                    var b = Named(command, "ChildPath") ?? values.ElementAtOrDefault(Named(command, "Path") is null ? 1 : 0);
                    var left = Evaluate(a, depth + 1);
                    var right = Evaluate(b, depth + 1);
                    return left is null || right is null ? null : left.TrimEnd('\\', '/') + "\\" + right.TrimStart('\\', '/');
                }
                default:
                    return null;
            }
        }

        private static Node? Named(CommandNode command, params string[] names)
            => command.Arguments.FirstOrDefault(a => a.Parameter is not null && names.Any(n => n.Equals(a.Parameter, StringComparison.OrdinalIgnoreCase)))?.Value;
    }

    // ---- Syntax tree ----------------------------------------------------------------------------------

    internal abstract record Node;
    internal sealed record LiteralNode(string Value) : Node;
    internal sealed record VariableNode(string Name, bool Env) : Node;
    internal sealed record ExpandNode(IReadOnlyList<Node> Parts) : Node;
    internal sealed record ConcatNode(Node Left, Node Right) : Node;
    internal sealed record UnknownNode : Node;
    internal sealed record HashNode(IReadOnlyList<(Node Key, Node Value)> Pairs) : Node;
    internal sealed record CommandNode(string Name, IReadOnlyList<Argument> Arguments) : Node;
    internal sealed record Argument(string? Parameter, Node? Value, string? Splat);

    internal abstract record Statement;
    internal sealed record AssignStatement(string Name, Node Value) : Statement;
    internal sealed record CommandStatement(CommandNode Command) : Statement;

    // ---- Tokens ---------------------------------------------------------------------------------------

    internal enum TokenKind { Word, Parameter, Variable, Splat, String, Operator, NewLine, End }

    internal sealed record Token(TokenKind Kind, string Text, bool SpaceBefore, IReadOnlyList<Node>? Parts = null, bool Env = false);

    internal static class Tokenizer
    {
        public static List<Token> Tokenize(string text)
        {
            var tokens = new List<Token>();
            var i = 0;
            var space = true;
            while (i < text.Length)
            {
                var c = text[i];
                if (c is ' ' or '\t' or '\f' or ' ') { i++; space = true; continue; }
                if (c == '`' && i + 1 < text.Length && text[i + 1] is '\r' or '\n')
                {
                    i++;
                    if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    i++;
                    space = true;
                    continue;
                }
                if (c is '\r' or '\n') { tokens.Add(new Token(TokenKind.NewLine, "\n", space)); i++; space = true; continue; }
                if (c == '<' && At(text, i, "<#"))
                {
                    var end = text.IndexOf("#>", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? text.Length : end + 2;
                    space = true;
                    continue;
                }
                if (c == '#' && space)
                {
                    while (i < text.Length && text[i] is not '\r' and not '\n') i++;
                    continue;
                }
                if (c == '@' && i + 1 < text.Length && text[i + 1] is '\'' or '"' && i + 2 < text.Length && text[i + 2] is '\r' or '\n')
                {
                    var quote = text[i + 1];
                    var start = text.IndexOf('\n', i) + 1;
                    var close = text.IndexOf("\n" + quote + "@", start - 1, StringComparison.Ordinal);
                    if (close < 0) close = text.Length;
                    var body = text[start..Math.Max(start, close)].TrimEnd('\r');
                    tokens.Add(quote == '\'' ? new Token(TokenKind.String, body, space, [new LiteralNode(body)]) : new Token(TokenKind.String, body, space, ExpandString(body)));
                    i = Math.Min(text.Length, close + 3);
                    space = false;
                    continue;
                }
                if (c is '\'' or '‘' or '’')
                {
                    var sb = new StringBuilder();
                    i++;
                    while (i < text.Length)
                    {
                        if (text[i] is '\'' or '‘' or '’')
                        {
                            if (i + 1 < text.Length && text[i + 1] is '\'' or '‘' or '’') { sb.Append('\''); i += 2; continue; }
                            i++;
                            break;
                        }
                        sb.Append(text[i++]);
                    }
                    tokens.Add(new Token(TokenKind.String, sb.ToString(), space, [new LiteralNode(sb.ToString())]));
                    space = false;
                    continue;
                }
                if (c is '"' or '“' or '”')
                {
                    var start = ++i;
                    var depth = 0;
                    while (i < text.Length)
                    {
                        if (text[i] == '`' && i + 1 < text.Length) { i += 2; continue; }
                        if (text[i] == '$' && i + 1 < text.Length && text[i + 1] == '(') { depth++; i += 2; continue; }
                        if (depth > 0 && text[i] == ')') { depth--; i++; continue; }
                        if (depth == 0 && text[i] is '"' or '“' or '”')
                        {
                            if (i + 1 < text.Length && text[i + 1] is '"') { i += 2; continue; }
                            break;
                        }
                        i++;
                    }
                    var body = text[start..Math.Min(i, text.Length)];
                    i = Math.Min(text.Length, i + 1);
                    tokens.Add(new Token(TokenKind.String, body, space, ExpandString(body)));
                    space = false;
                    continue;
                }
                if (c == '$' && i + 1 < text.Length && text[i + 1] == '(')
                {
                    var (inner, next) = Balanced(text, i + 1);
                    tokens.Add(new Token(TokenKind.Operator, "$(", space, [ParseInner(inner)]));
                    i = next;
                    space = false;
                    continue;
                }
                if (c == '$')
                {
                    var (name, env, next) = ReadVariable(text, i + 1);
                    tokens.Add(new Token(TokenKind.Variable, name, space, Env: env));
                    i = next;
                    space = false;
                    continue;
                }
                if (c == '@' && i + 1 < text.Length && (char.IsLetter(text[i + 1]) || text[i + 1] == '_'))
                {
                    var (name, _, next) = ReadVariable(text, i + 1);
                    tokens.Add(new Token(TokenKind.Splat, name, space));
                    i = next;
                    space = false;
                    continue;
                }
                if (c == '@' && i + 1 < text.Length && text[i + 1] is '{' or '(')
                {
                    tokens.Add(new Token(TokenKind.Operator, "@" + text[i + 1], space));
                    i += 2;
                    space = true;
                    continue;
                }
                if (c is '(' or ')' or '{' or '}' or ';' or '|' or ',' or '[' or ']')
                {
                    tokens.Add(new Token(c == ';' ? TokenKind.NewLine : TokenKind.Operator, c.ToString(), space));
                    i++;
                    space = c is '(' or '{' or ';' or '|' or ',';
                    continue;
                }
                if (c == '=' && (i + 1 >= text.Length || text[i + 1] != '='))
                {
                    tokens.Add(new Token(TokenKind.Operator, "=", space));
                    i++;
                    space = true;
                    continue;
                }
                if (c == '+' && (space || (i + 1 < text.Length && char.IsWhiteSpace(text[i + 1]))))
                {
                    tokens.Add(new Token(TokenKind.Operator, "+", space));
                    i++;
                    space = true;
                    continue;
                }
                // Bareword: command names, parameters, numbers, paths.
                var wordStart = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not '(' and not ')' and not '{' and not '}' and not ';' and not '|' and not ',' and not '"' and not '\'' and not '$' and not '=' and not '`' and not '[' and not ']')
                    i++;
                if (i == wordStart) { i++; space = false; continue; }
                var word = text[wordStart..i];
                var isParameter = space && word.Length > 1 && word[0] == '-' && char.IsLetter(word[1]);
                tokens.Add(new Token(isParameter ? TokenKind.Parameter : TokenKind.Word, word, space));
                space = false;
            }
            tokens.Add(new Token(TokenKind.End, string.Empty, true));
            return tokens;
        }

        private static bool At(string text, int index, string value) => string.CompareOrdinal(text, index, value, 0, value.Length) == 0;

        private static (string Name, bool Env, int Next) ReadVariable(string text, int i)
        {
            if (i < text.Length && text[i] == '{')
            {
                var end = text.IndexOf('}', i);
                if (end < 0) end = text.Length;
                return Split(text[(i + 1)..end], end + 1);
            }
            var start = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '?' || (text[i] == ':' && i + 1 < text.Length && (char.IsLetter(text[i + 1]) || text[i + 1] == '_'))))
                i++;
            return Split(text[start..i], i);

            static (string, bool, int) Split(string raw, int next)
            {
                var colon = raw.IndexOf(':', StringComparison.Ordinal);
                if (colon < 0) return (raw, false, next);
                var scope = raw[..colon];
                var name = raw[(colon + 1)..];
                return scope.Equals("env", StringComparison.OrdinalIgnoreCase) ? (name, true, next) : (name, false, next);
            }
        }

        private static (string Inner, int Next) Balanced(string text, int open)
        {
            var depth = 0;
            var i = open;
            for (; i < text.Length; i++)
            {
                if (text[i] == '(') depth++;
                else if (text[i] == ')' && --depth == 0) break;
                else if (text[i] is '\'' or '"')
                {
                    var quote = text[i];
                    i++;
                    while (i < text.Length && text[i] != quote) { if (text[i] == '`') i++; i++; }
                }
            }
            return (text[(open + 1)..Math.Min(i, text.Length)], Math.Min(text.Length, i + 1));
        }

        private static Node ParseInner(string inner)
        {
            var statements = new Parser(Tokenize(inner)).ParseScript(collectExpressions: true);
            if (statements.Count != 1) return new UnknownNode();
            return statements[0] switch
            {
                CommandStatement command => command.Command,
                ExpressionStatement expression => expression.Value,
                _ => new UnknownNode(),
            };
        }

        /// <summary>Parts of a double-quoted string: literal text, $var, ${var}, $env:X and $( ... ).</summary>
        internal static IReadOnlyList<Node> ExpandString(string body)
        {
            var parts = new List<Node>();
            var literal = new StringBuilder();
            void Flush() { if (literal.Length > 0) { parts.Add(new LiteralNode(literal.ToString())); literal.Clear(); } }
            for (var i = 0; i < body.Length; i++)
            {
                var c = body[i];
                if (c == '`' && i + 1 < body.Length)
                {
                    var e = body[++i];
                    literal.Append(e switch { 'n' => '\n', 'r' => '\r', 't' => '\t', '0' => '\0', _ => e });
                    continue;
                }
                if (c == '"' && i + 1 < body.Length && body[i + 1] == '"') { literal.Append('"'); i++; continue; }
                if (c == '$' && i + 1 < body.Length && body[i + 1] == '(')
                {
                    Flush();
                    var (inner, next) = Balanced(body, i + 1);
                    parts.Add(ParseInner(inner));
                    i = next - 1;
                    continue;
                }
                if (c == '$' && i + 1 < body.Length && (char.IsLetter(body[i + 1]) || body[i + 1] is '_' or '{'))
                {
                    Flush();
                    var (name, env, next) = ReadVariable(body, i + 1);
                    parts.Add(new VariableNode(name, env));
                    i = next - 1;
                    continue;
                }
                literal.Append(c);
            }
            Flush();
            return parts;
        }
    }

    internal sealed record ExpressionStatement(Node Value) : Statement;

    // ---- Parser ---------------------------------------------------------------------------------------

    internal sealed class Parser(List<Token> tokens)
    {
        private int _position;

        private Token Peek(int offset = 0) => tokens[Math.Min(_position + offset, tokens.Count - 1)];
        private Token Next() => tokens[Math.Min(_position++, tokens.Count - 1)];
        private bool IsOp(Token token, string op) => token.Kind == TokenKind.Operator && token.Text == op;

        private static bool IsEnd(Token token)
            => token.Kind is TokenKind.NewLine or TokenKind.End || (token.Kind == TokenKind.Operator && token.Text is ")" or "}" or "{" or "|");

        public List<Statement> ParseScript(bool collectExpressions = false)
        {
            var statements = new List<Statement>();
            while (Peek().Kind != TokenKind.End)
            {
                var token = Peek();
                if (token.Kind == TokenKind.NewLine || IsOp(token, "{") || IsOp(token, "}") || IsOp(token, "|") || IsOp(token, ")")) { _position++; continue; }

                if (token.Kind == TokenKind.Word && Keywords.Contains(token.Text))
                {
                    _position++;
                    if (token.Text.Equals("function", StringComparison.OrdinalIgnoreCase) || token.Text.Equals("filter", StringComparison.OrdinalIgnoreCase))
                    {
                        if (Peek().Kind == TokenKind.Word) _position++;
                    }
                    if (IsOp(Peek(), "(")) SkipBalanced();
                    continue;
                }

                if (token.Kind == TokenKind.Variable && IsOp(Peek(1), "="))
                {
                    _position += 2;
                    var value = ParseExpression();
                    statements.Add(new AssignStatement(token.Text, value));
                    SkipToStatementEnd();
                    continue;
                }

                if (token.Kind == TokenKind.Word && !IsNumber(token.Text))
                {
                    _position++;
                    statements.Add(new CommandStatement(ParseCommand(token.Text)));
                    continue;
                }

                if (collectExpressions)
                {
                    statements.Add(new ExpressionStatement(ParseExpression()));
                    SkipToStatementEnd();
                    continue;
                }
                _position++;
            }
            return statements;
        }

        private void SkipBalanced()
        {
            var depth = 0;
            do
            {
                var token = Next();
                if (token.Kind == TokenKind.End) return;
                if (IsOp(token, "(") || IsOp(token, "@(")) depth++;
                else if (IsOp(token, ")")) depth--;
            }
            while (depth > 0);
        }

        private void SkipToStatementEnd()
        {
            while (!IsEnd(Peek())) _position++;
        }

        private CommandNode ParseCommand(string name)
        {
            var arguments = new List<Argument>();
            while (!IsEnd(Peek()))
            {
                var token = Peek();
                if (token.Kind == TokenKind.Splat) { _position++; arguments.Add(new Argument(null, null, token.Text)); continue; }
                if (token.Kind == TokenKind.Parameter)
                {
                    _position++;
                    var parameter = token.Text[1..];
                    var colon = parameter.IndexOf(':', StringComparison.Ordinal);
                    if (colon >= 0)
                    {
                        var inline = parameter[(colon + 1)..];
                        parameter = parameter[..colon];
                        Node? value = inline.Length > 0 ? new LiteralNode(inline) : (!IsEnd(Peek()) && !Peek().SpaceBefore ? ParseArgumentValue() : null);
                        arguments.Add(new Argument(parameter, value, null));
                        continue;
                    }
                    Node? next = null;
                    if (!IsEnd(Peek()) && Peek().Kind is not TokenKind.Parameter and not TokenKind.Splat) next = ParseArgumentValue();
                    arguments.Add(new Argument(parameter, next, null));
                    continue;
                }
                arguments.Add(new Argument(null, ParseArgumentValue(), null));
            }
            return new CommandNode(name, arguments);
        }

        /// <summary>One command argument: adjacent pieces with no space between them form one value ($toolsDir\setup.exe).</summary>
        private Node ParseArgumentValue()
        {
            var parts = new List<Node> { ParsePrimary(argumentMode: true) };
            while (!IsEnd(Peek()) && !Peek().SpaceBefore && Peek().Kind is TokenKind.Word or TokenKind.Variable or TokenKind.String || (!Peek().SpaceBefore && IsOp(Peek(), "$(")))
                parts.Add(ParsePrimary(argumentMode: true));
            return parts.Count == 1 ? parts[0] : new ExpandNode(parts);
        }

        private Node ParseExpression()
        {
            var left = ParsePrimary(argumentMode: false);
            while (IsOp(Peek(), "+"))
            {
                _position++;
                left = new ConcatNode(left, ParsePrimary(argumentMode: false));
            }
            // Formatting, -replace, arrays and the like are not followed: the value is unknown.
            if (!IsEnd(Peek()) && (Peek().Kind == TokenKind.Parameter || IsOp(Peek(), ",") || Peek().Kind == TokenKind.Word))
            {
                SkipToStatementEnd();
                return new UnknownNode();
            }
            return left;
        }

        private Node ParsePrimary(bool argumentMode)
        {
            var token = Next();
            switch (token.Kind)
            {
                case TokenKind.String:
                    return token.Parts is { Count: 1 } single ? single[0] : new ExpandNode(token.Parts ?? []);
                case TokenKind.Variable:
                    // Member access ($MyInvocation.MyCommand.Definition) is not followed.
                    if (!Peek().SpaceBefore && Peek().Kind == TokenKind.Word && Peek().Text.StartsWith('.'))
                    {
                        if (argumentMode && !LooksLikeMember(Peek().Text)) return new VariableNode(token.Text, token.Env);
                        _position++;
                        return new UnknownNode();
                    }
                    if (!Peek().SpaceBefore && IsOp(Peek(), "[")) { SkipIndex(); return new UnknownNode(); }
                    return new VariableNode(token.Text, token.Env);
                case TokenKind.Word:
                    if (argumentMode || IsNumber(token.Text)) return new LiteralNode(token.Text);
                    return ParseCommand(token.Text);
                case TokenKind.Operator when token.Text == "$(":
                    return token.Parts?[0] ?? new UnknownNode();
                case TokenKind.Operator when token.Text == "(":
                {
                    var start = _position;
                    var depth = 1;
                    while (depth > 0 && Peek().Kind != TokenKind.End)
                    {
                        var t = Next();
                        if (IsOp(t, "(") || IsOp(t, "@(")) depth++;
                        else if (IsOp(t, ")")) depth--;
                    }
                    var inner = tokens.GetRange(start, Math.Max(0, _position - start - 1));
                    inner.Add(new Token(TokenKind.End, string.Empty, true));
                    var statements = new Parser(inner).ParseScript(collectExpressions: true);
                    Node result = statements.Count != 1 ? new UnknownNode() : statements[0] switch
                    {
                        CommandStatement command => command.Command,
                        ExpressionStatement expression => expression.Value,
                        _ => new UnknownNode(),
                    };
                    // (Get-Item $toolsDir\*.exe).FullName: the resolved path already is the full name.
                    if (!Peek().SpaceBefore && Peek().Kind == TokenKind.Word && Peek().Text is ".FullName" or ".Path" or ".ProviderPath")
                    {
                        _position++;
                        return result;
                    }
                    return result;
                }
                case TokenKind.Operator when token.Text == "@{":
                    return ParseHash();
                case TokenKind.Operator when token.Text == "@(":
                    _position--;
                    SkipBalanced();
                    return new UnknownNode();
                default:
                    return new UnknownNode();
            }
        }

        private static bool LooksLikeMember(string text) => text.Length > 1 && char.IsLetter(text[1]) && !text.Contains('\\', StringComparison.Ordinal);

        private void SkipIndex()
        {
            var depth = 0;
            do
            {
                var token = Next();
                if (token.Kind == TokenKind.End) return;
                if (IsOp(token, "[")) depth++;
                else if (IsOp(token, "]")) depth--;
            }
            while (depth > 0);
        }

        private HashNode ParseHash()
        {
            var pairs = new List<(Node, Node)>();
            while (Peek().Kind != TokenKind.End && !IsOp(Peek(), "}"))
            {
                if (Peek().Kind == TokenKind.NewLine) { _position++; continue; }
                var keyToken = Next();
                Node key = keyToken.Kind switch
                {
                    TokenKind.Word => new LiteralNode(keyToken.Text),
                    TokenKind.String => keyToken.Parts is { Count: 1 } p ? p[0] : new ExpandNode(keyToken.Parts ?? []),
                    _ => new UnknownNode(),
                };
                if (!IsOp(Peek(), "=")) { while (!IsEnd(Peek()) ) _position++; continue; }
                _position++;
                var value = ParseExpression();
                pairs.Add((key, value));
                while (!IsEnd(Peek())) _position++;
            }
            if (IsOp(Peek(), "}")) _position++;
            return new HashNode(pairs);
        }

        private static bool IsNumber(string text) => double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
    }
}
