using System.Text.Json;
using AutoChemMaster.Chemistry;
using BmTools;

if(args is [("catalog" or "catalog-legacy"),var source,var sha,var output])
{
    var generated=args[0]=="catalog-legacy"?new SourceScanner().Scan(source,sha):SpacemanCatalog.Scan(source,sha);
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
if(args is ["simulate",var simulateCatalog,var scenarioPath,..]){
    var catalog=ChemistryCatalog.Load(simulateCatalog);
    var scenario=JsonSerializer.Deserialize<SimScenario>(File.ReadAllText(scenarioPath),ChemistryCatalog.Json)
        ??throw new InvalidDataException("Пустой сценарий симуляции.");
    var simulator=DispenserSimulator.Create(catalog,scenario.Setup);
    var result=simulator.RunScenario(scenario);
    string json=JsonSerializer.Serialize(result,ChemistryCatalog.Json);
    if(args.Length>3)File.WriteAllText(args[3],json);
    else Console.WriteLine(json);
    return;
}
if(args is ["self-test"]){SelfTest.Run();return;}
Console.Error.WriteLine("Launch AutoChemMaster.exe for the desktop application or use a CLI command.");
