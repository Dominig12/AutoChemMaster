namespace AutoChemMaster.Chemistry;
public static class SelfTest
{
    public static void Run()
    {
        SourceScannerTests.Run();
        var root=Path.Combine(Path.GetTempPath(),"autochem-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{
            File.WriteAllText(Path.Combine(root,"tgstation.dme"),"#include \"chem.dm\"");
            File.WriteAllText(Path.Combine(root,"chem.dm"),"""
/datum/reagent
    pH = 7
    specific_heat = 1
/datum/reagent/a
    name = "Alpha"
/datum/reagent/b
    name = "Beta"
/datum/reagent/c
    name = "Gamma"
/datum/chemical_reaction
    var/list/required_reagents = new/list()
    var/list/required_catalysts = new/list()
    var/list/results = new/list()
    var/required_temp = 0
/datum/chemical_reaction/example
    name = "Example"
    required_reagents = list(
        /datum/reagent/a = 1, // comment
        /datum/reagent/b = 2)
    results = list(/datum/reagent/c = 3)
/datum/chemical_reaction/example/alternate
    required_temp = 400
/datum/chemical_reaction/example/alternate/on_reaction(datum/reagents/holder)
    return
""");
            var cat=new SourceScanner().Scan(root,"test");
            void Assert(bool value,string label){if(!value)throw new Exception("Test failed: "+label);}
            Assert(cat.Reagents.Length==3&&cat.Reactions.Length==2,"catalog counts");
            var first=cat.Reactions.Single(r=>r.Path.EndsWith("/example"));
            var alt=cat.Reactions.Single(r=>r.Path.EndsWith("/alternate"));
            Assert(first.Ordinary&&first.Inputs.Count==2&&first.Results.Values.Single()==3,"multiline and ordinary");
            Assert(!alt.Ordinary&&alt.HasCode&&alt.Inputs.Count==2,"inheritance and hook");
            var tree=new ReactionGraph(cat).Tree("/datum/reagent/c",6,new HashSet<string>{"/datum/reagent/a","/datum/reagent/b"});
            Assert(tree.Alternatives.Length==2&&tree.Alternatives[0].Inputs.Any(x=>x.Amount==4),"alternative dependency tree");
            Assert(ThermalModel.ThermalReaction("/datum/chemical_reaction/pyrosium_oxygen",300,5)==350,"heat");
            Assert(ThermalModel.ThermalReaction("/datum/chemical_reaction/cryostylane_oxygen",20,5)==0,"cool");
            Assert(ThermalModel.Mix(20,1,300,1,1)==160,"thermal mixing");
            Assert(ThermalModel.Quantize(1.2349m)==1.235m&&ThermalModel.Quantize(0.0005m)==0.001m&&
                ThermalModel.Quantize(0.0004m)==0&&ThermalModel.Quantize(3m/7,0.0001m)==0.4286m,"DM quantization");
            Assert(ThermalModel.AddPH(7,10,3,10)==5,"pH mixing");
            Assert(ThermalModel.RemovePH(5,20,3,10)==6,"pH removal");
            var fermi=new FermiParameters(200,800,900,5,10,3,2,2,1,0.1m,10,0.15m);
            var tick=FermiModel.Tick(fermi,500,7,1,10,2,0,20);
            Assert(tick.ProductAmount==2.5m&&tick.ReactantMultiplier==1.25m&&tick.Temperature==502&&tick.PH==7.25m,"Fermi tick");
            Assert(FermiModel.Tick(fermi,901,7,1,10,2,0,20).State=="overheat","Fermi overheat");
            var live=new LiveDispenser("chemistry","dispenser",1,new("source","session","stream"),1,1,DateTimeOffset.UtcNow,
                new(1,1,false,true,true,false,1,1,100,100,0,100,7,0,100,[1,5,10],
                    [new("alpha","Alpha",7,null),new("beta","Beta",7,null)],[],[]));
            var plan=new SynthesisPlanner(cat,live).Plan("/datum/reagent/c",6);
            Assert(plan.Expected==6&&plan.Steps.Last().After.Beaker.GetValueOrDefault("/datum/reagent/c")==6,"ordinary synthesis plan");
            ExecutorTests.Run(live,plan);
            // Isolated fixture: the thermal path must simulate oxygen dilution
            // and repeated temperature changes, not merely sum nominal degrees.
            var hot=first with {Fields=new(first.Fields){["required_temp"]="320"},Numbers=new(first.Numbers){["required_temp"]=320}};
            var hook=new Reaction("/datum/chemical_reaction/pyrosium_oxygen","heat","fixture",
                new(){[ThermalModel.Pyrosium]=1,[ThermalModel.Oxygen]=1},
                new(){[ThermalModel.Pyrosium]=1},new(),new(),new(),true,[]);
            var thermalCatalog=cat with {Reagents=[..cat.Reagents,
                new Reagent(ThermalModel.Pyrosium,"Pyrosium","pyrosium",7,1,new()),
                new Reagent(ThermalModel.Oxygen,"Oxygen","oxygen",7,1,new())],Reactions=[hot,hook]};
            var thermalLive=live with {Value=live.Value with {Chemicals=[..live.Value.Chemicals!,
                new("pyrosium","Pyrosium",7,null),new("oxygen","Oxygen",7,null)]}};
            var thermalPlan=new SynthesisPlanner(thermalCatalog,thermalLive,true).Plan("/datum/reagent/c",6);
            Assert(thermalPlan.Expected==6&&thermalPlan.Steps.Last().After.Beaker.Count==1,"thermal clean result");
            Assert(thermalPlan.Steps.Any(s=>s.EstimatedTemperature>=320),"temperature reaches threshold");
            Assert(thermalPlan.Steps.Any(s=>s.Action=="dispense"&&s.Parameters.GetProperty("reagent").GetString()=="oxygen"),"oxygen used");
            ExecutorTests.Run(thermalLive,thermalPlan);
            FermiTests.Run(cat,live,first);
            PlannerRegressionTests.Run(cat,live,first);
            RecoveryTests.Run(cat,live,first);
            SimulatorTests.Run();
            Console.WriteLine("All chemistry self-tests passed.");
        }finally{Directory.Delete(root,true);}
    }
}
