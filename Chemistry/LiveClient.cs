using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AutoChemMaster.Chemistry;
public sealed record ConnectionSettings(string Origin,string ReadKey,string ActionKey,string? BuildPath=null)
{
    public bool CanAct => !string.IsNullOrEmpty(ActionKey);
    public override string ToString() => "InterceptorTGUI";
}
public interface IDispenserClient
{
    Task<LiveDispenser[]> ReadAsync(CancellationToken ct);
    Task<ActionTarget[]> TargetsAsync(CancellationToken ct);
    Task<ActionReceipt> DispatchAsync(ActionTarget target,PlanStep step,CancellationToken ct);
}
public sealed class LiveClient:IDispenserClient,IDisposable
{
    private readonly HttpClient http;
    private readonly ConnectionSettings settings;
    public static void Validate(ConnectionSettings s)
    {
        if(!Uri.TryCreate(s.Origin,UriKind.Absolute,out var uri)||!uri.IsLoopback||
            uri.Scheme is not ("http" or "https")||uri.AbsolutePath!="/"||uri.UserInfo.Length!=0||
            uri.Query.Length!=0||uri.Fragment.Length!=0)throw new PlanningException("Укажите локальный адрес Интерцептора без пути и параметров.");
        static bool ValidKey(string key)=>key is { Length: >=32 and <=4096 } && key.All(c=>c is >= '!' and <= '~');
        if(!ValidKey(s.ReadKey)||s.ActionKey is null||s.CanAct&&(!ValidKey(s.ActionKey)||s.ReadKey==s.ActionKey))
            throw new PlanningException("Ключ чтения обязателен. Укажите разные ключи от 32 символов или оставьте ключ действий пустым.");
    }
    public LiveClient(ConnectionSettings settings)
    {
        Validate(settings);this.settings=settings;
        http=new(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false}){BaseAddress=new(settings.Origin),Timeout=TimeSpan.FromSeconds(5)};
    }
    private async Task<T> Request<T>(HttpMethod method,string path,string key,object? body,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(method,path);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
        if(body!=null)request.Content=JsonContent.Create(body);
        using var response=await http.SendAsync(request,ct);
        if(response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            throw new PlanningException(key==settings.ReadKey?"Интерцептор отклонил ключ чтения.":"Интерцептор отклонил ключ действий.");
        if(response.StatusCode==System.Net.HttpStatusCode.NotFound&&path=="/api/v1/actions/targets")
            throw new PlanningException("Канал действий отключён в Интерцепторе. Можно подключиться только для чтения.");
        if(response.StatusCode!=System.Net.HttpStatusCode.Conflict||typeof(T)!=typeof(ActionReceipt))response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken:ct)??throw new InvalidDataException("Missing response");
    }
    public Task<LiveDispenser[]> ReadAsync(CancellationToken ct)=>Request<LiveDispenser[]>(HttpMethod.Get,"/api/v1/datasets/chemistry/dispenser",settings.ReadKey,null,ct);
    public Task<ActionTarget[]> TargetsAsync(CancellationToken ct)=>settings.CanAct?
        Request<ActionTarget[]>(HttpMethod.Get,"/api/v1/actions/targets",settings.ActionKey,null,ct):Task.FromResult(Array.Empty<ActionTarget>());
    public async Task<ActionReceipt> DispatchAsync(ActionTarget target,PlanStep step,CancellationToken ct)
    {
        if(!settings.CanAct)throw new PlanningException("Подключение доступно только для чтения.");
        var id=Guid.NewGuid();
        var result=await Request<ActionReceipt>(HttpMethod.Post,"/api/v1/actions",settings.ActionKey,
            new{id,target.Identity,target.Generation,step.Action,step.Parameters},ct);
        if(result.Id!=id)throw new InvalidDataException("Receipt mismatch");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        while(result.State is "queued" or "delivered")
        {
            await Task.Delay(100,deadline.Token);
            result=await Request<ActionReceipt>(HttpMethod.Get,"/api/v1/actions/"+id.ToString("D"),settings.ActionKey,null,deadline.Token);
            if(result.Id!=id)throw new InvalidDataException("Receipt mismatch");
        }
        return result;
    }
    public void Dispose()=>http.Dispose();
}
public sealed record RunStatus(string State,int Completed,int Total,string Message,PlanStep? Current=null,int Replans=0);
public sealed record TraceEvent(DateTimeOffset At,string Phase,int Step,PlanStep? Expected=null,Inventory? Observed=null,long? Revision=null,decimal? ObservedPH=null,decimal? Energy=null,string? Detail=null,SynthesisPlan? ReplacementPlan=null);
public sealed class SynthesisExecutor
{
    private sealed class RecoveryNeeded(string message,long revision):Exception(message){public long Revision=>revision;}
    private const int MaxReplans=3;
    public static bool PHModelMatches(decimal? expected,decimal? observed)=>expected is decimal e&&observed is decimal o&&Math.Abs(e-o)<=0.05m;
    public async Task RunAsync(IDispenserClient client,SynthesisPlan plan,Action<RunStatus> report,CancellationToken ct,Action<TraceEvent>? trace=null,Func<LiveDispenser,SynthesisPlan>? recover=null)
    {
        int completed=0,replans=0,total=plan.Steps.Length;
        bool allowRecovery=recover!=null&&!plan.Steps.Any(s=>s.Fermi!=null);
        void Report(RunStatus s)=>report(s with{Replans=replans});
        void NeedRecovery(string reason,long revision){if(allowRecovery)throw new RecoveryNeeded(reason,revision);throw new PlanningException(reason);}
        var original=plan;
        void Trace(string phase,PlanStep? step=null,LiveDispenser? snapshot=null,string? detail=null)
        {
            trace?.Invoke(new(DateTimeOffset.UtcNow,phase,completed,step,
                snapshot is null?null:SynthesisPlanner.ReadInventory(snapshot.Value),snapshot?.Revision,
                snapshot?.Value.BeakerPH,snapshot?.Value.Energy,detail));
        }
        try{
            Report(new("running",0,total,"Checking dispenser"));
            while(true)
            {
            try{
            var live=await Snapshot();
            Trace("initial",snapshot:live);
            if(!SynthesisPlanner.Matches(plan.Initial,SynthesisPlanner.ReadInventory(live.Value))||
                plan.InitialPH is decimal initialPH&&!PHModelMatches(initialPH,live.Value.BeakerPH))
                NeedRecovery("Dispenser changed since planning.",live.Revision);
            decimal? verifiedPH=null;
            foreach(var step in plan.Steps)
            {
                ct.ThrowIfCancellationRequested();
                live=await Snapshot();
                Trace("before",step,live);
                if(verifiedPH!=null&&!PHModelMatches(verifiedPH,live.Value.BeakerPH))
                    NeedRecovery("Observed pH changed after the previous verified action.",live.Revision);
                if(!SynthesisPlanner.Matches(step.Before,SynthesisPlanner.ReadInventory(live.Value)))
                    NeedRecovery("Unexpected inventory before action.",live.Revision);
                var targets=await client.TargetsAsync(ct);
                var target=targets.SingleOrDefault(x=>x.Identity==plan.Identity&&x.Generation==plan.Generation&&x.InterfaceName=="ChemDispenser")
                    ??throw new PlanningException("Interactive dispenser closed or replaced.");
                if(!target.Actions.Contains(step.Action))throw new PlanningException("Unsupported action.");
                Report(new("running",completed,total,step.Description,step));
                ActionReceipt receipt;
                for(int attempt=0;;attempt++)
                {
                    Trace("dispatch",step,detail:$"Attempt {attempt+1}");
                    receipt=await client.DispatchAsync(target,step,ct);
                    Trace("receipt",step,detail:receipt.State+": "+receipt.Detail);
                    if(receipt.State=="dispatched")break;
                    // Retry only explicit pre-dispatch rejections; a lost,
                    // unknown or dispatched command is never repeated.
                    bool transient=receipt.State=="rejected"&&receipt.Detail is
                        ("capture_changed" or "control_unavailable" or "Local UI rejected before dispatch." or
                         "No current interactive listener for this window generation." or "Command mailbox busy.");
                    if(!transient||attempt>=2)
                        throw new PlanningException($"Step {completed+1} ({step.Description}) rejected: {receipt.State}; {receipt.Detail ?? "No reason supplied by Interceptor."}");
                    await Task.Delay(250*(attempt+1),ct);
                    var fresh=await Snapshot();
                    if(!SynthesisPlanner.Matches(step.Before,SynthesisPlanner.ReadInventory(fresh.Value))||
                        live.Value.BeakerPH!=fresh.Value.BeakerPH)
                        NeedRecovery("State changed after explicitly rejected action; replan without replay.",fresh.Revision);
                    live=fresh;
                    target=(await client.TargetsAsync(ct)).SingleOrDefault(x=>x.Identity==plan.Identity&&x.Generation==plan.Generation&&x.InterfaceName=="ChemDispenser")
                        ??throw new PlanningException("Interactive dispenser closed after rejection.");
                    if(!target.Actions.Contains(step.Action))throw new PlanningException("Action became unavailable.");
                    Trace("retry-before-dispatch",step,fresh,receipt.Detail);
                }
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(step.Fermi is null?8:Math.Clamp(step.Fermi.Ticks*3+15,20,735)));
                var fermi=step.Fermi;
                int frameIndex=-1;
                long lastRevision=-1;
                long finalSince=0;
                try{
                    while(true)
                    {
                        var next=await Snapshot(deadline.Token);
                        var actual=SynthesisPlanner.ReadInventory(next.Value);
                        if(fermi is null)
                        {
                            if(next.Revision>live.Revision&&SynthesisPlanner.Matches(step.After,actual)&&
                                (!step.RequiresPHVerification||PHModelMatches(step.EstimatedPH,next.Value.BeakerPH)))
                            {Trace("verified",step,next);break;}
                            if(next.Revision>live.Revision&&!SynthesisPlanner.Matches(step.Before,actual)&&!SynthesisPlanner.Matches(step.After,actual))
                            {Trace("diverged",step,next);NeedRecovery("Observed composition diverged after dispatched action.",next.Revision);}
                            if(next.Revision>live.Revision&&step.RequiresPHVerification&&SynthesisPlanner.Matches(step.After,actual)&&
                                !PHModelMatches(step.EstimatedPH,next.Value.BeakerPH)&&
                                (!SynthesisPlanner.Matches(step.Before,actual)||next.Value.BeakerPH!=live.Value.BeakerPH))
                            {Trace("diverged",step,next,"Observed pH mismatch");NeedRecovery("Observed pH diverged after dispatched action.",next.Revision);}
                        }
                        else if(next.Revision>live.Revision)
                        {
                            var match=FermiObservation.Match(step,actual,next.Value.BeakerPH,frameIndex);
                            if(match<0)
                            {
                                if(frameIndex>=0||!SynthesisPlanner.Matches(step.Before,actual))
                                {Trace("diverged",step,next,"Fermi frame mismatch");throw new PlanningException("Unexpected Fermi composition or pH; no further command sent.");}
                                finalSince=0;
                            }
                            else
                            {
                                frameIndex=Math.Max(frameIndex,match);
                                if(next.Revision!=lastRevision)
                                {
                                    Trace("fermi-progress",step,next,$"Predicted tick {frameIndex}/{fermi.Ticks}");
                                    Report(new("running",completed,total,$"Fermi: observed frame {frameIndex}/{fermi.Ticks}; waiting for completion",step));
                                    lastRevision=next.Revision;
                                }
                                if(frameIndex==fermi.Ticks&&SynthesisPlanner.Matches(step.After,actual))
                                {
                                    if(finalSince==0)finalSince=System.Diagnostics.Stopwatch.GetTimestamp();
                                    if(System.Diagnostics.Stopwatch.GetElapsedTime(finalSince)>=TimeSpan.FromSeconds(3))
                                    {Trace("verified",step,next,"Final Fermi composition and pH stable; active flag not exposed.");break;}
                                }
                                else finalSince=0;
                            }
                        }
                        await Task.Delay(fermi is null?100:250,deadline.Token);
                    }
                }catch(OperationCanceledException)when(!ct.IsCancellationRequested)
                {throw new PlanningException("No matching game state after action. Inspect dispenser; action will not be replayed.");}
                verifiedPH=step.RequiresPHVerification?step.EstimatedPH:null;
                completed++;
            }
            Trace("complete");
            Report(new("complete",completed,total,$"Verified {plan.Expected} u of {plan.Reagent}"));
            return;
            }catch(RecoveryNeeded e){
                if(replans>=MaxReplans)throw new PlanningException("Recovery limit reached; current reagents retained. "+e.Message);
                Report(new("replanning",completed,total,e.Message+" Reconstructing from observed inventory."));
                var stable=await StableSnapshot(e.Revision);
                Trace("replan-observed",snapshot:stable,detail:e.Message);
                ct.ThrowIfCancellationRequested();
                var replacement=recover!(stable);
                ct.ThrowIfCancellationRequested();
                if(replacement.Identity!=original.Identity||replacement.Generation!=original.Generation||
                   replacement.CatalogRevision!=original.CatalogRevision||replacement.Reagent!=original.Reagent||
                   replacement.Requested!=original.Requested||replacement.MinimumPurity!=original.MinimumPurity||
                   replacement.OptimizePurity!=original.OptimizePurity||
                   !SynthesisPlanner.Matches(replacement.Initial,SynthesisPlanner.ReadInventory(stable.Value))||
                   replacement.InitialPH is decimal expectedPH&&!PHModelMatches(expectedPH,stable.Value.BeakerPH))
                    throw new PlanningException("Replacement plan does not match the original synthesis goal or observed inventory.");
                replans++;plan=replacement;total=completed+plan.Steps.Length;
                if(plan.Steps.Any(s=>s.Fermi!=null))allowRecovery=false;
                trace?.Invoke(new(DateTimeOffset.UtcNow,"replanned",completed,Observed:replacement.Initial,Revision:stable.Revision,ObservedPH:stable.Value.BeakerPH,Detail:e.Message,ReplacementPlan:replacement));
                Report(new("running",completed,total,$"Recovery {replans}: {plan.Steps.Length} remaining operations"));
            }
            }
        }catch(OperationCanceledException)when(ct.IsCancellationRequested){Trace("stopped");Report(new("stopped",completed,total,"Stopped. Last dispatched action may still have reached the game."));}
        catch(Exception ex){Trace("failed",detail:ex.Message);Report(new("failed",completed,total,ex.Message));}
        async Task<LiveDispenser> StableSnapshot(long minRevision)
        {
            var previous=await Snapshot();
            if(previous.Revision<minRevision)throw new PlanningException("Recovery snapshot is older than the observed divergence.");
            var settled=System.Diagnostics.Stopwatch.GetTimestamp();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try{
                while(true)
                {
                    await Task.Delay(250,timeout.Token);
                    var next=await Snapshot(timeout.Token);
                    if(next.Revision<previous.Revision)throw new PlanningException("Snapshot revision regressed during recovery.");
                    if(!SynthesisPlanner.Matches(SynthesisPlanner.ReadInventory(previous.Value),SynthesisPlanner.ReadInventory(next.Value))||
                        previous.Value.BeakerPH!=next.Value.BeakerPH||previous.Value.BeakerCapacity!=next.Value.BeakerCapacity||
                        previous.Value.StorageCapacity!=next.Value.StorageCapacity)
                        settled=System.Diagnostics.Stopwatch.GetTimestamp();
                    previous=next;
                    if(System.Diagnostics.Stopwatch.GetElapsedTime(settled)>=TimeSpan.FromSeconds(1.5))
                    {
                        if(!(await client.TargetsAsync(timeout.Token)).Any(t=>t.Identity==original.Identity&&t.Generation==original.Generation&&t.InterfaceName=="ChemDispenser"))
                            throw new PlanningException("No interactive dispenser available for recovery.");
                        return next;
                    }
                }
            }catch(OperationCanceledException)when(!ct.IsCancellationRequested)
            {throw new PlanningException("Dispenser did not stabilize; recovery stopped without further actions.");}
        }
        async Task<LiveDispenser> Snapshot(CancellationToken token=default)
        {
            var values=await client.ReadAsync(token==default?ct:token);
            return values.SingleOrDefault(x=>x.Identity==plan.Identity&&x.Generation==plan.Generation&&x.SchemaVersion==1)
                ??throw new PlanningException("Selected dispenser disconnected or changed generation.");
        }
    }
}
