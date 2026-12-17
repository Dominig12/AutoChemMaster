using System.Text.RegularExpressions;

namespace AutoChemMaster.Chemistry;

internal sealed class SimReagentInstance
{
    public required string Path;
    public required string Name;
    public decimal Volume;
    public decimal Purity;
    public decimal PH;
    public decimal SpecificHeat;
    public long Flags;
}

/// <summary>
/// Модель сосуда с реагентом: повторяет /datum/reagents из holder.dm для
/// жидкостной химии. Реакции и особые хуки передаются в SimulationEngine.
/// </summary>
public sealed class LiquidHolder
{
    internal readonly SimulationEngine Engine;
    internal readonly List<SimReagentInstance> ItemList = new();

    public string Name { get; }
    public decimal Capacity { get; internal set; }
    public bool NoReact { get; }
    public string? AtomType { get; }
    public bool IsFood { get; }
    public ContainerSim? Container { get; internal set; }

    public decimal TotalVolume { get; private set; }
    public decimal PH { get; internal set; }
    /// <summary>Поле chem_temp в DM: температура содержимого сосуда.</summary>
    public decimal Temperature { get; internal set; }

    internal bool FermiIsReacting { get; set; }
    internal Reaction? FermiReaction { get; set; }
    internal decimal FermiTargetVol { get; set; }
    internal decimal FermiReactedVol { get; set; }
    internal int FermiTicks { get; set; }

    internal LiquidHolder(SimulationEngine engine, string name, decimal capacity, bool noReact, string? atomType, bool isFood = false)
    {
        Engine = engine;
        Name = name;
        Capacity = capacity;
        NoReact = noReact;
        AtomType = atomType;
        IsFood = isFood;
        PH = engine.NormalPH;
        Temperature = 150m; // /datum/reagents/var/chem_temp = 150
    }

    public IReadOnlyList<SimReagentState> Contents =>
        ItemList.Select(x => new SimReagentState(x.Path, x.Volume, x.Purity)).ToArray();

    internal SimReagentInstance? Find(string path) => ItemList.FirstOrDefault(x => x.Path == path);

    internal SimReagentInstance[] SnapshotItems() => ItemList.ToArray();

    public decimal GetAmount(string path)
    {
        var item = Find(path);
        return item is null ? 0m : ThermalModel.Quantize(item.Volume);
    }

    public bool HasReagent(string path, decimal amount = -1m)
    {
        var item = Find(path);
        if (item is null) return false;
        if (amount <= 0m) return true;
        return ThermalModel.Quantize(item.Volume) >= amount;
    }

    internal void UpdateTotal()
    {
        TotalVolume = 0m;
        for (int i = 0; i < ItemList.Count;)
        {
            var item = ItemList[i];
            if (item.Volume <= 0m || (item.Volume < 0.01m && !FermiIsReacting))
            {
                ItemList.RemoveAt(i);
                continue;
            }
            TotalVolume += item.Volume;
            i++;
        }
        if (ItemList.Count == 0 || TotalVolume <= 0m) PH = Engine.NormalPH;
    }

    internal void DelReagent(string path)
    {
        int index = ItemList.FindIndex(x => x.Path == path);
        if (index < 0) return;
        ItemList.RemoveAt(index);
        UpdateTotal();
    }

    internal void ClearReagents()
    {
        ItemList.Clear();
        TotalVolume = 0m;
        PH = Engine.NormalPH;
    }

