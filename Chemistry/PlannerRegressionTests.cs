namespace AutoChemMaster.Chemistry;
public static class PlannerRegressionTests
{
    private static void Assert(bool condition,string label){if(!condition)throw new Exception("Planning regression: "+label);}
    private static Reaction Recipe(string name,Dictionary<string,decimal> inputs,Dictionary<string,decimal> results)
        =>new("/datum/chemical_reaction/"+name,name,"fixture",inputs,results,new(),new(),new(),false,[]);
    public static void Run(ChemistryCatalog cat,LiveDispenser live,Reaction original)
    {
        const string a="/datum/reagent/a",b="/datum/reagent/b",c="/datum/reagent/c",
            m="/datum/reagent/m",missing="/datum/reagent/missing",loop="/datum/reagent/loop";
        var reagent=new Reagent(m,"Intermediate","intermediate",7,1,new());
        var absent=new Reagent(missing,"Unavailable","unavailable",7,1,new());
        var good=Recipe("zz_available",new(){[a]=1,[b]=2},new(){[c]=3});
        var bad=Recipe("aa_unavailable",new(){[missing]=1},new(){[c]=3});
        var cycle=Recipe("ab_cycle",new(){[loop]=1},new(){[missing]=1});
        var reverseCycle=Recipe("ac_cycle",new(){[missing]=1},new(){[loop]=1});
        var unsupported=original with{Path="/datum/chemical_reaction/00_special",HasCode=true};
        // The valid alternative must survive a large collection of invalid
        // recipes, including an apparently cheap but cyclic source.
        var alternatives=Enumerable.Range(0,1000).Select(i=>bad with{Path=bad.Path+i}).Append(good).Append(cycle).Append(reverseCycle).Append(unsupported).ToArray();
        // Keep the synthetic special recipe from competing with the valid one.
        alternatives[^1]=unsupported with{Inputs=new(){[missing]=1}};
        var alternativeCat=cat with{Reagents=[..cat.Reagents,absent,new Reagent(loop,"Loop","loop",7,1,new())],Reactions=alternatives};
        var alternativePlan=new SynthesisPlanner(alternativeCat,live).Plan(c,6);
        Assert(alternativePlan.Expected==6,"available alternate route");
        Assert(alternativePlan.Steps.All(s=>!s.After.Beaker.ContainsKey(missing)),"never use unavailable source");

        // Four units of an intermediate require twelve units of feedstock;
        // the beaker holds only ten. The final synthesis must use two batches.
        var intermediate=Recipe("intermediate",new(){[a]=6},new(){[m]=2});
        var result=Recipe("final",new(){[m]=4,[b]=1},new(){[c]=5});
        var batchCat=cat with{Reagents=[..cat.Reagents,reagent],Reactions=[intermediate,result]};
        var small=live with{Value=live.Value with{BeakerCapacity=10,TransferAmounts=[1,5,10]}};
        var batchPlan=new SynthesisPlanner(batchCat,small).Plan(c,5);
        Assert(batchPlan.Expected==5,"intermediate batch route");
        Assert(batchPlan.Steps.Max(s=>s.After.Storage.GetValueOrDefault(m))>=4,"accumulated intermediate");
        Assert(batchPlan.Steps.All(s=>s.After.Beaker.Values.Sum()<=10),"beaker capacity respected");
        Assert(batchPlan.Steps.Last().After.Beaker.Count==1,"clean product");
        ExecutorTests.Run(small,batchPlan);

        // Intermediate preparation must not consume stock already reserved
        // for the parent without replenishing it.
        const string n="/datum/reagent/n";
        var nReagent=new Reagent(n,"Nested","nested",7,1,new());
        var shared=Recipe("shared",new(){[a]=1},new(){[m]=1});
        var nested=Recipe("nested",new(){[m]=1,[b]=1},new(){[n]=1});
        var combined=Recipe("combined",new(){[m]=2,[n]=1},new(){[c]=3});
        var stockCat=cat with{Reagents=[..cat.Reagents,reagent,nReagent],Reactions=[shared,nested,combined]};
        var stock=new SynthesisPlanner(stockCat,live).Plan(c,3);
        Assert(stock.Expected==3&&stock.Steps.Last().After.Beaker.Count==1,"shared prerequisite stock reservation");
        Assert(stock.Steps.Any(s=>s.After.Storage.GetValueOrDefault(m)>=2&&s.After.Storage.GetValueOrDefault(n)>=1),"simultaneous required intermediate stock");
        // Identical declarative reactions are not an ambiguity.
        var equivalent=good with{Path="/datum/chemical_reaction/equivalent"};
        var eqPlan=new SynthesisPlanner(cat with{Reactions=[good,equivalent]},live).Plan(c,6);
        Assert(eqPlan.Expected==6,"equivalent equal-priority recipes");
        // Regenerative hooks must not become self-recursive manufacturing routes.
        var regenerate=Recipe("regenerate",new(){[m]=1,[b]=1},new(){[m]=1});
        var stockOnly=cat with{Reagents=[..cat.Reagents,reagent],Reactions=[regenerate,shared]};
        var production=new SynthesisPlanner(stockOnly,live).Plan(m,2);
        Assert(production.Expected==2&&production.Steps.All(s=>s.Action!="dispense"||s.Parameters.GetProperty("reagent").GetString()!="beta"),"zero-net reaction excluded as source");
        // A fractionally scaled recipe can require a larger integer factor.
        var fractional=Recipe("fractional",new(){[a]=1.5m,[b]=0.5m},new(){[c]=2});
        var fractionalPlan=new SynthesisPlanner(cat with{Reactions=[fractional]},live).Plan(c,2);
        Assert(fractionalPlan.Expected==2,"larger integral stoichiometric factor with excess stored");
    }
}
