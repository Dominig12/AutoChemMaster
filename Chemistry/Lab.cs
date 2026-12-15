namespace AutoChemMaster.Chemistry;

public sealed record LabSetup(string Dispenser, string Beaker, int Manipulator=1, int MatterBin=1,
    decimal Energy=1000, bool Emagged=false);
public sealed record LabPlanRequest(LabSetup Setup, string Reagent, decimal Amount,
    bool AllowThermal=false, bool AllowFermi=false, bool AllowPHAdjustment=false,
    decimal? MinimumPurity=null, bool OptimizePurity=false);
public sealed record LabAddition(string Reagent, decimal Amount, decimal Temperature=300, decimal Purity=1);
public sealed record MixRequest(LabSetup Setup, LabAddition[] Additions);
public sealed record LabResult(PlanStep[] Steps, string[] Warnings);

// Локальный расчёт. Модель не создаёт HTTP-клиент и не умеет отправлять команды.
public static class Lab
{
    public static LiveDispenser Create(ChemistryCatalog catalog, LabSetup setup)
    {
        if (setup is null || setup.Manipulator is <1 or >5 || setup.MatterBin is <1 or >5 ||
            setup.Energy is <0 or >1000000)
            throw new PlanningException("Проверьте уровень деталей и запас энергии.");
        var machine=catalog.Dispensers.SingleOrDefault(x=>x.Path==setup.Dispenser)
            ?? throw new PlanningException("Выберите раздатчик из текущего билда.");
        var vessel=catalog.Beakers.SingleOrDefault(x=>x.Path==setup.Beaker && !x.NoReact && !x.Prefilled)
            ?? throw new PlanningException("Выберите пустую ёмкость, поддерживающую реакции.");
        var paths = new HashSet<string>(StringComparer.Ordinal);
        void Include(string key) => paths.UnionWith(machine.Reagents.GetValueOrDefault(key)??[]);
        Include("dispensable_reagents");
        for (int i=1;i<setup.Manipulator;i++) Include(i==1?"upgrade_reagents":"upgrade_reagents"+i);
        if (setup.Emagged) Include("emagged_reagents");
        var chemicals=catalog.Reagents.Where(r=>paths.Contains(r.Path))
            .Select(r=>new DispenserChemical(r.Key,r.Name,r.PH,null,r.Color)).ToArray();
        if (chemicals.Length!=paths.Count||paths.Count==0)
            throw new PlanningException("Не все исходные реагенты найдены в каталоге.");
        var acid=chemicals.Where(c=>c.PH!=null).MinBy(c=>c.PH);
        var alkali=chemicals.Where(c=>c.PH!=null).MaxBy(c=>c.PH);
        var equipment=machine.Numbers;
        decimal Number(string name)=>equipment.TryGetValue(name,out var n)?n:
            throw new PlanningException($"Не найден параметр DM {name}. Перестройте каталог.");
        var step=setup.Manipulator switch {1=>5,2=>3,3=>2,_=>1};
        var capacity=Number("CHEM_DISPENSER_BASE_STORAGE")*setup.MatterBin;
        var presets=vessel.TransferAmounts.Where(n=>n>0&&n<=1000&&n==Math.Truncate(n)).Select(n=>(int)n).ToArray();
        int dose=(int)Math.Min(Number("amount"),vessel.Volume);
        return new("chemistry","dispenser",1,new("offline","lab",machine.Path),1,1,null,
            new((int)Number("dispenser_type"),setup.Manipulator,machine.Path.Contains("/drinks"),
                true,Number("canStore")!=0,false,dose,step,setup.Energy,setup.Energy,0,vessel.Volume,7,
                0,capacity,presets,chemicals,[],[],setup.Emagged,acid?.Name,alkali?.Name,acid?.PH,alkali?.PH));
    }

    public static string[] VesselWarnings(ChemistryCatalog catalog,LabSetup setup,PlanStep[] steps)
    {
        var vessel=catalog.Beakers.Single(v=>v.Path==setup.Beaker);
        List<string> warnings=[];
        if(vessel.ContainerFlags.Contains("PH_WEAK")&&steps.Any(s=>s.EstimatedPH is <1.5m or >12.5m ||
            s.Fermi?.Frames.Any(f=>f.PH is <1.5m or >12.5m)==true))
            warnings.Add("Эта ёмкость чувствительна к pH. В игре она может получить повреждения.");
        if(vessel.ContainerFlags.Contains("TEMP_WEAK")&&steps.Any(s=>s.EstimatedTemperature>=444 ||
            s.Fermi?.Frames.Any(f=>f.Temperature>=444)==true))
            warnings.Add("Эта ёмкость чувствительна к нагреву от 444 K. Проверьте материал.");
        return warnings.ToArray();
    }
}
