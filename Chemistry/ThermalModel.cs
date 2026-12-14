namespace AutoChemMaster.Chemistry;

// Game mechanics, not real chemistry. Temperature is an estimate unless another
// visible interface supplies a measured value.
public static class ThermalModel
{
    public const string Pyrosium="/datum/reagent/pyrosium";
    public const string Cryostylane="/datum/reagent/cryostylane";
    public const string Oxygen="/datum/reagent/oxygen";
    public static decimal Mix(decimal currentTemperature,decimal currentHeatCapacity,
        decimal addedTemperature,decimal addedAmount,decimal specificHeat)
    {
        var addedCapacity=addedAmount*specificHeat;
        if(currentHeatCapacity<0||addedCapacity<0||currentHeatCapacity+addedCapacity<=0)
            throw new ArgumentOutOfRangeException(nameof(currentHeatCapacity));
        return (currentTemperature*currentHeatCapacity+addedTemperature*addedCapacity)/(currentHeatCapacity+addedCapacity);
    }
    public static decimal ThermalReaction(string reaction,decimal currentTemperature,decimal multiplier)
    {
        if(multiplier<0)throw new ArgumentOutOfRangeException(nameof(multiplier));
        return reaction switch {
            "/datum/chemical_reaction/pyrosium" or "/datum/chemical_reaction/cryostylane"=>20,
            "/datum/chemical_reaction/pyrosium_oxygen"=>currentTemperature+10*multiplier,
            "/datum/chemical_reaction/cryostylane_oxygen"=>Math.Max(0,currentTemperature-10*multiplier),
            _=>throw new NotSupportedException(reaction)
        };
    }
}
