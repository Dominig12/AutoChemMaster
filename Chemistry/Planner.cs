using System.Text.Json;

namespace AutoChemMaster.Chemistry;

public sealed class PlanningException(string message):Exception(message);
public sealed class SynthesisPlanner
{
    private readonly ChemistryCatalog catalog;
    private readonly ReactionGraph graph;
    private readonly Dictionary<string,Reagent> reagents;
    private readonly Dictionary<string,string> dispense=new(StringComparer.Ordinal);
    private readonly Dictionary<string,Reaction[]> reactionsByInput;
    private readonly LiveDispenser live;
    private readonly int[] doses;
    private readonly decimal capacity,storageCapacity;
    private readonly bool allowThermal,allowFermi,allowPHAdjustment;
    private decimal? minimumPurity;
    private bool optimizePurity;
    private int searchBudget=6000,totalBudget=50000,routePreference;
    private bool searchIncomplete;
    private CancellationToken cancellation;
    private Dictionary<string,int> reachable=new(StringComparer.Ordinal);
    private const int RootRecipeBudget=6000,IntermediateRecipeBudget=1500;
    private const int MaxSteps=600;
    private const decimal Tolerance=0.005m;
    private sealed class State
    {
        public Dictionary<string,decimal> Beaker=new(StringComparer.Ordinal),Storage=new(StringComparer.Ordinal);
        public List<PlanStep> Steps=[];
        public List<ReactionEvent> Events=[];
        public List<string> BeakerOrder=[];
        public bool EstimatedRegistryOrder;
        public Dictionary<string,decimal> BeakerPurity=new(StringComparer.Ordinal),StoragePurity=new(StringComparer.Ordinal);
        public FermiProgress? PendingFermi;
        public int Dose;
        public decimal? Temperature,StorageTemperature,Energy,PH,StoragePH;
        public bool Thermal;
        public State Clone()=>new(){
            Beaker=new(Beaker,StringComparer.Ordinal),Storage=new(Storage,StringComparer.Ordinal),
            Steps=[..Steps],BeakerOrder=[..BeakerOrder],EstimatedRegistryOrder=EstimatedRegistryOrder,BeakerPurity=new(BeakerPurity,StringComparer.Ordinal),StoragePurity=new(StoragePurity,StringComparer.Ordinal),PendingFermi=PendingFermi,Dose=Dose,Temperature=Temperature,StorageTemperature=StorageTemperature,
            Energy=Energy,PH=PH,StoragePH=StoragePH,Thermal=Thermal};
        public Inventory Inventory()=>new(Dose,new(Beaker,StringComparer.Ordinal),new(Storage,StringComparer.Ordinal));
    }
    public SynthesisPlanner(ChemistryCatalog catalog,LiveDispenser live,bool allowThermal=false,bool allowFermi=false,bool allowPHAdjustment=false)
    {
        this.catalog=catalog;graph=new(catalog);this.live=live;this.allowThermal=allowThermal;this.allowFermi=allowFermi;this.allowPHAdjustment=allowPHAdjustment;
        reagents=catalog.Reagents.ToDictionary(x=>x.Path,StringComparer.Ordinal);
        // holder.dm indexes each recipe by its FIRST required reagent only.
        reactionsByInput=catalog.Reactions.Where(r=>r.Inputs.Count>0)
            .Select(r=>(k:r.Inputs.Keys.First(),r)).GroupBy(x=>x.k,StringComparer.Ordinal)
            .ToDictionary(g=>g.Key,g=>g.Select(x=>x.r).Distinct().ToArray(),StringComparer.Ordinal);
        var d=live.Value;
        if(live.SchemaVersion!=1||d.IsBeakerLoaded!=true||d.Recording||d.Amount is not >0||
            d.BeakerCapacity is not >0||d.Beaker is null||d.Storage is null||d.Chemicals is null||
            d.BeakerVolume is null||d.StoredVolume is null)
            throw new PlanningException("Open an interactive dispenser with an inserted beaker and complete state.");
        capacity=d.BeakerCapacity.Value;storageCapacity=d.StorageCapacity??0;
        doses=(d.TransferAmounts??[]).Append(1).Where(n=>n>0&&n<=capacity&&
            (n==1||n%5==0||d.StepAmount is >0&&n%d.StepAmount.Value==0)).Distinct().OrderDescending().ToArray();
        var index=catalog.Reagents.ToLookup(r=>r.Key,StringComparer.Ordinal);
        foreach(var group in d.Chemicals.GroupBy(c=>c.Id,StringComparer.Ordinal))
        {
            if(group.Count()!=1||string.IsNullOrEmpty(group.Key))continue;
            var c=group.First();
            var matches=index[c.Id].Take(2).ToArray();
            if(matches.Length==1&&
                (c.PH is null||matches[0].PH is null||Math.Abs(matches[0].PH!.Value-c.PH.Value)<0.01m))
                dispense[matches[0].Path]=c.Id;
        }
    }
    public IReadOnlyCollection<string> Available=>dispense.Keys;
    public SynthesisPlan Plan(string target,decimal amount,decimal? minPurity=null,bool maximizePurity=false,bool resumeExisting=false,CancellationToken cancellationToken=default)
    {
        cancellation=cancellationToken;cancellation.ThrowIfCancellationRequested();
        if(!reagents.ContainsKey(target))throw new PlanningException("Unknown reagent type.");
        if(amount<=0||amount>capacity||amount!=decimal.Truncate(amount))
            throw new PlanningException("Choose a positive whole number of units within the beaker capacity.");
        if(minPurity is <0 or >1)throw new PlanningException("Minimum purity must be between 0 and 1.");
        minimumPurity=minPurity;optimizePurity=maximizePurity;
        searchBudget=RootRecipeBudget;totalBudget=50000;searchIncomplete=false;
        var d=live.Value;
        var initial=new State{Beaker=Read(d.Beaker!),Storage=Read(d.Storage!),Dose=d.Amount!.Value,Energy=d.Energy,PH=d.BeakerPH};
        initial.BeakerOrder.AddRange(initial.Beaker.Keys);
        if(Math.Abs(Sum(initial.Beaker)-d.BeakerVolume!.Value)>0.05m||Math.Abs(Sum(initial.Storage)-d.StoredVolume!.Value)>0.05m)
            throw new PlanningException("Incomplete composition telemetry.");
        if(initial.Beaker.Count>0&&!resumeExisting)throw new PlanningException("Вставьте пустую мензурку или включите использование текущей смеси. Хранилище сохранится.");
        if(resumeExisting)ValidateRecovery(initial);
        State? result=null;
        List<string> failures=[];
        // A later pass prefers a different intermediate recipe, so an otherwise
        // valid prerequisite route cannot permanently mask its alternatives.
        for(routePreference=0;routePreference<3&&totalBudget>0;routePreference++)
        {
            searchBudget=RootRecipeBudget;reachable=BuildReachability(initial);
            try{result=initial.Beaker.Count>0?Recover(initial,target,amount):Make(initial,target,amount,new HashSet<string>(StringComparer.Ordinal),false);break;}
            catch(PlanningException e){if(!failures.Contains(e.Message))failures.Add(e.Message);}
        }
        var final=result??throw new PlanningException(
            (searchIncomplete?"Search incomplete; no verified route found within the current exploration budget. ":"No verified route found for this dispenser and settings. ")+
            string.Join(" | ",failures.Take(3)));
        if(final.Beaker.Keys.Any(k=>k!=target)||Get(final.Beaker,target)+Tolerance<amount)
            throw new PlanningException("No clean product route.");
        var estimatedPurity=Purity(final,target);
        if(!MeetsPurity(final,target,false))throw new PlanningException("Requested purity cannot be established.");
        var warnings=new List<string>();
        if(resumeExisting)warnings.Add("Начальные температура и чистота смеси неизвестны. Остатки сохраняются.");
        if(final.Steps.Any(s=>s.Fermi!=null))warnings.Add("В ходе FermiChem можно сверить только состав и pH. Температура и чистота расчётные.");
        if(final.EstimatedRegistryOrder)warnings.Add("При равных условиях принят порядок объявлений DM. Требуется сверка состава.");
        if(final.Thermal)warnings.Add("Раздатчик не передаёт температуру. Нагрев и охлаждение рассчитаны по модели.");
        if(Get(final.Beaker,target)!=amount)warnings.Add("Выход реакции превышает заказанный объём.");
        if(catalog.Diagnostics.Length>0)warnings.Add("У сканера есть замечания к исходникам. Проверьте диагностику каталога.");
        bool verifyPH=final.Steps.Any(s=>s.Fermi!=null||s.RequiresPHVerification);
        var steps=final.Steps.Select(s=>verifyPH&&s.EstimatedPH!=null?s with{RequiresPHVerification=true}:s).ToArray();
        if(searchIncomplete)warnings.Add("Найден подходящий план. Часть альтернатив не проверена.");
        if(minimumPurity is >0||optimizePurity)warnings.Add("Чистота рассчитана по модели. Раздатчик её не измеряет.");
        return new(catalog.Revision,target,amount,Get(final.Beaker,target),live.Identity,live.Generation,initial.Inventory(),steps,warnings.ToArray(),estimatedPurity,minimumPurity,optimizePurity,d.BeakerPH);
    }
    private void ValidateRecovery(State s)
    {
        if(s.Beaker.Keys.Concat(s.Storage.Keys).Any(k=>!reagents.ContainsKey(k)))
            throw new PlanningException("Cannot reconstruct an inventory containing unknown reagent types.");
        if(Sum(s.Beaker)>capacity+Tolerance||Sum(s.Storage)>storageCapacity+Tolerance)
            throw new PlanningException("Observed inventory exceeds the reported capacity.");
        // The current TGUI does not expose the active Fermi processing flag.
        // Never start a recovery operation if an active batch cannot be excluded.
        if(catalog.Reactions.Any(r=>!r.Zero("FermiChem")&&r.Inputs.Count>0&&
            (r.Inputs.Keys.All(k=>Get(s.Beaker,k)>0)&&r.Catalysts.Keys.All(k=>Get(s.Beaker,k)>0)||
             r.Results.Keys.Any(k=>Get(s.Beaker,k)>0))))
            throw new PlanningException("Possible Fermi processing in the existing beaker; manual inspection required.");
    }
    private State Recover(State initial,string target,decimal amount)
    {
        State? best=null;
        bool Clean(State s)=>s.Beaker.Keys.All(k=>k==target)&&Get(s.Beaker,target)+Tolerance>=amount&&MeetsPurity(s,target,false);
        State? Accept(State trial)
        {
            if(!Clean(trial))return null;
            if(Better(trial,best,target))best=trial;
            return !optimizePurity||Purity(trial,target)==1?trial:null;
        }
        // Keep already produced units and try completing the mixture in place.
        if(Clean(initial))return initial.Clone();
        var remaining=Math.Max(0,amount-Get(initial.Beaker,target));
        if(initial.Beaker.Keys.All(k=>k==target)&&remaining>0&&remaining==decimal.Truncate(remaining))
        {
            try{
                var trial=initial.Clone();
                Load(trial,target,remaining);
                if(Accept(trial) is {} done)return done;
            }catch(PlanningException){}
        }
        foreach(var recipe in graph.Recipes(target).Where(r=>r.Ordinary&&Supported(r)&&r.Inputs.Count>0)
            .OrderBy(RecipeCost))
        {
            if(searchBudget<=0||totalBudget<=0)break;
            if(recipe.Inputs.Keys.Any(recipe.Catalysts.ContainsKey))continue;
            var ingredientSet=recipe.Inputs.Keys.Concat(recipe.Catalysts.Keys).ToHashSet(StringComparer.Ordinal);
            if(!initial.Beaker.Keys.Any(ingredientSet.Contains))continue;
            var factor=Math.Max(1,Math.Ceiling(remaining/recipe.Results[target]));
            for(int n=0;n<6;n++,factor++)
            {
                var wanted=recipe.Inputs.ToDictionary(x=>x.Key,x=>x.Value*factor,StringComparer.Ordinal);
                foreach(var c in recipe.Catalysts)wanted[c.Key]=Math.Ceiling(c.Value);
                var missing=wanted.ToDictionary(x=>x.Key,x=>Math.Max(0,x.Value-Get(initial.Beaker,x.Key)),StringComparer.Ordinal);
                if(missing.Values.Any(q=>q!=decimal.Truncate(q)))continue;
                if(missing.Any(x=>x.Value>Get(initial.Storage,x.Key)&&!dispense.ContainsKey(x.Key)))continue;
                foreach(var order in Orders(missing.Where(x=>x.Value>0).Select(x=>x.Key).ToArray()).DefaultIfEmpty([]))
                {
                    if(searchBudget<=0||totalBudget<=0)break;
                    var trial=initial.Clone();
                    try{
                        CheckBudget(trial);
                        foreach(var k in trial.Beaker.Keys.Where(k=>k!=target&&!ingredientSet.Contains(k)).ToArray())
                            Store(trial,k,Get(trial.Beaker,k));
                        foreach(var k in order)Load(trial,k,missing[k]);
                        if(Get(trial.Beaker,target)+Tolerance<amount)continue;
                        foreach(var k in trial.Beaker.Keys.Where(k=>k!=target).ToArray())
                            Store(trial,k,Get(trial.Beaker,k));
                        if(Accept(trial) is {} done)return done;
                    }catch(PlanningException){}
                }
            }
        }
        // If in-place completion is impossible, park the remaining mixture in
        // storage. No clear/remove/eject operation is ever generated.
        try{
            var parked=initial.Clone();
            foreach(var k in parked.Beaker.Keys.ToArray())Store(parked,k,Get(parked.Beaker,k));
            if(parked.Beaker.Count!=0)throw new PlanningException("Cannot preserve the whole current mixture in storage.");
            reachable=BuildReachability(parked);
            // Reuse already-produced target units instead of making them twice.
            var reuse=Math.Min(amount,Math.Floor(Get(parked.Storage,target)));
            if(reuse>0&&reuse<amount&&!dispense.ContainsKey(target)&&(minimumPurity is null or 0)&&!optimizePurity)
            {
                try{
                    // Intermediate mode forbids taking existing stock as the newly made batch.
                    var partial=Make(parked,target,amount-reuse,new(StringComparer.Ordinal),true);
                    var needed=amount-Get(partial.Beaker,target);
                    if(needed>0)Load(partial,target,needed);
                    if(Accept(partial) is {} done)return done;
                }catch(PlanningException){}
            }
            var result=Make(parked,target,amount,new(StringComparer.Ordinal),false);
            if(Accept(result) is {} complete)return complete;
        }catch(PlanningException e){
            if(best is null)throw new PlanningException("Cannot recover without discarding existing reagents: "+e.Message);
        }
        return best??throw new PlanningException("No verified recovery route from the current mixture.");
    }
    private static decimal? Purity(State s,string id)=>s.BeakerPurity.TryGetValue(id,out var value)?value:null;
    private bool MeetsPurity(State s,string id,bool intermediate)=>intermediate||((minimumPurity is null or 0)&&!optimizePurity)||
        Purity(s,id) is decimal q&&q>=(minimumPurity??0);
    private static Dictionary<string,decimal> Read(ChemicalQuantity[] data)
    {
        var result=new Dictionary<string,decimal>(StringComparer.Ordinal);
        foreach(var x in data)
        {
            if(x.Volume==0)continue; // Fermi intermediate amounts may round to zero in TGUI.
            if(x.Volume is not >0||string.IsNullOrWhiteSpace(x.Id)||!result.TryAdd(x.Id,x.Volume.Value))
                throw new PlanningException("Invalid reagent telemetry.");
        }
        return result;
    }
    public static Inventory ReadInventory(DispenserView d)
    {
        if(d.Amount is not >0||d.Beaker is null||d.Storage is null||d.Recording||d.IsBeakerLoaded!=true)
            throw new PlanningException("Dispenser state unavailable.");
        return new(d.Amount.Value,Read(d.Beaker),Read(d.Storage));
    }
    public static bool Matches(Inventory expected,Inventory observed)
        => expected.Dose==observed.Dose&&Same(expected.Beaker,observed.Beaker)&&Same(expected.Storage,observed.Storage);
    private static bool Same(Dictionary<string,decimal> x,Dictionary<string,decimal> y)
        => x.Keys.Concat(y.Keys).Distinct(StringComparer.Ordinal).All(k=>Math.Abs(Get(x,k)-Get(y,k))<=0.015m);
    private static decimal NetYield(Reaction r,string id)=>r.Results.GetValueOrDefault(id)-r.Inputs.GetValueOrDefault(id);
    private IEnumerable<Reaction> Producers(string id)=>graph.Recipes(id).Where(r=>NetYield(r,id)>0);
    private static decimal Get(Dictionary<string,decimal> x,string id)=>x.GetValueOrDefault(id);
    private static decimal Sum(Dictionary<string,decimal> x)=>x.Values.Sum();
    private static void Add(Dictionary<string,decimal> x,string id,decimal q)
    {
        var value=Get(x,id)+q;
        if(value<-Tolerance)throw new PlanningException("Negative inventory.");
        if(value<0.01m)x.Remove(id);else x[id]=value;
    }
    private static void AddBeaker(State s,string id,decimal q)
    {
        bool existed=s.Beaker.ContainsKey(id);
        Add(s.Beaker,id,q);
        if(!s.Beaker.ContainsKey(id))s.BeakerOrder.Remove(id);
        else if(!existed)s.BeakerOrder.Add(id);
    }
    private void CheckBudget(State s)
    {
        cancellation.ThrowIfCancellationRequested();
        if(s.Steps.Count>MaxSteps)throw new PlanningException("Route exceeds the maximum number of executable operations.");
        if(--searchBudget<0||--totalBudget<0)
        {
            searchIncomplete=true;
            throw new PlanningException("Exploration paused for this route.");
        }
    }
    // A least-cost fixed point from the actual dispenser and existing storage.
    // It rejects closed dependency cycles and missing base chemicals before
    // expensive permutations, without treating reachability as feasibility.
    private Dictionary<string,int> BuildReachability(State initial)
    {
        var costs=dispense.Keys.Concat(initial.Storage.Keys).Distinct(StringComparer.Ordinal)
            .ToDictionary(k=>k,_=>0,StringComparer.Ordinal);
        var recipes=catalog.Reactions.Where(r=>r.Inputs.Count>0&&r.Results.Count>0&&Supported(r)).ToArray();
        for(int pass=0;pass<=reagents.Count;pass++)
        {
            cancellation.ThrowIfCancellationRequested();
            bool changed=false;
            foreach(var r in recipes)
            {
                var ingredients=r.Inputs.Keys.Concat(r.Catalysts.Keys).Distinct().ToArray();
                if(ingredients.Any(k=>!costs.ContainsKey(k)))continue;
                int cost=1+ingredients.Sum(k=>Math.Min(10000,costs[k]));
                foreach(var k in r.Results.Keys.Where(k=>NetYield(r,k)>0))
                    if(!costs.TryGetValue(k,out int old)||cost<old){costs[k]=cost;changed=true;}
            }
            if(!changed)break;
        }
        return costs;
    }
    private int RecipeCost(Reaction r)=>r.Inputs.Keys.Concat(r.Catalysts.Keys).Distinct()
        .Sum(k=>reachable.GetValueOrDefault(k,100000));
    private static IEnumerable<string[]> Orders(string[] keys)
    {
        HashSet<string> seen=new(StringComparer.Ordinal);
        List<string[]> orders=[];
        void AddOrder(string[] order){if(seen.Add(string.Join("\u001f",order)))orders.Add(order);}
        for(int i=0;i<keys.Length;i++)
        {
            var rotated=keys.Skip(i).Concat(keys.Take(i)).ToArray();
            AddOrder(rotated);AddOrder(rotated.Reverse().ToArray());
            AddOrder(keys.Where(k=>k!=keys[i]).Append(keys[i]).ToArray());
        }
        // Exhaust all orderings for small recipes; larger ones use a bounded set.
        if(keys.Length<=4)
        {
            void Walk(string[] prefix,string[] rest)
            {
                if(rest.Length==0){AddOrder(prefix);return;}
                foreach(var k in rest)Walk([..prefix,k],rest.Where(x=>x!=k).ToArray());
            }
            Walk([],keys);
        }
        return orders.Take(32);
    }
    private State Make(State initial,string target,decimal amount,HashSet<string> stack,bool intermediate)
    {
        CheckBudget(initial);
        if(!stack.Add(target))throw new PlanningException("Cyclic ingredient dependency: "+target);
        try{
            if(initial.Beaker.Count!=0)throw new PlanningException("Intermediate synthesis needs an empty beaker.");
            State? best=null;
            var direct=initial.Clone();
            if(!intermediate&&Get(direct.Storage,target)>=amount||dispense.ContainsKey(target))
            {
                try{
                    Load(direct,target,amount);
                    if(Get(direct.Beaker,target)>=amount-Tolerance&&direct.Beaker.Keys.All(k=>k==target)&&MeetsPurity(direct,target,intermediate))
                    {
                        if(intermediate||!optimizePurity||Purity(direct,target)==1)return direct;
                        best=direct;
                    }
                }catch(PlanningException){}
            }
            var candidates=Producers(target).Where(r=>r.Inputs.Count>0&&r.Results.Count>0)
                .OrderBy(r=>Supported(r)?0:1).ThenBy(RecipeCost)
                .ThenBy(r=>r.Ordinary?0:1).ThenBy(r=>r.Inputs.Count).ThenBy(r=>r.Path,StringComparer.Ordinal).ToArray();
            if(intermediate&&routePreference>0&&candidates.Length>1)
            {
                int offset=routePreference%candidates.Length;
                candidates=candidates.Skip(offset).Concat(candidates.Take(offset)).ToArray();
            }
            string reason="No usable reaction or direct source.";
            List<string> reasons=[];
            void Reject(Reaction r,string why)
            {
                var message=r.Path+": "+why;
                if(!reasons.Contains(message)&&reasons.Count<8)reasons.Add(message);
            }
            foreach(var r in candidates)
            {
                if(totalBudget<=0){searchIncomplete=true;break;}
                if(r.Inputs.Keys.Any(r.Catalysts.ContainsKey)){Reject(r,"Overlapping input and catalyst");continue;}
                if(r.Inputs.Keys.Concat(r.Catalysts.Keys).Any(k=>stack.Contains(k)&&Get(initial.Storage,k)<1&&!dispense.ContainsKey(k)))
                {Reject(r,"Requires an unavailable ancestor or seed");continue;}
                if(!Supported(r)){
                    Reject(r,!r.Zero("FermiChem")?(allowFermi?string.Join("; ",FermiSupport.Inspect(r).Reasons):"FermiChem disabled"):
                        r.Diagnostics.Length>0?string.Join("; ",r.Diagnostics):"Unsupported reaction conditions or handler");
                    continue;
                }
                var missing=r.Inputs.Keys.Concat(r.Catalysts.Keys).Where(k=>!reachable.ContainsKey(k)).Distinct().ToArray();
                if(missing.Length>0){Reject(r,"No available source for "+string.Join(", ",missing));continue;}
                int parentBudget=searchBudget;
                int allocated=intermediate?Math.Min(Math.Max(parentBudget,0),IntermediateRecipeBudget):RootRecipeBudget;
                searchBudget=allocated;
                try{
                var factor=Math.Ceiling(amount/NetYield(r,target));
                // Round up to a realizable whole-unit dose combination, never silently underproduce.
                for(int n=0;n<12;n++,factor++)
                {
                    if(searchBudget<=0||totalBudget<=0){searchIncomplete=true;break;}
                    if(r.Results[target]*factor>capacity){reason="Minimum output batch exceeds beaker capacity.";break;}
                    var required=r.Inputs.ToDictionary(x=>x.Key,x=>x.Value*factor,StringComparer.Ordinal);
                    foreach(var c in r.Catalysts)required[c.Key]=Math.Ceiling(c.Value);
                    if(required.Values.Sum()>capacity){reason=$"Required input batch {required.Values.Sum()} u exceeds {capacity} u beaker capacity.";break;}
                    if(required.Values.Any(v=>v!=decimal.Truncate(v))){reason="No integral dose for this batch factor.";continue;}
                    bool tempControl=!r.Zero("required_temp")||!r.Zero("FermiChem");
                    var thermoDefault=r.Zero("is_cold_recipe")?ThermalModel.Pyrosium:ThermalModel.Cryostylane;
                    var variants=(tempControl?new[]{0,1,3,5,10,20}:new[]{0}).Select(n=>(Qty:n,Id:thermoDefault)).ToList();
                    if(!r.Zero("FermiChem")&&allowThermal)
                        variants.AddRange(new[]{1,3,5,10,20}.Select(n=>(Qty:n,Id:thermoDefault==ThermalModel.Pyrosium?ThermalModel.Cryostylane:ThermalModel.Pyrosium)));
                    // Synthesize the shared prerequisites once for every thermal
                    // variant, instead of recursively repeating identical work.
                    var prepared=initial.Clone();
                    try{
                        CheckBudget(prepared);
                        EnsureRequirements(prepared,required,stack);
                    }catch(PlanningException e){reason=e.Message;Reject(r,reason);continue;}
                    foreach(var variant in variants)
                    {
                        int thermoQty=variant.Qty;
                        if(thermoQty>0&&!allowThermal)continue;
                        if(searchBudget<=0||totalBudget<=0){searchIncomplete=true;break;}
                        if(thermoQty>0&&(!reachable.ContainsKey(variant.Id)||!dispense.ContainsKey(ThermalModel.Oxygen)))continue;
                        var s=prepared.Clone();
                        try{
                            CheckBudget(s);
                            var thermo=variant.Id;
                            if(thermoQty>0)
                            {
                                var withThermo=new Dictionary<string,decimal>(required,StringComparer.Ordinal);
                                withThermo[thermo]=withThermo.GetValueOrDefault(thermo)+thermoQty;
                                EnsureRequirements(s,withThermo,stack);
                                if(!dispense.ContainsKey(ThermalModel.Oxygen))throw new PlanningException("No direct oxygen supply.");
                            }
                            // Put catalysts first; rotate reagent order to avoid premature competing reactions.
                            var keys=required.Keys.OrderBy(k=>r.Catalysts.ContainsKey(k)?0:1).ThenByDescending(k=>required[k]).ToArray();
                            foreach(var order in Orders(keys))
                            {
                                var trial=s.Clone();
                                try{
                                    CheckBudget(trial);
                                    if(!r.Zero("FermiChem")&&(thermoQty>0||allowPHAdjustment))
                                    {
                                        foreach(var k in order.Take(order.Length-1))Load(trial,k,required[k]);
                                        trial=PrepareFermi(trial,r,target,amount,thermo,thermoQty,order[^1],required[order[^1]],intermediate);
                                    }
                                    else
                                    {
                                        foreach(var k in order)Load(trial,k,required[k]);
                                        if(Get(trial.Beaker,target)+Tolerance<amount&&thermoQty>0)
                                        {
                                            Load(trial,thermo,thermoQty);
                                            trial=AdjustTemperature(trial,r,target,amount,thermo);
                                        }
                                    }
                                    if(Get(trial.Beaker,target)+Tolerance<amount)throw new PlanningException("Predicted output missing.");
                                    foreach(var id in trial.Beaker.Keys.Where(k=>k!=target).ToArray())Store(trial,id,Get(trial.Beaker,id));
                                    if(!intermediate && Get(trial.Beaker,target)>amount && live.Value.CanStore==true)
                                    {
                                        var extra=Get(trial.Beaker,target)-amount;
                                        if(extra==decimal.Truncate(extra)&&Sum(trial.Storage)+extra<=storageCapacity)Store(trial,target,extra);
                                    }
                                    if(!MeetsPurity(trial,target,intermediate))throw new PlanningException("Estimated product purity below requested minimum or unknown.");
                                    if(intermediate||!optimizePurity)return trial;
                                    if(Better(trial,best,target))best=trial;
                                    if(Purity(trial,target)==1)return trial;
                                }catch(PlanningException e){reason=e.Message;}
                            }
                        }catch(PlanningException e){reason=e.Message;}
                    }
                    // A larger integral factor may avoid premature reactions
                    // or allow a dose sequence that the first factor could not.
                }
                Reject(r,reason);
                }finally
                {
                    if(intermediate)searchBudget=Math.Max(0,parentBudget-Math.Max(0,allocated-searchBudget));
                    else searchBudget=RootRecipeBudget;
                }
            }
            if(best!=null)return best;
            throw new PlanningException($"{target}: "+(reasons.Count==0?reason:string.Join(" | ",reasons.Select(x=>x.Length>700?x[..700]+" …":x))));
        }finally{stack.Remove(target);}
    }
    private static bool Better(State a,State? b,string target)=>b is null||
        (Purity(a,target)??-1)>(Purity(b,target)??-1)||
        Purity(a,target)==Purity(b,target)&&a.Steps.Count<b.Steps.Count;
    // Do not heat the complete Fermi mixture through its automatic start threshold.
    // Keep one required component out and test adding it at each predicted temperature.
    private State PrepareFermi(State initial,Reaction reaction,string target,decimal amount,string thermo,
        int thermoQty,string last,decimal lastAmount,bool intermediate)
    {
        if(!reaction.Inputs.ContainsKey(last)&&!reaction.Catalysts.ContainsKey(last))
            throw new PlanningException("Missing Fermi trigger component.");
        if(Get(initial.Beaker,last)>Tolerance)
            throw new PlanningException("Fermi trigger is already present before preconditioning.");
        var state=initial.Clone();
        if(thermoQty>0)Load(state,thermo,thermoQty);
        var param=FermiModel.Parameters(reaction);
        bool cold=thermo==ThermalModel.Cryostylane;
        State? Trigger(State candidate)
        {
            var trial=candidate.Clone();
            try{
                Load(trial,last,lastAmount);
                if(Get(trial.Beaker,target)+Tolerance<amount||!MeetsPurity(trial,target,intermediate))return null;
                if(trial.Beaker.Any(x=>x.Key!=target&&live.Value.CanStore!=true))
                    return null;
                if(trial.Beaker.Where(x=>x.Key!=target).Sum(x=>x.Value)+Sum(trial.Storage)>storageCapacity)return null;
                return trial;
            }catch(PlanningException){return null;}
        }
        State? TriggerWithPH(State candidate)
        {
            var best=Trigger(candidate);
            if(best!=null&&(intermediate||!optimizePurity||Purity(best,target)==1)||!allowPHAdjustment)return best;
            // Try only explicitly modelled direct pH regulators. No arbitrary reagent hooks.
            if(candidate.Beaker.Count==0||candidate.PH is null)return best;
            foreach(var id in PHModel.Regulators.Where(id=>dispense.ContainsKey(id)&&Get(candidate.Storage,id)<1&&
                !reaction.Inputs.ContainsKey(id)&&!reaction.Catalysts.ContainsKey(id)&&id!=target&&id!=last&&Get(candidate.Beaker,id)==0))
            {
                var ph=reagents.GetValueOrDefault(id)?.PH;
                if(ph is null)continue;
                // Test each dose through real inventory and reaction simulation, including
                // final input dilution and the full Fermi processing cycle.
                foreach(var q in doses.Where(q=>q<=10&&Sum(candidate.Beaker)+q+lastAmount<=capacity).Order())
                {
                    var adjusted=candidate.Clone();
                    try{
                        CheckBudget(adjusted);
                        Load(adjusted,id,q);
                        if(adjusted.Steps.Skip(candidate.Steps.Count).Any(s=>s.Fermi!=null))continue;
                        var result=Trigger(adjusted);
                        if(result!=null&&Better(result,best,target))best=result;
                        if(best!=null&&(intermediate||!optimizePurity||Purity(best,target)==1))return best;
                    }catch(PlanningException){}
                    if(searchBudget<=0)return best;
                }
            }
            return best;
        }
        State? bestRoute=null;
        int additionalSearch=0;
        for(int i=0;i<100;i++)
        {
            if(TriggerWithPH(state) is {} direct)
            {
                if(intermediate||!optimizePurity||Purity(direct,target)==1)return direct;
                if(Better(direct,bestRoute,target))bestRoute=direct;
            }
            if(thermoQty==0||searchBudget<=0||totalBudget<=0||bestRoute!=null&&additionalSearch++>=12)break;
            CheckBudget(state);
            decimal current=state.Temperature??throw new PlanningException("Unknown Fermi preconditioning temperature.");
            // Search is bounded by the temperature of the isolated mixture, not the
            // nominal threshold alone: the final ingredient will change it again.
            var maxDose=Math.Min(Get(state.Beaker,thermo),capacity-Sum(state.Beaker));
            var choices=new List<(State State,decimal Progress,int Cost,State? Completed)>();
            foreach(int dose in doses.Where(d=>d<=maxDose))
            {
                var trial=state.Clone();
                try{
                    Load(trial,ThermalModel.Oxygen,dose);
                    if(trial.Steps.Skip(state.Steps.Count).Any(s=>s.Fermi!=null))continue;
                    if(trial.Temperature is not decimal next)continue;
                    var progress=cold?current-next:next-current;
                    if(progress<=0)continue;
                    var done=TriggerWithPH(trial);
                    choices.Add((trial,progress,trial.Steps.Count-state.Steps.Count,done));
                }catch(PlanningException){}
            }
            var completed=choices.Where(x=>x.Completed!=null)
                .OrderByDescending(x=>intermediate||!optimizePurity?0:Purity(x.Completed!,target)??-1)
                .ThenBy(x=>x.Completed!.Steps.Count).ThenBy(x=>x.Progress).FirstOrDefault();
            if(completed.Completed is {} completedRoute)
            {
                if(intermediate||!optimizePurity||Purity(completedRoute,target)==1)return completedRoute;
                if(Better(completedRoute,bestRoute,target))bestRoute=completedRoute;
            }
            if(choices.Count==0)break;
            // Smallest advancing move near the threshold preserves a narrow
            // feasible window; farther away, prefer progress per action.
            var near=Math.Abs(current-param.OptimalTempMin)<50;
            state=(near?choices.OrderBy(x=>x.Progress).ThenBy(x=>x.Cost):
                choices.OrderByDescending(x=>x.Progress/Math.Max(1,x.Cost))).First().State;
        }
        if(bestRoute!=null)return bestRoute;
        throw new PlanningException("No complete Fermi batch found after preconditioning; adjust starting pH, available reagents or volume.");
    }
    // Evaluate each supported oxygen dose through the same reaction simulator,
    // including dilution, thermal hooks, competing reactions and capacity.
    private State AdjustTemperature(State initial,Reaction reaction,string target,decimal amount,string thermo)
    {
        if(!reaction.Numbers.TryGetValue("required_temp",out var threshold)&&!reaction.Zero("required_temp"))
            throw new PlanningException("Unknown temperature threshold.");
        if(!reaction.Zero("FermiChem"))threshold=Math.Max(threshold,FermiModel.Parameters(reaction).OptimalTempMin);
        bool cold=!reaction.Zero("is_cold_recipe");
        decimal Gap(decimal t)=>Math.Max(0,cold?t-threshold:threshold-t);
        var state=initial;
        for(int i=0;i<100;i++)
        {
            if(Get(state.Beaker,target)+Tolerance>=amount)return state;
            var current=state.Temperature??throw new PlanningException("Thermal estimate unavailable.");
            var gap=Gap(current);
            if(gap==0)throw new PlanningException("Expected thermal reaction did not occur.");
            var maxDose=Math.Min(Get(state.Beaker,thermo),capacity-Sum(state.Beaker));
            var choices=new List<(State State,bool Done,decimal Gap,int Cost,int Oxygen)>();
            foreach(var dose in doses.Where(d=>d<=maxDose))
            {
                var trial=state.Clone();
                try
                {
                    Load(trial,ThermalModel.Oxygen,dose);
                    bool done=Get(trial.Beaker,target)+Tolerance>=amount;
                    if(trial.Temperature is not decimal next&&!done)continue;
                    var nextGap=trial.Temperature is decimal t?Gap(t):0;
                    if(!done&&nextGap>=gap)continue;
                    choices.Add((trial,done,nextGap,trial.Steps.Count-state.Steps.Count,dose));
                }
                catch(PlanningException){}
            }
            if(choices.Count==0)
                throw new PlanningException("No oxygen dose advances the simulated temperature within current constraints.");
            // Prefer a completed reaction with the fewest actions and least oxygen.
            // Otherwise maximise predicted progress per operation.
            state=choices.OrderByDescending(c=>c.Done)
                .ThenBy(c=>c.Done?c.Cost:-(gap-c.Gap)/Math.Max(1,c.Cost))
                .ThenBy(c=>c.Oxygen).First().State;
        }
        throw new PlanningException("Temperature adjustment limit reached.");
    }
    // Preparing B can consume A that was already reserved for the parent.
    // Reconcile ALL quantities after preparation, not just each item once.
    private void EnsureRequirements(State state,Dictionary<string,decimal> required,HashSet<string> stack)
    {
        var items=required.Where(x=>!dispense.ContainsKey(x.Key)).ToArray();
        items=(routePreference switch {
            1=>items.OrderBy(x=>reachable.GetValueOrDefault(x.Key)).ThenByDescending(x=>x.Value),
            2=>items.OrderByDescending(x=>x.Value),
            _=>items.OrderByDescending(x=>reachable.GetValueOrDefault(x.Key)).ThenByDescending(x=>x.Value)
        }).ToArray();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        for(int pass=0;pass<=items.Length+2;pass++)
        {
            cancellation.ThrowIfCancellationRequested();
            var missing=items.Where(x=>Get(state.Storage,x.Key)+Tolerance<x.Value).ToArray();
            if(missing.Length==0)return;
            var signature=string.Join(";",items.Select(x=>x.Key+":"+Get(state.Storage,x.Key).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if(!seen.Add(signature))throw new PlanningException("Required intermediate stocks cannot be accumulated simultaneously.");
            foreach(var x in missing)EnsureStored(state,x.Key,x.Value,stack);
        }
        throw new PlanningException("Intermediate stock preparation did not converge.");
    }
    private void EnsureStored(State state,string id,decimal quantity,HashSet<string> stack)
    {
        if(dispense.ContainsKey(id))return;
        if(quantity-Get(state.Storage,id)<=Tolerance)return;
        if(live.Value.CanStore!=true)throw new PlanningException("Dispenser lacks intermediate storage.");
        if(quantity!=decimal.Truncate(quantity))throw new PlanningException("Fractional intermediate dose unsupported.");
        if(!reachable.ContainsKey(id))throw new PlanningException("No available source: "+id);
        // Try the largest statically feasible batch first. When a full batch
        // does not fit, generate smaller ones and accumulate in storage.
        decimal maxYield=Producers(id).Where(r=>Supported(r)&&r.Inputs.Count>0)
            .Select(r=>{
                var input=r.Inputs.Values.Sum();
                var catalysts=r.Catalysts.Values.Sum(x=>Math.Ceiling(x));
                if(input<=0||capacity<=catalysts)return 0m;
                return Math.Min(capacity,Math.Floor((capacity-catalysts)/input)*NetYield(r,id));
            }).DefaultIfEmpty(0).Max();
        int batches=0;
        while(quantity-Get(state.Storage,id)>Tolerance)
        {
            CheckBudget(state);
            if(++batches>100)throw new PlanningException("Intermediate production exceeds 100 batches: "+id);
            decimal missing=quantity-Get(state.Storage,id);
            decimal free=storageCapacity-Sum(state.Storage);
            if(free+Tolerance<missing)throw new PlanningException("Insufficient storage for intermediate: "+id);
            decimal requested=Math.Ceiling(missing);
            decimal preferred=Math.Max(1,Math.Min(requested,Math.Floor(maxYield)));
            var sizes=new List<decimal>{preferred};
            if(requested<=capacity&&requested!=preferred)sizes.Add(requested);
            for(var size=Math.Floor(preferred/2);size>=1;size=Math.Floor(size/2))sizes.Add(size);
            if(!sizes.Contains(1))sizes.Add(1);
            State? produced=null;
            string reason="No feasible intermediate batch.";
            foreach(decimal batch in sizes.Distinct())
            {
                if(batch>capacity||searchBudget<=0||totalBudget<=0)continue;
                try{
                    var s=Make(state,id,batch,stack,true);
                    Store(s,id,Get(s.Beaker,id));
                    if(s.Beaker.Count!=0)throw new PlanningException("Intermediate stage left a residue.");
                    if(Get(s.Storage,id)<=Get(state.Storage,id)+Tolerance)
                        throw new PlanningException("Intermediate batch did not increase stock.");
                    produced=s;break;
                }catch(PlanningException e){reason=e.Message;}
            }
            if(produced is null)throw new PlanningException(id+": "+reason);
            state.Beaker=produced.Beaker;state.BeakerOrder=produced.BeakerOrder;state.EstimatedRegistryOrder=produced.EstimatedRegistryOrder;state.Storage=produced.Storage;
            state.BeakerPurity=produced.BeakerPurity;state.StoragePurity=produced.StoragePurity;
            state.Steps=produced.Steps;state.Dose=produced.Dose;
            state.Temperature=produced.Temperature;state.StorageTemperature=produced.StorageTemperature;
            state.Energy=produced.Energy;state.PH=produced.PH;state.StoragePH=produced.StoragePH;state.Thermal=produced.Thermal;
        }
    }
    private void Step(State s,string action,object parameters,string description,Inventory before,bool verifyPH=false)
    {
        if(s.Steps.Count>=MaxSteps)throw new PlanningException("Too many operations.");
        if(s.PendingFermi is {} f&&!Same(f.Frames[^1].Contents,s.Beaker))
            throw new PlanningException("Fermi finish triggers further reactions; unsupported observation sequence.");
        s.Steps.Add(new(action,JsonSerializer.SerializeToElement(parameters),description,before,s.Inventory(),s.Temperature,s.PH,s.StorageTemperature,s.PendingFermi,verifyPH)
            { Reactions=s.Events.ToArray(), RemainingEnergy=s.Energy });
        s.Events.Clear();
        s.PendingFermi=null;
    }
    private void SetDose(State s,int dose)
    {
        if(s.Dose==dose)return;
        var before=s.Inventory();s.Dose=dose;
        Step(s,"amount",new{target=dose},$"Установить дозу {dose} u",before);
    }
    private int PickDose(decimal q)
    {
        if(q!=decimal.Truncate(q)||q<=0)throw new PlanningException("Non-integral dose cannot be represented.");
        return doses.FirstOrDefault(n=>n<=q) is >0 and var dose?dose:throw new PlanningException("No usable dose preset.");
    }
    private void Load(State s,string id,decimal q)
    {
        while(q>Tolerance)
        {
            if(!reagents.ContainsKey(id))throw new PlanningException("Unknown reagent metadata: "+id);
            bool fromStorage=Get(s.Storage,id)>=1;
            var available=fromStorage?Math.Min(q,decimal.Truncate(Get(s.Storage,id))):q;
            int dose=PickDose(available);
            if(Sum(s.Beaker)+dose>capacity)throw new PlanningException("Beaker capacity exceeded.");
            if(!fromStorage&&!dispense.TryGetValue(id,out _))throw new PlanningException("No source: "+id);
            if(!fromStorage&&s.Energy is decimal energy&&energy<dose)throw new PlanningException("Insufficient dispenser energy.");
            SetDose(s,dose);var before=s.Inventory();
            var incoming=fromStorage?s.StorageTemperature:300m;
            var incomingPurity=fromStorage?(s.StoragePurity.TryGetValue(id,out var sp)?sp:(decimal?)null):1m;
            AddToBeaker(s,id,dose,incoming,incomingPurity,fromStorage);
            if(fromStorage){s.StoragePH=ThermalModel.RemovePH(s.StoragePH,Sum(s.Storage),reagents[id].PH,dose);Add(s.Storage,id,-dose);if(!s.Storage.ContainsKey(id))s.StoragePurity.Remove(id);if(s.Storage.Count==0){s.StorageTemperature=null;s.StoragePH=7;}}
            else if(s.Energy.HasValue)s.Energy-=dose;
            React(s);
            if(fromStorage)Step(s,"unstore",new{id},$"Из хранилища · {reagents[id].Name} · {dose} u",before);
            else Step(s,"dispense",new{reagent=dispense[id]},$"Добавить · {reagents[id].Name} · {dose} u",before,PHModel.Buffer(id)!=null);
            q-=dose;
        }
    }
    // Порядок соответствует holder.dm/add_reagent. trans_id_to передаёт no_react,
    // а разбор реакций вызывает после переноса. pH учитывает сам реагент.
    private void AddToBeaker(State s,string id,decimal dose,decimal? temperature,decimal? purity,bool transfer)
    {
        if(!reagents.TryGetValue(id,out var reagent))throw new PlanningException("Нет данных о реагенте "+id);
        if(!transfer&&id=="/datum/reagent/water"&&s.Beaker.Count>0&&(s.PH is null or <2))
            throw new PlanningException("При добавлении воды в эту смесь возможна особая реакция. Измените порядок смешивания.");
        var buffer=PHModel.Buffer(id);
        if(buffer is {} metadata&&(reagent.PH!=metadata.PH||
            reagent.Fields.TryGetValue("strength",out var strength)&&
            (reagent.Numbers.TryGetValue("strength",out var n)?n:SourceScanner.Number(strength))!=metadata.Strength))
            throw new PlanningException("Параметры буфера отличаются от поддерживаемой модели.");
        var previousVolume=Sum(s.Beaker);
        bool fresh=!s.Beaker.ContainsKey(id);
        if(buffer!=null&&transfer&&fresh&&previousVolume>0)
            throw new PlanningException("Перенос этого буфера зависит от невидимых данных хранилища.");
        s.Temperature=Mix(s.Beaker,s.Temperature,id,dose,temperature);
        s.PH=ThermalModel.AddPH(s.PH,previousVolume,reagent.PH,dose);
        MixPurity(s.Beaker,s.BeakerPurity,id,dose,purity);
        var volume=ThermalModel.Quantize(dose);
        AddBeaker(s,id,volume);
        if(!s.Beaker.ContainsKey(id))
        {
            s.BeakerPurity.Remove(id);
            if(s.Beaker.Count==0)s.PH=7;
            return;
        }
        if(buffer is {} b&&fresh&&previousVolume>0&&!s.Beaker.ContainsKey(PHModel.Stabilizer))
        {
            if(s.PH is null)throw new PlanningException("Для буфера требуется известный pH смеси.");
            if(PHModel.Consumes(s.PH.Value,b))
            {
                s.PH=PHModel.ApplyBuffer(s.PH.Value,previousVolume,volume,b);
                AddBeaker(s,id,-volume);s.BeakerPurity.Remove(id);
            }
        }
    }

    public PlanStep[] MixInOrder(LabAddition[] additions,CancellationToken ct=default)
    {
        if(additions is not {Length: >0 and <=100})throw new PlanningException("Выберите от 1 до 100 добавлений.");
        var s=new State{PH=7};
        foreach(var a in additions)
        {
            ct.ThrowIfCancellationRequested();
            if(a is null||string.IsNullOrEmpty(a.Reagent)||!reagents.TryGetValue(a.Reagent,out var reagent)||
                a.Amount is <0.001m or >10000 || a.Temperature is <0 or >10000 || a.Purity is <0 or >1)
                throw new PlanningException("Проверьте реагент, объём, температуру и чистоту.");
            if(a.Amount+Sum(s.Beaker)>capacity)throw new PlanningException($"Добавление {s.Steps.Count+1} переполнит ёмкость.");
            var before=s.Inventory();
            AddToBeaker(s,a.Reagent,a.Amount,a.Temperature,a.Purity,false);
            React(s);
            Step(s,"mix",a,$"{reagent.Name} · {a.Amount} u · {a.Temperature} K",before);
        }
        return s.Steps.ToArray();
    }

    private void Store(State s,string id,decimal q)
    {
        if(live.Value.CanStore!=true)throw new PlanningException("Storage unavailable.");
        while(q>Tolerance)
        {
            // store ограничивается фактическим объёмом реагента. Дробный остаток
            // можно забрать целиком, не отправляя дробную команду дозирования.
            int preset=PickDose(Math.Ceiling(q));
            decimal dose=Math.Min(preset,Get(s.Beaker,id));
            if(dose<=0||dose>q)throw new PlanningException("Нельзя отмерить часть остатка в хранилище.");
            if(Get(s.Beaker,id)+Tolerance<dose||Sum(s.Storage)+dose>storageCapacity)
                throw new PlanningException("Storage capacity or reagent quantity exceeded.");
            SetDose(s,preset);var before=s.Inventory();
            s.StorageTemperature=Mix(s.Storage,s.StorageTemperature,id,dose,s.Temperature);
            s.StoragePH=ThermalModel.AddPH(s.StoragePH,Sum(s.Storage),reagents[id].PH,dose);
            s.PH=ThermalModel.RemovePH(s.PH,Sum(s.Beaker),reagents[id].PH,dose);
            MixPurity(s.Storage,s.StoragePurity,id,dose,s.BeakerPurity.TryGetValue(id,out var bp)?bp:null);
            AddBeaker(s,id,-dose);Add(s.Storage,id,dose);
            if(!s.Beaker.ContainsKey(id))s.BeakerPurity.Remove(id);
            if(s.Beaker.Count==0){s.Temperature=null;s.PH=7;}
            Step(s,"store",new{id},$"В хранилище · {reagents.GetValueOrDefault(id)?.Name??id} · {dose} u",before);
            q-=dose;
        }
    }
    private static void MixPurity(Dictionary<string,decimal> holder,Dictionary<string,decimal> purity,string id,decimal q,decimal? incoming)
    {
        var old=Get(holder,id);
        if(incoming is null||old>0&&!purity.ContainsKey(id)){purity.Remove(id);return;}
        purity[id]=FermiBatch.MergePurity(old,purity.GetValueOrDefault(id,1),q,incoming.Value);
    }
    private decimal? Mix(Dictionary<string,decimal> holder,decimal? old,string reagent,decimal amount,decimal? incoming)
    {
        if(holder.Count==0)return incoming;
        if(old is null||incoming is null)return null;
        if(old==incoming)return old;
        var heat=reagents.GetValueOrDefault(reagent)?.SpecificHeat;
        if(heat is null or <=0)return null;
        decimal total=0;
        foreach(var x in holder)
        {
            var c=reagents.GetValueOrDefault(x.Key)?.SpecificHeat;
            if(c is null or <=0)return null;
            total+=c.Value*x.Value;
        }
        return ThermalModel.Mix(old.Value,total,incoming.Value,amount,heat.Value);
    }
    private static bool Equivalent(Reaction a,Reaction b)=>!a.HasCode&&!b.HasCode&&a.Zero("FermiChem")&&b.Zero("FermiChem")&&
        a.Zero("special_react")&&b.Zero("special_react")&&a.Inputs.Count==b.Inputs.Count&&a.Results.Count==b.Results.Count&&a.Catalysts.Count==b.Catalysts.Count&&
        a.Inputs.All(x=>b.Inputs.GetValueOrDefault(x.Key)==x.Value)&&a.Results.SequenceEqual(b.Results)&&a.Catalysts.All(x=>b.Catalysts.GetValueOrDefault(x.Key)==x.Value);
    private static bool ThermalHook(Reaction r)=>r.Path is
        "/datum/chemical_reaction/pyrosium" or "/datum/chemical_reaction/cryostylane" or
        "/datum/chemical_reaction/pyrosium_oxygen" or "/datum/chemical_reaction/cryostylane_oxygen";
    private bool Supported(Reaction r)=>r.Diagnostics.Length==0&&r.Zero("required_container")&&r.Zero("required_other")&&
        r.Zero("special_react")&&
        (r.Zero("FermiChem")?(!r.HasCode||allowThermal&&ThermalHook(r)):allowFermi&&FermiSupported(r))&&
        (r.Zero("required_temp")||(allowThermal||allowFermi&&!r.Zero("FermiChem"))&&r.Numbers.ContainsKey("required_temp"));
    private static bool FermiSupported(Reaction r)=>FermiSupport.Inspect(r).Eligible;
    private void React(State s)
    {
        int budget=100;
        React(s,ref budget,0);
    }
    private void React(State s,ref int budget,int depth)
    {
        if(depth>32)throw new PlanningException("Reaction nesting limit.");
        while(budget-->0)
        {
            var matches=new List<Reaction>();
            foreach(var r in s.BeakerOrder.SelectMany(k=>reactionsByInput.GetValueOrDefault(k)??[]))
            {
                if(r.Inputs.Any(x=>ThermalModel.Quantize(Get(s.Beaker,x.Key))<x.Value)||r.Catalysts.Any(x=>ThermalModel.Quantize(Get(s.Beaker,x.Key))<x.Value))continue;
                // Container-bound extracts/food machines cannot react in the ordinary dispenser beaker.
                if(!r.Zero("required_container")&&r.Fields.GetValueOrDefault("required_container") is string container&&
                    !container.StartsWith("/obj/item/reagent_containers",StringComparison.Ordinal))continue;
                if(!r.Zero("required_other"))continue; // slime extract charges cannot exist in a dispenser beaker
                if(!r.Zero("required_temp"))
                {
                    if(s.Temperature is null||!r.Numbers.TryGetValue("required_temp",out var temp))
                        throw new PlanningException("Cannot resolve competing thermal condition: "+r.Path);
                    if(r.Zero("is_cold_recipe")?s.Temperature.Value<temp:s.Temperature.Value>temp)continue;
                }
                matches.Add(r);
            }
            if(matches.Count==0)return;
            if(matches.Any(r=>!r.Numbers.ContainsKey("priority")&&r.Fields.ContainsKey("priority")))
                throw new PlanningException("Unknown reaction priority.");
            var highest=matches.Max(r=>r.Numbers.GetValueOrDefault("priority",0));
            var best=matches.Where(r=>r.Numbers.GetValueOrDefault("priority",0)==highest).ToArray();
            if(best.Length>1)
            {
                // cmp_chemical_reactions_default: priority descending; then
                // hot threshold descending or cold threshold ascending.
                bool cold=!best[0].Zero("is_cold_recipe");
                if(best.Any(r=>!r.Zero("is_cold_recipe")!=cold))
                    throw new PlanningException("Ambiguous mixed hot/cold reactions.");
                decimal limit=cold?best.Min(r=>r.Numbers.GetValueOrDefault("required_temp",0)):
                    best.Max(r=>r.Numbers.GetValueOrDefault("required_temp",0));
                best=best.Where(r=>r.Numbers.GetValueOrDefault("required_temp",0)==limit).ToArray();
            }
            // The game's TimSort is stable. For equal comparator results,
            // the first indexed reagent in holder order wins. For the same
            // indexed reagent, only equivalent transformations are exact;
            // otherwise infer registry order for supported declarative recipes.
            if(best.Length>1)
            {
                string anchor=best[0].Inputs.Keys.First();
                best=best.Where(r=>r.Inputs.Keys.First()==anchor).ToArray();
                if(best.Length>1&&!best.All(r=>Equivalent(best[0],r)))
                {
                    if(best.Any(r=>!Supported(r)||r.HasCode||!r.Zero("FermiChem")))
                        throw new PlanningException("Unresolved competing handlers: "+string.Join(", ",best.Select(r=>r.Path)));
                    best=best.OrderBy(r=>r.DeclarationOrder??int.MaxValue).ThenBy(r=>r.Path,StringComparer.Ordinal).ToArray();
                    s.EstimatedRegistryOrder=true;
                }
            }
            var selected=best[0];
            if(!selected.Zero("required_temp"))s.Thermal=true;
            if(!selected.Zero("FermiChem"))
            {
                var parameters=FermiModel.Parameters(selected);
                if(s.Temperature is null||s.PH is null)throw new PlanningException("Unknown Fermi temperature or pH.");
                if(s.Temperature>parameters.ExplodeTemp)throw new PlanningException("Predicted Fermi overheat.");
                if(s.Temperature<parameters.OptimalTempMin||s.PH<parameters.OptimalPHMin-parameters.ReactPHLimit||s.PH>parameters.OptimalPHMax+parameters.ReactPHLimit)return;
                if(!Supported(selected))throw new PlanningException("Unsupported Fermi reaction: "+selected.Path);
                if(s.PendingFermi!=null||depth>0)throw new PlanningException("Nested Fermi reaction requires a separate observation window.");
                var progress=FermiBatch.Simulate(selected,s.Beaker,s.BeakerPurity,s.Temperature.Value,s.PH.Value,capacity,id=>reagents.GetValueOrDefault(id)?.PH);
                s.Events.Add(new(selected.Path,null));
                s.BeakerOrder.RemoveAll(k=>!s.Beaker.ContainsKey(k));
                foreach(var k in s.Beaker.Keys)if(!s.BeakerOrder.Contains(k))s.BeakerOrder.Add(k);
                s.PendingFermi=progress;
                s.Temperature=progress.Frames[^1].Temperature;s.PH=progress.Frames[^1].PH;s.Thermal=true;
                continue;
            }
            if(!Supported(selected)||selected.Results.Count==0)
                throw new PlanningException("Unsupported or special reaction: "+selected.Path);
            var multiplier=selected.Inputs.Min(x=>ThermalModel.Quantize(ThermalModel.Quantize(Get(s.Beaker,x.Key))/x.Value));
            if(multiplier<1-Tolerance)throw new PlanningException("Invalid reaction multiplier.");
            s.Events.Add(new(selected.Path,multiplier));
            foreach(var x in selected.Inputs){AddBeaker(s,x.Key,-Math.Min(Get(s.Beaker,x.Key),x.Value*multiplier));if(!s.Beaker.ContainsKey(x.Key))s.BeakerPurity.Remove(x.Key);}
            if(s.Beaker.Count==0)s.PH=7;
            foreach(var x in selected.Results)
            {
                var q=x.Value*Math.Max(multiplier,1);
                if(q<0.001m)continue;
                if(q>capacity-Sum(s.Beaker))throw new PlanningException("Reaction overflow.");
                AddToBeaker(s,x.Key,q,s.Temperature,1,false);
                // DM add_reagent() runs handle_reactions() before the parent on_reaction hook.
                React(s,ref budget,depth+1);
            }
            if(Sum(s.Beaker)>capacity+Tolerance)throw new PlanningException("Reaction overflow.");
            if(ThermalHook(selected))
            {
                s.Thermal=true;
                s.Temperature=s.Temperature.HasValue?ThermalModel.ThermalReaction(selected.Path,s.Temperature.Value,multiplier):
                    selected.Path.EndsWith("_oxygen",StringComparison.Ordinal)?null:20m;
            }
        }
        throw new PlanningException("Reaction loop limit.");
    }
}
