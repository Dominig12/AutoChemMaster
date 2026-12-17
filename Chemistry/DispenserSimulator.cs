namespace AutoChemMaster.Chemistry;

/// <summary>
/// Один химраздатчик и одна вставленная в него ёмкость. Моделирует
/// ui_act(dispense/dispense_ph/remove/store/unstore/...), энергию, апгрейды,
/// реакции в мензурке и отложенный process() FermiChem.
/// </summary>
public sealed class DispenserSimulator
{
    private readonly SimulationEngine engine;
    private readonly Dictionary<string, Reagent> available;
    private readonly List<string> availableOrder;

    public ChemistryCatalog Catalog { get; }
    public SimSetup Setup { get; }
    public LiquidHolder Beaker { get; }
    public LiquidHolder Storage { get; }
    public ContainerSim? Container { get; }
    public int Amount { get; private set; }
    public decimal Energy { get; private set; }
    public decimal MaxEnergy { get; }
    public decimal Powerefficiency { get; }
    public decimal RechargeAmount { get; }
    public int RechargeInterval { get; }
    public int Manipulator { get; }
    public int MatterBin { get; }
    public int Capacitor { get; }
    public bool Emagged { get; }
    public int DispenseUnit { get; }
    public bool CanStore { get; }
    public int TickCount { get; private set; }
    public int RechargeCounter { get; private set; }
    public int FermiProcessTicks { get; private set; }
    public bool FermiActive => Beaker.FermiIsReacting;
    public IReadOnlyList<SimEvent> Events => engine.Events;
    public IReadOnlyList<string> Warnings => engine.Warnings;

    private DispenserSimulator(ChemistryCatalog catalog, SimSetup setup, DispenserDefinition dispenser,
        BeakerDefinition beakerDef, SimulationEngine engine, LiquidHolder beaker, LiquidHolder storage,
        Dictionary<string, Reagent> available, List<string> availableOrder,
        decimal energy, decimal maxEnergy, decimal powerefficiency, decimal rechargeAmount,
        int rechargeInterval, int manipulator, int matterBin, int capacitor, bool emagged,
        int dispenseUnit, bool canStore, int amount)
    {
        Catalog = catalog;
        Setup = setup;
        this.engine = engine;
        this.available = available;
        this.availableOrder = availableOrder;
        Beaker = beaker;
        Storage = storage;
        Container = beaker.Container;
        Energy = energy;
        MaxEnergy = maxEnergy;
        Powerefficiency = powerefficiency;
        RechargeAmount = rechargeAmount;
        RechargeInterval = rechargeInterval;
        Manipulator = manipulator;
        MatterBin = matterBin;
        Capacitor = capacitor;
        Emagged = emagged;
        DispenseUnit = dispenseUnit;
        CanStore = canStore;
        Amount = amount;
    }

