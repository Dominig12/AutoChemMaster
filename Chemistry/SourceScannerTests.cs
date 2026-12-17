using System.Text.Json;

namespace AutoChemMaster.Chemistry;

public static class SourceScannerTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("DM source scanner: " + message);
    }

    public static void Run()
    {
        var dir = Directory.CreateTempSubdirectory("autochem-scanner-");
        try
        {
            void Write(string file, string text) => File.WriteAllText(Path.Combine(dir.FullName, file), text);
            Write("tgstation.dme", """
                #define ACTIVE
                #define N (2**2)
                #define CHEM_DISPENSER_BASE_STORAGE 200
                #define REAGENT_NORMAL_PH 7
                #if defined(UNIT_TESTS) || defined(SPACEMAN_DMM)
                #include "missing.dm"
                #elif defined(ACTIVE) && N >= 4
                #include "chem.dm"
                #else
                /datum/reagent/wrong
                #endif
                #undef N
                #define N 8
                /datum/reagent/b
                    pH = N
                    parent_type = /datum/reagent/a
                    name = "Beta"
                /datum/chemical_reaction/beta
                    required_reagents = list(/datum/reagent/a = N)
                    results = list(/datum/reagent/b = 2)
                #include "hardware.dm"
                """);
            Write("chem.dm", """
                /* Outer /* nested */ comment
                /datum/reagent/commented
                */
                /datum/reagent
                    var/pH = REAGENT_NORMAL_PH
                    var/specific_heat = N * 50
                    var/purity = 1
                    a
                        name = "A_B's-C 3"
                        description = "url // literal /* unchanged */"
                        color = rgb(10, 111, 255)
                        chemical_flags = (1<<5) | (1<<8)
                        proc/on_new(data)
                            pH = 99
                            to_chat(user, "[pick("one", "can't")]")
                /datum/reagent/c // This must survive the apostrophe in the nested expression.
                    name = "Gamma"
                /datum/chemical_reaction
                    var/priority = 100
                    gamma
                        required_reagents = list(
                            /datum/reagent/a = N / 2,
                            /datum/reagent/b = 1.5)
                        required_catalysts = list(/datum/reagent/a = 1)
                        results = list(/datum/reagent/c = N)
                        hook
                            on_reaction(holder)
                                required_temp = 1000
                /datum/chemical_reaction/gamma/hook/child
                    required_temp = 320
                /datum/chemical_reaction/broken
                    required_reagents = list(/datum/reagent/absent = 1)
                    results = list(/datum/reagent/c = 1)
                """);
            Write("hardware.dm", """
                /obj/machinery/chem_dispenser
                    var/dispenseUnit = 5
                    var/list/dispensable_reagents = list(
                        /datum/reagent/a, /datum/reagent/b)
                    var/list/upgrade_reagents = list(/datum/reagent/c)
                /obj/machinery/chem_dispenser/variant
                    upgrade_reagents = null
                /obj/item/reagent_containers
                    var/container_HP = 2
                /obj/item/reagent_containers/glass/beaker
                    name = "beaker"
                    volume = 60
                    possible_transfer_amounts = list(0.5, 1, 5)
                /obj/item/reagent_containers/glass/beaker/noreact
                    reagent_flags = OPENCONTAINER | NO_REACT
                    list_reagents = list(/datum/reagent/a = 5)
                """);

            var catalog = new SourceScanner().Scan(dir.FullName, "fixture");
            Assert(catalog.Diagnostics.Length == 0 && catalog.Reagents.Length == 3 && catalog.Reactions.Length == 5,
                "active branches, comments and nested paths");
            var a = catalog.Reagents.Single(r => r.Path.EndsWith("/a"));
            var b = catalog.Reagents.Single(r => r.Path.EndsWith("/b"));
            Assert(a.Key == "absc3" && a.Description == "url // literal /* unchanged */" && a.Color == "#0A6FFF",
                "BYOND ckey, string literals, rgb");
            Assert(a.PH == 7 && b.PH == 8 && a.SpecificHeat == 200 && b.SpecificHeat == 200 && b.Numbers["chemical_flags"] == 288,
                "explicit inheritance, macro lifetime, arithmetic, shifts, bit masks");
            Assert(b.Hooks["on_new"].StartsWith("chem.dm:") && a.Source.StartsWith("chem.dm:"), "hook and source provenance");
            var gamma = catalog.Reactions.Single(r => r.Path.EndsWith("/gamma"));
            var child = catalog.Reactions.Single(r => r.Path.EndsWith("/child"));
            var beta = catalog.Reactions.Single(r => r.Path.EndsWith("/beta"));
            Assert(gamma.DeclarationOrder < beta.DeclarationOrder && gamma.Inputs[a.Path] == 2 && beta.Inputs[a.Path] == 8,
                "DME order, nested includes and redefined constants");
            Assert(gamma.Ordinary && gamma.Catalysts[a.Path] == 1 && child.HasCode && child.Hooks.ContainsKey("on_reaction")
                && child.Numbers["required_temp"] == 320, "custom hooks with inherited recipe");
            var broken = catalog.Reactions.Single(r => r.Path.EndsWith("/broken"));
            Assert(!broken.Ordinary && broken.Diagnostics.Length == 1, "missing reagent blocks ordinary synthesis");
            Assert(catalog.Constants["REAGENT_NORMAL_PH"] == 7 && catalog.Dispensers[0].Reagents["dispensable_reagents"].Length == 2
                && catalog.Dispensers[1].Reagents["upgrade_reagents"].Length == 0
                && catalog.Dispensers[1].Numbers["CHEM_DISPENSER_BASE_STORAGE"] == 200, "dispenser levels and constants");
            Assert(catalog.Constants["N"] == 8 && catalog.Constants["CHEM_DISPENSER_BASE_STORAGE"] == 200,
                "numeric macro table is exposed to the simulator");
            Assert(child.HookBodies.TryGetValue("on_reaction", out var childBody) &&
                childBody.Contains("on_reaction") && childBody.Contains("required_temp"),
                "hook source body is captured with its declaration");
            Assert(catalog.Beakers[1] is { Volume: 60, Health: 2, NoReact: true, Prefilled: true }
                && catalog.Beakers[0].TransferAmounts.SequenceEqual([0.5m,1,5]), "beaker presets");
            Write("catalog.json", JsonSerializer.Serialize(catalog, ChemistryCatalog.Json));
            var loaded = ChemistryCatalog.Load(Path.Combine(dir.FullName, "catalog.json"));
            Assert(loaded.Reagents[0].Hooks.Count > 0 && loaded.Beakers[1].NoReact && loaded.Dispensers.Length == 2,
                "round trip");
            var regenerated = beta with { Results = new() { [a.Path] = 8 } };
            var empty = beta with { Results = new() { [a.Path] = 0 } };
            var graph = new ReactionGraph(catalog with { Reactions = [regenerated,empty] });
            Assert(graph.Tree(a.Path, 5, new HashSet<string>()).Alternatives.Length == 0,
                "no source for zero or non-positive net output");
        }
        finally { dir.Delete(recursive: true); }
    }
}
