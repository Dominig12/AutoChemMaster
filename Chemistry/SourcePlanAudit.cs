using System.Text.RegularExpressions;
namespace AutoChemMaster.Chemistry;
public static class SourcePlanAudit
{
    // Construct an offline dispenser snapshot from the real DM base reagent
    // declaration. This is a simulator regression, not live game execution.
    public static object Run(ChemistryCatalog catalog,string source)
    {
        string dm=File.ReadAllText(Path.Combine(source,"code/modules/reagents/chemistry/machinery/chem_dispenser.dm"));
        var declaration=Regex.Match(dm,@"var/list/dispensable_reagents\s*=\s*list\(([^)]*)\)",RegexOptions.Singleline);
        if(!declaration.Success)throw new InvalidDataException("Base dispenser declaration not found.");
        var ids=Regex.Matches(declaration.Groups[1].Value,@"/datum/reagent(?:/[A-Za-z0-9_]+)+").Select(m=>m.Value)
            .ToHashSet(StringComparer.Ordinal);
        var chemicals=catalog.Reagents.Where(r=>ids.Contains(r.Path)).Select(r=>new DispenserChemical(r.Key,r.Name,r.PH,null)).ToArray();
        if(chemicals.Length<20)throw new InvalidDataException("Incomplete base dispenser fixture.");
        var live=new LiveDispenser("chemistry","dispenser",1,new("audit","source","base"),1,1,DateTimeOffset.UtcNow,
            new(1,1,false,true,true,false,5,5,1000,1000,0,100,7,0,300,[1,5,10,15,20,25,30,50,100],chemicals,[],[]));
        var samples=new List<object>();
        foreach(var (id,amount,beakerCapacity,stockCapacity) in new[]{("/datum/reagent/teslium",6m,100,300),("/datum/reagent/teslium",15m,100,300),
            ("/datum/reagent/pyrosium",3m,100,300),("/datum/reagent/blood/synthetics",3m,100,300),
            ("/datum/reagent/medicine/synthflesh",3m,100,300),("/datum/reagent/consumable/eggyolk",3m,100,300),
            ("/datum/reagent/consumable/organicprecursor",1m,100,300),("/datum/reagent/consumable/organicprecursor/bionanites",2m,100,300),
            ("/datum/reagent/consumable/organicprecursor/advbionanites",25m,100,300),
            ("/datum/reagent/consumable/organicprecursor/advbionanites",25m,200,600),
            ("/datum/reagent/consumable/organicprecursor/advbionanites",25m,300,900),
            ("/datum/reagent/consumable/eggyolk",30m,100,300),
            ("/datum/reagent/consumable/organicprecursor/bionanites",20m,100,300)})
        {
            var watch=System.Diagnostics.Stopwatch.StartNew();
            try{
                var fixture=live with{Value=live.Value with{BeakerCapacity=beakerCapacity,StorageCapacity=stockCapacity,Energy=3000,MaxEnergy=3000}};
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var plan=new SynthesisPlanner(catalog,fixture,allowThermal:true).Plan(id,amount,cancellationToken:deadline.Token);
                samples.Add(new{reagent=id,amount,beakerCapacity,stockCapacity,ok=true,elapsedMs=watch.ElapsedMilliseconds,expected=plan.Expected,
                    steps=plan.Steps.Length,temperature=plan.Steps.Max(s=>s.EstimatedTemperature),warnings=plan.Warnings});
            }catch(Exception ex)when(ex is PlanningException or OperationCanceledException){
                samples.Add(new{reagent=id,amount,beakerCapacity,stockCapacity,ok=false,elapsedMs=watch.ElapsedMilliseconds,error=ex.Message});
            }
        }
        var alternatives=catalog.Reactions.SelectMany(r=>r.Results.Keys.Select(k=>(k,r.Path)))
            .GroupBy(x=>x.k).Where(g=>g.Select(x=>x.Path).Distinct().Count()>1).Count();
        return new{catalog.Revision,baseReagents=chemicals.Length,alternateProducts=alternatives,samples};
    }
}
