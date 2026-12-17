using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoChemMaster.Chemistry;

public sealed class SourceScanner
{
    private const string R = "/datum/reagent", C = "/datum/chemical_reaction",
        D = "/obj/machinery/chem_dispenser", B = "/obj/item/reagent_containers/glass/beaker";
    private static readonly string[] Roots = [R, C, D, B];
    private static readonly string[] Constants = ["CHEMICAL_QUANTISATION_LEVEL", "CHEMICAL_REACTION_PRIORITY_DEFAULT",
        "REAGENT_NORMAL_PH", "REAGENT_PH_ACCURACY", "REAGENT_PURITY_ACCURACY", "SPECIFIC_HEAT_DEFAULT",
        "REAGENT_FORCEONNEW", "REACTION_CLEAR_IMPURE", "REACTION_CLEAR_INVERSE", "PH_WEAK", "TEMP_WEAK", "NO_REACT"];
    private static readonly string[] SourceLists = ["dispensable_reagents", "upgrade_reagents", "upgrade_reagents2",
        "upgrade_reagents3", "upgrade_reagents4", "emagged_reagents"];
    private static readonly Regex Header = new(@"^/?([A-Za-z_]\w*(?:/[A-Za-z_]\w*)*)\s*(\(|$)", RegexOptions.Compiled);
    private static readonly Regex Field = new(@"^(?:var/(?:[A-Za-z_]\w*/)*)?([A-Za-z_]\w*)\s*=\s*(.*)$", RegexOptions.Compiled);
    private static readonly Regex List = new(@"^(?:new/)?list\s*\((.*)\)$", RegexOptions.Singleline);
    private static readonly Regex ReagentId = new(@"^/datum/reagent(?:/[A-Za-z_]\w*)+$");
    private static readonly HashSet<string> ReagentHolderHooks = new(StringComparer.Ordinal) { "on_new", "on_merge" };
    private sealed record Value(string Raw, string Expanded);
    private sealed class Decl(string path, string source, int order)
    {
        public readonly string Path = path;
        public string Source = source;
        public readonly int Order = order;
        public readonly Dictionary<string,Value> Fields = new(StringComparer.Ordinal);
        public readonly Dictionary<string,string> Hooks = new(StringComparer.Ordinal);
        public readonly Dictionary<string,string> HookBodies = new(StringComparer.Ordinal);
        public readonly List<string> Issues = [];
        public string? Get(string name) => Fields.GetValueOrDefault(name)?.Expanded;
        public Dictionary<string,string> Raw => Fields.ToDictionary(x => x.Key, x => x.Value.Raw, StringComparer.Ordinal);
        public Dictionary<string,decimal> Numbers()
        {
            var result = new Dictionary<string,decimal>(StringComparer.Ordinal);
            foreach (var (key, field) in Fields)
                if (DmExpression.Evaluate(field.Expanded) is decimal n) result.Add(key, n);
            return result;
        }
    }

    private readonly Dictionary<string,Decl> declarations = new(StringComparer.Ordinal);
    private readonly List<string> issues = [];

    public ChemistryCatalog Scan(string source, string revision)
    {
        declarations.Clear();
        issues.Clear();
        string root = Path.GetFullPath(source);
        string dme = Path.Combine(root, "tgstation.dme");
        if (!File.Exists(dme)) throw new FileNotFoundException("Expected BlueMoon tgstation.dme", dme);
        var dm = new DmSource(root, issues);
        Parse(dm);
        PopulateHookBodies(root);
        var all = declarations.Values.OrderBy(x => x.Path, StringComparer.Ordinal).Select(Resolve).ToArray();
        var reagents = all.Where(d => d.Path.StartsWith(R + "/", StringComparison.Ordinal)).Select(ReadReagent).ToArray();
        var reactions = all.Where(d => d.Path.StartsWith(C + "/", StringComparison.Ordinal)).Select(ReadReaction).ToArray();
        if (reactions.Length == 0 || reagents.Length == 0) throw new InvalidDataException("No chemistry declarations were parsed");
        var dispensers = all.Where(d => IsType(d.Path, D)).Select(d => ReadDispenser(d, dm)).ToArray();
        var beakers = all.Where(d => IsType(d.Path, B)).Select(ReadBeaker).OfType<BeakerDefinition>().ToArray();
        var constants = CollectConstants(dm);
        return new(revision, reagents, reactions, issues.Distinct().ToArray())
            { Dispensers = dispensers, Beakers = beakers, Constants = constants };
    }