    internal bool AddReagent(string path, decimal amount, decimal reagTemp = 300m, decimal purity = 1m,
        decimal? otherPH = null, bool noReact = false, bool ignorePH = false)
    {
        if (amount == 0m || amount < Engine.Quantum) return false;
        if (!Engine.Reagents.TryGetValue(path, out var meta))
        {
            Engine.WarnOnce($"add_reagent: неизвестный реагент {path}");
            return false;
        }

        // holder.dm:add_reagent — особая реакция воды в кислоте (не еда).
        if (path == "/datum/reagent/water" && !noReact && !IsFood && PH < 2m && ItemList.Count > 0)
            return AcidWaterSmoke(amount);

        var metaPH = meta.PH ?? Engine.NormalPH;
        if (PH == 0m) otherPH = metaPH;
        UpdateTotal();
        decimal cachedTotal = TotalVolume;
        if (cachedTotal + amount > Capacity)
        {
            amount = Capacity - cachedTotal;
            if (amount <= 0m) return false;
        }
        decimal newTotal = cachedTotal + amount;
        decimal cachedTemp = Temperature;
        decimal cachedPH = PH;

        // Смешивание температур: точная формула holder.dm/add_reagent.
        decimal specificHeat = 0m, thermalEnergy = 0m;
        foreach (var existing in ItemList)
        {
            specificHeat += existing.SpecificHeat * (existing.Volume / newTotal);
            thermalEnergy += existing.SpecificHeat * existing.Volume * cachedTemp;
        }
        decimal addedHeat = meta.SpecificHeat ?? Engine.DefaultSpecificHeat;
        specificHeat += addedHeat * (amount / newTotal);
        thermalEnergy += addedHeat * amount * reagTemp;
        Temperature = thermalEnergy / (specificHeat * newTotal);

        if (ignorePH)
            PH = ((cachedPH * cachedTotal) + ((otherPH ?? 0m) * amount)) / (cachedTotal + amount);
        else
            PH = ((cachedPH * cachedTotal) + (metaPH * amount)) / (cachedTotal + amount);
        Container?.CheckPH(this);

        foreach (var existing in ItemList)
        {
            if (existing.Path != path) continue;
            existing.Volume += ThermalModel.Quantize(amount);
            existing.Purity = ((existing.Purity * existing.Volume) + (purity * amount)) / (existing.Volume + amount);
            UpdateTotal();
            if (!noReact) Engine.HandleReactions(this);
            return true;
        }

        var instance = new SimReagentInstance
        {
            Path = path,
            Name = meta.Name,
            Volume = ThermalModel.Quantize(amount),
            Purity = purity,
            PH = metaPH,
            SpecificHeat = addedHeat,
            Flags = meta.Numbers.TryGetValue("chemical_flags", out var flags) ? (long)flags : 0L
        };
        ItemList.Add(instance);
        if ((instance.Flags & Engine.FlagForceOnNew) != 0)
            Engine.InvokeOnNew(this, instance, PH);
        UpdateTotal();
        if (!noReact) Engine.HandleReactions(this);
        return true;
    }

    /// <summary>
    /// holder.dm:1020-1053: при добавлении воды в кислоту (pH &lt; 2) часть
    /// каждого реагента уходит в кислотный дым, а сама вода не добавляется.
    /// </summary>
    private bool AcidWaterSmoke(decimal amount)
    {
        decimal portionTarget = amount / Engine.AcidWaterDivisor;
        decimal smokeLeft = 3000m;
        var moved = new List<string>();
        foreach (var item in ItemList.ToArray())
        {
            if (!ItemList.Contains(item)) continue;
            decimal portion = Math.Min(portionTarget, Math.Min(item.Volume, smokeLeft));
            if (portion < Engine.Quantum) continue;
            smokeLeft -= portion;
            moved.Add($"{item.Path}={portion:0.###}");
            // R.add_reagent(reagentgas.type, portion, no_react = TRUE) идёт в
            // отдельный дымовой держатель; на состав мензурки влияет только
            // remove_reagent(..., safety = TRUE).
            RemoveReagent(item.Path, portion, safety: true);
            if (ItemList.Count == 0) break;
        }
        Engine.RecordEvent("acid_water_smoke", reagent: "/datum/reagent/water", amount: amount,
            detail: moved.Count == 0 ? "пусто" : string.Join(", ", moved));
        return false;
    }

    internal bool RemoveReagent(string path, decimal amount, bool safety = false, bool ignorePH = false)
    {
        if (amount < 0m) return false;
        var item = Find(path);
        if (item is null) return false;
        if (!ignorePH && TotalVolume > 0m)
            PH = (((PH - item.PH) / TotalVolume) * amount) + PH;
        Container?.CheckPH(this);
        decimal clamped = Math.Clamp(amount, 0m, item.Volume);
        item.Volume -= clamped;
        UpdateTotal();
        if (TotalVolume <= 0m) PH = Engine.NormalPH;
        if (!safety) Engine.HandleReactions(this);
        return true;
    }

    internal decimal RemoveAll(decimal amount)
    {
        if (TotalVolume <= 0m) return 0m;
        decimal part = amount / TotalVolume;
        foreach (var item in ItemList.ToArray())
        {
            if (!ItemList.Contains(item)) continue;
            RemoveReagent(item.Path, item.Volume * part, safety: false, ignorePH: true);
        }
        PH = Engine.NormalPH;
        UpdateTotal();
        Engine.HandleReactions(this);
        return amount;
    }

    internal decimal TransIdTo(LiquidHolder target, string path, decimal amount, bool preserveData = true)
    {
        if (TotalVolume <= 0m || GetAmount(path) <= 0m) return 0m;
        if (amount < 0m) return 0m;
        if (GetAmount(path) < amount) amount = GetAmount(path);
        amount = Math.Min(amount, target.Capacity - target.TotalVolume);
        if (amount < 0m) amount = 0m;
        var current = Find(path);
        if (current is null) return 0m;
        target.AddReagent(current.Path, amount, reagTemp: Temperature, purity: current.Purity,
            otherPH: PH, noReact: true);
        RemoveReagent(current.Path, amount, safety: true);
        UpdateTotal();
        target.UpdateTotal();
        target.Engine.HandleReactions(target);
        return amount;
    }

