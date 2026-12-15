using System.Text.Json;

namespace AutoChemMaster.Chemistry;
public sealed class AppState(string dataDirectory)
{
    private readonly object gate=new();
    private ChemistryCatalog? catalog;
    private ConnectionSettings? connection;
    private RunStatus status=new("idle",0,0,"Ready");
    private CancellationTokenSource? active;
    private string? lastTrace;
    private SynthesisPlan? currentPlan;
    public SynthesisPlan? CurrentPlan {get{lock(gate)return currentPlan;}}
    public string? LastTrace {get{lock(gate)return lastTrace;}}
    public string CatalogPath=>Path.Combine(dataDirectory,"catalog.json");
    public string SettingsPath=>Path.Combine(dataDirectory,"connection.json");
    public string BuildPathFile=>Path.Combine(dataDirectory,"build-path.json");
    public string? BuildPath {get{lock(gate)return File.Exists(BuildPathFile)?JsonSerializer.Deserialize<string>(File.ReadAllText(BuildPathFile)):Connection?.BuildPath;}}
    public ConnectionSettings? Connection
    {
        get{lock(gate){
            if(IsManaged) return connection??=LoadManagedConnection();
            return connection??=File.Exists(SettingsPath)?JsonSerializer.Deserialize<ConnectionSettings>(File.ReadAllText(SettingsPath),ChemistryCatalog.Json):null;
        }}
    }
    public ChemistryCatalog Catalog
    {
        get{lock(gate)return catalog??=ChemistryCatalog.Load(CatalogPath);}
    }
    public RunStatus Status{get{lock(gate)return status;}}
    public void SaveConnection(ConnectionSettings s)
    {
        LiveClient.Validate(s);
        lock(gate){EnsureIdle();if(IsManaged){var m=LoadManagedConnection();if(m is null||new Uri(s.Origin)!=new Uri(m.Origin)||s.ReadKey!=m.ReadKey||s.ActionKey!=m.ActionKey)throw new PlanningException("Connection is managed by InterceptorTGUI.");}else Write(SettingsPath,s);connection=s;}
    }
    public ChemistryCatalog Rebuild(string source)
    {
        lock(gate)
        {
            EnsureIdle();
            var revision="local:"+DateTimeOffset.UtcNow.ToString("O");
            var generated=new SourceScanner().Scan(source,revision);
            Write(CatalogPath,generated);catalog=generated;Write(BuildPathFile,Path.GetFullPath(source));
            if(Connection is {} c){connection=c with{BuildPath=Path.GetFullPath(source)};if(!IsManaged)Write(SettingsPath,connection);}
            return generated;
        }
    }
    public void Start(SynthesisPlan plan,ConnectionSettings settings,PlanRequest? request=null)
    {
        lock(gate)
        {
            EnsureIdle();
            if(Catalog.Revision!=plan.CatalogRevision||Connection!=settings)throw new PlanningException("Settings or catalog changed since planning.");
            var traceDirectory=Path.Combine(dataDirectory,"logs");
            Directory.CreateDirectory(traceDirectory);
            var tracePath=Path.Combine(traceDirectory,$"synthesis-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.jsonl");
            var compact=new JsonSerializerOptions(JsonSerializerDefaults.Web);
            File.WriteAllText(tracePath,JsonSerializer.Serialize(new{phase="plan",plan.CatalogRevision,plan.Reagent,plan.Requested,plan.Expected,plan.EstimatedPurity,plan.MinimumPurity,plan.OptimizePurity,plan.Steps,plan.Warnings},compact)+Environment.NewLine);
            lastTrace=tracePath;currentPlan=plan;
            var pinnedCatalog=Catalog;
            var cts=new CancellationTokenSource();active=cts;
            status=new("running",0,plan.Steps.Length,"Starting");
            _=Task.Run(async()=>{
                try{
                    using var client=new LiveClient(settings);
                    Func<LiveDispenser,SynthesisPlan>? recover=request?.AutoRecover==true?live=>{
                        cts.Token.ThrowIfCancellationRequested();
                        var replacement=new SynthesisPlanner(pinnedCatalog,live,request.AllowThermal,request.AllowFermi,request.AllowPHAdjustment)
                            .Plan(request.Reagent,request.Amount,request.MinimumPurity,request.OptimizePurity,resumeExisting:true,cancellationToken:cts.Token);
                        return replacement;
                    }:null;
                    await new SynthesisExecutor().RunAsync(client,plan,s=>{lock(gate)status=s;},cts.Token,e=>{
                        if(e.ReplacementPlan is {} replacement){lock(gate)currentPlan=replacement;}
                        try{File.AppendAllText(tracePath,JsonSerializer.Serialize(e,compact)+Environment.NewLine);}
                        catch(IOException){/* A diagnostic write must not interrupt a dispatched command. */}
                        catch(UnauthorizedAccessException){}
                    },recover);
                }catch(Exception e){lock(gate)status=new("failed",0,plan.Steps.Length,e.Message);}
                finally{lock(gate){active=null;cts.Dispose();}}
            });
        }
    }
    public void Stop(){lock(gate)active?.Cancel();}
    private static bool IsManaged=>Environment.GetEnvironmentVariable("BM_TOOLS_MANAGED")=="1";
    private static ConnectionSettings? LoadManagedConnection()
    {
        var endpoint=Environment.GetEnvironmentVariable("BM_TOOLS_ENDPOINT")??"";
        var read=Environment.GetEnvironmentVariable("BM_TOOLS_READ_KEY")??"";
        var action=Environment.GetEnvironmentVariable("BM_TOOLS_ACTION_KEY")??"";
        if (!Uri.TryCreate(endpoint,UriKind.Absolute,out var u)||!u.IsLoopback||
            u.Scheme is not ("http" or "https")||u.AbsolutePath!="/"||u.Query.Length!=0||
            u.Fragment.Length!=0||u.UserInfo.Length!=0||read.Length<32||
            (action.Length!=0&&(action.Length<32||action==read)))
            throw new PlanningException("Invalid managed connection.");
        return action.Length==0?null:new(endpoint,read,action);
    }
    private void EnsureIdle(){if(active is not null)throw new PlanningException("Stop current synthesis first.");}
    private static void Write<T>(string path,T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path+".tmp",JsonSerializer.Serialize(value,ChemistryCatalog.Json));
        File.Move(path+".tmp",path,true);
    }
}
public sealed record BuildRequest(string Path);
public sealed record PlanRequest(Identity Identity,long Generation,string Reagent,decimal Amount,bool AllowThermal,bool AllowFermi=false,bool AllowPHAdjustment=false,decimal? MinimumPurity=null,bool OptimizePurity=false,bool AutoRecover=true,bool ResumeExisting=false);