    public static DispenserSimulator Create(ChemistryCatalog catalog, SimSetup setup)
    {
        if (setup is null) throw new PlanningException("Не заданы параметры симулятора.");
        if (setup.Manipulator is < 1 or > 5 || setup.MatterBin is < 1 or > 5 || setup.Capacitor is < 1 or > 5)
            throw new PlanningException("Уровни деталей должны быть от 1 до 5.");
        if (setup.Energy < 0m || setup.Energy > 1_000_000m ||
            (setup.MaxEnergy is decimal maxSetup && (maxSetup < setup.Energy || maxSetup > 1_000_000m)))
            throw new PlanningException("Проверьте запас и максимум энергии.");
        var dispenser = catalog.Dispensers.FirstOrDefault(x => x.Path == setup.Dispenser)
            ?? throw new PlanningException("Выберите раздатчик из текущего билда.");
        var beakerDef = catalog.Beakers.FirstOrDefault(x => x.Path == setup.Beaker)
            ?? throw new PlanningException("Выберите ёмкость из текущего билда.");
        if (beakerDef.NoReact || beakerDef.Prefilled)
            throw new PlanningException("Выберите пустую ёмкость, поддерживающую реакции.");
        var engine = new SimulationEngine(catalog);
        decimal Constant(string key, decimal fallback) =>
            catalog.Constants.TryGetValue(key, out var value) ? value : fallback;
        decimal DispenserNumber(string key, decimal fallback) =>
            dispenser.Numbers.TryGetValue(key, out var value) ? value : Constant(key, fallback);

        decimal baseStorage = Constant("CHEM_DISPENSER_BASE_STORAGE", 200m);
        decimal efficiencyPerRating = Constant("CHEM_DISPENSER_EFFICIENCY_PER_RATING", 0.0166666666m);
        decimal baseEfficiency = DispenserNumber("powerefficiency",
            Constant("CHEM_DISPENSER_BASE_EFFICIENCY", 0.0666666m));
        decimal powerefficiency = ThermalModel.Quantize(baseEfficiency + efficiencyPerRating * setup.MatterBin, 0.01m);
        decimal storageCapacity = baseStorage * setup.MatterBin;
        decimal baseRecharge = DispenserNumber("recharge_amount", Constant("CHEM_DISPENSER_BASE_RECHARGE", 300m));
        decimal rechargeAmount = baseRecharge * setup.Capacitor;
        int rechargeInterval = (int)Constant("CHEM_DISPENSER_RECHARGE_INTERVAL", 4m);
        int manipulator = setup.Manipulator;
        int dispenseUnit = manipulator switch { <= 1 => 5, 2 => 3, 3 => 2, _ => 1 };

        var order = new List<string>();
        void Include(string key)
        {
            foreach (var path in dispenser.Reagents.GetValueOrDefault(key) ?? [])
                if (!order.Contains(path, StringComparer.Ordinal)) order.Add(path);
        }
        Include("dispensable_reagents");
        if (manipulator > 1) Include("upgrade_reagents");
        if (manipulator > 2) Include("upgrade_reagents2");
        if (manipulator > 3) Include("upgrade_reagents3");
        if (manipulator > 4) Include("upgrade_reagents4");
        if (setup.Emagged) Include("emagged_reagents");
        var available = new Dictionary<string, Reagent>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var path in order)
        {
            var reagent = catalog.Reagents.FirstOrDefault(x => x.Path == path);
            if (reagent is null) missing.Add(path);
            else available[path] = reagent;
        }
        if (missing.Count > 0)
            throw new PlanningException("В каталоге нет реагентов раздатчика: " + string.Join(", ", missing.Take(5)));
        if (available.Count == 0) throw new PlanningException("У раздатчика нет доступных реагентов.");

