using System.Text.Json;

namespace AutoChemMaster.Chemistry;

public sealed record Reagent(string Path,string Name,string Key,decimal? PH,decimal? SpecificHeat,
    Dictionary<string,string> Fields)
{
    public string Source { get; init; } = "";
    public string Description { get; init; } = "";
    public string? Color { get; init; }
    public Dictionary<string,decimal> Numbers { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string,string> Hooks { get; init; } = new(StringComparer.Ordinal);
    /// Исходный текст объявленных хуков, которые могут сработать в жидкой химии.
    public Dictionary<string,string> HookBodies { get; init; } = new(StringComparer.Ordinal);
    public string[] Diagnostics { get; init; } = [];
}
public sealed record DispenserDefinition(string Path,string Name,string Source,
    Dictionary<string,string[]> Reagents,Dictionary<string,decimal> Numbers);
public sealed record BeakerDefinition(string Path,string Name,string Source,decimal Volume,
    decimal[] TransferAmounts,string ContainerFlags,bool NoReact,bool Prefilled)
{
    public decimal? Health { get; init; }
}
public sealed record Reaction(string Path,string Name,string Source,
    Dictionary<string,decimal> Inputs,Dictionary<string,decimal> Results,Dictionary<string,decimal> Catalysts,
    Dictionary<string,string> Fields,Dictionary<string,decimal> Numbers,bool HasCode,string[] Diagnostics,int? DeclarationOrder=null)
{
    public Dictionary<string,string> Hooks { get; init; } = new(StringComparer.Ordinal);
    /// Исходный текст действующих хуков реакции (on_reaction, Fermi*, check_special_react).
    public Dictionary<string,string> HookBodies { get; init; } = new(StringComparer.Ordinal);
    public string? ParentType => Fields.TryGetValue("parent_type",out var parent)&&parent.StartsWith('/')?parent:null;
    public bool Ordinary => Diagnostics.Length==0 && !HasCode && Inputs.Count>0 && Results.Count>0 &&
        Zero("required_temp") && Zero("required_container") && Zero("required_other") &&
        Zero("special_react") && Zero("FermiChem") && Zero("is_cold_recipe");
    public bool Zero(string k) => !Fields.TryGetValue(k,out var v) || v is "0" or "FALSE" or "null" || Numbers.GetValueOrDefault(k,decimal.MinValue)==0;
}
public sealed record ChemistryCatalog(string Revision,Reagent[] Reagents,Reaction[] Reactions,string[] Diagnostics)
{
    public string Parser { get; init; } = "Legacy source scanner";
    public DispenserDefinition[] Dispensers { get; init; } = [];
    public BeakerDefinition[] Beakers { get; init; } = [];
    public Dictionary<string,decimal> Constants { get; init; } = new(StringComparer.Ordinal);
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web){WriteIndented=true};
    public static ChemistryCatalog Load(string file) =>
        JsonSerializer.Deserialize<ChemistryCatalog>(File.ReadAllText(file),Json) ?? throw new InvalidDataException("Empty catalog");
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
            decimal yield=r.Results[id]-r.Inputs.GetValueOrDefault(id);
            if(yield<=0)continue;
            decimal scale=q/yield;
            List<Dependency> inputs=[],catalysts=[];
            foreach(var x in r.Inputs)inputs.Add(Visit(x.Key,x.Value*scale,available,depth-1,stack,ref budget));
            foreach(var x in r.Catalysts)catalysts.Add(Visit(x.Key,x.Value,available,depth-1,stack,ref budget));
            alternatives.Add(new(r.Path,yield,r.Ordinary,r.Fields,inputs.ToArray(),catalysts.ToArray()));
        }
        stack.Remove(id);
        return new(id,q,alternatives.Count>0?"recipe":"missing",alternatives.ToArray());
    }
}
