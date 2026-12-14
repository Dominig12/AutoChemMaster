using System.Text.Json;

namespace AutoChemMaster.Chemistry;
public sealed class AppState(string dataDirectory)
{
    private readonly object gate=new();
    private ChemistryCatalog? catalog;
    private ConnectionSettings? connection;
    private RunStatus status=new("idle",0,0,"Ready");
    private CancellationTokenSource? active;
    public string CatalogPath=>Path.Combine(dataDirectory,"catalog.json");
    public string SettingsPath=>Path.Combine(dataDirectory,"connection.json");
    public string BuildPathFile=>Path.Combine(dataDirectory,"build-path.json");
    public string? BuildPath {get{lock(gate)return File.Exists(BuildPathFile)?JsonSerializer.Deserialize<string>(File.ReadAllText(BuildPathFile)):Connection?.BuildPath;}}
    public ConnectionSettings? Connection
    {
        get{lock(gate)return connection??=File.Exists(SettingsPath)?
            JsonSerializer.Deserialize<ConnectionSettings>(File.ReadAllText(SettingsPath),ChemistryCatalog.Json):null;}
    }
    public ChemistryCatalog Catalog
    {
        get{lock(gate)return catalog??=ChemistryCatalog.Load(CatalogPath);}
    }
    public RunStatus Status{get{lock(gate)return status;}}
    public void SaveConnection(ConnectionSettings s)
    {
        LiveClient.Validate(s);
        lock(gate){EnsureIdle();Write(SettingsPath,s);connection=s;}
    }
    public ChemistryCatalog Rebuild(string source)
    {
        lock(gate)
        {
            EnsureIdle();
            var revision="local:"+DateTimeOffset.UtcNow.ToString("O");
            var generated=new SourceScanner().Scan(source,revision);
            Write(CatalogPath,generated);catalog=generated;Write(BuildPathFile,Path.GetFullPath(source));
            if(Connection is {} c){connection=c with{BuildPath=Path.GetFullPath(source)};Write(SettingsPath,connection);}
            return generated;
        }
    }
    public void Start(SynthesisPlan plan,ConnectionSettings settings)
    {
        lock(gate)
        {
            EnsureIdle();
            if(Catalog.Revision!=plan.CatalogRevision||Connection!=settings)throw new PlanningException("Settings or catalog changed since planning.");
            var cts=new CancellationTokenSource();active=cts;
            status=new("running",0,plan.Steps.Length,"Starting");
            _=Task.Run(async()=>{
                try{
                    using var client=new LiveClient(settings);
                    await new SynthesisExecutor().RunAsync(client,plan,s=>{lock(gate)status=s;},cts.Token);
                }catch(Exception e){lock(gate)status=new("failed",0,plan.Steps.Length,e.Message);}
                finally{lock(gate){active=null;cts.Dispose();}}
            });
        }
    }
    public void Stop(){lock(gate)active?.Cancel();}
    private void EnsureIdle(){if(active is not null)throw new PlanningException("Stop current synthesis first.");}
    private static void Write<T>(string path,T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path+".tmp",JsonSerializer.Serialize(value,ChemistryCatalog.Json));
        File.Move(path+".tmp",path,true);
    }
}
public sealed record BuildRequest(string Path);
public sealed record PlanRequest(Identity Identity,long Generation,string Reagent,decimal Amount,bool AllowThermal);