        var beaker = new LiquidHolder(engine, beakerDef.Name, beakerDef.Volume, noReact: false, atomType: beakerDef.Path)
        {
            Container = new ContainerSim(engine, beakerDef)
        };
        var storage = new LiquidHolder(engine, "storage", storageCapacity, noReact: true, atomType: dispenser.Path);
        int baseAmount = (int)Math.Floor(DispenserNumber("amount", 30m));
        int amount = Math.Max(1, Math.Min(baseAmount, (int)Math.Floor(beakerDef.Volume)));
        bool canStore = DispenserNumber("canStore", 1m) != 0m;
        decimal maxEnergy = setup.MaxEnergy ?? setup.Energy;
        return new DispenserSimulator(catalog, setup, dispenser, beakerDef, engine, beaker, storage,
            available, order, setup.Energy, maxEnergy, powerefficiency, rechargeAmount,
            rechargeInterval, manipulator, setup.MatterBin, setup.Capacitor, setup.Emagged,
            dispenseUnit, canStore, amount);
    }

    public bool HasReagentAvailable(string input)
    {
        return TryResolveAvailable(input, out _, out _);
    }

    private bool TryResolveAvailable(string input, out string path, out Reagent reagent)
    {
        path = "";
        reagent = null!;
        if (string.IsNullOrWhiteSpace(input)) return false;
        string text = input.Trim();
        if (available.TryGetValue(text, out var byPath))
        {
            path = text;
            reagent = byPath;
            return true;
        }
        foreach (var pair in available)
        {
            if (string.Equals(pair.Value.Key, text, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pair.Value.Name, text, StringComparison.OrdinalIgnoreCase))
            {
                path = pair.Key;
                reagent = pair.Value;
                return true;
            }
        }
        // В сценариях допустимы type path из каталога, даже если имя/ключ различаются.
        if (Catalog.Reagents.FirstOrDefault(x => x.Path == text) is { } catalogReagent &&
            available.TryGetValue(catalogReagent.Path, out var direct))
        {
            path = catalogReagent.Path;
            reagent = direct;
            return true;
        }
        return false;
    }

    private bool ResolveAnyReagent(string input, out Reagent reagent)
    {
        reagent = null!;
        if (string.IsNullOrWhiteSpace(input)) return false;
        string text = input.Trim();
        reagent = Catalog.Reagents.FirstOrDefault(x =>
            x.Path == text ||
            string.Equals(x.Key, text, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(x.Name, text, StringComparison.OrdinalIgnoreCase))!;
        return reagent is not null;
    }

    private void Reject(string action, string detail, string? reagent = null) =>
        engine.RecordEvent("rejected", reagent: reagent, detail: $"{action}: {detail}");

    public void SetAmount(int inputAmount)
    {
        if (inputAmount <= 1) Amount = Math.Max(inputAmount, 1);
        else if (inputAmount % 5 == 0) Amount = inputAmount;
        else
        {
            inputAmount -= inputAmount % DispenseUnit;
            Amount = inputAmount == 0 ? DispenseUnit : inputAmount;
        }
    }

    private bool CanOperateBeaker()
    {
        if (Container?.Destroyed == true)
        {
            Reject("beaker", "ёмкость разрушена");
            return false;
        }
        return true;
    }

    public bool Dispense(string reagentInput, decimal? amountOverride = null)
    {
        if (!CanOperateBeaker()) return false;
        if (!TryResolveAvailable(reagentInput, out var path, out _))
        {
            Reject("dispense", "реагент недоступен в этом раздатчике", reagentInput);
            return false;
        }
        decimal amount = amountOverride ?? Amount;
        decimal free = Beaker.Capacity - Beaker.TotalVolume;
        if (amount <= 0m || free <= 0m)
        {
            Reject("dispense", "нет места в ёмкости или нулевая доза", path);
            return false;
        }
        // ui_act: actual = min(amount, (cell.charge*powerefficiency)*10, free),
        // затем cell.use(actual/powerefficiency). При actual > energy ячейка
        // не отдаёт заряд, поэтому команда отклоняется целиком.
        decimal actual = Math.Min(amount, Energy * 10m);
        actual = Math.Min(actual, free);
        if (actual <= 0m || actual > Energy + 0.0000001m)
        {
            Reject("dispense", "недостаточно энергии", path);
            return false;
        }
        Energy -= actual;
        Beaker.AddReagent(path, actual);
        engine.RecordEvent("dispense", reagent: path, amount: actual);
        return true;
    }

    public bool DispensePH(string type)
    {
        if (!CanOperateBeaker()) return false;
        bool acid = string.Equals(type, "acid", StringComparison.OrdinalIgnoreCase);
        if (!acid && !string.Equals(type, "base", StringComparison.OrdinalIgnoreCase))
        {
            Reject("dispense_ph", "ожидается acid или base");
            return false;
        }
        string? bestPath = null;
        decimal bestPH = acid ? decimal.MaxValue : decimal.MinValue;
        foreach (var path in availableOrder)
        {
            if (!available.TryGetValue(path, out var reagent) || reagent.PH is not decimal ph) continue;
            if (acid ? ph < bestPH : ph > bestPH)
            {
                bestPH = ph;
                bestPath = path;
            }
        }
        if (bestPath is null)
        {
            Reject("dispense_ph", "нет подходящего реагента");
            return false;
        }
        if (Beaker.Capacity - Beaker.TotalVolume < 1m)
        {
            Reject("dispense_ph", "ёмкость заполнена", bestPath);
            return false;
        }
        if (Energy < 1m)
        {
            Reject("dispense_ph", "недостаточно энергии", bestPath);
            return false;
        }
        Energy -= 1m;
        Beaker.AddReagent(bestPath, 1m);
        engine.RecordEvent("dispense_ph", reagent: bestPath, amount: 1m, detail: acid ? "acid" : "base");
        return true;
    }

    public bool Mix(string reagentInput, decimal amount, decimal temperature = 300m, decimal purity = 1m)
    {
        if (!CanOperateBeaker()) return false;
        if (!ResolveAnyReagent(reagentInput, out var reagent))
        {
            Reject("mix", "реагент не найден в каталоге", reagentInput);
            return false;
        }
        if (amount <= 0m || temperature < 0m || temperature > 10000m || purity < 0m || purity > 1m)
        {
            Reject("mix", "некорректные объём, температура или чистота", reagent.Path);
            return false;
        }
        decimal free = Beaker.Capacity - Beaker.TotalVolume;
        if (free <= 0m)
        {
            Reject("mix", "переполнение ёмкости", reagent.Path);
            return false;
        }
        decimal actual = Math.Min(amount, free);
        Beaker.AddReagent(reagent.Path, actual, reagTemp: temperature, purity: purity);
        engine.RecordEvent("mix", reagent: reagent.Path, amount: actual, detail: $"T={temperature:0.###} purity={purity:0.###}");
        return true;
    }

    public bool Remove(decimal? amount = null)
    {
        if (!CanOperateBeaker()) return false;
        if (Beaker.TotalVolume <= 0m) return false;
        decimal target = amount ?? Beaker.TotalVolume;
        if (target <= 0m)
        {
            Reject("remove", "нулевой объём");
            return false;
        }
        Beaker.RemoveAll(target);
        engine.RecordEvent("remove", amount: target);
        return true;
    }

    public bool Store(string reagentInput, decimal? amountOverride = null)
    {
        if (!CanOperateBeaker()) return false;
        if (Beaker.FermiIsReacting)
        {
            Reject("store", "идёт Fermi-реакция", reagentInput);
            return false;
        }
        if (!ResolveAnyReagent(reagentInput, out var reagent))
        {
            Reject("store", "реагент не найден", reagentInput);
            return false;
        }
        var item = Beaker.Find(reagent.Path);
        if (item is null)
        {
            Reject("store", "реагента нет в ёмкости", reagent.Path);
            return false;
        }
        decimal free = Storage.Capacity - Storage.TotalVolume;
        if (free <= 0m)
        {
            Reject("store", "хранилище заполнено", reagent.Path);
            return false;
        }
        decimal potential = Math.Min(amountOverride ?? Amount, Math.Min(item.Volume, free));
        if (potential <= 0m) return false;
        Beaker.TransIdTo(Storage, reagent.Path, potential);
        engine.RecordEvent("store", reagent: reagent.Path, amount: potential);
        return true;
    }

    public bool Unstore(string reagentInput, decimal? amountOverride = null)
    {
        if (!CanOperateBeaker()) return false;
        if (!ResolveAnyReagent(reagentInput, out var reagent))
        {
            Reject("unstore", "реагент не найден", reagentInput);
            return false;
        }
        var item = Storage.Find(reagent.Path);
        if (item is null)
        {
            Reject("unstore", "реагента нет в хранилище", reagent.Path);
            return false;
        }
        decimal amount = Math.Min(amountOverride ?? Amount, item.Volume);
        if (amount <= 0m) return false;
        decimal moved = Storage.TransIdTo(Beaker, reagent.Path, amount);
        engine.RecordEvent("unstore", reagent: reagent.Path, amount: moved);
        return moved > 0m;
    }

    public bool StoreAll()
    {
        if (!CanOperateBeaker()) return false;
        if (!CanStore)
        {
            Reject("store_all", "хранилище отключено");
            return false;
        }
        if (Beaker.FermiIsReacting)
        {
            Reject("store_all", "идёт Fermi-реакция");
            return false;
        }
        if (Beaker.TotalVolume <= 0m) return false;
        decimal amount = Beaker.TotalVolume;
        Beaker.TransTo(Storage, amount, noReact: true);
        engine.RecordEvent("store_all", amount: amount);
        return true;
    }

    public bool UnstoreAll()
    {
        if (!CanOperateBeaker()) return false;
        if (Storage.TotalVolume <= 0m) return false;
        decimal amount = Storage.TotalVolume;
        Storage.TransTo(Beaker, amount);
        engine.RecordEvent("unstore_all", amount: amount);
        return true;
    }

    public bool ClearStorage()
    {
        if (Storage.TotalVolume <= 0m) return false;
        decimal amount = Storage.TotalVolume;
        Storage.RemoveAll(amount);
        engine.RecordEvent("clear_storage", amount: amount);
        return true;
    }

    /// <summary>Один тик симулятора: process() FermiChem, износ посуды, зарядка.</summary>
    public void Tick(int ticks = 1)
    {
        if (ticks < 0) throw new PlanningException("Число тиков не может быть отрицательным.");
        for (int i = 0; i < ticks; i++)
        {
            TickCount++;
            if (Beaker.FermiIsReacting)
            {
                FermiProcessTicks++;
                engine.ProcessFermiTick(Beaker);
            }
            Container?.ProcessTick(Beaker);
            if (RechargeCounter >= RechargeInterval)
            {
                Energy = Math.Min(MaxEnergy, Energy + RechargeAmount * Powerefficiency);
                RechargeCounter = 0;
            }
            else
            {
                RechargeCounter++;
            }
        }
    }

    /// <summary>Крутит process() только для активной Fermi-реакции.</summary>
    public int AdvanceFermi(int maxTicks = 240)
    {
        if (maxTicks < 0) throw new PlanningException("Лимит тиков не может быть отрицательным.");
        int done = 0;
        while (Beaker.FermiIsReacting && done < maxTicks)
        {
            FermiProcessTicks++;
            engine.ProcessFermiTick(Beaker);
            done++;
        }
        if (Beaker.FermiIsReacting)
            engine.WarnOnce($"Fermi-реакция {Beaker.FermiReaction?.Path} не завершилась за {maxTicks} тиков.");
        return done;
    }

    public SimSnapshot Snapshot()
    {
        var result = new SimSnapshot(
            Setup.Dispenser, Setup.Beaker,
            Beaker.Contents.ToArray(), Storage.Contents.ToArray(),
            Beaker.TotalVolume, Beaker.PH, Beaker.Temperature,
            Container?.Health ?? 0m, Container?.Destroyed ?? false,
            Storage.TotalVolume, Storage.PH, Storage.Temperature, Storage.Capacity,
            Amount, Energy, MaxEnergy, Emagged, Manipulator, MatterBin, Capacitor,
            Beaker.FermiIsReacting, Beaker.FermiReaction?.Path, TickCount);
        return result;
    }

    public SimResult Result()
    {
        var warnings = new List<string>(engine.Warnings);
        if (Container is { Destroyed: false })
        {
            if (Container.PHWeak && (Beaker.PH < 1.5m || Beaker.PH > 12.5m))
                warnings.Add("Ёмкость чувствительна к pH: при таком pH она будет повреждена.");
            if (Container.TempWeak && Beaker.Temperature >= 444m)
                warnings.Add("Ёмкость чувствительна к нагреву от 444 K: проверьте материал.");
        }
        return new SimResult(Snapshot(), engine.Events.ToArray(), warnings.Distinct().ToArray());
    }

    public SimResult RunScenario(SimScenario scenario, CancellationToken cancellationToken = default)
    {
        if (scenario is null || scenario.Setup != Setup)
            throw new PlanningException("Сценарий относится к другому раздатчику или пуст.");
        foreach (var action in scenario.Actions ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            RunAction(action);
            if (scenario.AutoAdvanceFermi && Beaker.FermiIsReacting)
                AdvanceFermi();
        }
        return Result();
    }

    public bool RunAction(SimAction action)
    {
        if (action is null) return false;
        string name = (action.Action ?? "").Trim().ToLowerInvariant();
        return name switch
        {
            "amount" => RunAmount(action),
            "dispense" => Dispense(action.Reagent ?? "", action.Amount),
            "dispense_ph" => DispensePH(action.Type ?? ""),
            "mix" or "add" => Mix(action.Reagent ?? "", action.Amount ?? 0m,
                action.Temperature ?? 300m, action.Purity ?? 1m),
            "remove" => Remove(action.Amount),
            "store" => Store(action.Reagent ?? "", action.Amount),
            "unstore" => Unstore(action.Reagent ?? "", action.Amount),
            "store_all" => StoreAll(),
            "unstore_all" => UnstoreAll(),
            "clear_storage" => ClearStorage(),
            "tick" => RunTick(action),
            "advance" => RunAdvance(action),
            _ => RejectUnknown(name)
        };
    }

    private bool RunAmount(SimAction action)
    {
        int target = action.Target ?? (action.Amount is decimal amount ? (int)amount : 0);
        SetAmount(target);
        engine.RecordEvent("amount", amount: Amount);
        return true;
    }

    private bool RunTick(SimAction action)
    {
        Tick(action.Ticks ?? 1);
        return true;
    }

    private bool RunAdvance(SimAction action)
    {
        AdvanceFermi(action.Ticks ?? 240);
        return true;
    }

    private bool RejectUnknown(string name)
    {
        Reject("unknown", $"неизвестное действие '{name}'");
        return false;
    }
}