    // Production import: SpacemanDMM supplies actual types, resolved inheritance,
    // evaluated initializers and proc overrides. The old preprocessor is used
    // only for named equipment/chemistry macro labels not exposed in the tree.
    internal ChemistryCatalog ImportTree(string source,string revision,DmmExport export)
    {
        declarations.Clear();issues.Clear();
        if(export.Schema!=1||export.Types.Length==0)throw new InvalidDataException("Invalid SpacemanDMM export schema.");
        var metadata=new DmSource(Path.GetFullPath(source),new List<string>());
        foreach(var _ in metadata.Read()){} // collect supplemental named macros
        var roots=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var type in export.Types)
        {
            if(!roots.TryAdd(type.Path,type.Root))throw new InvalidDataException("Duplicate exported DM type: "+type.Path);
            var d=new Decl(type.Path,type.Source,type.Order);
            foreach(var (key,value) in type.Fields)
            {
                // A zero-argument new /list() is an empty DM list, not an unknown expression.
                var normalized=value=="new /list()"?"list()":value;
                d.Fields[key]=new(value,normalized);
            }
            foreach(var key in type.Unresolved)d.Fields[key]=new("<unresolved>","<unresolved>");
            foreach(var (key,value) in type.Hooks)d.Hooks[key]=value;
            if(type.Parent is string parent)d.Fields["parent_type"]=new(parent,parent);
            declarations.Add(type.Path,d);
        }
        var all=declarations.Values.OrderBy(x=>x.Path,StringComparer.Ordinal).ToArray();
        PopulateHookBodies(Path.GetFullPath(source));
        var reagents=all.Where(d=>roots[d.Path]==R&&d.Path!=R).Select(ReadReagent).ToArray();
        var reactions=all.Where(d=>roots[d.Path]==C&&d.Path!=C).Select(ReadReaction).ToArray();
        var dispensers=all.Where(d=>roots[d.Path]==D).Select(d=>ReadDispenser(d,metadata)).ToArray();
        foreach(var d in all.Where(d=>roots[d.Path]==B))
        {
            bool Flag(string field,string macro)=>DmExpression.Evaluate(d.Get(field)) is decimal value&&
                DmExpression.Evaluate(metadata.Expand(macro)) is decimal mask&&mask!=0&&((long)value&(long)mask)!=0;
            if(Flag("container_flags","PH_WEAK"))d.Fields["__autochem_ph_weak"]=new("1","1");
            if(Flag("container_flags","TEMP_WEAK"))d.Fields["__autochem_temp_weak"]=new("1","1");
            if(Flag("reagent_flags","NO_REACT"))d.Fields["__autochem_no_react"]=new("1","1");
        }
        var beakers=all.Where(d=>roots[d.Path]==B).Select(ReadBeaker).OfType<BeakerDefinition>().ToArray();
        var constants=CollectConstants(metadata);
        if(reagents.Length==0||reactions.Length==0)throw new InvalidDataException("SpacemanDMM did not export chemistry types.");
        // SpacemanDMM возвращает и подсказки стиля (": hint:"); они не являются
        // ошибками разбора и не должны валить предупреждения планировщика.
        return new(revision,reagents,reactions,issues
                .Concat(export.Diagnostics.Where(x=>!x.Contains(": hint:",StringComparison.Ordinal)))
                .Distinct().ToArray())
            {Dispensers=dispensers,Beakers=beakers,Constants=constants,Parser=export.Parser};
    }

    private static bool IsType(string path, string type) => path == type || path.StartsWith(type + "/", StringComparison.Ordinal);

    /// Собирает все числовые макросы активной ветки DME и известные константы
    /// химии. Экранные и устаревшие имена оставляет совместимыми с прежним
    /// каталогом: SourceScannerTests и Lab ожидают конкретные ключи.
    private static Dictionary<string,decimal> CollectConstants(DmSource dm)
    {
        var constants = new Dictionary<string,decimal>(dm.NumericDefines, StringComparer.Ordinal);
        foreach (var key in Constants)
            if (DmExpression.Evaluate(dm.Expand(key)) is decimal value) constants[key] = value;
        return constants;
    }

    /// Читает исходник хука по метке file:line. Нужен, чтобы симулятор мог
    /// отличать обычные реакции от хуков, меняющих состав/температуру/среду.
    private void PopulateHookBodies(string root)
    {
        var cache = new Dictionary<string,string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var decl in declarations.Values)
        {
            bool reaction = IsType(decl.Path, C);
            bool reagent = IsType(decl.Path, R);
            if (!reaction && !reagent) continue;
            foreach (var (hook, location) in decl.Hooks)
            {
                if (!reaction && !ReagentHolderHooks.Contains(hook)) continue;
                string? body = ReadHookBody(root, location, cache);
                if (body != null) decl.HookBodies[hook] = body;
            }
        }
    }

    private static string? ReadHookBody(string root, string location, Dictionary<string,string[]> cache)
    {
        int split = location.LastIndexOf(':');
        if (split <= 0 || !int.TryParse(location[(split + 1)..], out int line) || line <= 0) return null;
        string relative = location[..split];
        if (relative is "(builtin)" or "(unknown)" || Path.IsPathRooted(relative)) return null;
        if (!cache.TryGetValue(relative, out var lines))
        {
            string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) return null;
            lines = File.ReadAllLines(path);
            cache[relative] = lines;
        }
        int index = line - 1;
        if (index >= lines.Length) return null;
        int Indent(string text)
        {
            int i = 0;
            while (i < text.Length && (text[i] == '\t' || text[i] == ' ')) i++;
            return i;
        }
        int baseIndent = Indent(lines[index]);
        var body = new List<string> { lines[index] };
        for (int i = index + 1; i < lines.Length; i++)
        {
            string text = lines[i];
            if (text.Trim().Length == 0) { body.Add(text); continue; }
            if (Indent(text) <= baseIndent) break;
            body.Add(text);
        }
        // Убираем общий отступ объявления; пустые строки в конце не нужны.
        string prefix = baseIndent < lines[index].Length ? lines[index][..baseIndent] : "";
        var dedented = body.Select(x => x.StartsWith(prefix, StringComparison.Ordinal) ? x[prefix.Length..] : x).ToList();
        while (dedented.Count > 0 && dedented[^1].Trim().Length == 0) dedented.RemoveAt(dedented.Count - 1);
        return string.Join("\n", dedented);
    }

    private Decl Get(string path, string location)
    {
        if (!declarations.TryGetValue(path, out var d)) declarations[path] = d = new(path, location, declarations.Count);
        return d;
    }

    private void Parse(DmSource dm)
    {
        var scope = new Stack<(int Indent, string? Path)>();
        using var lines = dm.Read().GetEnumerator();
        while (lines.MoveNext())
        {
            var line = lines.Current;
            string text = line.Text.Trim();
            int indent = 0;
            foreach (var ch in line.Text)
            {
                if (!char.IsWhiteSpace(ch)) break;
                indent += ch == '\t' ? 4 : 1;
            }
            while (scope.Count > 0 && scope.Peek().Indent >= indent) scope.Pop();
            string? parent = scope.Count == 0 ? "" : scope.Peek().Path;
            if (parent == null || (indent > 0 && parent.Length == 0)) continue;
            if (parent.Length > 0 && declarations.TryGetValue(parent, out var owner))
            {
                var field = Field.Match(text);
                if (field.Success)
                {
                    string key = field.Groups[1].Value, value = field.Groups[2].Value.Trim();
                    if (value.StartsWith("list", StringComparison.Ordinal) || value.StartsWith("new/list", StringComparison.Ordinal))
                    {
                        int balance = Balance(value);
                        while (balance > 0 && lines.MoveNext())
                        {
                            value += " " + lines.Current.Text.Trim();
                            balance += Balance(lines.Current.Text);
                        }
                        if (balance != 0) owner.Issues.Add("Unbalanced list " + key + " at " + line.Location);
                    }
                    else if (value.StartsWith("{\"") && !value.EndsWith("\"}"))
                    {
                        while (!value.EndsWith("\"}") && lines.MoveNext()) value += "\n" + lines.Current.Text.Trim();
                    }
                    owner.Fields[key] = new(value, dm.Expand(value));
                    continue;
                }
                if (text == "var" || text.StartsWith("var/", StringComparison.Ordinal)) continue;
            }
            var header = Header.Match(text);
            if (!header.Success) continue;
            string path = parent + "/" + header.Groups[1].Value;
            if (header.Groups[2].Value == "(")
            {
                int split = path.LastIndexOf('/');
                string target = path[..split];
                if (target.EndsWith("/proc", StringComparison.Ordinal)) target = target[..^5];
                if (Roots.Any(root => IsType(target, root)))
                {
                    Get(target, line.Location).Hooks[path[(split+1)..]] = line.Location;
                    // Local assignments in a proc body are never type fields.
                    scope.Push((indent, null));
                }
                continue;
            }
            if (Roots.Any(root => IsType(path, root)) || path is "/obj/item/reagent_containers" or "/obj/item/reagent_containers/glass")
            {
                if (path.Contains("/proc/") || path.Contains("/var/")) continue;
                var d = Get(path, line.Location);
                if (d.Fields.Count == 0) d.Source = line.Location;
            }
            else if (!Roots.Any(root => IsType(root, path))) continue;
            scope.Push((indent, path));
        }
    }

    private static int Balance(string text)
    {
        int count = 0;
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted && c == '\\') { i++; continue; }
            if (c == '"') quoted = !quoted;
            else if (!quoted && c == '(') count++;
            else if (!quoted && c == ')') count--;
        }
        return count;
    }

    private Decl Resolve(Decl d)
    {
        var resolved = new Decl(d.Path, d.Source, d.Order);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lineage = new Stack<Decl>();
        Decl? current = d;
        while (current != null)
        {
            if (!seen.Add(current.Path))
            {
                resolved.Issues.Add("Inheritance cycle: " + current.Path);
                break;
            }
            lineage.Push(current);
            string? explicitParent = current.Get("parent_type");
            string parent = explicitParent ?? current.Path[..current.Path.LastIndexOf('/')];
            if (explicitParent != null && !declarations.ContainsKey(parent) && parent is not ("/datum" or "/obj" or "null"))
                resolved.Issues.Add("Unresolved parent_type: " + parent);
            // DM creates implicit intermediate types, including /flask for /flask/large.
            while (!declarations.ContainsKey(parent) && parent.LastIndexOf('/') > 0)
                parent = parent[..parent.LastIndexOf('/')];
            current = declarations.GetValueOrDefault(parent);
        }
        foreach (var ancestor in lineage)
        {
            foreach (var (key, value) in ancestor.Fields)
                if (key != "parent_type" || ancestor == d) resolved.Fields[key] = value;
            // Generic base implementations are modelled by the simulator itself.
            if (ancestor.Path != C && ancestor.Path != R)
                foreach (var (name, location) in ancestor.Hooks)
                {
                    resolved.Hooks[name] = location;
                    if (ancestor.HookBodies.TryGetValue(name, out var body)) resolved.HookBodies[name] = body;
                }
            resolved.Issues.AddRange(ancestor.Issues);
        }
        return resolved;
    }

    private static Reagent ReadReagent(Decl d)
    {
        var name = Name(d);
        var numbers = d.Numbers();
        decimal? NumberField(string key)
        {
            if (numbers.TryGetValue(key, out var value)) return value;
            if (d.Get(key) is string raw) d.Issues.Add($"Unresolved {key}: {raw}");
            return null;
        }
        return new(d.Path, name, Key(name), NumberField("pH"), NumberField("specific_heat"), d.Raw)
        {
            Source = d.Source, Description = Text(d.Get("description")) ?? "", Color = Color(d.Get("color")),
            Numbers = numbers, Hooks = new(d.Hooks, StringComparer.Ordinal),
            HookBodies = new(d.HookBodies, StringComparer.Ordinal), Diagnostics = d.Issues.Distinct().ToArray()
        };
    }

    private Reaction ReadReaction(Decl d)
    {
        Dictionary<string,decimal> Map(string field)
        {
            var map = new Dictionary<string,decimal>(StringComparer.Ordinal);
            foreach (string piece in Pieces(d, field))
            {
                var pair = piece.Split('=', 2, StringSplitOptions.TrimEntries);
                if (pair.Length != 2 || !ReagentId.IsMatch(pair[0]) ||
                    DmExpression.Evaluate(pair[1]) is not decimal q || q <= 0)
                {
                    d.Issues.Add($"Unresolved {field}: {piece}");
                    continue;
                }
                if (!map.TryAdd(pair[0], q)) d.Issues.Add($"Duplicate reagent in {field}: {pair[0]}");
                if (!declarations.ContainsKey(pair[0])) d.Issues.Add($"Missing reagent in {field}: {pair[0]}");
            }
            return map;
        }

        var inputs = Map("required_reagents");
        var results = Map("results");
        var catalysts = Map("required_catalysts");
        var numbers = d.Numbers();
        foreach (var key in new[] { "priority", "required_temp", "is_cold_recipe", "FermiChem", "required_other", "special_react" })
            if (d.Get(key) is string raw && !numbers.ContainsKey(key)) d.Issues.Add($"Unresolved {key}: {raw}");
        return new(d.Path, Name(d), d.Source, inputs, results, catalysts, d.Raw, numbers,
            d.Hooks.Count != 0, d.Issues.Distinct().ToArray(), d.Order)
        {
            Hooks = new(d.Hooks, StringComparer.Ordinal),
            HookBodies = new(d.HookBodies, StringComparer.Ordinal)
        };
    }

    private DispenserDefinition ReadDispenser(Decl d, DmSource dm)
    {
        var lists = new Dictionary<string,string[]>(StringComparer.Ordinal);
        foreach (string key in SourceLists)
        {
            var paths = new List<string>();
            foreach (var path in Pieces(d, key))
            {
                if (ReagentId.IsMatch(path) && declarations.ContainsKey(path)) paths.Add(path);
                else d.Issues.Add($"Unresolved {key}: {path}");
            }
            lists[key] = paths.Distinct().ToArray();
        }
        var numbers = d.Numbers();
        foreach (string key in new[] { "CHEM_DISPENSER_BASE_STORAGE", "CHEM_DISPENSER_BASE_EFFICIENCY",
            "CHEM_DISPENSER_EFFICIENCY_PER_RATING", "CHEM_DISPENSER_BASE_RECHARGE", "CHEM_DISPENSER_RECHARGE_INTERVAL" })
            if (DmExpression.Evaluate(dm.Expand(key)) is decimal value) numbers[key] = value;
        issues.AddRange(d.Issues.Select(issue => $"{d.Path}: {issue}"));
        return new(d.Path, Name(d), d.Source, lists, numbers);
    }

    private static string ContainerFlags(Decl d)=>(d.Fields.GetValueOrDefault("container_flags")?.Raw??"")+
        (d.Get("__autochem_ph_weak")=="1"?" PH_WEAK":"")+(d.Get("__autochem_temp_weak")=="1"?" TEMP_WEAK":"");
    private BeakerDefinition? ReadBeaker(Decl d)
    {
        var transfers = Pieces(d, "possible_transfer_amounts").Select(DmExpression.Evaluate).ToArray();
        if (DmExpression.Evaluate(d.Get("volume")) is not decimal volume || volume <= 0 ||
            transfers.Length == 0 || transfers.Any(x => x == null || x <= 0))
            d.Issues.Add("Unresolved volume or possible_transfer_amounts");
        else if (d.Issues.Count == 0)
            return new(d.Path, Name(d), d.Source, volume, transfers.Select(t => t!.Value).ToArray(),
                ContainerFlags(d),
                d.Fields.GetValueOrDefault("reagent_flags")?.Raw.Contains("NO_REACT") == true || d.Get("__autochem_no_react")=="1",
                d.Get("list_reagents") is not (null or "null" or "list()" or "new /list()"))
                { Health = DmExpression.Evaluate(d.Get("container_HP")) };
        issues.AddRange(d.Issues.Select(issue => $"{d.Path}: {issue}"));
        return null;
    }

    private static string[] Pieces(Decl d, string field)
    {
        var raw = d.Get(field);
        if (raw is null or "null") return [];
        var match = List.Match(raw);
        if (!match.Success)
        {
            d.Issues.Add($"Unsupported {field}: {raw}");
            return [];
        }
        return match.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static string? Text(string? raw)
    {
        if (raw == null) return null;
        if (raw.StartsWith("{\"") && raw.EndsWith("\"}")) return raw[2..^2];
        if (!raw.StartsWith('"') || !raw.EndsWith('"')) return null;
        try { return JsonSerializer.Deserialize<string>(raw); }
        catch (JsonException) { return raw[1..^1].Replace("\\\"", "\""); }
    }

    private static string? Color(string? raw)
    {
        if (raw is null) return null;
        if (Text(raw) is string literal)
        {
            string hex = literal.TrimStart('#');
            return (hex.Length is 3 or 6 or 8) && hex.All(char.IsAsciiHexDigit) ? "#" + hex : null;
        }
        if (!raw.StartsWith("rgb(") || !raw.EndsWith(')')) return null;
        var channels = raw[4..^1].Split(',').Select(DmExpression.Evaluate).ToArray();
        return channels.Length is 3 or 4 && channels.All(c => c is >= 0 and <= 255 && decimal.IsInteger(c.Value))
            ? "#" + string.Concat(channels.Select(c => ((byte)c!.Value).ToString("X2"))) : null;
    }

    private static string Name(Decl d) => Text(d.Get("name")) is string name ?
        Regex.Replace(name, @"^\\(?:im)?proper\s+", "") : d.Path[(d.Path.LastIndexOf('/') + 1)..];
    public static decimal? Number(string? raw) => decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
    public static string Key(string name) => Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]", "");
}
