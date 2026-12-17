namespace AutoChemMaster.Chemistry;

public static class SimulatorTests
{
    private const string DispenserPath = "/obj/machinery/chem_dispenser";
    private const string BeakerPath = "/obj/item/reagent_containers/glass/beaker";
    private const string Water = "/datum/reagent/water";
    private const string Stabilizer = "/datum/reagent/stabilizing_agent";
    private const string Pyrosium = "/datum/reagent/pyrosium";
    private const string Oxygen = "/datum/reagent/oxygen";

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("Simulator: " + message);
    }

    private static Dictionary<string, decimal> Numbers(params (string Key, decimal Value)[] pairs)
    {
        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs) result[key] = value;
        return result;
    }

    private static Reagent Rg(string path, string name, decimal ph = 7m, decimal heat = 1m,
        long flags = 0, Dictionary<string, string>? fields = null, Dictionary<string, decimal>? numbers = null)
    {
        var allNumbers = Numbers(("chemical_flags", flags));
        foreach (var pair in numbers ?? []) allNumbers[pair.Key] = pair.Value;
        string key = path[(path.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return new Reagent(path, name, key, ph, heat, fields ?? new Dictionary<string, string>()) { Numbers = allNumbers };
    }

    private static Reaction Rx(string path, Dictionary<string, decimal> inputs, Dictionary<string, decimal> results,
        Dictionary<string, decimal>? catalysts = null, Dictionary<string, decimal>? numbers = null,
        Dictionary<string, string>? fields = null, Dictionary<string, string>? hooks = null,
        Dictionary<string, string>? bodies = null, bool hasCode = false, int order = 0)
    {
        return new Reaction(path, path[(path.LastIndexOf('/') + 1)..], "fixture", inputs, results,
            catalysts ?? new Dictionary<string, decimal>(), fields ?? new Dictionary<string, string>(),
            numbers ?? new Dictionary<string, decimal>(), hasCode, [], order)
        {
            Hooks = hooks ?? new Dictionary<string, string>(),
            HookBodies = bodies ?? new Dictionary<string, string>()
        };
    }

    private static Dictionary<string, decimal> Map(params (string Path, decimal Amount)[] pairs)
    {
        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var (path, amount) in pairs) result[path] = amount;
        return result;
    }

    private static ChemistryCatalog Cat(Reagent[] reagents, Reaction[] reactions,
        string[]? dispensable = null, string[]? upgrade1 = null, string[]? upgrade2 = null,
        string[]? upgrade3 = null, string[]? upgrade4 = null, string[]? emagged = null)
    {
        string[] list = dispensable ?? reagents.Select(x => x.Path).ToArray();
        var dispenser = new DispenserDefinition(DispenserPath, "Dispenser", "fixture",
            new Dictionary<string, string[]>
            {
                ["dispensable_reagents"] = list,
                ["upgrade_reagents"] = upgrade1 ?? [],
                ["upgrade_reagents2"] = upgrade2 ?? [],
                ["upgrade_reagents3"] = upgrade3 ?? [],
                ["upgrade_reagents4"] = upgrade4 ?? [],
                ["emagged_reagents"] = emagged ?? []
            },
            Numbers(("amount", 30m), ("powerefficiency", 0.0666666m), ("recharge_amount", 300m), ("canStore", 1m)));
        var beaker = new BeakerDefinition(BeakerPath, "beaker", "fixture", 60m, [1m, 5m, 10m],
            "PH_WEAK", false, false) { Health = 2m };
        var plastic = new BeakerDefinition("/obj/item/reagent_containers/glass/beaker/plastic", "plastic beaker", "fixture",
            180m, [5m, 10m], "TEMP_WEAK", false, false) { Health = 2m };
        return new ChemistryCatalog("fixture", reagents, reactions, [])
        {
            Dispensers = [dispenser],
            Beakers = [beaker, plastic],
            Constants = new Dictionary<string, decimal>(StringComparer.Ordinal)
            {
                ["CHEMICAL_QUANTISATION_LEVEL"] = 0.001m,
                ["REAGENT_NORMAL_PH"] = 7m,
                ["SPECIFIC_HEAT_DEFAULT"] = 1m,
                ["CHEM_DISPENSER_BASE_STORAGE"] = 200m,
                ["CHEM_DISPENSER_EFFICIENCY_PER_RATING"] = 0.0166666666m,
                ["CHEM_DISPENSER_BASE_EFFICIENCY"] = 0.0666666m,
                ["CHEM_DISPENSER_BASE_RECHARGE"] = 300m,
                ["CHEM_DISPENSER_RECHARGE_INTERVAL"] = 4m,
                ["REAGENT_FORCEONNEW"] = 32m,
                ["REACTION_CLEAR_IMPURE"] = 1m,
                ["REACTION_CLEAR_INVERSE"] = 2m,
                ["ACID_WATER_SMOKE_DIVISOR"] = 5m,
                ["CHEMICAL_REACTION_PRIORITY_DEFAULT"] = 100m
            }
        };
    }

    private static DispenserSimulator Sim(ChemistryCatalog catalog, int manipulator = 1, int matter = 1,
        int capacitor = 1, decimal energy = 100m, decimal? maxEnergy = null, bool emagged = false,
        string beaker = BeakerPath)
    {
        return DispenserSimulator.Create(catalog,
            new SimSetup(DispenserPath, beaker, manipulator, matter, capacitor, energy, maxEnergy, emagged));
    }

    private static readonly Reagent A = Rg("/datum/reagent/a", "Alpha");
    private static readonly Reagent B = Rg("/datum/reagent/b", "Beta", ph: 10m);
    private static readonly Reagent C = Rg("/datum/reagent/c", "Gamma");
    private static readonly Reagent D = Rg("/datum/reagent/d", "Delta");
    private static readonly Reagent E = Rg("/datum/reagent/e", "Epsilon");

    public static void Run()
    {
        DispenserActions();
        OrdinaryAndOrdering();
        HooksAndSpecialCases();
        FermiProcessing();
        StorageAndTransfers();
    }

    private static void DispenserActions()
    {
        var acid = Rg("/datum/reagent/acid", "Acid", ph: 0m);
        var alkali = Rg("/datum/reagent/alkali", "Alkali", ph: 14m);
        var upgrade = Rg("/datum/reagent/upgrade", "Upgrade");
        var emag = Rg("/datum/reagent/emag", "Emag");
        var cat = Cat([A, acid, alkali, upgrade, emag], [],
            dispensable: ["/datum/reagent/a", "/datum/reagent/acid", "/datum/reagent/alkali"],
            upgrade1: ["/datum/reagent/upgrade"], upgrade2: ["/datum/reagent/upgrade"],
            emagged: ["/datum/reagent/emag"]);
        var sim = Sim(cat, energy: 70m, maxEnergy: 150m);
        Assert(sim.Amount == 30 && sim.DispenseUnit == 5, "initial amount and dispenseUnit");
        sim.SetAmount(1); Assert(sim.Amount == 1, "dose 1");
        sim.SetAmount(2); Assert(sim.Amount == 5, "dose 2 rounds to dispenseUnit");
        sim.SetAmount(7); Assert(sim.Amount == 5, "dose 7 rounds down to 5");
        sim.SetAmount(25); Assert(sim.Amount == 25, "multiple of 5");
        sim.SetAmount(10);
        Assert(sim.Dispense("/datum/reagent/a"), "dispense a");
        Assert(sim.Beaker.GetAmount("/datum/reagent/a") == 10m && sim.Energy == 60m, "dispense bookkeeping");
        Assert(!sim.HasReagentAvailable("/datum/reagent/upgrade"), "upgrade hidden at tier 1");
        Assert(!sim.HasReagentAvailable("/datum/reagent/emag"), "emag hidden without emag");
        // При энергии 5 и дозе 10 cell.use() не отдаёт заряд — команда не проходит.
        var low = Sim(cat, energy: 5m, maxEnergy: 150m);
        low.SetAmount(10);
        Assert(!low.Dispense("/datum/reagent/a") && low.Energy == 5m &&
            low.Beaker.TotalVolume == 0m, "insufficient energy rejects whole command");
        sim.SetAmount(30);
        Assert(sim.Dispense("/datum/reagent/a") && sim.Energy == 30m, "second dispense");
        // Тик 1..4 только двигает счётчик, на 5-м выдаёт 300*0.08 = 24.
        sim.Tick(4);
        Assert(sim.Energy == 30m && sim.RechargeCounter == 4, "recharge interval wait");
        sim.Tick(1);
        Assert(sim.Energy == 54m && sim.RechargeCounter == 0, "recharge pulse");
        // dispense_ph: берёт минимальный/максимальный pH и тратит 1 энергии.
        Assert(sim.DispensePH("acid") && sim.Beaker.GetAmount("/datum/reagent/acid") == 1m && sim.Energy == 53m,
            "dispense_ph acid");
        Assert(sim.DispensePH("base") && sim.Beaker.GetAmount("/datum/reagent/alkali") == 1m && sim.Energy == 52m,
            "dispense_ph base");
        Assert(!sim.DispensePH("neutral") && sim.Energy == 52m, "dispense_ph rejects unknown type");

        // Апгрейды: манипулятор раскрывает списки и меняет dispenseUnit,
        // материнский бин — объём хранилища и КПД, конденсатор — зарядку.
        var upgraded = Sim(cat, manipulator: 3, matter: 2, capacitor: 2, emagged: true, energy: 500m);
        Assert(upgraded.DispenseUnit == 2 && upgraded.Storage.Capacity == 400m, "upgrade sizes");
        Assert(Math.Abs(upgraded.Powerefficiency - 0.10m) < 0.0001m, "matter bin efficiency");
        Assert(upgraded.HasReagentAvailable("/datum/reagent/upgrade") && upgraded.HasReagentAvailable("/datum/reagent/emag"),
            "upgrade and emag lists");
        Assert(upgraded.RechargeAmount == 600m, "capacitor recharge scale");
        upgraded.SetAmount(3); // 3 % 5 != 0, dispenseUnit=2 => 3-1=2
        Assert(upgraded.Amount == 2, "SetAmount uses upgraded dispenseUnit");
    }

    private static void OrdinaryAndOrdering()
    {
        var cReaction = Rx("/datum/chemical_reaction/ab_c", Map(("/datum/reagent/a", 1m), ("/datum/reagent/b", 2m)),
            Map(("/datum/reagent/c", 3m)), order: 1);
        var cat = Cat([A, B, C, D, E], [cReaction]);
        var sim = Sim(cat, energy: 200m);
        sim.SetAmount(5);
        Assert(sim.Dispense("/datum/reagent/a"), "dispense a 5");
        sim.SetAmount(10);
        Assert(sim.Dispense("/datum/reagent/b"), "dispense b 10");
        Assert(sim.Beaker.GetAmount("/datum/reagent/c") == 15m && sim.Beaker.ItemList.Count == 1,
            "ordinary reaction consumes inputs and makes 3x multiplier");
        Assert(sim.Events.Any(x => x.Kind == "reaction" && x.Reaction == cReaction.Path && x.Multiplier == 5m),
            "reaction event multiplier");

        // Дробные дозы (как в сценариях Mix) и квантование 0.001.
        var fractionalReaction = Rx("/datum/chemical_reaction/fractional",
            Map(("/datum/reagent/a", 2m)), Map(("/datum/reagent/c", 1m)), order: 10);
        var fractional = Sim(Cat([A, C], [fractionalReaction]));
        fractional.Mix("/datum/reagent/a", 3m);
        Assert(fractional.Beaker.GetAmount("/datum/reagent/a") == 0m &&
            fractional.Beaker.GetAmount("/datum/reagent/c") == 1.5m, "fractional multiplier");

        // Приоритет: более высокий priority выполняется первым.
        var hi = Rx("/datum/chemical_reaction/hi", Map(("/datum/reagent/a", 1m)),
            Map(("/datum/reagent/d", 1m)), numbers: Numbers(("priority", 200m)), order: 2);
        var lo = Rx("/datum/chemical_reaction/lo", Map(("/datum/reagent/a", 1m)),
            Map(("/datum/reagent/e", 1m)), numbers: Numbers(("priority", 100m)), order: 3);
        var prio = Sim(Cat([A, D, E], [lo, hi]));
        prio.Mix("/datum/reagent/a", 1m);
        Assert(prio.Beaker.GetAmount("/datum/reagent/d") == 1m && prio.Beaker.GetAmount("/datum/reagent/e") == 0m,
            "priority selects high recipe");

        // Катализатор не расходуется.
        var catalystReaction = Rx("/datum/chemical_reaction/cat", Map(("/datum/reagent/a", 1m)),
            Map(("/datum/reagent/c", 2m)), catalysts: Map(("/datum/reagent/b", 0.5m)), order: 4);
        var catSim = Sim(Cat([A, B, C], [catalystReaction]));
        catSim.Mix("/datum/reagent/b", 1m);
        catSim.Mix("/datum/reagent/a", 1m);
        Assert(catSim.Beaker.GetAmount("/datum/reagent/c") == 2m &&
            catSim.Beaker.GetAmount("/datum/reagent/b") == 1m, "catalyst retained");

        // Температурные условия: hot и cold рецепты.
        var hot = Rx("/datum/chemical_reaction/hot", Map(("/datum/reagent/a", 1m)),
            Map(("/datum/reagent/d", 1m)), numbers: Numbers(("required_temp", 400m)), order: 5);
        var hotSim = Sim(Cat([A, D], [hot]));
        hotSim.Mix("/datum/reagent/a", 1m, temperature: 300m);
        Assert(hotSim.Beaker.GetAmount("/datum/reagent/a") == 1m, "hot waits below threshold");
        hotSim.Mix("/datum/reagent/a", 1m, temperature: 600m); // смесь 300 и 600 => 450K
        Assert(hotSim.Beaker.GetAmount("/datum/reagent/d") == 2m, "hot reacts at 450K");
        var cold = Rx("/datum/chemical_reaction/cold", Map(("/datum/reagent/a", 1m)),
            Map(("/datum/reagent/e", 1m)),
            numbers: Numbers(("required_temp", 100m), ("is_cold_recipe", 1m)), order: 6);
        var coldSim = Sim(Cat([A, E], [cold]));
        coldSim.Mix("/datum/reagent/a", 1m, temperature: 50m);
        Assert(coldSim.Beaker.GetAmount("/datum/reagent/e") == 1m, "cold reacts at 50K");
        var coldWait = Sim(Cat([A, E], [cold]));
        coldWait.Mix("/datum/reagent/a", 1m, temperature: 300m);
        Assert(coldWait.Beaker.GetAmount("/datum/reagent/a") == 1m, "cold waits above threshold");

        // Цепочка: продукт первой реакции запускает вторую во время add_reagent.
        var first = Rx("/datum/chemical_reaction/chain1", Map(("/datum/reagent/a", 1m)),
            Map(("/datum/reagent/b", 1m)), order: 7);
        var second = Rx("/datum/chemical_reaction/chain2", Map(("/datum/reagent/b", 1m)),
            Map(("/datum/reagent/c", 1m)), order: 8);
        var chain = Sim(Cat([A, B, C], [first, second]));
        chain.Mix("/datum/reagent/a", 1m);
        Assert(chain.Beaker.GetAmount("/datum/reagent/c") == 1m && chain.Beaker.ItemList.Count == 1,
            "chained reaction");
        var chainEvents = chain.Events.Where(x => x.Kind == "reaction").Select(x => x.Reaction).ToArray();
        Assert(chainEvents.SequenceEqual([first.Path, second.Path]), "nested reaction order");

        // Реакция без результатов расходует входы (item-рецепты).
        var noResult = Rx("/datum/chemical_reaction/noresult", Map(("/datum/reagent/a", 1m)), Map(), order: 9);
        var noResultSim = Sim(Cat([A], [noResult]));
        noResultSim.Mix("/datum/reagent/a", 1m);
        Assert(noResultSim.Beaker.ItemList.Count == 0 && noResultSim.Events.Any(x => x.Reaction == noResult.Path),
            "zero-result reaction consumes inputs");
    }

    private static void HooksAndSpecialCases()
    {
        // Термический хук из исходника: pyrosium + oxygen.
        var pyroOxy = Rx("/datum/chemical_reaction/pyrosium_oxygen",
            Map((Pyrosium, 1m), (Oxygen, 1m)), Map((Pyrosium, 1m)), hasCode: true,
            hooks: new() { ["on_reaction"] = "pyro:1" },
            bodies: new() { ["on_reaction"] = "/datum/chemical_reaction/pyrosium_oxygen/on_reaction\n\tholder.chem_temp += 10*multiplier" });
        var thermalCat = Cat([Rg(Pyrosium, "Pyrosium"), Rg(Oxygen, "Oxygen")], [pyroOxy]);
        var thermal = Sim(thermalCat);
        thermal.Mix(Pyrosium, 1m);
        thermal.Mix(Oxygen, 1m);
        Assert(Math.Abs(thermal.Beaker.Temperature - 310m) < 0.001m, "thermal hook adds 10*multiplier");

        // Ранний выход при стабилизаторе и clear_reagents() в базовом хуке.
        var explosionBase = Rx("/datum/chemical_reaction/reagent_explosion", Map(),
            Map(), hasCode: true,
            hooks: new() { ["on_reaction"] = "base:1" },
            bodies: new() { ["on_reaction"] = "/datum/chemical_reaction/reagent_explosion/on_reaction\n\tholder.clear_reagents()" });
        var meth = Rx("/datum/chemical_reaction/reagent_explosion/methsplosion", Map(("/datum/reagent/c", 1m)),
            Map(("/datum/reagent/d", 1m)), hasCode: true,
            hooks: new() { ["on_reaction"] = "meth:1" },
            bodies: new()
            {
                ["on_reaction"] = "/datum/chemical_reaction/reagent_explosion/methsplosion/on_reaction\n\tholder.chem_temp = 1000\n\t..()"
            }, order: 1);
        var boomCat = Cat([A, B, C, D, Rg(Stabilizer, "Stabilizer")], [explosionBase, meth]);
        var boom = Sim(boomCat);
        boom.Mix("/datum/reagent/c", 1m);
        Assert(boom.Beaker.ItemList.Count == 0 && boom.Beaker.Temperature == 1000m &&
            boom.Events.Any(x => x.Kind == "clear_reagents"), "inherited clear and temperature hook");

        var guarded = Rx("/datum/chemical_reaction/guarded", Map(("/datum/reagent/a", 1m)),
            Map(("/datum/reagent/b", 2m)), hasCode: true,
            hooks: new() { ["on_reaction"] = "guarded:1" },
            bodies: new()
            {
                ["on_reaction"] = "/datum/chemical_reaction/guarded/on_reaction\n" +
                    "\tif(holder.has_reagent(/datum/reagent/stabilizing_agent))\n\t\treturn\n" +
                    "\tholder.remove_reagent(/datum/reagent/b, multiplier*2)"
            });
        var guardedCat = Cat([A, B, Rg(Stabilizer, "Stabilizer")], [guarded]);
        var guardedSim = Sim(guardedCat);
        guardedSim.Mix("/datum/reagent/a", 1m);
        Assert(guardedSim.Beaker.ItemList.Count == 0, "guarded hook removes product without stabilizer");
        var stabilized = Sim(guardedCat);
        stabilized.Mix(Stabilizer, 1m);
        stabilized.Mix("/datum/reagent/a", 1m);
        Assert(stabilized.Beaker.GetAmount("/datum/reagent/b") == 2m, "stabilizer stops guarded hook");

        var nitro = Rx("/datum/chemical_reaction/reagent_explosion/nitroglycerin",
            Map(("/datum/reagent/a", 1m)), Map(("/datum/reagent/b", 2m)), hasCode: true,
            hooks: new() { ["on_reaction"] = "nitro:1" },
            bodies: new()
            {
                ["on_reaction"] = "/datum/chemical_reaction/reagent_explosion/nitroglycerin/on_reaction\n\tif(holder.has_reagent(/datum/reagent/stabilizing_agent))\n\t\treturn\n\tholder.remove_reagent(/datum/reagent/nitroglycerin, multiplier*2)\n\t..()"
            });
        var nitroParent = explosionBase;
        // Родитель уже объявлен выше; отдельный каталог для проверки наследования
        // nitro -> reagent_explosion через ParentType.
        var nitroCat = Cat([A, B, Rg(Stabilizer, "Stabilizer"), Rg("/datum/reagent/nitroglycerin", "Nitroglycerin")],
            [nitroParent, nitro with { Fields = new Dictionary<string, string> { ["parent_type"] = "/datum/chemical_reaction/reagent_explosion" } }]);
        var nitroSim = Sim(nitroCat);
        nitroSim.Mix("/datum/reagent/a", 1m);
        Assert(nitroSim.Beaker.ItemList.Count == 0, "nitroglycerin explodes without stabilizer");
        var nitroStab = Sim(nitroCat);
        nitroStab.Mix(Stabilizer, 1m);
        nitroStab.Mix("/datum/reagent/a", 1m);
        Assert(nitroStab.Beaker.GetAmount("/datum/reagent/b") == 2m, "nitroglycerin stays stabilized");

        // Вода в кислой смеси (pH<2): часть реагентов уходит в дым, вода не добавляется.
        var acid = Rg("/datum/reagent/acid", "Acid", ph: 0m);
        var water = Rg(Water, "Water");
        var acidCat = Cat([acid, water], []);
        var acidSim = Sim(acidCat, energy: 100m);
        acidSim.Mix("/datum/reagent/acid", 10m);
        acidSim.SetAmount(10);
        Assert(acidSim.Dispense(Water), "water dispense action consumes energy");
        Assert(acidSim.Beaker.GetAmount("/datum/reagent/acid") == 8m &&
            acidSim.Beaker.GetAmount(Water) == 0m, "acid-water smoke special case");
        Assert(acidSim.Events.Any(x => x.Kind == "acid_water_smoke"), "acid-water event");
        Assert(acidSim.Energy == 90m, "water special case still spends energy");

        // Буферный реагент с REAGENT_FORCEONNEW: on_new меняет pH и тратит себя.
        var weakAcid = Rg("/datum/reagent/x", "X", ph: 2m);
        var basicBuffer = Rg("/datum/reagent/fermi/basic_buffer", "Basic buffer", ph: 14m, flags: 32,
            fields: new() { ["strength"] = "1.5" }, numbers: Numbers(("strength", 1.5m)));
        var bufferCat = Cat([weakAcid, basicBuffer], []);
        var bufferSim = Sim(bufferCat);
        bufferSim.Mix("/datum/reagent/x", 10m);
        bufferSim.Mix("/datum/reagent/fermi/basic_buffer", 2m);
        Assert(bufferSim.Beaker.GetAmount("/datum/reagent/x") == 10m &&
            bufferSim.Beaker.Find("/datum/reagent/fermi/basic_buffer") is null, "buffer consumed");
        Assert(Math.Abs(bufferSim.Beaker.PH - 7m) < 0.0001m, "buffer shifts pH by on_new formula");

        // Износ PH_WEAK посуды: pH<1.5 запускает process(), тик уменьшает прочность.
        var beakerSim = Sim(Cat([acid], []), energy: 100m);
        beakerSim.Mix("/datum/reagent/acid", 10m);
        Assert(beakerSim.Container!.Processing, "pH check starts container processing");
        decimal healthBefore = beakerSim.Container.Health;
        beakerSim.Tick(1);
        Assert(beakerSim.Container.Health < healthBefore, "container damaged per tick");
    }

    private static Reaction FermiRecipe(string path, Dictionary<string, decimal> inputs,
        Dictionary<string, decimal> results, decimal tempMin = 200m, decimal tempMax = 300m,
        decimal explodeTemp = 900m, decimal phMin = 5m, decimal phMax = 9m, decimal phLimit = 2m,
        decimal curveT = 1m, decimal curvePH = 1m, decimal thermic = 0m, decimal ion = 0m,
        decimal rate = 100m, decimal purityMin = 0.15m, decimal clearConversion = 0m)
    {
        return Rx(path, inputs, results, numbers: Numbers(
            ("FermiChem", 1m), ("OptimalTempMin", tempMin), ("OptimalTempMax", tempMax),
            ("ExplodeTemp", explodeTemp), ("OptimalpHMin", phMin), ("OptimalpHMax", phMax),
            ("ReactpHLim", phLimit), ("CurveSharpT", curveT), ("CurveSharppH", curvePH),
            ("ThermicConstant", thermic), ("HIonRelease", ion), ("RateUpLim", rate),
            ("PurityMin", purityMin), ("clear_conversion", clearConversion)));
    }

    private static void FermiProcessing()
    {
        const string Prod = "/datum/reagent/product";
        var prod = Rg(Prod, "Product");
        var recipe = FermiRecipe("/datum/chemical_reaction/fermi_test",
            Map(("/datum/reagent/a", 1m), ("/datum/reagent/b", 1m)), Map((Prod, 2m)));
        var cat = Cat([A, B, prod], [recipe]);
        var sim = Sim(cat);
        sim.Mix("/datum/reagent/a", 1m);
        sim.Mix("/datum/reagent/b", 1m);
        Assert(sim.FermiActive && sim.Beaker.GetAmount(Prod) == 0m, "Fermi starts without instant product");
        sim.AdvanceFermi(10);
        Assert(!sim.FermiActive && sim.Beaker.GetAmount(Prod) == 2m &&
            sim.Beaker.ItemList.Count == 1, "Fermi completes in one tick");
        Assert(sim.Events.Any(x => x.Kind == "fermi_start") && sim.Events.Any(x => x.Kind == "fermi_end"),
            "Fermi events");

        // Перегрев на старте: температура выше ExplodeTemp очищает ёмкость.
        var hotRecipe = FermiRecipe("/datum/chemical_reaction/fermi_hot",
            Map(("/datum/reagent/a", 1m), ("/datum/reagent/b", 1m)), Map((Prod, 2m)), explodeTemp: 250m);
        var hotSim = Sim(Cat([A, B, prod], [hotRecipe]));
        hotSim.Mix("/datum/reagent/a", 1m);
        hotSim.Mix("/datum/reagent/b", 1m);
        Assert(hotSim.Beaker.ItemList.Count == 0 && hotSim.Events.Any(x => x.Kind == "fermi_explode"),
            "Fermi start overheat clears mixture");

        // Слишком низкая чистота после шага -> FermiExplode.
        var impureRecipe = FermiRecipe("/datum/chemical_reaction/fermi_impure",
            Map(("/datum/reagent/a", 1m), ("/datum/reagent/b", 1m)), Map((Prod, 2m)), purityMin: 1.5m);
        var impureSim = Sim(Cat([A, B, prod], [impureRecipe]));
        impureSim.Mix("/datum/reagent/a", 1m);
        impureSim.Mix("/datum/reagent/b", 1m);
        impureSim.AdvanceFermi(10);
        Assert(impureSim.Beaker.ItemList.Count == 0 && impureSim.Events.Any(x => x.Kind == "fermi_explode"),
            "Fermi purity threshold explosion");

        // clear_conversion=REACTION_CLEAR_INVERSE: нечистый продукт заменяется inverse_chem.
        const string weak = "/datum/reagent/weak";
        var weakReagent = Rg(weak, "Weak", fields: new() { ["inverse_chem"] = "/datum/reagent/product" },
            numbers: Numbers(("inverse_chem_val", 0.9m)));
        // A(pH 7)+B(pH 10) дают pH 8.5; окно 9..10, ReactpHLim=3 =>
        // deltapH=(2.5/3)^1=0.8333, чистота ниже порога 0.9.
        var conversionRecipe = FermiRecipe("/datum/chemical_reaction/fermi_inverse",
            Map(("/datum/reagent/a", 1m), ("/datum/reagent/b", 1m)), Map((weak, 2m)),
            tempMin: 200m, tempMax: 300m, phMin: 9m, phMax: 10m, phLimit: 3m, clearConversion: 2m);
        var conversionSim = Sim(Cat([A, B, weakReagent, prod], [conversionRecipe]));
        conversionSim.Mix("/datum/reagent/a", 1m);
        conversionSim.Mix("/datum/reagent/b", 1m);
        conversionSim.AdvanceFermi(10);
        Assert(conversionSim.Beaker.GetAmount(weak) == 0m &&
            conversionSim.Beaker.GetAmount("/datum/reagent/product") == 2m,
            "Fermi clear_conversion inverse");
    }

    private static void StorageAndTransfers()
    {
        var cat = Cat([A, B, C], []);
        var sim = Sim(cat, energy: 100m);
        sim.SetAmount(10);
        Assert(sim.Dispense("/datum/reagent/a"), "dispense a 10");
        sim.SetAmount(5);
        Assert(sim.Store("/datum/reagent/a"), "store a 5");
        Assert(sim.Beaker.GetAmount("/datum/reagent/a") == 5m &&
            sim.Storage.GetAmount("/datum/reagent/a") == 5m, "store volumes");
        Assert(sim.Storage.Temperature == 300m, "storage receives source temperature");
        Assert(sim.Unstore("/datum/reagent/a"), "unstore a 5");
        Assert(sim.Beaker.GetAmount("/datum/reagent/a") == 10m && sim.Storage.TotalVolume == 0m, "unstore volume");
        Assert(sim.StoreAll() && sim.Beaker.TotalVolume == 0m && sim.Storage.GetAmount("/datum/reagent/a") == 10m,
            "store_all");
        Assert(sim.UnstoreAll() && sim.Beaker.GetAmount("/datum/reagent/a") == 10m && sim.Storage.TotalVolume == 0m,
            "unstore_all");
        Assert(!sim.ClearStorage(), "empty storage clear rejected");
        sim.SetAmount(10);
        sim.Store("/datum/reagent/a");
        Assert(sim.ClearStorage() && sim.Storage.TotalVolume == 0m, "clear_storage");

        // unstore запускает реакции после переноса всей порции.
        var reaction = Rx("/datum/chemical_reaction/ab_c",
            Map(("/datum/reagent/a", 1m), ("/datum/reagent/b", 1m)), Map(("/datum/reagent/c", 2m)));
        var reactive = Sim(Cat([A, B, C], [reaction]), energy: 100m);
        reactive.SetAmount(5);
        reactive.Dispense("/datum/reagent/a");
        reactive.Store("/datum/reagent/a");
        reactive.Dispense("/datum/reagent/b");
        Assert(reactive.Beaker.GetAmount("/datum/reagent/b") == 5m, "b dispensed before unstore");
        Assert(reactive.Unstore("/datum/reagent/a"), "unstore a");
        Assert(reactive.Beaker.GetAmount("/datum/reagent/c") == 10m && reactive.Beaker.ItemList.Count == 1,
            "unstore reacts after transfer");

        // remove_all удаляет пропорционально и сбрасывает pH.
        var removal = Sim(Cat([A, B], []));
        removal.Mix("/datum/reagent/a", 10m);
        removal.Mix("/datum/reagent/b", 10m);
        Assert(removal.Remove(10m), "remove 10");
        Assert(removal.Beaker.GetAmount("/datum/reagent/a") == 5m &&
            removal.Beaker.GetAmount("/datum/reagent/b") == 5m && removal.Beaker.PH == 7m,
            "proportional remove_all");
    }
}
