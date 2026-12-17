using System.Text.RegularExpressions;

namespace AutoChemMaster.Chemistry;

/// <summary>
/// Исполнитель жидкостной химии: переносит handle_reactions(), process() и
/// хуки реакций/реагентов из holder.dm и рецептов BlueMoon в чистую модель.
/// Один экземпляр обслуживает один симулятор раздатчика.
/// </summary>
internal sealed class SimulationEngine
{
    private const int MaxReactionDepth = 64;
    private static readonly Regex StabilizerGuard = new(
        @"if\s*\(\s*holder\.has_reagent\(\s*/datum/reagent/stabilizing_agent\s*\)\s*\)\s*\r?\n\s*return\b",
        RegexOptions.Compiled);
    private static readonly Regex ClearReagentsPattern = new(
        @"(?:holder|my_atom\.reagents|R0|R)\.clear_reagents\s*\(\s*\)", RegexOptions.Compiled);
    private static readonly Regex TempSetPattern = new(
        @"holder\.chem_temp\s*=\s*(\d+(?:\.\d+)?)", RegexOptions.Compiled);
    private static readonly Regex TempSubtractClampPattern = new(
        @"holder\.chem_temp\s*=\s*max\s*\(\s*holder\.chem_temp\s*-\s*10\s*\*\s*multiplier\s*,\s*0\s*\)",
        RegexOptions.Compiled);
    private static readonly Regex TempAddMultiplierPattern = new(
        @"holder\.chem_temp\s*\+=\s*10\s*\*\s*multiplier", RegexOptions.Compiled);
    private static readonly Regex RemoveReagentMultiplierPattern = new(
        @"holder\.remove_reagent\(\s*(/datum/reagent/[A-Za-z0-9_/]+)\s*,\s*multiplier\s*\*\s*(\d+(?:\.\d+)?)\s*\)",
        RegexOptions.Compiled);
    private static readonly Regex ParentHookCall = new(
        @"(?m)^\s*(?:return\s+)?\.\.\s*\(", RegexOptions.Compiled);
    private static readonly Regex UnmodeledHolderMutation = new(
        @"holder\.(?:add_reagent|remove_reagent|trans_to|trans_id_to)\b", RegexOptions.Compiled);

    public ChemistryCatalog Catalog { get; }
    public Dictionary<string, Reagent> Reagents { get; }
    public Dictionary<string, Reaction> Reactions { get; }
    public Dictionary<string, Reaction[]> ReactionsByInput { get; }
    public List<SimEvent> Events { get; } = new();
    public List<string> Warnings { get; } = new();
    private readonly HashSet<string> warned = new(StringComparer.Ordinal);

    public decimal Quantum { get; }
    public decimal NormalPH { get; }
    public decimal DefaultSpecificHeat { get; }
    public decimal AcidWaterDivisor { get; }
    public long FlagForceOnNew { get; }
    public long ReactionClearImpure { get; }
    public long ReactionClearInverse { get; }
    public decimal DefaultPriority { get; }

