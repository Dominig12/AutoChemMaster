namespace AutoChemMaster.Chemistry;
public sealed record FermiFrame(int Tick,Dictionary<string,decimal> Contents,decimal Temperature,decimal PH,decimal Purity);
public sealed record FermiProgress(string Reaction,string Product,FermiFrame[] Frames,decimal EstimatedPurity)
{
    public int Ticks=>Frames.Length-1;
}
public static class FermiBatch
{
    public const int MaxTicks=240;
    private static decimal RoundFine(decimal n)=>ThermalModel.Quantize(n,0.0001m);
    // DM uses the already-increased existing volume as the merge weight.
    public static decimal MergePurity(decimal existingVolume,decimal old,decimal amount,decimal added)
    {
        if(existingVolume==0)return added;
        var increased=existingVolume+ThermalModel.Quantize(amount);
        return (old*increased+added*amount)/(increased+amount);
    }
    public static FermiProgress Simulate(Reaction reaction,Dictionary<string,decimal> composition,
        Dictionary<string,decimal> purity,decimal temperature,decimal ph,decimal capacity,
        Func<string,decimal?> reagentPH)
    {
        if(reaction.Results.Count!=1||reaction.Inputs.Count==0)
            throw new PlanningException("Only single-product Fermi reactions are supported.");
        if(composition.Keys.Any(k=>!purity.ContainsKey(k)))
            throw new PlanningException("Fermi requires known purity for every reagent in the beaker.");
        if(reaction.Inputs.Concat(reaction.Catalysts).Any(x=>x.Value<=0||ThermalModel.Quantize(composition.GetValueOrDefault(x.Key))<x.Value))
            throw new PlanningException("Fermi requires all inputs and catalysts.");
        var p=FermiModel.Parameters(reaction);
        var product=reaction.Results.Single();
        decimal Amount(string k)=>composition.GetValueOrDefault(k);
        decimal Multiplier()=>reaction.Inputs.Min(x=>RoundFine(ThermalModel.Quantize(Amount(x.Key))/x.Value));
        decimal target=product.Value*Multiplier(),reacted=0;
        var frames=new List<FermiFrame>();
        void Frame(int n)=>frames.Add(new(n,new(composition,StringComparer.Ordinal),temperature,ph,purity.GetValueOrDefault(product.Key,1)));
        Frame(0);
        if(temperature<p.OptimalTempMin||temperature>p.ExplodeTemp||ph<p.OptimalPHMin-p.ReactPHLimit||ph>p.OptimalPHMax+p.ReactPHLimit)
            throw new PlanningException("Fermi start conditions not satisfied.");
        for(int i=1;i<=MaxTicks;i++)
        {
            var multiplier=Multiplier();
            if(multiplier<=0||reaction.Catalysts.Any(x=>Amount(x.Key)<=0))
                throw new PlanningException("Fermi exhausted reactants before the target volume.");
            var tick=FermiModel.Tick(p,temperature,ph,composition.Keys.Average(k=>purity[k]),multiplier,product.Value,reacted,target);
            if(tick.State is "stalled" or "overheat")
                throw new PlanningException("Fermi simulation rejected: "+tick.State);
            if(tick.ProductAmount<=0)
                throw new PlanningException("Fermi quantization would stall.");
            foreach(var x in reaction.Inputs)
            {
                var left=Amount(x.Key)-Math.Min(Amount(x.Key),tick.ReactantMultiplier*x.Value);
                if(left<=0){composition.Remove(x.Key);purity.Remove(x.Key);}
                else composition[x.Key]=left;
            }
            var volume=composition.Values.Sum();
            if(volume+tick.ProductAmount>capacity)throw new PlanningException("Fermi product overflow.");
            var productPH=reagentPH(product.Key)??throw new PlanningException("Unknown Fermi product pH.");
            var old=Amount(product.Key);
            if(PHModel.Buffer(product.Key)!=null&&old==0&&composition.Count>0&&!composition.ContainsKey(PHModel.Stabilizer))
                throw new PlanningException("Fermi buffer creation invokes a self-consuming DM hook.");
            var merged=MergePurity(old,purity.GetValueOrDefault(product.Key,1),tick.ProductAmount,tick.Purity);
            if(merged<p.PurityMin)throw new PlanningException("Fermi merged purity below limit.");
            composition[product.Key]=old+ThermalModel.Quantize(tick.ProductAmount);
            purity[product.Key]=merged;
            // holder.dm: remove_reagent(ignore_pH = TRUE), add_reagent, затем pH += HIonRelease.
            // Только температура считается от сохранённого значения до добавления продукта.
            var mixed=ThermalModel.AddPH(ph,volume,productPH,tick.ProductAmount)!.Value;
            temperature=tick.Temperature;
            ph=Math.Clamp(mixed+p.HIonRelease*tick.ProductAmount,0,14);
            reacted=tick.ReactedVolume;
            if(ThermalModel.Quantize(reacted)==ThermalModel.Quantize(target))
            {
                foreach(var k in composition.Keys.ToArray())
                {
                    var q=ThermalModel.Quantize(composition[k]);
                    if(q<0.01m){composition.Remove(k);purity.Remove(k);}
                    else composition[k]=q;
                }
                Frame(i);
                return new(reaction.Path,product.Key,frames.ToArray(),purity.GetValueOrDefault(product.Key));
            }
            Frame(i);
        }
        throw new PlanningException("Fermi exceeds bounded processing window (240 ticks); no command will be dispatched.");
    }
}
