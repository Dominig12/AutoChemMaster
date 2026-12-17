using System.Text.RegularExpressions;

namespace AutoChemMaster.Chemistry;

internal readonly record struct DmLine(string File, int Number, string Text)
{
    public string Location => $"{File}:{Number}";
}

// Walk #includes at their actual position. A later #undef or redefinition cannot
// retroactively change an earlier field. No DM code or build scripts are run.
internal sealed class DmSource(string root, List<string> diagnostics)
{
    private readonly Dictionary<string,string?> defines = new(StringComparer.Ordinal);
    private readonly Dictionary<string,decimal> numericDefines = new(StringComparer.Ordinal);
    private readonly HashSet<string> includes = new(StringComparer.OrdinalIgnoreCase);
    private readonly record struct Branch(bool Parent, bool Taken);
    private static readonly Regex Directive = new(@"^#\s*(\w+)\b\s*(.*)$", RegexOptions.Compiled);
    private static readonly Regex Define = new(@"^([A-Za-z_]\w*)(.*)$", RegexOptions.Compiled);
    private static readonly Regex Defined = new(@"\bdefined\s*\(\s*([A-Za-z_]\w*)\s*\)");
    private static readonly Regex Identifier = new(
        "\"(?:\\\\.|[^\"\\\\])*\"|'(?:\\\\.|[^'\\\\])*'|\\b[A-Za-z_]\\w*\\b", RegexOptions.Compiled);

    /// Числовые макросы, вычисленные на момент объявления. Нужны симулятору
    /// для констант holder.dm и chem_dispenser.dm, которых нет среди полей типов.
    public IReadOnlyDictionary<string,decimal> NumericDefines => numericDefines;

    public IEnumerable<DmLine> Read()
    {
        // BlueMoon pins the compiler's built-in macros here.
        string dependencies = Path.Combine(root, "dependencies.sh");
        if (File.Exists(dependencies))
            foreach (Match m in Regex.Matches(File.ReadAllText(dependencies),
                @"(?m)^\s*(?:export\s+)?BYOND_(MAJOR|MINOR)=(\d+)\s*$"))
                defines[m.Groups[1].Value == "MAJOR" ? "DM_VERSION" : "DM_BUILD"] = m.Groups[2].Value;
        return Visit(Path.Combine(root, "tgstation.dme"));
    }

    public string Expand(string text)
    {
        if (!text.Any(char.IsAsciiLetter)) return text;
        int budget = 128;
        var active = new HashSet<string>(StringComparer.Ordinal);
        string ExpandToken(Match match)
        {
            string token = match.Value;
            if (!defines.TryGetValue(token, out var value) || string.IsNullOrEmpty(value) ||
                --budget < 0 || active.Count >= 24 || !active.Add(token)) return token;
            var expanded = Identifier.Replace(value, ExpandToken);
            active.Remove(token);
            return expanded;
        }
        return Identifier.Replace(text, ExpandToken);
    }

    private bool Condition(string expression, string location)
    {
        expression = Defined.Replace(expression, m => defines.ContainsKey(m.Groups[1].Value) ? "1" : "0");
        if (DmExpression.Evaluate(Expand(expression)) is decimal result) return result != 0;
        diagnostics.Add($"Unsupported #if at {location}: {expression}");
        return false;
    }

