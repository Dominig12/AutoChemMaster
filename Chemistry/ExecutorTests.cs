namespace AutoChemMaster.Chemistry;
public static class ExecutorTests
{
    private sealed class Fake(LiveDispenser initial,bool diverge=false,bool ambiguous=false,bool rejectOnce=false,bool rejectAndChange=false):IDispenserClient
    {
        private LiveDispenser current=initial;
        public int DispatchCount{get;private set;}
        public Task<LiveDispenser[]> ReadAsync(CancellationToken ct)=>Task.FromResult(new[]{current});
        public Task<ActionTarget[]> TargetsAsync(CancellationToken ct)=>Task.FromResult(new[]{new ActionTarget(current.Identity,current.Generation,
            "ChemDispenser","window",["amount","dispense","store","unstore"])});
        public Task<ActionReceipt> DispatchAsync(ActionTarget target,PlanStep step,CancellationToken ct)
        {
            DispatchCount++;
            var now=DateTimeOffset.UtcNow;
            if(rejectOnce&&DispatchCount==1)
            {
                if(rejectAndChange)current=current with{Value=current.Value with{BeakerPH=6}};
                return Task.FromResult(new ActionReceipt(Guid.NewGuid(),"rejected","capture_changed",now,now));
            }
            if(ambiguous)return Task.FromResult(new ActionReceipt(Guid.NewGuid(),"unknown","response lost",now,now));
            var after=step.After;
            ChemicalQuantity[] Quantities(Dictionary<string,decimal> contents)=>contents.Select(x=>new ChemicalQuantity(x.Key,x.Key,x.Value,7)).ToArray();
            var b=diverge?new Dictionary<string,decimal>{{"/datum/reagent/unexpected",1}}:after.Beaker;
            current=current with{Revision=current.Revision+1,Value=current.Value with{Amount=after.Dose,
                Beaker=Quantities(b),Storage=Quantities(after.Storage),BeakerVolume=b.Values.Sum(),StoredVolume=after.Storage.Values.Sum()}};
            return Task.FromResult(new ActionReceipt(Guid.NewGuid(),"dispatched",null,now,now));
        }
    }
    public static void Run(LiveDispenser live,SynthesisPlan plan)
    {
        var executor=new SynthesisExecutor();
        RunStatus? status=null;
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ok=new Fake(live);
        List<TraceEvent> trace=[];
        executor.RunAsync(ok,plan,s=>status=s,cts.Token,trace.Add).GetAwaiter().GetResult();
        if(status?.State!="complete"||ok.DispatchCount!=plan.Steps.Length)throw new Exception("Verified execution failed");
        if(trace.Count(x=>x.Phase=="verified")!=plan.Steps.Length||trace.Last().Phase!="complete")throw new Exception("Missing verification trace");
        trace.Clear();
        var bad=new Fake(live,true);
        executor.RunAsync(bad,plan,s=>status=s,cts.Token,trace.Add).GetAwaiter().GetResult();
        if(status?.State!="failed"||bad.DispatchCount!=1)throw new Exception("Divergence must stop execution");
        if(!trace.Any(x=>x.Phase=="diverged"&&x.Observed!=null&&x.Expected!=null))throw new Exception("Missing divergence trace");
        var unknown=new Fake(live,ambiguous:true);
        executor.RunAsync(unknown,plan,s=>status=s,cts.Token).GetAwaiter().GetResult();
        if(status?.State!="failed"||unknown.DispatchCount!=1)throw new Exception("Ambiguous command must not be replayed");
        var retry=new Fake(live,rejectOnce:true);
        trace.Clear();
        executor.RunAsync(retry,plan,s=>status=s,cts.Token,trace.Add).GetAwaiter().GetResult();
        if(status?.State!="complete"||retry.DispatchCount!=plan.Steps.Length+1||!trace.Any(x=>x.Phase=="retry-before-dispatch"))
            throw new Exception("Transient rejection must recover after unchanged snapshot");
        var changed=new Fake(live,rejectOnce:true,rejectAndChange:true);
        executor.RunAsync(changed,plan,s=>status=s,cts.Token).GetAwaiter().GetResult();
        if(status?.State!="failed"||changed.DispatchCount!=1)throw new Exception("Changed pH must prevent retry");
    }
}
