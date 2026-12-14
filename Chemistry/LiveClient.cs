using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AutoChemMaster.Chemistry;
public sealed record ConnectionSettings(string Origin,string ReadKey,string ActionKey,string? BuildPath=null);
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
            uri.Query.Length!=0||uri.Fragment.Length!=0)throw new PlanningException("Use a local Interceptor origin.");
        if(string.IsNullOrWhiteSpace(s.ReadKey)||string.IsNullOrWhiteSpace(s.ActionKey)||s.ReadKey==s.ActionKey)
            throw new PlanningException("Separate read and action keys are required.");
    }
    public LiveClient(ConnectionSettings settings)
    {
        Validate(settings);this.settings=settings;
        http=new(new HttpClientHandler{AllowAutoRedirect=false}){BaseAddress=new(settings.Origin),Timeout=TimeSpan.FromSeconds(5)};
    }
    private async Task<T> Request<T>(HttpMethod method,string path,string key,object? body,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(method,path);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
        if(body!=null)request.Content=JsonContent.Create(body);
        using var response=await http.SendAsync(request,ct);
        if(response.StatusCode!=System.Net.HttpStatusCode.Conflict||typeof(T)!=typeof(ActionReceipt))response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken:ct)??throw new InvalidDataException("Missing response");
    }
    public Task<LiveDispenser[]> ReadAsync(CancellationToken ct)=>Request<LiveDispenser[]>(HttpMethod.Get,"/api/v1/datasets/chemistry/dispenser",settings.ReadKey,null,ct);
    public Task<ActionTarget[]> TargetsAsync(CancellationToken ct)=>Request<ActionTarget[]>(HttpMethod.Get,"/api/v1/actions/targets",settings.ActionKey,null,ct);
    public async Task<ActionReceipt> DispatchAsync(ActionTarget target,PlanStep step,CancellationToken ct)
    {
        var id=Guid.NewGuid();
        var result=await Request<ActionReceipt>(HttpMethod.Post,"/api/v1/actions",settings.ActionKey,
            new{id,target.Identity,target.Generation,step.Action,step.Parameters},ct);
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
public sealed record RunStatus(string State,int Completed,int Total,string Message,PlanStep? Current=null);
public sealed class SynthesisExecutor
{
    public async Task RunAsync(IDispenserClient client,SynthesisPlan plan,Action<RunStatus> report,CancellationToken ct)
    {
        int completed=0;
        try{
            report(new("running",0,plan.Steps.Length,"Checking dispenser"));
            var live=await Snapshot();
            if(!SynthesisPlanner.Matches(plan.Initial,SynthesisPlanner.ReadInventory(live.Value)))
                throw new PlanningException("Dispenser changed since planning.");
            foreach(var step in plan.Steps)
            {
                ct.ThrowIfCancellationRequested();
                live=await Snapshot();
                if(!SynthesisPlanner.Matches(step.Before,SynthesisPlanner.ReadInventory(live.Value)))
                    throw new PlanningException("Unexpected inventory before action.");
                var targets=await client.TargetsAsync(ct);
                var target=targets.SingleOrDefault(x=>x.Identity==plan.Identity&&x.Generation==plan.Generation&&x.InterfaceName=="ChemDispenser")
                    ??throw new PlanningException("Interactive dispenser closed or replaced.");
                if(!target.Actions.Contains(step.Action))throw new PlanningException("Unsupported action.");
                report(new("running",completed,plan.Steps.Length,step.Description,step));
                var receipt=await client.DispatchAsync(target,step,ct);
                if(receipt.State!="dispatched")throw new PlanningException("Action "+receipt.State+": "+receipt.Detail);
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                try{
                    while(true)
                    {
                        var next=await Snapshot(deadline.Token);
                        var actual=SynthesisPlanner.ReadInventory(next.Value);
                        if(next.Revision>live.Revision&&SynthesisPlanner.Matches(step.After,actual))break;
                        if(!SynthesisPlanner.Matches(step.Before,actual)&&!SynthesisPlanner.Matches(step.After,actual))
                            throw new PlanningException("Observed composition diverged; synthesis stopped.");
                        await Task.Delay(100,deadline.Token);
                    }
                }catch(OperationCanceledException)when(!ct.IsCancellationRequested)
                {throw new PlanningException("No matching game state after action. Inspect dispenser; action will not be replayed.");}
                completed++;
            }
            report(new("complete",completed,plan.Steps.Length,$"Verified {plan.Expected} u of {plan.Reagent}"));
        }catch(OperationCanceledException){report(new("stopped",completed,plan.Steps.Length,"Stopped. Last dispatched action may still have reached the game."));}
        catch(Exception ex){report(new("failed",completed,plan.Steps.Length,ex.Message));}
        async Task<LiveDispenser> Snapshot(CancellationToken token=default)
        {
            var values=await client.ReadAsync(token==default?ct:token);
            return values.SingleOrDefault(x=>x.Identity==plan.Identity&&x.Generation==plan.Generation&&x.SchemaVersion==1)
                ??throw new PlanningException("Selected dispenser disconnected or changed generation.");
        }
    }
}
