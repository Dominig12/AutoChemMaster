namespace AutoChemMaster.Chemistry;
public static class SelfTest
{
    public static void Run()
    {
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
            Console.WriteLine("All chemistry self-tests passed.");
        }finally{Directory.Delete(root,true);}
    }
}
