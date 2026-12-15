namespace AutoChemMaster.Chemistry;
public static class FermiTests
{
    private static void Assert(bool condition,string label){if(!condition)throw new Exception("Fermi test: "+label);}
    public static void Run(ChemistryCatalog cat,LiveDispenser live,Reaction recipe)
    {
        var numbers=new Dictionary<string,decimal>(recipe.Numbers){
            ["FermiChem"]=1,["OptimalTempMin"]=200,["OptimalTempMax"]=300,["ExplodeTemp"]=600,
            ["OptimalpHMin"]=6,["OptimalpHMax"]=8,["ReactpHLim"]=2,["CurveSharpT"]=1,["CurveSharppH"]=1,
            ["ThermicConstant"]=0,["HIonRelease"]=0,["RateUpLim"]=3,["PurityMin"]=0.2m};
        var fermi=recipe with{Fields=new(recipe.Fields){["FermiChem"]="TRUE"},Numbers=numbers};
        var fc=cat with{Reactions=[fermi]};
        live=live with{Value=live.Value with{TransferAmounts=[1,2,4,5,10]}};
        var plan=new SynthesisPlanner(fc,live,allowFermi:true).Plan("/datum/reagent/c",6);
        var qualityPlan=new SynthesisPlanner(fc,live,allowFermi:true).Plan("/datum/reagent/c",6,1,true);
        Assert(qualityPlan.EstimatedPurity==1&&qualityPlan.MinimumPurity==1&&qualityPlan.OptimizePurity,"purity contract");
        var lowPH=cat with{Reagents=cat.Reagents.Select(r=>r.Path=="/datum/reagent/a"||r.Path=="/datum/reagent/b"?r with{PH=5}:r).ToArray(),Reactions=[fermi]};
        var acidicLive=live with{Value=live.Value with{Chemicals=live.Value.Chemicals!.Select(c=>c with{PH=5}).ToArray()}};
        try{new SynthesisPlanner(lowPH,acidicLive,allowFermi:true).Plan("/datum/reagent/c",6,0.99m);throw new Exception("Low purity accepted");}catch(PlanningException){}
        var baseId="/datum/reagent/lye";
        var adjustable=lowPH with{Reagents=[..lowPH.Reagents,new Reagent(baseId,"Lye","lye",14,1,new())]};
        var adjustmentLive=live with{Value=live.Value with{Chemicals=[..acidicLive.Value.Chemicals!,new("lye","Lye",14,null)]}};
        var adjusted=new SynthesisPlanner(adjustable,adjustmentLive,allowFermi:true,allowPHAdjustment:true).Plan("/datum/reagent/c",6,0.99m);
        Assert(adjusted.EstimatedPurity>=0.99m&&adjusted.Steps.Any(x=>x.Action=="dispense"&&x.Parameters.GetProperty("reagent").GetString()=="lye"),"pH adjustment to purity target");
        Assert(PHModel.ApplyBuffer(6,10,2,new(0,1.5m))==4.2m,"buffer hook pH formula");
        Assert(!PHModel.Consumes(3,new(4,0.25m))&&PHModel.ApplyBuffer(3,10,1,new(4,0.25m))==3,"weak acid buffer no-effect branch");
        Assert(SynthesisExecutor.PHModelMatches(7,7.01m)&&!SynthesisExecutor.PHModelMatches(7,7.2m)&&!SynthesisExecutor.PHModelMatches(7,null),"observed pH verification");
        var bufferId="/datum/reagent/fermi/basic_buffer";
        var buffered=lowPH with{Reagents=[..lowPH.Reagents,new Reagent(bufferId,"Basic buffer","basicbuffer",14,1,new(){["strength"]="1.5"})]};
        var bufferLive=live with{Value=live.Value with{Chemicals=[..acidicLive.Value.Chemicals!,new("basicbuffer","Basic buffer",14,null)]}};
        var bufferPlan=new SynthesisPlanner(buffered,bufferLive,allowFermi:true,allowPHAdjustment:true).Plan("/datum/reagent/c",6,0.99m);
        var bufferStep=bufferPlan.Steps.Single(s=>s.Action=="dispense"&&s.Parameters.GetProperty("reagent").GetString()=="basicbuffer");
        Assert(bufferStep.RequiresPHVerification&&!bufferStep.After.Beaker.ContainsKey(bufferId),"consumed buffer and pH-only observation");
        Assert(bufferPlan.EstimatedPurity>=0.99m,"buffer-adjusted purity");
        var step=plan.Steps.Single(s=>s.Fermi!=null);
        var progress=step.Fermi!;
        Assert(progress.Ticks==2&&progress.EstimatedPurity==1&&plan.Expected==6,"two-tick batch");
        var shifted=FermiBatch.Simulate(fermi with{Numbers=new(numbers){["HIonRelease"]=0.1m}},
            new(){{"/datum/reagent/a",2},{"/datum/reagent/b",4}},
            new(){{"/datum/reagent/a",1},{"/datum/reagent/b",1}},300,7,100,_=>5);
        Assert(shifted.Frames[1].PH==6.3m&&shifted.Frames[2].PH==5.95m,"product pH is mixed before ion release");
        var fractional=FermiModel.Tick(FermiModel.Parameters(fermi) with{RateLimit=1.0006m},300,7,1,1,2,0,2);
        Assert(fractional.ProductAmount==1.001m&&fractional.ReactantMultiplier==0.5m,"independent rounding of raw tick amounts");
        var mid=progress.Frames[1];
        var observed=new Inventory(step.After.Dose,mid.Contents,step.After.Storage);
        Assert(FermiObservation.Match(step,observed,mid.PH,-1)==1,"intermediate frame");
        Assert(FermiObservation.Match(step,observed,mid.PH,2)==-1,"reject regression");
        Assert(FermiObservation.Match(step,observed,14,0)==-1,"reject unexpected pH");
        Assert(FermiObservation.Match(step,step.After,progress.Frames[^1].PH,1)==2,"final frame");
        try{new SynthesisPlanner(fc,live).Plan("/datum/reagent/c",6);throw new Exception("Fermi enabled without opt-in");}catch(PlanningException){}
        var impure=new Dictionary<string,decimal>{{"/datum/reagent/a",0.01m},{"/datum/reagent/b",0.01m}};
        var contents=new Dictionary<string,decimal>{{"/datum/reagent/a",2},{"/datum/reagent/b",4}};
        try{FermiBatch.Simulate(fermi,contents,impure,300,7,100,_=>7);throw new Exception("Impure route accepted");}catch(PlanningException){}
        // Test an actual executor transition with intermediate snapshots followed by a stable final snapshot.
        var fake=new FermiFake(live,plan);
        RunStatus? status=null;
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var trace=new List<TraceEvent>();
        new SynthesisExecutor().RunAsync(fake,plan,x=>status=x,cts.Token,trace.Add).GetAwaiter().GetResult();
        Assert(status?.State=="complete"&&fake.DispatchCount==plan.Steps.Length,"verified live-style Fermi progression");
        Assert(trace.Any(x=>x.Phase=="fermi-progress"),"progress trace");
        // A Fermi reaction requiring heat must be planned with the last input
        // withheld; heating the completed mixture would trigger too early.
        var heated=fermi with{Numbers=new(numbers){["OptimalTempMin"]=310,["OptimalTempMax"]=320}};
        var heatHook=new Reaction("/datum/chemical_reaction/pyrosium_oxygen","heat","fixture",
            new(){[ThermalModel.Pyrosium]=1,[ThermalModel.Oxygen]=1},new(){[ThermalModel.Pyrosium]=1},
            new(),new(),new(),true,[]);
        var heatedCat=cat with{Reagents=[..cat.Reagents,
            new Reagent(ThermalModel.Pyrosium,"Pyrosium","pyrosium",7,1,new()),
            new Reagent(ThermalModel.Oxygen,"Oxygen","oxygen",7,1,new())],Reactions=[heated,heatHook]};
        var heatedLive=live with{Value=live.Value with{Chemicals=[..live.Value.Chemicals!,
            new("pyrosium","Pyrosium",7,null),new("oxygen","Oxygen",7,null)]}};
        var heatedPlan=new SynthesisPlanner(heatedCat,heatedLive,true,true).Plan("/datum/reagent/c",6);
        var triggerIndex=Array.FindIndex(heatedPlan.Steps,s=>s.Fermi!=null);
        Assert(triggerIndex>0&&heatedPlan.Steps.Take(triggerIndex).Any(s=>s.Action=="dispense"&&s.Parameters.GetProperty("reagent").GetString()=="oxygen"),"preheat before Fermi starts");
        Assert(heatedPlan.Steps[triggerIndex].Fermi!.Frames[0].Temperature>=310,"trigger temperature");
    }
    private sealed class FermiFake(LiveDispenser initial,SynthesisPlan plan):IDispenserClient
    {
        private LiveDispenser current=initial;
        private Queue<FermiFrame> frames=new();
        public int DispatchCount{get;private set;}
        private void Update(Inventory state,decimal? ph)
        {
            ChemicalQuantity[] Q(Dictionary<string,decimal> v)=>v.Select(x=>new ChemicalQuantity(x.Key,x.Key,x.Value,7)).ToArray();
            current=current with{Revision=current.Revision+1,Value=current.Value with{
                Amount=state.Dose,Beaker=Q(state.Beaker),Storage=Q(state.Storage),BeakerVolume=state.Beaker.Values.Sum(),StoredVolume=state.Storage.Values.Sum(),BeakerPH=ph}};
        }
        public Task<LiveDispenser[]> ReadAsync(CancellationToken ct)
        {
            if(frames.TryDequeue(out var frame))
            {
                var step=plan.Steps[DispatchCount-1];
                Update(new(step.After.Dose,frame.Contents,step.After.Storage),frame.PH);
            }
            return Task.FromResult(new[]{current});
        }
        public Task<ActionTarget[]> TargetsAsync(CancellationToken ct)=>Task.FromResult(new[]{new ActionTarget(current.Identity,current.Generation,
            "ChemDispenser","window",["amount","dispense","store","unstore"])});
        public Task<ActionReceipt> DispatchAsync(ActionTarget target,PlanStep step,CancellationToken ct)
        {
            DispatchCount++;
            if(step.Fermi is {} f)frames=new(f.Frames);
            else Update(step.After,step.EstimatedPH);
            var now=DateTimeOffset.UtcNow;
            return Task.FromResult(new ActionReceipt(Guid.NewGuid(),"dispatched",null,now,now));
        }
    }
}