    public SimulationEngine(ChemistryCatalog catalog)
    {
        Catalog = catalog;
        var constants = catalog.Constants;
        decimal Constant(string key, decimal fallback) =>
            constants.TryGetValue(key, out var value) ? value : fallback;
        Quantum = Constant("CHEMICAL_QUANTISATION_LEVEL", 0.001m);
        NormalPH = Constant("REAGENT_NORMAL_PH", 7m);
        DefaultSpecificHeat = Constant("SPECIFIC_HEAT_DEFAULT", 200m);
        AcidWaterDivisor = Constant("ACID_WATER_SMOKE_DIVISOR", 5m);
        FlagForceOnNew = (long)Constant("REAGENT_FORCEONNEW", 32m);
        ReactionClearImpure = (long)Constant("REACTION_CLEAR_IMPURE", 1m);
        ReactionClearInverse = (long)Constant("REACTION_CLEAR_INVERSE", 2m);
        DefaultPriority = Constant("CHEMICAL_REACTION_PRIORITY_DEFAULT", 100m);
        Reagents = catalog.Reagents.GroupBy(x => x.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        Reactions = catalog.Reactions.GroupBy(x => x.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        // build_chemical_reactions_list() кладёт рецепт только в список первого
        // обязательного реагента; порядок внутри списка — порядок объявлений DM.
        var byInput = new Dictionary<string, List<Reaction>>(StringComparer.Ordinal);
        foreach (var reaction in catalog.Reactions
                     .OrderBy(r => r.DeclarationOrder ?? int.MaxValue)
                     .ThenBy(r => r.Path, StringComparer.Ordinal))
        {
            if (reaction.Inputs.Count == 0) continue;
            string key = reaction.Inputs.Keys.First();
            if (!byInput.TryGetValue(key, out var list))
                byInput[key] = list = new List<Reaction>();
            list.Add(reaction);
        }
        ReactionsByInput = byInput.ToDictionary(x => x.Key, x => x.Value.ToArray(), StringComparer.Ordinal);
    }

    public SimEvent[] DrainEvents()
    {
        var result = Events.ToArray();
        Events.Clear();
        return result;
    }

    public void RecordEvent(string kind, string? reaction = null, string? reagent = null,
        decimal? multiplier = null, decimal? amount = null, string? detail = null) =>
        Events.Add(new SimEvent(kind, reaction, reagent, multiplier, amount, detail));

    public void WarnOnce(string message)
    {
        if (!warned.Add(message)) return;
        Warnings.Add(message);
    }

    public decimal ReactionNumber(Reaction reaction, string key, decimal fallback = 0m)
    {
        if (reaction.Numbers.TryGetValue(key, out var number)) return number;
        if (reaction.Fields.TryGetValue(key, out var raw))
        {
            string trimmed = raw.Trim();
            if (trimmed == "TRUE") return 1m;
            if (trimmed is "FALSE" or "null" or "") return 0m;
            if (SourceScanner.Number(trimmed) is decimal parsed) return parsed;
            if (Catalog.Constants.TryGetValue(trimmed, out var constant)) return constant;
        }
        return fallback;
    }

    public decimal ReagentNumber(Reagent reagent, string key, decimal fallback = 0m)
    {
        if (reagent.Numbers.TryGetValue(key, out var number)) return number;
        if (reagent.Fields.TryGetValue(key, out var raw))
        {
            string trimmed = raw.Trim();
            if (trimmed == "TRUE") return 1m;
            if (trimmed is "FALSE" or "null" or "") return 0m;
            if (SourceScanner.Number(trimmed) is decimal parsed) return parsed;
            if (Catalog.Constants.TryGetValue(trimmed, out var constant)) return constant;
        }
        return fallback;
    }

    public string? FieldPath(IReadOnlyDictionary<string, string> fields, string key)
    {
        if (!fields.TryGetValue(key, out var raw)) return null;
        string text = raw.Trim();
        if (text is "" or "null" or "0" or "FALSE") return null;
        if (text.Length >= 2 && ((text[0] == '"' && text[^1] == '"') || (text[0] == '\'' && text[^1] == '\'')))
            text = text[1..^1];
        return text.StartsWith('/') ? text : text;
    }

    public string? RequiredContainer(Reaction reaction) => FieldPath(reaction.Fields, "required_container");

    public bool HasRequiredOther(Reaction reaction)
    {
        if (ReactionNumber(reaction, "required_other", 0m) != 0m) return false;
        if (reaction.Fields.TryGetValue("required_other", out var raw))
        {
            string text = raw.Trim();
            if (text is not ("" or "0" or "null" or "FALSE")) return false;
        }
        return true;
    }

    public bool IsFermi(Reaction reaction) => ReactionNumber(reaction, "FermiChem", 0m) != 0m;

    public bool IsRandomized(Reaction reaction) =>
        reaction.Hooks.ContainsKey("New") ||
        reaction.Path.StartsWith("/datum/chemical_reaction/randomized", StringComparison.Ordinal);

    public Reaction? ParentOf(Reaction reaction)
    {
        if (reaction.ParentType is { } parent && Reactions.TryGetValue(parent, out var known))
            return known;
        string path = reaction.ParentType ?? reaction.Path;
        int slash = path.LastIndexOf('/');
        while (slash > 0)
        {
            path = path[..slash];
            if (Reactions.TryGetValue(path, out var candidate)) return candidate;
            slash = path.LastIndexOf('/');
        }
        return null;
    }

    private (Reaction Owner, string Body)? ResolveHook(Reaction reaction, string hookName)
    {
        if (!reaction.Hooks.TryGetValue(hookName, out var location)) return null;
        var owner = reaction;
        while (true)
        {
            var parent = ParentOf(owner);
            if (parent is null || !parent.Hooks.TryGetValue(hookName, out var parentLocation) ||
                parentLocation != location) break;
            owner = parent;
        }
        return owner.HookBodies.TryGetValue(hookName, out var body) ? (owner, body) : (owner, "");
    }

    private void ApplyReactionHook(LiquidHolder holder, Reaction reaction, string hookName,
        decimal multiplier, decimal specialReact = 0m, int depth = 0)
    {
        var resolved = ResolveHook(reaction, hookName);
        if (resolved is null) return;
        var (owner, body) = resolved.Value;
        if (hookName == "on_reaction")
        {
            if (body.Length == 0)
            {
                ApplyLegacyThermalHook(holder, owner, multiplier);
                return;
            }
            if (StabilizerGuard.IsMatch(body) && holder.HasReagent("/datum/reagent/stabilizing_agent"))
                return;
            ApplyOnReactionBody(holder, owner, body, multiplier);
            if (ParentHookCall.IsMatch(body))
            {
                var parent = ParentOf(owner);
                if (parent is not null)
                    ApplyReactionHook(holder, parent, hookName, multiplier, specialReact, depth + 1);
            }
        }
    }

    private void ApplyLegacyThermalHook(LiquidHolder holder, Reaction reaction, decimal multiplier)
    {
        switch (reaction.Path)
        {
            case "/datum/chemical_reaction/pyrosium":
            case "/datum/chemical_reaction/cryostylane":
                holder.Temperature = 20m;
                break;
            case "/datum/chemical_reaction/pyrosium_oxygen":
                holder.Temperature += 10m * multiplier;
                break;
            case "/datum/chemical_reaction/cryostylane_oxygen":
                holder.Temperature = Math.Max(holder.Temperature - 10m * multiplier, 0m);
                break;
        }
    }

    private void ApplyOnReactionBody(LiquidHolder holder, Reaction owner, string body, decimal multiplier)
    {
        if (TempSubtractClampPattern.IsMatch(body))
            holder.Temperature = Math.Max(holder.Temperature - 10m * multiplier, 0m);
        else if (TempAddMultiplierPattern.IsMatch(body))
            holder.Temperature += 10m * multiplier;
        else
        {
            var temp = TempSetPattern.Match(body);
            if (temp.Success && SourceScanner.Number(temp.Groups[1].Value) is decimal value)
                holder.Temperature = value;
        }

        int matchedRemovals = 0;
        foreach (Match match in RemoveReagentMultiplierPattern.Matches(body))
        {
            matchedRemovals++;
            if (SourceScanner.Number(match.Groups[2].Value) is decimal factor)
                holder.RemoveReagent(match.Groups[1].Value, factor * multiplier);
        }
        if (ClearReagentsPattern.IsMatch(body))
        {
            holder.ClearReagents();
            RecordEvent("clear_reagents", reaction: owner.Path);
        }
        string residual = RemoveReagentMultiplierPattern.Replace(body, "");
        if (UnmodeledHolderMutation.IsMatch(residual))
            WarnOnce($"Хук {owner.Path}/{ "on_reaction"} меняет состав держателя не по шаблону; эффект не симулирован.");
    }

    internal void InvokeOnNew(LiquidHolder holder, SimReagentInstance instance, decimal mixedPH)
    {
        var buffer = PHModel.Buffer(instance.Path);
        if (buffer is not null)
        {
            if (holder.NoReact) return;
            if (holder.HasReagent(PHModel.Stabilizer)) return;
            if (holder.ItemList.Count == 1) return;
            bool acidic = buffer.PH <= 4m;
            if (acidic ? mixedPH < instance.PH : mixedPH > instance.PH) return;
            decimal strength = 0m;
            if (Reagents.TryGetValue(instance.Path, out var meta))
            {
                if (meta.Numbers.TryGetValue("strength", out var number)) strength = number;
                else if (meta.Fields.TryGetValue("strength", out var raw) && SourceScanner.Number(raw) is decimal parsed)
                    strength = parsed;
            }
            if (strength <= 0m) strength = buffer.Strength;
            decimal total = holder.TotalVolume;
            if (total <= 0m) return;
            holder.PH = Math.Clamp(
                ((holder.PH * (total - (instance.Volume * strength))) + (instance.PH * (instance.Volume * strength))) / total,
                0m, 14m);
            // В on_new buffer вызывает remove_reagent(type, volume, ignore_pH = TRUE)
            // без safety, поэтому handle_reactions запускается сразу.
            holder.RemoveReagent(instance.Path, instance.Volume, safety: false, ignorePH: true);
            return;
        }
        if ((instance.Flags & FlagForceOnNew) != 0)
            WarnOnce($"on_new реагента {instance.Path} не смоделирован.");
    }

    public void HandleReactions(LiquidHolder holder, int depth = 0)
    {
        if (depth > MaxReactionDepth)
            throw new PlanningException("Превышена глубина вложенных реакций (возможен цикл рецепта).");
        if (holder.FermiIsReacting || holder.NoReact) return;

        bool reactionOccurred;
        bool continueReacting = false;
        do
        {
            reactionOccurred = false;
            var possible = new List<Reaction>();
            foreach (var item in holder.SnapshotItems())
            {
                if (!ReactionsByInput.TryGetValue(item.Path, out var candidates)) continue;
                foreach (var reaction in candidates)
                {
                    if (!Matches(holder, reaction)) continue;
                    if (!possible.Contains(reaction)) possible.Add(reaction);
                }
            }
            if (possible.Count == 0) break;
            StableSort(possible, CompareReactions);
            var selected = possible[0];

            if (IsFermi(selected) && !continueReacting)
            {
                if (IsRandomized(selected))
                {
                    WarnOnce($"Реакция {selected.Path} рандомизируется в New() и не симулируется.");
                    return;
                }
                FermiParameters parameters;
                try { parameters = FermiModel.Parameters(selected); }
                catch (PlanningException e)
                {
                    WarnOnce($"Fermi-реакция {selected.Path} пропущена: {e.Message}");
                    return;
                }
                if (holder.Temperature > parameters.ExplodeTemp)
                {
                    FermiExplode(holder, selected, holder.TotalVolume, holder.Temperature, holder.PH);
                    return;
                }
                decimal multiplier = decimal.MaxValue;
                foreach (var input in selected.Inputs)
                    multiplier = Math.Min(multiplier,
                        ThermalModel.Quantize(holder.GetAmount(input.Key) / input.Value, 0.0001m));
                decimal targetVolume = 0m;
                foreach (var product in selected.Results)
                    targetVolume = selected.Results[product.Key] * multiplier;
                if (selected.Results.Count == 0) return;
                if (holder.Temperature < parameters.OptimalTempMin) return;
                if (holder.PH < parameters.OptimalPHMin - parameters.ReactPHLimit ||
                    holder.PH > parameters.OptimalPHMax + parameters.ReactPHLimit) return;
                if (holder.FermiIsReacting) return;
                holder.FermiIsReacting = true;
                holder.FermiReaction = selected;
                holder.FermiTargetVol = targetVolume;
                holder.FermiReactedVol = 0m;
                holder.FermiTicks = 0;
                RecordEvent("fermi_start", reaction: selected.Path, multiplier: multiplier);
                return;
            }

            if (IsFermi(selected))
            {
                // continue_reacting: DM обрабатывает такую ветку как обычную
                // реакцию, но при перегреве всё равно взрывает смесь.
                try
                {
                    var parameters = FermiModel.Parameters(selected);
                    if (holder.Temperature > parameters.ExplodeTemp)
                    {
                        FermiExplode(holder, selected, holder.TotalVolume, holder.Temperature, holder.PH);
                        return;
                    }
                }
                catch (PlanningException) { }
            }

            if (selected.Inputs.Count == 0) break;
            decimal mult = decimal.MaxValue;
            foreach (var input in selected.Inputs)
                mult = Math.Min(mult, ThermalModel.Quantize(holder.GetAmount(input.Key) / input.Value, Quantum));
            if (mult == decimal.MaxValue) mult = 1m;
            RecordEvent("reaction", reaction: selected.Path, multiplier: mult);
            foreach (var input in selected.Inputs)
                holder.RemoveReagent(input.Key, mult * input.Value, safety: true, ignorePH: true);
            foreach (var result in selected.Results)
            {
                mult = Math.Max(mult, 1m);
                decimal amount = result.Value * mult;
                if (amount < Quantum) continue;
                holder.AddReagent(result.Key, amount, reagTemp: holder.Temperature, purity: 1m);
            }
            ApplyReactionHook(holder, selected, "on_reaction", mult);
            reactionOccurred = true;
            continueReacting = true;
        } while (reactionOccurred);
    }

    private bool Matches(LiquidHolder holder, Reaction reaction)
    {
        if (reaction.Diagnostics.Length > 0 || IsRandomized(reaction)) return false;
        foreach (var input in reaction.Inputs)
            if (!holder.HasReagent(input.Key, input.Value)) return false;
        foreach (var catalyst in reaction.Catalysts)
            if (!holder.HasReagent(catalyst.Key, catalyst.Value)) return false;
        var container = RequiredContainer(reaction);
        if (container is not null)
        {
            if (holder.AtomType != container) return false;
        }
        if (!HasRequiredOther(reaction)) return false;
        decimal requiredTemp = ReactionNumber(reaction, "required_temp", 0m);
        bool cold = ReactionNumber(reaction, "is_cold_recipe", 0m) != 0m;
        if (requiredTemp != 0m)
        {
            if (cold && holder.Temperature > requiredTemp) return false;
            if (!cold && holder.Temperature < requiredTemp) return false;
        }
        if (ReactionNumber(reaction, "special_react", 0m) != 0m && !CheckSpecialReact(holder, reaction))
            return false;
        return true;
    }

    private bool CheckSpecialReact(LiquidHolder holder, Reaction reaction)
    {
        // В сборке special_react используется для проверки крови генокрада по
        // данным реагента. В симуляторе раздатчика данных крови нет.
        return false;
    }

    private int CompareReactions(Reaction a, Reaction b)
    {
        decimal pa = ReactionNumber(a, "priority", DefaultPriority);
        decimal pb = ReactionNumber(b, "priority", DefaultPriority);
        if (pa != pb) return pb.CompareTo(pa);
        decimal ta = ReactionNumber(a, "required_temp", 0m);
        decimal tb = ReactionNumber(b, "required_temp", 0m);
        if (ReactionNumber(a, "is_cold_recipe", 0m) != 0m) return ta.CompareTo(tb);
        return tb.CompareTo(ta);
    }

    private static void StableSort(List<Reaction> items, Comparison<Reaction> comparison)
    {
        for (int i = 1; i < items.Count; i++)
        {
            var current = items[i];
            int j = i - 1;
            while (j >= 0 && comparison(items[j], current) > 0)
            {
                items[j + 1] = items[j];
                j--;
            }
            items[j + 1] = current;
        }
    }

    public void ProcessFermiTick(LiquidHolder holder)
    {
        if (!holder.FermiIsReacting) return;
        var reaction = holder.FermiReaction;
        if (reaction is null) { FermiEnd(holder); return; }
        holder.FermiTicks++;
        decimal multiplier = decimal.MaxValue;
        foreach (var input in reaction.Inputs)
            multiplier = Math.Min(multiplier,
                ThermalModel.Quantize(holder.GetAmount(input.Key) / input.Value, 0.0001m));
        if (multiplier <= 0m) { FermiEnd(holder); return; }
        foreach (var catalyst in reaction.Catalysts)
            if (!holder.HasReagent(catalyst.Key)) { FermiEnd(holder); return; }
        FermiParameters parameters;
        try { parameters = FermiModel.Parameters(reaction); }
        catch (PlanningException e)
        {
            WarnOnce($"Fermi-реакция {reaction.Path} пропущена: {e.Message}");
            FermiEnd(holder);
            return;
        }
        if (holder.Temperature < parameters.OptimalTempMin) { FermiEnd(holder); return; }
        if (holder.PH < parameters.OptimalPHMin - parameters.ReactPHLimit ||
            holder.PH > parameters.OptimalPHMax + parameters.ReactPHLimit) { FermiEnd(holder); return; }
        decimal reacted = FermiReactStep(holder, reaction, parameters, multiplier);
        if (!holder.FermiIsReacting) return; // взрыв уже сбросил состояние
        holder.FermiReactedVol = reacted;
        if (ThermalModel.Quantize(holder.FermiReactedVol) == ThermalModel.Quantize(holder.FermiTargetVol))
        {
            FermiEnd(holder);
            return;
        }
        if (reacted == 0m) FermiEnd(holder);
    }

    private decimal FermiReactStep(LiquidHolder holder, Reaction reaction, FermiParameters parameters, decimal multiplier)
    {
        // holder.dm:fermiReact перебирает results и для каждого продукта
        // пересчитывает step/add/remove, но расход реагентов и прирост
        // reactedVol применяет один раз — по последнему продукту.
        var yielded = reaction.Results.Last();
        decimal reactantPurity = ReactantPurity(holder);
        FermiTick tick;
        try
        {
            tick = FermiModel.Tick(parameters, holder.Temperature, holder.PH, reactantPurity,
                multiplier, yielded.Value, holder.FermiReactedVol, holder.FermiTargetVol);
        }
        catch (ArgumentOutOfRangeException e)
        {
            WarnOnce($"Fermi-реакция {reaction.Path}: некорректные параметры: {e.Message}");
            FermiEnd(holder);
            return 0m;
        }
        if (tick.State == "overheat")
        {
            holder.FermiIsReacting = false;
            FermiExplode(holder, reaction, holder.TotalVolume, holder.Temperature, holder.PH);
            return 0m;
        }
        if (tick.ProductAmount <= 0m) return 0m;
        decimal cachedTemp = holder.Temperature;
        foreach (var input in reaction.Inputs)
            holder.RemoveReagent(input.Key, tick.ReactantMultiplier * input.Value, safety: true, ignorePH: true);
        foreach (var product in reaction.Results)
        {
            holder.AddReagent(product.Key, tick.ProductAmount, reagTemp: cachedTemp, purity: tick.Purity);
            var produced = holder.Find(product.Key);
            if (produced is not null && produced.Purity < parameters.PurityMin)
            {
                holder.FermiIsReacting = false;
                FermiExplode(holder, reaction, holder.TotalVolume, holder.Temperature, holder.PH);
                return 0m;
            }
        }
        InvokeFermiCreate(holder, reaction, tick.ProductAmount, tick.Purity);
        holder.Temperature = tick.Temperature;
        holder.PH = Math.Clamp(holder.PH + parameters.HIonRelease * tick.ProductAmount, 0m, 14m);
        decimal reacted = holder.FermiReactedVol + tick.ProductAmount;
        if (holder.Temperature > parameters.ExplodeTemp)
        {
            holder.FermiIsReacting = false;
            FermiExplode(holder, reaction, holder.TotalVolume, holder.Temperature, holder.PH);
            return 0m;
        }
        return reacted;
    }

    private decimal ReactantPurity(LiquidHolder holder)
    {
        if (holder.ItemList.Count == 0) return 0m;
        decimal sum = 0m;
        foreach (var item in holder.ItemList) sum += item.Purity;
        return Math.Clamp(sum / holder.ItemList.Count, 0m, 1m);
    }

    private void InvokeFermiCreate(LiquidHolder holder, Reaction reaction, decimal addedVolume, decimal addedPurity)
    {
        if (reaction.Path != "/datum/chemical_reaction/synthtissue") return;
        var tissue = holder.Find("/datum/reagent/synthtissue");
        var sugar = holder.Find("/datum/reagent/consumable/sugar");
        if (tissue is null) return;
        if (holder.Temperature > 320m)
        {
            decimal tempRatio = 1m - ((330m - holder.Temperature) / 10m);
            holder.RemoveReagent("/datum/reagent/synthtissue", addedVolume * tempRatio);
            if (holder.Find("/datum/reagent/synthtissue") is null) return;
        }
        tissue = holder.Find("/datum/reagent/synthtissue");
        if (tissue is null) return;
        if (tissue.Purity < 1m)
        {
            tissue.Volume *= tissue.Purity;
            addedVolume *= tissue.Purity;
            tissue.Purity = 1m;
        }
        if (sugar is null) return;
        decimal amount = Math.Clamp(0.002m, 0m, sugar.Volume);
        sugar.Volume -= amount;
        // Остальные поля synthtissue (data["grown_volume"], name) не влияют на
        // состав смеси; volume sugar меняется без update_total, как в DM.
    }

    private void InvokeFermiFinish(LiquidHolder holder, Reaction reaction)
    {
        if (reaction.Hooks.ContainsKey("FermiFinish"))
        {
            switch (reaction.Path)
            {
                case "/datum/chemical_reaction/fermi/breast_enlarger":
                case "/datum/chemical_reaction/fermi/penis_enlarger":
                {
                    var productPath = reaction.Results.Keys.FirstOrDefault();
                    if (productPath is null) return;
                    var product = holder.Find(productPath);
                    if (product is null || product.Purity >= 0.35m) return;
                    string smaller = reaction.Path.EndsWith("breast_enlarger", StringComparison.Ordinal)
                        ? "/datum/reagent/fermi/BEsmaller"
                        : "/datum/reagent/fermi/PEsmaller";
                    decimal volume = product.Volume;
                    holder.RemoveReagent(productPath, volume);
                    holder.AddReagent(smaller, volume);
                    return;
                }
                default:
                    return; // остальные FermiFinish меняют только data/текст
            }
        }
        long mask = (long)ReactionNumber(reaction, "clear_conversion", 0m);
        if (mask == 0) return;
        foreach (var productPath in reaction.Results.Keys)
        {
            var product = holder.Find(productPath);
            if (product is null || product.Purity == 1m) continue;
            decimal cachedVolume = product.Volume;
            Reagent? meta = null;
            if (mask == ReactionClearInverse && Reagents.TryGetValue(product.Path, out meta) &&
                FieldPath(meta.Fields, "inverse_chem") is { } inverseChem)
            {
                decimal threshold = ReagentNumber(meta, "inverse_chem_val", 0m);
                if (threshold > product.Purity)
                {
                    holder.RemoveReagent(product.Path, cachedVolume, safety: false);
                    holder.AddReagent(inverseChem, cachedVolume, purity: 1m);
                }
            }
            else if (mask == ReactionClearImpure && Reagents.TryGetValue(product.Path, out var impureMeta) &&
                     FieldPath(impureMeta.Fields, "impure_chem") is { } impureChem)
            {
                product = holder.Find(product.Path);
                if (product is null) continue;
                decimal impureVolume = cachedVolume * (1m - product.Purity);
                holder.RemoveReagent(product.Path, impureVolume, safety: false);
                holder.AddReagent(impureChem, impureVolume, purity: 1m);
                if (holder.Find(product.Path) is { } original) original.Purity = 1m;
            }
        }
    }

    public void FermiEnd(LiquidHolder holder)
    {
        var reaction = holder.FermiReaction;
        holder.FermiIsReacting = false;
        holder.FermiReactedVol = 0m;
        holder.FermiTargetVol = 0m;
        holder.FermiReaction = null;
        foreach (var item in holder.ItemList)
            item.Volume = ThermalModel.Quantize(item.Volume);
        holder.Container?.CheckPH(holder);
        if (reaction is not null) InvokeFermiFinish(holder, reaction);
        HandleReactions(holder);
        holder.UpdateTotal();
        if (reaction is not null)
            RecordEvent("fermi_end", reaction: reaction.Path, detail: reaction.Name);
    }

    public void FermiExplode(LiquidHolder holder, Reaction reaction, decimal volume, decimal temperature, decimal ph)
    {
        holder.ResetFermi();
        if (reaction.Path == "/datum/chemical_reaction/fermi/secretcatchem")
            holder.RemoveAll(5m);
        else
            holder.ClearReagents();
        RecordEvent("fermi_explode", reaction: reaction.Path, amount: volume,
            detail: $"T={temperature:0.###} pH={ph:0.###}");
        WarnOnce($"Fermi-реакция {reaction.Path} взорвалась при {temperature:0.###} K / pH {ph:0.###}.");
    }
}
