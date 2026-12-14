using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoChemMaster.Chemistry;

public sealed record Reagent(string Path,string Name,string Key,decimal? PH,decimal? SpecificHeat,
    Dictionary<string,string> Fields);
public sealed record Reaction(string Path,string Name,string Source,
    Dictionary<string,decimal> Inputs,Dictionary<string,decimal> Results,Dictionary<string,decimal> Catalysts,
    Dictionary<string,string> Fields,Dictionary<string,decimal> Numbers,bool HasCode,string[] Diagnostics,int? DeclarationOrder=null)
{
    public bool Ordinary => Diagnostics.Length==0 && !HasCode && Inputs.Count>0 && Results.Count>0 &&
        Zero("required_temp") && Zero("required_container") && Zero("required_other") &&
        Zero("special_react") && Zero("FermiChem") && Zero("is_cold_recipe");
    public bool Zero(string k) => !Fields.TryGetValue(k,out var v) || v is "0" or "FALSE" or "null" || Numbers.GetValueOrDefault(k,decimal.MinValue)==0;
}
public sealed record ChemistryCatalog(string Revision,Reagent[] Reagents,Reaction[] Reactions,string[] Diagnostics)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web){WriteIndented=true};
    public static ChemistryCatalog Load(string file) =>
        JsonSerializer.Deserialize<ChemistryCatalog>(File.ReadAllText(file),Json) ?? throw new InvalidDataException("Empty catalog");
}
public sealed class SourceScanner
{
    private const string R="/datum/reagent", C="/datum/chemical_reaction";
    private sealed class Decl(string path,string source)
    {
        public string Path=path,Source=source;
        public Dictionary<string,string> Fields=new(StringComparer.Ordinal);
        public bool Code;
        public List<string> Issues=[];
    }
    private readonly Dictionary<string,Decl> declarations=new(StringComparer.Ordinal);
    private readonly List<string> issues=[];
    private readonly Dictionary<string,string?> constants=new(StringComparer.Ordinal);
    private readonly HashSet<string> visited=new(StringComparer.OrdinalIgnoreCase);
    private string root="";
    private static readonly Regex Header=new(@"^(/datum/(?:chemical_reaction|reagent)(?:/[A-Za-z_][A-Za-z0-9_]*)*)(.*)$");
    private static readonly Regex Field=new(@"^(?:var/(?:[A-Za-z_]\w*/)*)?([A-Za-z_]\w*)\s*=\s*(.*)$");
    private static readonly Regex Include=new("^[ \\t]*#include[ \\t]+\"([^\"]+)\"",RegexOptions.Multiline);
    private static readonly Regex Comment=new("\"(?:\\\\.|[^\"\\\\])*\"|'(?:\\\\.|[^'\\\\])*'|//[^\\r\\n]*|/\\*[\\s\\S]*?\\*/");
    private static string StripComments(string text)=>Comment.Replace(text,m=>m.Value.StartsWith("/")?
        new string(m.Value.Select(c=>c is '\r' or '\n'?c:' ').ToArray()):m.Value);
    private static int Indent(string s)=>s.TakeWhile(char.IsWhiteSpace).Sum(c=>c=='\t'?4:1);
    private Decl Get(string path,string source)
    {
        if(!declarations.TryGetValue(path,out var d))declarations[path]=d=new(path,source);
        return d;
    }
    public ChemistryCatalog Scan(string source,string revision)
    {
        declarations.Clear();issues.Clear();visited.Clear();constants.Clear();root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var dme=Path.Combine(root,"tgstation.dme");
        if(!File.Exists(dme))throw new FileNotFoundException("Expected BlueMoon tgstation.dme",dme);
        Visit(dme);
        var declarationOrder=declarations.Keys.Select((path,index)=>(path,index)).ToDictionary(x=>x.path,x=>x.index,StringComparer.Ordinal);
        var all=declarations.Values.OrderBy(x=>x.Path,StringComparer.Ordinal).ToArray();
        var reagents=all.Where(d=>d.Path.StartsWith(R+"/",StringComparison.Ordinal)).Select(d=>{
            var (f,_,_)=Resolve(d,new HashSet<string>(StringComparer.Ordinal));
            var name=ReadName(f.GetValueOrDefault("name"),d.Path);
            return new Reagent(d.Path,name,Key(name),Evaluate(f.GetValueOrDefault("pH")),Evaluate(f.GetValueOrDefault("specific_heat")),f);
        }).ToArray();
        var reactions=all.Where(d=>d.Path.StartsWith(C+"/",StringComparison.Ordinal)).Select(d=>{
            var (f,code,diag)=Resolve(d,new HashSet<string>(StringComparer.Ordinal));
            var inputs=ParseMap(f.GetValueOrDefault("required_reagents"),"required_reagents",diag);
            var results=ParseMap(f.GetValueOrDefault("results"),"results",diag);
            var catalysts=ParseMap(f.GetValueOrDefault("required_catalysts"),"required_catalysts",diag);
            return new Reaction(d.Path,ReadName(f.GetValueOrDefault("name"),d.Path),d.Source,
                inputs,results,catalysts,f,f.Select(x=>(x.Key,Value:Evaluate(x.Value))).Where(x=>x.Value.HasValue).ToDictionary(x=>x.Key,x=>x.Value!.Value),code,diag.Distinct().ToArray(),declarationOrder[d.Path]);
        }).ToArray();
        if(reactions.Length==0 || reagents.Length==0)throw new InvalidDataException("No chemistry declarations were parsed");
        return new(revision,reagents,reactions,issues.ToArray());
    }
    private void Visit(string path)
    {
        path=Path.GetFullPath(path);
        if(!path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||!visited.Add(path))return;
        if(!File.Exists(path)){issues.Add("Missing include: "+Path.GetRelativePath(root,path));return;}
        var ext=Path.GetExtension(path);
        if(!ext.Equals(".dm",StringComparison.OrdinalIgnoreCase)&&!ext.Equals(".dme",StringComparison.OrdinalIgnoreCase))return;
        var raw=File.ReadAllText(path);
        var relative=Path.GetRelativePath(root,path).Replace('\\','/');
        foreach(Match m in Regex.Matches(raw,@"^[ \t]*#define[ \t]+([A-Za-z_]\w*)[ \t]+([^\r\n]+)",RegexOptions.Multiline))
        {
            var name=m.Groups[1].Value;var value=StripComments(m.Groups[2].Value).Trim();
            if(constants.TryGetValue(name,out var old)&&old!=value)constants[name]=null;
            else constants.TryAdd(name,value);
        }
        if(raw.Contains("/datum/chemical_reaction",StringComparison.Ordinal)||raw.Contains("/datum/reagent",StringComparison.Ordinal))
            Parse(StripComments(raw),relative);
        foreach(Match m in Include.Matches(StripComments(raw)))
        {
            var name=m.Groups[1].Value.Replace('\\',Path.DirectorySeparatorChar);
            var next=Path.Combine(Path.GetDirectoryName(path)!,name);
            if(!File.Exists(next))next=Path.Combine(root,name);
            if(Path.GetExtension(next) is ".dm" or ".dme")Visit(next);
        }
    }
    private void Parse(string text,string file)
    {
        Decl? current=null;
        int direct=-1;
        var lines=text.Replace("\r","").Split('\n');
        for(int i=0;i<lines.Length;i++)
        {
            var s=lines[i];var t=s.Trim();
            if(t.Length==0)continue;
            int indent=Indent(s);
            if(indent==0)
            {
                current=null;direct=-1;
                var m=Header.Match(t);
                if(!m.Success)continue;
                var path=m.Groups[1].Value;
                var tail=m.Groups[2].Value.Trim();
                if(tail.Length==0)
                {
                    if(path.Contains("/proc/")||path.Contains("/var/"))continue;
                    current=Get(path,file+":"+(i+1));continue;
                }
                if(tail.StartsWith('(')&&path.StartsWith(C+"/",StringComparison.Ordinal))
                {
                    var owner=path[..path.LastIndexOf('/')];
                    if(owner.EndsWith("/proc",StringComparison.Ordinal))owner=owner[..^5];
                    if(owner.StartsWith(C,StringComparison.Ordinal))Get(owner,file+":"+(i+1)).Code=true;
                }
                continue;
            }
            if(current is null)continue;
            if(direct<0)direct=indent;
            if(indent!=direct)continue;
            var field=Field.Match(t);
            if(!field.Success)
            {
                if(t.Contains('(')&&current.Path.StartsWith(C,StringComparison.Ordinal))current.Code=true;
                else if(!t.StartsWith("var/",StringComparison.Ordinal)&&!t.StartsWith("proc/",StringComparison.Ordinal)&&Regex.IsMatch(t,@"^[A-Za-z_]\w*(?:/[A-Za-z_]\w*)*$")&&current.Path.StartsWith(C,StringComparison.Ordinal))
                    current.Issues.Add("Nested declaration requires DM AST: "+file+":"+(i+1));
                continue;
            }
            string key=field.Groups[1].Value,value=field.Groups[2].Value.Trim();
            if(Regex.IsMatch(value,@"^(?:new/)?list\s*\("))
            {
                int balance=Parentheses(value);
                while(balance>0&&i+1<lines.Length)
                {
                    value+=" "+lines[++i].Trim();balance=Parentheses(value);
                }
                if(balance!=0)current.Issues.Add("Unbalanced list "+key);
            }
            if(current.Fields.TryGetValue(key,out var old)&&old!=value)
                current.Issues.Add("Multiple assignments: "+key);
            current.Fields[key]=value;
        }
    }
    private static int Parentheses(string s)
    {
        int count=0;bool quoted=false,escape=false;
        foreach(char c in s)
        {
            if(escape){escape=false;continue;}
            if(quoted&&c=='\\'){escape=true;continue;}
            if(c=='"'){quoted=!quoted;continue;}
            if(!quoted){if(c=='(')count++;else if(c==')')count--;}
        }
        return count;
    }
    private (Dictionary<string,string>,bool,List<string>) Resolve(Decl d,HashSet<string> seen)
    {
        if(!seen.Add(d.Path))return(new(StringComparer.Ordinal),true,["Inheritance cycle: "+d.Path]);
        var parent=d.Fields.GetValueOrDefault("parent_type")??(d.Path.Contains('/')?d.Path[..d.Path.LastIndexOf('/')]: "");
        while(!declarations.ContainsKey(parent)&&parent.StartsWith("/datum/",StringComparison.Ordinal))
            parent=parent[..parent.LastIndexOf('/')];
        (Dictionary<string,string> f,bool code,List<string> diag)=declarations.TryGetValue(parent,out var p)?
            Resolve(p,seen):(new(StringComparer.Ordinal),false,[]);
        // The base reaction's generic no-op hooks are not custom behavior.
        if(parent==C)code=false;
        foreach(var x in d.Fields)f[x.Key]=x.Value;
        diag.AddRange(d.Issues);
        return(f,code||(d.Path!=C&&d.Code),diag);
    }
    private Dictionary<string,decimal> ParseMap(string? raw,string field,List<string> issues)
    {
        Dictionary<string,decimal> result=new(StringComparer.Ordinal);
        if(raw is null||raw=="null")return result;
        var match=Regex.Match(raw,@"^(?:new/)?list\s*\((.*)\)$",RegexOptions.Singleline);
        if(!match.Success){issues.Add("Unsupported "+field+": "+raw);return result;}
        foreach(var piece in match.Groups[1].Value.Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
        {
            var m=Regex.Match(piece,@"^(/datum/reagent(?:/[A-Za-z_]\w*)+)\s*=\s*(.+)$");
            if(!m.Success||Evaluate(m.Groups[2].Value) is not decimal q||q<=0)
            {issues.Add("Unresolved "+field+": "+piece);continue;}
            if(!result.TryAdd(m.Groups[1].Value,q))issues.Add("Duplicate reagent in "+field+": "+m.Groups[1].Value);
        }
        return result;
    }
    public static decimal? Number(string? raw)=>decimal.TryParse(raw,NumberStyles.Float,CultureInfo.InvariantCulture,out var n)?n:null;
    private decimal? Evaluate(string? raw,HashSet<string>? chain=null)
    {
        if(raw is null)return null;
        raw=raw.Trim();
        if(raw is "TRUE")return 1;
        if(raw is "FALSE" or "null")return 0;
        if(Number(raw) is decimal n)return n;
        chain??=new(StringComparer.Ordinal);
        if(Regex.IsMatch(raw,@"^[A-Za-z_]\w*$"))
        {
            if(!chain.Add(raw))return null;
            var result=Evaluate(constants.GetValueOrDefault(raw),chain);
            chain.Remove(raw);
            return result;
        }
        try{
            var tokens=Regex.Matches(raw,@"\d+(?:\.\d*)?(?:[eE][+-]?\d+)?|\.\d+(?:[eE][+-]?\d+)?|[A-Za-z_]\w*|\*\*|[()+*/-]")
                .Select(m=>m.Value).ToArray();
            if(string.Concat(tokens)!=Regex.Replace(raw,@"\s+",""))return null;
            int i=0;
            decimal Atom(){
                if(i==tokens.Length)throw new FormatException();
                string t=tokens[i++];
                if(t=="("){var val=Sum();if(i==tokens.Length||tokens[i++]!=")")throw new FormatException();return val;}
                if(t=="-")return -Atom();if(t=="+")return Atom();
                return Evaluate(t,chain)??throw new FormatException();
            }
            decimal Power(){var v=Atom();if(i<tokens.Length&&tokens[i]=="**"){i++;v=(decimal)Math.Pow((double)v,(double)Power());}return v;}
            decimal Product(){var v=Power();while(i<tokens.Length&&tokens[i] is "*" or "/"){var op=tokens[i++];var b=Power();v=op=="*"?v*b:v/b;}return v;}
            decimal Sum(){var v=Product();while(i<tokens.Length&&tokens[i] is "+" or "-"){var op=tokens[i++];var b=Product();v=op=="+"?v+b:v-b;}return v;}
            // Avoid recursively re-parsing a single punctuation token.
            if(tokens.Length<2)return null;
            var result=Sum();return i==tokens.Length?result:null;
        }catch(Exception e)when(e is FormatException or ArithmeticException){return null;}
    }

    private static string ReadName(string? raw,string path)
    {
        if(raw is not null && raw.StartsWith('"'))
            try{return JsonSerializer.Deserialize<string>(raw)??path;}catch(JsonException){}
        return path[(path.LastIndexOf('/')+1)..];
    }
    public static string Key(string name)=>Regex.Replace(name.ToLowerInvariant(),"[^a-z0-9_]","");
}

public sealed record Dependency(string Reagent,decimal Amount,string Status,RecipeBranch[] Alternatives);
public sealed record RecipeBranch(string Reaction,decimal Yield,bool Ordinary,Dictionary<string,string> Conditions,Dependency[] Inputs,Dependency[] Catalysts);
public sealed class ReactionGraph(ChemistryCatalog catalog)
{
    private readonly Dictionary<string,Reaction[]> byResult=catalog.Reactions.SelectMany(r=>r.Results.Keys.Select(k=>(k,r)))
        .GroupBy(x=>x.k,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.Select(x=>x.r).ToArray(),StringComparer.Ordinal);
    public IReadOnlyList<Reaction> Recipes(string reagent)=>byResult.GetValueOrDefault(reagent)??[];
    public Dependency Tree(string reagent,decimal amount,IReadOnlySet<string> available,int depth=5)
    {
        int budget=1500;
        return Visit(reagent,amount,available,depth,new HashSet<string>(StringComparer.Ordinal),ref budget);
    }
    private Dependency Visit(string id,decimal q,IReadOnlySet<string> available,int depth,HashSet<string> stack,ref int budget)
    {
        if(--budget<0||depth<0)return new(id,q,"limit",[]);
        if(available.Contains(id))return new(id,q,"available",[]);
        if(!stack.Add(id))return new(id,q,"cycle",[]);
        List<RecipeBranch> alternatives=[];
        foreach(var r in Recipes(id))
        {
            decimal yield=r.Results[id],scale=q/yield;
            List<Dependency> inputs=[],catalysts=[];
            foreach(var x in r.Inputs)inputs.Add(Visit(x.Key,x.Value*scale,available,depth-1,stack,ref budget));
            foreach(var x in r.Catalysts)catalysts.Add(Visit(x.Key,x.Value,available,depth-1,stack,ref budget));
            alternatives.Add(new(r.Path,yield,r.Ordinary,r.Fields,inputs.ToArray(),catalysts.ToArray()));
        }
        stack.Remove(id);
        return new(id,q,alternatives.Count>0?"recipe":"missing",alternatives.ToArray());
    }
}
