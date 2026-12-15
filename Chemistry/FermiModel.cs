namespace AutoChemMaster.Chemistry;

// Scalar processing tick from holder.dm. Runtime hooks and impurity conversions
// must be verified before enabling live FermiChem synthesis.
public sealed record FermiParameters(decimal OptimalTempMin,decimal OptimalTempMax,decimal ExplodeTemp,
    decimal OptimalPHMin,decimal OptimalPHMax,decimal ReactPHLimit,decimal CurveT,decimal CurvePH,
    decimal ThermicConstant,decimal HIonRelease,decimal RateLimit,decimal PurityMin);
public sealed record FermiTick(string State,decimal ProductAmount,decimal ReactantMultiplier,
    decimal Temperature,decimal PH,decimal Purity,decimal ReactedVolume);
public static class FermiModel
{
    public static FermiParameters Parameters(Reaction r)
    {
        decimal N(string key)=>r.Numbers.TryGetValue(key,out var n)?n:throw new PlanningException("Unresolved Fermi parameter: "+key);
        return new(N("OptimalTempMin"),N("OptimalTempMax"),N("ExplodeTemp"),N("OptimalpHMin"),N("OptimalpHMax"),N("ReactpHLim"),N("CurveSharpT"),N("CurveSharppH"),N("ThermicConstant"),N("HIonRelease"),N("RateUpLim"),N("PurityMin"));
    }
    private static decimal Pow(decimal x,decimal y)=>(decimal)Math.Pow((double)x,(double)y);
    public static FermiTick Tick(FermiParameters p,decimal temperature,decimal ph,decimal reactantPurity,
        decimal multiplier,decimal yield,decimal reacted,decimal target)
    {
        if(p.OptimalTempMax<=p.OptimalTempMin||p.OptimalPHMax<p.OptimalPHMin||p.ReactPHLimit<0||
            p.CurveT<0||p.CurvePH<0||p.RateLimit<=0||multiplier<=0||yield<=0||target<=0||
            reactantPurity<0||reactantPurity>1)throw new ArgumentOutOfRangeException(nameof(p));
        FermiTick Stop(string s)=>new(s,0,0,temperature,ph,reactantPurity,reacted);
        if(temperature>p.ExplodeTemp)return Stop("overheat");
        if(reacted>=target)return Stop("complete");
        if(temperature<p.OptimalTempMin||ph<p.OptimalPHMin-p.ReactPHLimit||ph>p.OptimalPHMax+p.ReactPHLimit)return Stop("stalled");
        decimal phFactor=1;
        if(ph<p.OptimalPHMin)phFactor=Pow((ph-(p.OptimalPHMin-p.ReactPHLimit))/p.ReactPHLimit,p.CurvePH);
        else if(ph>p.OptimalPHMax)phFactor=Pow((p.OptimalPHMax+p.ReactPHLimit-ph)/p.ReactPHLimit,p.CurvePH);
        decimal tempFactor=temperature>=p.OptimalTempMax?1:Pow((temperature-p.OptimalTempMin)/(p.OptimalTempMax-p.OptimalTempMin),p.CurveT);
        decimal raw=Math.Max(ThermalModel.Quantum,Math.Min(target-reacted,tempFactor*Math.Min(multiplier*yield,p.RateLimit)));
        decimal product=ThermalModel.Quantize(raw);
        decimal consume=ThermalModel.Quantize(raw/yield);
        decimal purity=phFactor*reactantPurity;
        decimal nextTemperature=Math.Floor(temperature+p.ThermicConstant*product);
        decimal nextPH=Math.Clamp(ph+p.HIonRelease*product,0,14);
        // Порог чистоты проверяется у смеси после слияния в FermiBatch.
        return new(nextTemperature>p.ExplodeTemp?"overheat":reacted+product>=target?"complete":"reacting",
            product,consume,nextTemperature,nextPH,purity,reacted+product);
    }
}
