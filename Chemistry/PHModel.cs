namespace AutoChemMaster.Chemistry;
public sealed record BufferProperties(decimal PH,decimal Strength);
public static class PHModel
{
    public const string Stabilizer="/datum/reagent/stabilizing_agent";
    public static readonly string[] Regulators=[
        "/datum/reagent/fermi/acidic_buffer/weak","/datum/reagent/fermi/basic_buffer/weak",
        "/datum/reagent/fermi/acidic_buffer","/datum/reagent/fermi/basic_buffer",
        "/datum/reagent/lye","/datum/reagent/toxin/acid","/datum/reagent/ammonia",
        "/datum/reagent/water"];
    public static BufferProperties? Buffer(string id)=>id switch{
        "/datum/reagent/fermi/acidic_buffer"=>new(0,1.5m),
        "/datum/reagent/fermi/basic_buffer"=>new(14,1.5m),
        "/datum/reagent/fermi/acidic_buffer/weak"=>new(4,0.25m),
        "/datum/reagent/fermi/basic_buffer/weak"=>new(10,0.25m),
        _=>null};
    public static bool Consumes(decimal mixedPH,BufferProperties b)=>b.PH<=4?mixedPH>=b.PH:mixedPH<=b.PH;
    // holder.add_reagent already mixed pH. on_new uses holder.total_volume
    // before the new reagent is included by the subsequent update_total.
    public static decimal ApplyBuffer(decimal mixedPH,decimal priorVolume,decimal dose,BufferProperties b)
    {
        if(priorVolume<=0||dose<=0)throw new ArgumentOutOfRangeException(nameof(priorVolume));
        if(!Consumes(mixedPH,b))return mixedPH;
        return Math.Clamp((mixedPH*(priorVolume-dose*b.Strength)+b.PH*dose*b.Strength)/priorVolume,0,14);
    }
}
