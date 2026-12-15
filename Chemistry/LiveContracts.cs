using System.Text.Json;

namespace AutoChemMaster.Chemistry;
public sealed record Identity(string SourceId,string SessionId,string StreamId);
public sealed record DispenserChemical(string Id,string? Name,decimal? PH,string? Category,string? ReagentColor=null);
public sealed record ChemicalQuantity(string Id,string? Name,decimal? Volume,decimal? PH,string? ReagentColor=null);
public sealed record DispenserView(int? DispenserType,int? ManipulatorTier,bool? IsDrinkDispenser,
    bool? IsBeakerLoaded,bool? CanStore,bool Recording,int? Amount,int? StepAmount,
    decimal? Energy,decimal? MaxEnergy,decimal? BeakerVolume,decimal? BeakerCapacity,decimal? BeakerPH,
    decimal? StoredVolume,decimal? StorageCapacity,int[]? TransferAmounts,
    DispenserChemical[]? Chemicals,ChemicalQuantity[]? Beaker,ChemicalQuantity[]? Storage,
    bool? IsEmagged=null,string? PhAcidName=null,string? PhBaseName=null,decimal? PhAcidPH=null,decimal? PhBasePH=null);
public sealed record LiveDispenser(string Module,string Name,int SchemaVersion,Identity Identity,long Generation,long Revision,
    DateTimeOffset? DataUpdatedAt,DispenserView Value);
public sealed record ActionTarget(Identity Identity,long Generation,string InterfaceName,string WindowKey,string[] Actions);
public sealed record ActionReceipt(Guid Id,string State,string? Detail,DateTimeOffset CreatedAt,DateTimeOffset ExpiresAt);
public sealed record Inventory(int Dose,Dictionary<string,decimal> Beaker,Dictionary<string,decimal> Storage);
public sealed record ReactionEvent(string Path,decimal? Multiplier);
public sealed record PlanStep(string Action,JsonElement Parameters,string Description,Inventory Before,Inventory After,decimal? EstimatedTemperature,decimal? EstimatedPH=null,decimal? EstimatedStorageTemperature=null,FermiProgress? Fermi=null,bool RequiresPHVerification=false)
{
    public ReactionEvent[] Reactions { get; init; } = [];
    public decimal? RemainingEnergy { get; init; }
}
public sealed record SynthesisPlan(string CatalogRevision,string Reagent,decimal Requested,decimal Expected,Identity Identity,long Generation,
    Inventory Initial,PlanStep[] Steps,string[] Warnings,decimal? EstimatedPurity=null,decimal? MinimumPurity=null,bool OptimizePurity=false,decimal? InitialPH=null);
