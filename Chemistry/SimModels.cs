namespace AutoChemMaster.Chemistry;

/// <summary>Настройки одного химраздатчика и вставленной в него мензурки.</summary>
public sealed record SimSetup(
    string Dispenser,
    string Beaker,
    int Manipulator = 1,
    int MatterBin = 1,
    int Capacitor = 1,
    decimal Energy = 1000,
    decimal? MaxEnergy = null,
    bool Emagged = false);

public sealed record SimReagentState(string Reagent, decimal Volume, decimal Purity);

public sealed record SimEvent(
    string Kind,
    string? Reaction = null,
    string? Reagent = null,
    decimal? Multiplier = null,
    decimal? Amount = null,
    string? Detail = null);

public sealed record SimSnapshot(
    string Dispenser,
    string Beaker,
    SimReagentState[] BeakerContents,
    SimReagentState[] StorageContents,
    decimal BeakerVolume,
    decimal BeakerPH,
    decimal BeakerTemperature,
    decimal BeakerHealth,
    bool BeakerDestroyed,
    decimal StorageVolume,
    decimal StoragePH,
    decimal StorageTemperature,
    decimal StorageCapacity,
    int Amount,
    decimal Energy,
    decimal MaxEnergy,
    bool Emagged,
    int Manipulator,
    int MatterBin,
    int Capacitor,
    bool FermiActive,
    string? ActiveFermi,
    int TickCount);

public sealed record SimResult(SimSnapshot Final, SimEvent[] Events, string[] Warnings);

public sealed record SimScenario(
    SimSetup Setup,
    SimAction[] Actions,
    bool AutoAdvanceFermi = true);

/// <summary>Команда сценария. Имена действий соответствуют ui_act раздатчика.</summary>
public sealed class SimAction
{
    public string Action { get; set; } = "";
    public string? Reagent { get; set; }
    public decimal? Amount { get; set; }
    public decimal? Temperature { get; set; }
    public decimal? Purity { get; set; }
    public int? Ticks { get; set; }
    public int? Target { get; set; }
    public string? Type { get; set; }
}
