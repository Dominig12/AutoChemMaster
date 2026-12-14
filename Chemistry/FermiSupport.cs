namespace AutoChemMaster.Chemistry;
public sealed record FermiCapability(string Path,string Name,bool Eligible,string[] Reasons,FermiParameters? Parameters);
public static class FermiSupport
{
    public static FermiCapability Inspect(Reaction r)
    {
        List<string> reasons=[];
        if(r.Zero("FermiChem"))reasons.Add("Not a Fermi reaction");
        if(r.Diagnostics.Length>0)reasons.Add("Unresolved DM declaration");
        if(r.HasCode)reasons.Add("Custom reaction handler requires a dedicated model");
        if(r.Results.Count!=1||r.Inputs.Count==0)reasons.Add("Unsupported stoichiometry");
        if(!r.Zero("clear_conversion"))reasons.Add("Custom impurity conversion");
        if(!r.Zero("FermiExplode"))reasons.Add("Custom failure behavior");
        if(!r.Zero("required_container")||!r.Zero("required_other")||!r.Zero("special_react"))
            reasons.Add("Special container or trigger");
        FermiParameters? p=null;
        try{
            p=FermiModel.Parameters(r);
            if(p.OptimalTempMax<=p.OptimalTempMin||p.ExplodeTemp<p.OptimalTempMin||
                p.OptimalPHMax<p.OptimalPHMin||p.ReactPHLimit<0||p.CurveT<0||p.CurvePH<0||p.RateLimit<=0||
                p.PurityMin<0||p.PurityMin>1)
                reasons.Add("Unsupported Fermi parameter range");
        }catch(PlanningException e){reasons.Add(e.Message);}
        return new(r.Path,r.Name,reasons.Count==0,reasons.ToArray(),p);
    }
    public static FermiCapability[] Catalog(ChemistryCatalog catalog)=>catalog.Reactions.Where(r=>!r.Zero("FermiChem"))
        .Select(Inspect).OrderBy(r=>r.Name,StringComparer.OrdinalIgnoreCase).ToArray();
}
