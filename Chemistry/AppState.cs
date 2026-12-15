using System.Text.Json;
using BmTools;

namespace AutoChemMaster.Chemistry;
public sealed class AppState(string dataDirectory)
{
    private readonly object gate=new();
    private ChemistryCatalog? catalog;
    private ConnectionSettings? connection;
    private RunStatus status=new("idle",0,0,"Ready");
    private CancellationTokenSource? active;
    private bool rebuilding;
    private string? lastTrace;
    private SynthesisPlan? currentPlan;
    public SynthesisPlan? CurrentPlan {get{lock(gate)return currentPlan;}}
    public string? LastTrace {get{lock(gate)return lastTrace;}}
    public string CatalogPath=>Path.Combine(dataDirectory,"catalog.json");
    public string SettingsPath=>Path.Combine(dataDirectory,"connection.dat");
    private string LegacyPath=>Path.Combine(dataDirectory,"connection.json");
    public string BuildPathFile=>Path.Combine(dataDirectory,"build-path.json");
    public string? BuildPath {get{lock(gate)return File.Exists(BuildPathFile)?JsonSerializer.Deserialize<string>(File.ReadAllText(BuildPathFile)):DiscoverBuild();}}
    private static string? DiscoverBuild()
    {
        foreach (var start in new[]{Environment.CurrentDirectory,AppContext.BaseDirectory})
            for(var parent=new DirectoryInfo(start);parent!=null;parent=parent.Parent)
            {
                var candidate=Path.Combine(parent.FullName,"MOLOT-BlueMoon-Station");
                if(File.Exists(Path.Combine(candidate,"tgstation.dme")))return candidate;
            }
        return null;
    }
    public ConnectionSettings? Connection
    {
        get{lock(gate){
            if(IsManaged) return connection??=LoadManagedConnection();
            if(connection!=null)return connection;
            if(File.Exists(SettingsPath))
            {
                var profile=BmToolsProfile.LoadFrom(SettingsPath);
                return connection=new(profile.BaseAddress,profile.ReadKey,profile.ActionKey);
            }
            if(!File.Exists(LegacyPath))return null;
            var old=JsonSerializer.Deserialize<ConnectionSettings>(File.ReadAllText(LegacyPath),ChemistryCatalog.Json);
            if(old==null)return null;
            LiveClient.Validate(old);
            if(OperatingSystem.IsWindows())SaveConnection(old);
            return connection=old;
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
        lock(gate)
        {
            EnsureIdle();
            if(IsManaged)throw new PlanningException("Подключением управляет Интерцептор. Измените настройки в его панели.");
            if(OperatingSystem.IsWindows())
            {
                var profile=new BmToolsProfile(s.Origin,s.ReadKey,s.ActionKey);
                profile.SaveTo(SettingsPath);
                if(File.Exists(LegacyPath)&&BmToolsProfile.LoadFrom(SettingsPath)==profile)
                {
                    if(!File.Exists(BuildPathFile)&&!string.IsNullOrWhiteSpace(s.BuildPath))Write(BuildPathFile,s.BuildPath);
                    File.Delete(LegacyPath);
                }
            }
            connection=s;
        }
    }
    public ChemistryCatalog Rebuild(string source,CancellationToken ct=default)
    {
        lock(gate)
        {
            EnsureIdle();
            if(string.IsNullOrWhiteSpace(source))throw new PlanningException("Выберите папку с tgstation.dme.");
            rebuilding=true;
        }
        try
        {
            var revision="local:"+DateTimeOffset.UtcNow.ToString("O");
            var generated=SpacemanCatalog.Scan(source,revision,ct);
            ct.ThrowIfCancellationRequested();
            lock(gate)
            {
                ct.ThrowIfCancellationRequested();
                Write(CatalogPath,generated);catalog=generated;Write(BuildPathFile,Path.GetFullPath(source));
            }
            return generated;
        }
        finally{lock(gate)rebuilding=false;}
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
    public static bool IsManaged=>Environment.GetEnvironmentVariable("BM_TOOLS_MANAGED")=="1";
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
        var managed=new ConnectionSettings(endpoint,read,action);
        LiveClient.Validate(managed);
        return managed;
    }
    private void EnsureIdle(){if(active is not null||rebuilding)throw new PlanningException("Дождитесь окончания синтеза или импорта каталога.");}
    private static void Write<T>(string path,T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path+".tmp",JsonSerializer.Serialize(value,ChemistryCatalog.Json));
        File.Move(path+".tmp",path,true);
    }
}
public sealed record BuildRequest(string Path);
public sealed record PlanRequest(Identity Identity,long Generation,string Reagent,decimal Amount,bool AllowThermal,bool AllowFermi=false,bool AllowPHAdjustment=false,decimal? MinimumPurity=null,bool OptimizePurity=false,bool AutoRecover=true,bool ResumeExisting=false);
