using System.Text.Json;
using AutoChemMaster.Chemistry;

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
if(args is ["self-test"]){SelfTest.Run();return;}
var builder=WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:5092");
var app=builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
var catalogPath=Path.Combine(AppContext.BaseDirectory,"catalog.json");
if(!File.Exists(catalogPath))catalogPath=Path.GetFullPath("catalog.json");
ChemistryCatalog GetCatalog()=>ChemistryCatalog.Load(catalogPath);
app.MapGet("/api/catalog",()=>File.Exists(catalogPath)?Results.Json(GetCatalog()):Results.Problem("Generate catalog.json with tools/update-source.ps1",statusCode:503));
app.MapGet("/api/tree",(string reagent,decimal amount)=> {
    if(amount<=0||amount>10000)return Results.BadRequest("Invalid amount");
    return Results.Json(new ReactionGraph(GetCatalog()).Tree(reagent,amount,new HashSet<string>(StringComparer.Ordinal)));
});
app.Run();