    private IEnumerable<DmLine> Visit(string path)
    {
        path = Path.GetFullPath(path);
        string file = Path.GetRelativePath(root, path).Replace('\\', '/');
        if (file.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(file))
        {
            diagnostics.Add($"Include outside source root: {file}");
            yield break;
        }
        if (!File.Exists(path)) { diagnostics.Add("Missing include: " + file); yield break; }
        if (includes.Count >= 128 || !includes.Add(path))
        {
            diagnostics.Add("Recursive include: " + file);
            yield break;
        }
        var raw = File.ReadAllText(path);
        bool chemistry = raw.Contains("datum/reagent") || raw.Contains("datum/chemical_reaction") ||
            raw.Contains("machinery/chem_dispenser") || raw.Contains("item/reagent_containers") ||
            Regex.IsMatch(raw, @"(?m)^/?(?:datum|obj)\s*\r?\n[ \t]+(?:reagent|chemical_reaction|machinery|item)\b");
        if (chemistry || raw.Contains('#'))
        {
            bool enabled = true;
            var stack = new Stack<Branch>();
            var lines = StripComments(raw).Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string text = lines[i].TrimEnd();
                if (text.Length == 0) continue;
                int number = i + 1;
                while (text.EndsWith('\\') && i + 1 < lines.Length)
                    text = text[..^1] + lines[++i].Trim();
                if (!text.TrimStart().StartsWith('#'))
                {
                    if (enabled && chemistry) yield return new(file, number, text);
                    continue;
                }
                var directive = Directive.Match(text.Trim());
                string name = directive.Groups[1].Value, arg = directive.Groups[2].Value.Trim();
                switch (name)
                {
                    case "ifdef":
                    case "ifndef":
                    case "if":
                        bool taken = enabled && (name switch
                        {
                            "ifdef" => defines.ContainsKey(arg),
                            "ifndef" => !defines.ContainsKey(arg),
                            _ => Condition(arg, $"{file}:{number}")
                        });
                        stack.Push(new(enabled, taken));
                        enabled = taken;
                        break;
                    case "elif":
                    case "else":
                        if (!stack.TryPop(out var branch)) { diagnostics.Add($"Unexpected #{name} at {file}:{number}"); break; }
                        enabled = branch.Parent && !branch.Taken && (name == "else" || Condition(arg, $"{file}:{number}"));
                        stack.Push(new(branch.Parent, branch.Taken || enabled));
                        break;
                    case "endif":
                        if (stack.TryPop(out var closed)) enabled = closed.Parent;
                        else diagnostics.Add($"Unexpected #endif at {file}:{number}");
                        break;
                    case "define" when enabled:
                        var definition = Define.Match(arg);
                        if (!definition.Success) break;
                        string value = definition.Groups[2].Value;
                        string macroName = definition.Groups[1].Value;
                        bool functionLike = value.StartsWith('(');
                        if (!functionLike && DmExpression.Evaluate(Expand(value.Trim())) is decimal numeric)
                            numericDefines[macroName] = numeric;
                        // Function-like macros participate in defined(), but are not evaluated.
                        defines[macroName] = functionLike ? null : value.Trim();
                        break;
                    case "undef" when enabled:
                        defines.Remove(arg);
                        numericDefines.Remove(arg);
                        break;
                    case "include" when enabled:
                        var include = Expand(arg).Trim('"').Replace('\\', Path.DirectorySeparatorChar);
                        if (Path.GetExtension(include).ToLowerInvariant() is not (".dm" or ".dme")) break;
                        var next = Path.Combine(Path.GetDirectoryName(path)!, include);
                        if (!File.Exists(next)) next = Path.Combine(root, include);
                        foreach (var line in Visit(next)) yield return line;
                        break;
                }
            }
            if (stack.Count != 0) diagnostics.Add($"Unclosed #if in {file}");
        }
        includes.Remove(path);
    }

    // DM permits nested block comments, and strings inside interpolation.
    // Preserve newlines for file:line links. A quote in another expression
    // must not swallow a later declaration's trailing comment.
    private static string StripComments(string raw)
    {
        if (!raw.Contains("//") && !raw.Contains("/*")) return raw;
        var text = raw.ToCharArray();
        int depth = 0;
        var quotes = new Stack<char>();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i], next = i + 1 < text.Length ? text[i+1] : '\0';
            if (c == '\n')
            {
                if (!quotes.Contains('}')) quotes.Clear();
                continue;
            }
            if (depth > 0)
            {
                text[i] = ' ';
                if (c == '*' && next == '/') { depth--; text[++i] = ' '; }
                else if (c == '/' && next == '*') { depth++; text[++i] = ' '; }
                continue;
            }
            if (quotes.TryPeek(out char end) && end != ']')
            {
                if (c == '\\' && next != '\0') { i++; continue; }
                if (c == '[' && end != '\'') quotes.Push(']');
                else if (end == '}' && c == '"' && next == '}') { quotes.Pop(); i++; }
                else if (c == end && end != '}') quotes.Pop();
                continue;
            }
            if (c == '/' && next == '/')
            {
                while (i < text.Length && text[i] != '\n') text[i++] = ' ';
                i--;
            }
            else if (c == '/' && next == '*') { text[i] = text[i+1] = ' '; i++; depth++; }
            else if (c == '{' && next == '"') { quotes.Push('}'); i++; }
            else if (c is '"' or '\'') quotes.Push(c);
            else if (c == '[' && end == ']') quotes.Push(']');
            else if (c == ']' && end == ']') quotes.Pop();
        }
        return new string(text);
    }
}
