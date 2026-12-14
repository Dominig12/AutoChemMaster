namespace AutoChemMaster.Chemistry;
public static class RecoveryTests
{
    private const string A="/datum/reagent/a",B="/datum/reagent/b",C="/datum/reagent/c",D="/datum/reagent/d";
    private static void Assert(bool condition,string label){if(!condition)throw new Exception("Recovery test: "+label);}
    private static LiveDispenser WithMixture(LiveDispenser live,Dictionary<string,decimal> beaker,Dictionary<string,decimal>? storage=null)
    {
        storage??=new();
        ChemicalQuantity[] Q(Dictionary<string,decimal> v)=>v.Select(x=>new ChemicalQuantity(x.Key,x.Key,x.Value,7)).ToArray();
        return live with{Revision=live.Revision+1,Value=live.Value with{Beaker=Q(beaker),Storage=Q(storage),
            BeakerVolume=beaker.Values.Sum(),StoredVolume=storage.Values.Sum(),BeakerPH=7}};
    }
    private static void Throws(Action action,string label)
    {
        try{action();}catch(PlanningException){return;}
        throw new Exception("Recovery test: expected rejection: "+label);
    }
    public static void Run(ChemistryCatalog original,LiveDispenser live,Reaction recipe)
    {
        var cat=original with{Reagents=[..original.Reagents,new Reagent(D,"Residue","residue",7,1,new())],Reactions=[recipe]};
        var initial=WithMixture(live,new(){[A]=2});
        Throws(()=>new SynthesisPlanner(cat,initial).Plan(C,6),"existing mixture needs explicit reuse");
        var plan=new SynthesisPlanner(cat,initial).Plan(C,6,resumeExisting:true);
        Assert(plan.Expected==6&&plan.Steps.All(s=>s.Action!="store"),"finish current mixture in place");
        Assert(plan.Steps.All(s=>s.Action!="dispense"||s.Parameters.GetProperty("reagent").GetString()!="alpha"),"do not redispense existing ingredient");
        var residue=WithMixture(live,new(){[D]=2});
        var parked=new SynthesisPlanner(cat,residue).Plan(C,6,resumeExisting:true);
        Assert(parked.Steps.Last().After.Storage.GetValueOrDefault(D)==2,"preserve unrelated residue");
        Assert(parked.Steps.All(s=>s.Action is "amount" or "store" or "unstore" or "dispense"),"no destructive operation");
        var noStore=residue with{Value=residue.Value with{CanStore=false}};
        Throws(()=>new SynthesisPlanner(cat,noStore).Plan(C,6,resumeExisting:true),"no storage and no feasible in-place route");
        var complete=WithMixture(live,new(){[C]=6});
        Assert(new SynthesisPlanner(cat,complete).Plan(C,6,resumeExisting:true).Steps.Length==0,"already completed result");
        var quality=new SynthesisPlanner(cat,complete).Plan(C,6,0.99m,resumeExisting:true);
        Assert(quality.Steps.Length>0&&quality.EstimatedPurity>=0.99m&&quality.Steps.Last().After.Storage.GetValueOrDefault(C)==6,"unknown old product preserved; fresh quality-constrained batch");
        var partial=WithMixture(live,new(){[C]=3});
        var combined=new SynthesisPlanner(cat,partial).Plan(C,6,resumeExisting:true);
        Assert(combined.Expected==6&&combined.Steps.Last().After.Storage.GetValueOrDefault(C)==0,"reuse completed target stock");
        var fermi=recipe with{Fields=new(recipe.Fields){["FermiChem"]="TRUE"},Numbers=new(recipe.Numbers){["FermiChem"]=1}};
        Throws(()=>new SynthesisPlanner(cat with{Reactions=[fermi]},complete).Plan(C,6,resumeExisting:true),"possible active Fermi");
        var freshPlan=new SynthesisPlanner(cat,live).Plan(C,6);
        SynthesisPlan Recover(LiveDispenser snapshot)=>new SynthesisPlanner(cat,snapshot).Plan(C,6,resumeExisting:true);
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        RunStatus? status=null;
        List<TraceEvent> trace=[];
        var client=new Fake(live);
        new SynthesisExecutor().RunAsync(client,freshPlan,s=>status=s,cts.Token,trace.Add,Recover).GetAwaiter().GetResult();
        Assert(status?.State=="complete"&&status.Replans==1,"verified recovery after divergence");
        Assert(trace.Any(x=>x.Phase=="replanned"&&x.ReplacementPlan!=null),"replacement plan trace");
        Assert(client.Actual.Value.Beaker!.Single().Id==C&&client.Actual.Value.BeakerVolume==6,"actual result");
        var beforeDispatch=new Fake(initial,skipDivergence:true);
        new SynthesisExecutor().RunAsync(beforeDispatch,freshPlan,s=>status=s,cts.Token,null,Recover).GetAwaiter().GetResult();
        Assert(status?.State=="complete"&&status.Replans==1&&beforeDispatch.Actual.Value.BeakerVolume==6,"replan before dispatch after observed inventory change");
        int recoverCalls=0;
        var unknown=new Fake(live,true);
        new SynthesisExecutor().RunAsync(unknown,freshPlan,s=>status=s,cts.Token,null,
            snap=>{recoverCalls++;return Recover(snap);}).GetAwaiter().GetResult();
        Assert(status?.State=="failed"&&recoverCalls==0&&unknown.DispatchCount==1,"ambiguous dispatch must not trigger recovery");
    }
    private sealed class Fake(LiveDispenser initial,bool ambiguous=false,bool skipDivergence=false):IDispenserClient
    {
        public LiveDispenser Actual{get;private set;}=initial;
        public int DispatchCount{get;private set;}
        private bool diverged=skipDivergence;
        public Task<LiveDispenser[]> ReadAsync(CancellationToken ct)=>Task.FromResult(new[]{Actual});
        public Task<ActionTarget[]> TargetsAsync(CancellationToken ct)=>Task.FromResult(new[]{new ActionTarget(Actual.Identity,Actual.Generation,
            "ChemDispenser","window",["amount","dispense","store","unstore"])});
        public Task<ActionReceipt> DispatchAsync(ActionTarget target,PlanStep step,CancellationToken ct)
        {
            DispatchCount++;
            var now=DateTimeOffset.UtcNow;
            if(ambiguous)return Task.FromResult(new ActionReceipt(Guid.NewGuid(),"unknown","response lost",now,now));
            var after=step.After;
            if(!diverged&&step.Action=="dispense")
            {
                diverged=true;
                Actual=WithMixture(Actual,new(){[A]=2},after.Storage);
                // Ensure this fixture always differs from the intended first dose.
                if(SynthesisPlanner.Matches(after,SynthesisPlanner.ReadInventory(Actual.Value)))
                    Actual=WithMixture(Actual,new(){[A]=1},after.Storage);
            }
            else Actual=WithMixture(Actual,after.Beaker,after.Storage);
            Actual=Actual with{Value=Actual.Value with{Amount=after.Dose,BeakerPH=step.EstimatedPH??7}};
            return Task.FromResult(new ActionReceipt(Guid.NewGuid(),"dispatched",null,now,now));
        }
    }
}
