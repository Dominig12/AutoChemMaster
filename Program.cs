using System.Text.Json;
using AutoChemMaster.Chemistry;
using BmTools;

if(args is ["catalog",var source,var sha,var output])
{
    var generated=new SourceScanner().Scan(source,sha);
    var full=Path.GetFullPath(output);
    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
    var temp=full+".tmp";
    File.WriteAllText(temp,JsonSerializer.Serialize(generated,ChemistryCatalog.Json));
    File.Move(temp,full,true);
    Console.WriteLine($"{generated.Reagents.Length} reagents; {generated.Reactions.Length} reactions; {generated.Reactions.Count(r=>r.Ordinary)} ordinary; {generated.Diagnostics.Length} source diagnostics");
    return;
}
if(args is ["fermi-audit",var auditPath]){
    var rows=FermiSupport.Catalog(ChemistryCatalog.Load(auditPath));
    Console.WriteLine(JsonSerializer.Serialize(rows,ChemistryCatalog.Json));
    Console.Error.WriteLine($"{rows.Length} Fermi recipes; {rows.Count(x=>x.Eligible)} statically eligible");
    return;
}
if(args is ["source-plan-audit",var catalogPath,var sourcePath]){
    Console.WriteLine(JsonSerializer.Serialize(SourcePlanAudit.Run(ChemistryCatalog.Load(catalogPath),sourcePath),ChemistryCatalog.Json));
    return;
}
if(args is ["self-test"]){SelfTest.Run();return;}
var builder=WebApplication.CreateBuilder(new WebApplicationOptions{
    Args=args,ContentRootPath=AppContext.BaseDirectory,
    WebRootPath=Directory.Exists(Path.Combine(AppContext.BaseDirectory,"wwwroot"))?Path.Combine(AppContext.BaseDirectory,"wwwroot"):Path.GetFullPath("wwwroot")
});
builder.WebHost.UseUrls("http://127.0.0.1:5092");
var app=builder.Build();
var dataDirectory=Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(),"wwwroot"))&&File.Exists(Path.Combine(Directory.GetCurrentDirectory(),"AutoChemMaster.csproj"))?Directory.GetCurrentDirectory():AppContext.BaseDirectory;
if (Environment.GetEnvironmentVariable("BM_TOOLS_MANAGED") == "1")
{
    var managedDirectory=Environment.GetEnvironmentVariable("BM_TOOLS_DATA_DIRECTORY");
    if (string.IsNullOrWhiteSpace(managedDirectory) || !Path.IsPathFullyQualified(managedDirectory)) throw new InvalidOperationException("Managed data directory required.");
    dataDirectory=managedDirectory;
    Directory.CreateDirectory(dataDirectory);
}
var state=new AppState(dataDirectory);
app.Lifetime.ApplicationStopping.Register(state.Stop);
if (Environment.GetEnvironmentVariable("BM_TOOLS_MANAGED") == "1" && Console.IsInputRedirected)
{
    _=Task.Run(async()=>{
        try { await Console.In.ReadLineAsync(); app.Lifetime.StopApplication(); }
        catch(IOException) { app.Lifetime.StopApplication(); }
    });
}
app.Use(async(ctx,next)=>{
    if(ctx.Request.Host.Host is not ("127.0.0.1" or "localhost"))
    {ctx.Response.StatusCode=403;return;}
    if(ctx.Request.Path.StartsWithSegments("/api")&&ctx.Request.Method!="GET"&&
       (ctx.Request.Headers.Origin.ToString()!="http://"+ctx.Request.Host||
        ctx.Request.Headers["X-AutoChem"].ToString()!="1"))
    {ctx.Response.StatusCode=403;return;}
    ctx.Response.Headers["Content-Security-Policy"]="default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; style-src 'self' 'unsafe-inline'";
    ctx.Response.Headers["Cache-Control"]="no-store";
    try{await next();}
    catch(OperationCanceledException)when(!ctx.RequestAborted.IsCancellationRequested)
    {
        if(ctx.Response.HasStarted)throw;
        ctx.Response.StatusCode=504;await ctx.Response.WriteAsJsonAsync(new{error="Интерцептор не ответил вовремя."});
    }
    catch(Exception e)when(e is PlanningException or IOException or InvalidDataException or JsonException or HttpRequestException or UnauthorizedAccessException or ArgumentException)
    {
        if(ctx.Response.HasStarted)throw;
        ctx.Response.StatusCode=400;await ctx.Response.WriteAsJsonAsync(new{error=e is HttpRequestException {StatusCode:null}?
            "Интерцептор недоступен. Запустите службу и проверьте адрес.":e.Message});
    }
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/config",()=> {
    ConnectionSettings? c=null;
    string? problem=null;
    try{c=state.Connection;}
    catch(Exception e)when(e is InvalidDataException or IOException or JsonException or PlanningException or UnauthorizedAccessException)
    {problem="Не удалось загрузить подключение. Проверьте профиль или введите ключи заново.";}
    return Results.Json(new{origin=c?.Origin??"http://127.0.0.1:5000",configured=c!=null,buildPath=state.BuildPath,
        catalogExists=File.Exists(state.CatalogPath),managed=AppState.IsManaged,canAct=c?.CanAct==true,
        profileAvailable=!AppState.IsManaged&&BmToolsProfile.Exists,protectedStorage=OperatingSystem.IsWindows(),problem});
});
app.MapPost("/api/config",(ConnectionSettings settings)=>{state.SaveConnection(settings);return Results.Ok();});
app.MapPost("/api/config/profile",()=>{
    if(AppState.IsManaged)throw new PlanningException("Подключением управляет Интерцептор.");
    var p=BmToolsProfile.Load();
    state.SaveConnection(new(p.BaseAddress,p.ReadKey,p.ActionKey));
    return Results.Ok();
});
app.MapPost("/api/folder",async(CancellationToken ct)=>Results.Json(new{path=await FolderPicker.PickAsync(ct)}));
app.MapPost("/api/catalog",(BuildRequest request)=> {
    var c=state.Rebuild(request.Path);
    return Results.Json(new{c.Revision,reagents=c.Reagents.Length,reactions=c.Reactions.Length,c.Diagnostics});
});
app.MapGet("/api/catalog",()=> {
    var c=state.Catalog;
    var recipes=new ReactionGraph(c);
    var reagents=c.Reagents.Select(r=>new{r.Path,r.Name,r.Key,r.PH,r.SpecificHeat,r.Color,
        recipes=recipes.Recipes(r.Path).Count(x=>x.Results[r.Path]>x.Inputs.GetValueOrDefault(r.Path)),
        fermi=recipes.Recipes(r.Path).Any(x=>!x.Zero("FermiChem"))});
    return Results.Json(new{c.Revision,reagents,c.Diagnostics,reactionCount=c.Reactions.Length,c.Dispensers,c.Beakers,c.Constants});
});
app.MapGet("/api/reagent",(string reagent)=>{
    var c=state.Catalog;
    var entry=c.Reagents.SingleOrDefault(r=>r.Path==reagent)??throw new PlanningException("Реагент не найден в каталоге.");
    var recipes=new ReactionGraph(c).Recipes(reagent);
    var usedIn=c.Reactions.Where(r=>r.Inputs.ContainsKey(reagent)||r.Catalysts.ContainsKey(reagent))
        .Select(r=>new{r.Path,r.Name,r.Results,catalyst=r.Catalysts.ContainsKey(reagent)});
    return Results.Json(new{entry,recipes,usedIn,fermi=recipes.Where(r=>!r.Zero("FermiChem")).Select(FermiSupport.Inspect)});
});
app.MapPost("/api/lab/device",(LabSetup setup)=>{
    var c=state.Catalog;
    var device=Lab.Create(c,setup);
    return Results.Json(new{device,available=new SynthesisPlanner(c,device).Available});
});
app.MapPost("/api/lab/plan",(LabPlanRequest r,CancellationToken ct)=>{
    var c=state.Catalog;
    var device=Lab.Create(c,r.Setup);
    var plan=new SynthesisPlanner(c,device,r.AllowThermal,r.AllowFermi,r.AllowPHAdjustment)
        .Plan(r.Reagent,r.Amount,r.MinimumPurity,r.OptimizePurity,cancellationToken:ct);
    return Results.Json(plan with{Warnings=[..plan.Warnings,..Lab.VesselWarnings(c,r.Setup,plan.Steps)]});
});
app.MapPost("/api/lab/mix",(MixRequest r,CancellationToken ct)=>{
    var c=state.Catalog;
    var steps=new SynthesisPlanner(c,Lab.Create(c,r.Setup),true,true).MixInOrder(r.Additions,ct);
    return Results.Json(new LabResult(steps,Lab.VesselWarnings(c,r.Setup,steps)));
});
app.MapGet("/api/fermi",(string? reagent)=>{
    var c=state.Catalog;
    var rows=FermiSupport.Catalog(c);
    if(reagent!=null){var paths=new ReactionGraph(c).Recipes(reagent).Select(x=>x.Path).ToHashSet(StringComparer.Ordinal);rows=rows.Where(x=>paths.Contains(x.Path)).ToArray();}
    return Results.Json(rows);
});
app.MapGet("/api/tree",(string reagent,decimal amount)=> {
    if(amount<=0||amount>10000)return Results.BadRequest("Invalid amount");
    return Results.Json(new ReactionGraph(state.Catalog).Tree(reagent,amount,new HashSet<string>(StringComparer.Ordinal)));
});
ConnectionSettings Connection()=>state.Connection??throw new PlanningException("Настройте подключение к Интерцептору.");
app.MapGet("/api/dispensers",async(CancellationToken ct)=>{
    using var client=new LiveClient(Connection());
    var dispensers=await client.ReadAsync(ct);
    ActionTarget[] targets=[];
    string? actionError=null;
    try{targets=await client.TargetsAsync(ct);}
    catch(Exception e)when(e is PlanningException or HttpRequestException){actionError=e.Message;}
    return Results.Json(new{actionError,devices=dispensers.Select(d=>new{device=d,interactive=targets.Any(t=>
        t.Identity==d.Identity&&t.Generation==d.Generation&&t.InterfaceName=="ChemDispenser"&&t.Actions.Contains("dispense"))})});
});
async Task<SynthesisPlan> MakePlan(PlanRequest request,ConnectionSettings settings,CancellationToken ct,bool execute=false)
{
    using var client=new LiveClient(settings);
    if(execute&&!settings.CanAct)throw new PlanningException("Для синтеза нужен ключ действий.");
    var targets=execute?await client.TargetsAsync(ct):[];
    var target=targets.SingleOrDefault(t=>t.Identity==request.Identity&&t.Generation==request.Generation&&t.InterfaceName=="ChemDispenser");
    if(execute&&target==null)throw new PlanningException("Откройте активное окно раздатчика и проверьте доступ к действиям.");
    var live=(await client.ReadAsync(ct)).SingleOrDefault(d=>d.Identity==request.Identity&&d.Generation==request.Generation)
        ??throw new PlanningException("Dispenser disconnected.");
    var plan=new SynthesisPlanner(state.Catalog,live,request.AllowThermal,request.AllowFermi,request.AllowPHAdjustment).Plan(request.Reagent,request.Amount,request.MinimumPurity,request.OptimizePurity,request.ResumeExisting,ct);
    if(execute&&plan.Steps.Any(s=>!target!.Actions.Contains(s.Action)))
        throw new PlanningException("Окно не поддерживает все действия плана.");
    return plan;
}
app.MapPost("/api/plan",async(PlanRequest request,CancellationToken ct)=>Results.Json(await MakePlan(request,Connection(),ct)));
app.MapPost("/api/synthesis",async(PlanRequest request,CancellationToken ct)=>{
    var settings=Connection();var plan=await MakePlan(request,settings,ct,true);
    ct.ThrowIfCancellationRequested();
    state.Start(plan,settings,request);return Results.Json(plan);
});
app.MapGet("/api/synthesis",()=>Results.Json(state.Status));
app.MapGet("/api/synthesis/plan",()=>state.CurrentPlan is {} plan?Results.Json(plan):Results.NotFound("No current plan."));
app.MapGet("/api/trace",()=>state.LastTrace is string path&&File.Exists(path)?
    Results.File(File.ReadAllBytes(path),"application/x-ndjson",Path.GetFileName(path)):Results.NotFound("No synthesis trace in this session."));
app.MapPost("/api/stop",()=>{state.Stop();return Results.Ok();});
app.Run();