    internal decimal TransTo(LiquidHolder target, decimal amount, decimal multiplier = 1m,
        bool preserveData = true, bool noReact = false)
    {
        if (TotalVolume <= 0m) return 0m;
        if (amount < 0m) return 0m;
        amount = Math.Min(Math.Min(amount, TotalVolume), target.Capacity - target.TotalVolume);
        if (amount < 0m) amount = 0m;
        decimal part = amount / TotalVolume;
        foreach (var item in ItemList.ToArray())
        {
            if (!ItemList.Contains(item)) continue;
            decimal transfer = item.Volume * part;
            if (transfer <= 0m) continue;
            target.AddReagent(item.Path, transfer * multiplier, reagTemp: Temperature,
                purity: item.Purity, otherPH: PH, noReact: true, ignorePH: true);
            RemoveReagent(item.Path, transfer, ignorePH: true);
        }
        UpdateTotal();
        target.UpdateTotal();
        if (!noReact)
        {
            target.Engine.HandleReactions(target);
            Engine.HandleReactions(this);
        }
        return amount;
    }

    internal void ExposeTemperature(decimal temperature, decimal coeff = 0.02m)
    {
        decimal delta = (temperature - Temperature) * coeff;
        if (delta > 0m) Temperature = Math.Min(Temperature + Math.Max(delta, 1m), temperature);
        else Temperature = Math.Max(Temperature + Math.Min(delta, -1m), temperature);
        Temperature = Math.Round(Temperature, 0, MidpointRounding.ToZero);
        Engine.HandleReactions(this);
    }

    internal void ResetFermi()
    {
        FermiIsReacting = false;
        FermiReaction = null;
        FermiTargetVol = 0m;
        FermiReactedVol = 0m;
    }
}

/// <summary>Состояние стеклянной/пластиковой посуды и её износ по pH/температуре.</summary>
public sealed class ContainerSim
{
    private readonly SimulationEngine engine;
    public string Path { get; }
    public string Name { get; }
    public bool PHWeak { get; }
    public bool TempWeak { get; }
    public decimal InitialHealth { get; }
    public decimal Health { get; internal set; }
    public bool Processing { get; internal set; }
    public bool Destroyed { get; internal set; }

    internal ContainerSim(SimulationEngine engine, BeakerDefinition definition)
    {
        this.engine = engine;
        Path = definition.Path;
        Name = definition.Name;
        PHWeak = definition.ContainerFlags.Contains("PH_WEAK", StringComparison.Ordinal);
        TempWeak = definition.ContainerFlags.Contains("TEMP_WEAK", StringComparison.Ordinal);
        InitialHealth = definition.Health is > 0m ? definition.Health.Value : 2m;
        Health = InitialHealth;
    }

    internal void CheckPH(LiquidHolder holder)
    {
        if (Destroyed) return;
        if (PHWeak)
        {
            if (holder.PH < 1.5m || holder.PH > 12.5m) Processing = true;
        }
        else if (holder.PH < -3m || holder.PH > 17m)
        {
            holder.PH = Math.Clamp(holder.PH, -3m, 17m);
            engine.RecordEvent("beaker_damaged", reagent: Path, amount: 1m, detail: "экстремальный pH");
            Health -= 1m;
            if (Health <= 0m) Destroy(holder, "экстремальный pH");
        }
    }

    internal void CheckTemperature(LiquidHolder holder)
    {
        if (!Destroyed && TempWeak && holder.Temperature >= 444m) Processing = true;
    }

    internal void ProcessTick(LiquidHolder holder)
    {
        if (Destroyed || !Processing) return;
        decimal damage = 0m;
        string? cause = null;
        if (PHWeak)
        {
            if (holder.PH < 2m) { damage = (2m - holder.PH) / 20m; cause = "экстремальный pH"; }
            else if (holder.PH > 12m) { damage = (holder.PH - 12m) / 20m; cause = "экстремальный pH"; }
        }
        if (TempWeak && holder.Temperature >= 444m)
        {
            decimal heat = (holder.Temperature / 444m) / 5m;
            damage += heat;
            cause = cause is null ? "высокая температура" : cause + " и высокая температура";
        }
        if (damage <= 0m)
        {
            Processing = false;
            return;
        }
        Health -= damage;
        decimal percent = InitialHealth > 0m ? Health / InitialHealth * 100m : 0m;
        if (percent <= 0m)
        {
            Destroy(holder, cause);
            return;
        }
        engine.RecordEvent("beaker_damaged", reagent: Path, amount: damage,
            detail: $"прочность {Health:0.###} ({Math.Max(0m, percent):0.#}%)");
    }

    private void Destroy(LiquidHolder holder, string? cause)
    {
        Destroyed = true;
        Processing = false;
        Health = Math.Min(Health, 0m);
        holder.ClearReagents();
        engine.RecordEvent("beaker_destroyed", reagent: Path, detail: cause);
        engine.WarnOnce($"Ёмкость {Name} {Path} расплавилась/разрушилась ({cause}).");
    }
}
