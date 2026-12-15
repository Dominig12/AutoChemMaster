using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AutoChemMaster.Chemistry;
using BmTools;
using Microsoft.Win32;

namespace AutoChemMaster.Desktop;
public partial class MainWindow : Window
{
    readonly AppState state;
    ChemistryCatalog? catalog;
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromMilliseconds(500)};
    CancellationTokenSource? job;
    SynthesisPlan? shown;
    ActionTarget[] targets=[];
    readonly List<LabAddition> additions=[];
    bool ready,updating,polling;
    int lastLivePoll;
    RunStatus? lastStatus;
    public sealed record Choice(string Path,string Label);
    public sealed record DeviceChoice(LiveDispenser Device,string Label);
    public sealed record StepRow(int Index,string Description,string Temperature,string PH,string Energy,PlanStep Step);
    bool Online=>ModeBox.SelectedIndex==1;
    Reagent? Selected=>ReagentList.SelectedItem as Reagent;
    bool Running=>state.Status.State is "running" or "replanning";
    public MainWindow(AppState state)
    {
        this.state=state;InitializeComponent();
        TierBox.ItemsSource=BinBox.ItemsSource=Enumerable.Range(1,5).ToArray();
        TierBox.SelectedIndex=BinBox.SelectedIndex=0;
        ready=true;
        Loaded+=(_,_)=>{try{if(File.Exists(state.CatalogPath))LoadCatalog(state.Catalog);else Summary.Text="Загрузите папку исходников";}catch(Exception e){Status.Text=e.Message;}ControlsState();};
        timer.Tick+=(_,_)=>Tick();timer.Start();
        Closing+=(_,_)=>{timer.Stop();job?.Cancel();state.Stop();};
    }
    // Executed on the UI dispatcher by CI with a synthetic exported catalog.
    internal async Task SmokeTestAsync()
    {
        if(catalog==null||catalog.Parser.IndexOf("SpacemanDMM",StringComparison.Ordinal)<0)
            throw new InvalidOperationException("Smoke catalog was not loaded.");
        if(MachineBox.Items.Count==0||BeakerBox.Items.Count==0)throw new InvalidOperationException("Equipment metadata was not loaded.");
        ReagentList.SelectedItem=(ReagentList.ItemsSource as Reagent[])?.Single(r=>r.Path=="/datum/reagent/a");
        if(Selected==null||DependencyTree.Items.Count==0||string.IsNullOrEmpty(DetailsText.Text))throw new InvalidOperationException("Reagent view was not populated.");
        AmountBox.Text="5";
        await Plan(false,CancellationToken.None);
        if(shown==null||shown.Expected!=5||shown.Steps.Length==0||StepsGrid.Items.Count!=shown.Steps.Length)
            throw new InvalidOperationException("Desktop simulation did not render the expected plan.");
        StepsGrid.SelectedIndex=0;
        if(string.IsNullOrEmpty(StepDetails.Text))throw new InvalidOperationException("Step inspector was not populated.");
    }
    static decimal Num(TextBox b,decimal min,decimal max)
    {
        if(!(decimal.TryParse(b.Text,NumberStyles.Number,CultureInfo.CurrentCulture,out var n)||decimal.TryParse(b.Text,NumberStyles.Number,CultureInfo.InvariantCulture,out n))||n<min||n>max)throw new PlanningException("Некорректное числовое значение: "+b.Text);
        return n;
    }
    ChemistryCatalog Catalog()=>catalog??throw new PlanningException("Загрузите каталог.");
    Reagent Reagent()=>Selected??throw new PlanningException("Выберите реагент.");
    ConnectionSettings Connection()=>state.Connection??throw new PlanningException("Настройте подключение.");
    LabSetup Setup()=>new((MachineBox.SelectedItem as Choice)?.Path??throw new PlanningException("Выберите раздатчик."),(BeakerBox.SelectedItem as Choice)?.Path??throw new PlanningException("Выберите ёмкость."),(int)(TierBox.SelectedItem??1),(int)(BinBox.SelectedItem??1),Num(EnergyBox,0,1000000),EmagBox.IsChecked==true);
    LiveDispenser Device()=>Online?(DeviceBox.SelectedItem as DeviceChoice)?.Device??throw new PlanningException("Выберите окно игры."):Lab.Create(Catalog(),Setup());
    void ControlsState()
    {
        if(!ready)return;bool idle=job==null&&!Running;
        BuildButton.IsEnabled=ConnectButton.IsEnabled=RefreshButton.IsEnabled=ModeBox.IsEnabled=idle;
        PlanButton.IsEnabled=idle&&Selected!=null;
        RunButton.IsEnabled=idle&&Online&&Selected!=null&&DeviceBox.SelectedItem is DeviceChoice d&&targets.Any(t=>t.Identity==d.Device.Identity&&t.Generation==d.Device.Generation&&t.Actions.Contains("dispense"));
        StopButton.IsEnabled=!idle;
    }
    async void Work(Func<CancellationToken,Task> work)
    {
        if(job!=null||Running)return;using var cts=new CancellationTokenSource();job=cts;ControlsState();Status.Text="Выполняется…";
        try{await work(cts.Token);if(!Running)Status.Text="Готово";}
        catch(OperationCanceledException){Status.Text="Отменено";}
        catch(Exception e){Status.Text=e.Message;MessageBox.Show(this,e.Message,"AutoChemMaster",MessageBoxButton.OK,MessageBoxImage.Warning);}
        finally{job=null;ControlsState();}
    }
    void BuildClick(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFolderDialog{Title="Папка билда с tgstation.dme",InitialDirectory=state.BuildPath??""};
        if(dialog.ShowDialog(this)!=true)return;
        Work(async ct=>{var c=await Task.Run(()=>state.Rebuild(dialog.FolderName,ct),ct);ct.ThrowIfCancellationRequested();LoadCatalog(c);});
    }
    void LoadCatalog(ChemistryCatalog c)
    {
        catalog=c;Summary.Text=$"{c.Reagents.Length} реагентов · {c.Reactions.Length} реакций · {c.Diagnostics.Length} диагностик · {c.Parser}";
        updating=true;
        MachineBox.ItemsSource=c.Dispensers.Select(x=>new Choice(x.Path,x.Name+" — "+x.Path)).ToArray();
        BeakerBox.ItemsSource=c.Beakers.Where(x=>!x.NoReact&&!x.Prefilled).Select(x=>new Choice(x.Path,x.Name+" ("+x.Volume+" u)")).ToArray();
        MachineBox.SelectedIndex=BeakerBox.SelectedIndex=0;updating=false;UpdateInventory();RefreshList();
    }
    void SearchChanged(object sender,RoutedEventArgs e){if(ready)RefreshList();}
    void AmountChanged(object sender,TextChangedEventArgs e){if(ready&&Selected!=null)ShowDependencies();}
    void EquipmentChanged(object sender,RoutedEventArgs e){if(ready&&!updating){UpdateInventory();if(FilterBox.SelectedIndex==3)RefreshList();}}
    void ModeChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready)return;LabPanel.Visibility=Online?Visibility.Collapsed:Visibility.Visible;LivePanel.Visibility=Online?Visibility.Visible:Visibility.Collapsed;UpdateInventory();RefreshList();
    }
    void UpdateInventory()
    {
        if(!ready||updating)return;
        try{RenderInventory(Device().Value);}
        catch(Exception e){InventoryText.Text=e.Message;SupplyList.ItemsSource=null;}ControlsState();
    }
    void RenderInventory(DispenserView d)
    {
        InventoryText.Text=$"Ёмкость: {d.BeakerVolume}/{d.BeakerCapacity} u\nХранилище: {d.StoredVolume}/{d.StorageCapacity} u\nЭнергия: {d.Energy}\npH: {d.BeakerPH}\nСостав: "+string.Join(", ",(d.Beaker??[]).Select(x=>$"{x.Name}: {x.Volume}"))+"\nЗапасы: "+string.Join(", ",(d.Storage??[]).Select(x=>$"{x.Name}: {x.Volume}"));
        SupplyList.ItemsSource=(d.Chemicals??[]).Select(x=>x.Name??x.Id).OrderBy(x=>x).ToArray();
    }
    void RefreshList()
    {
        if(catalog==null||updating)return;var path=Selected?.Path;var graph=new ReactionGraph(catalog);
        HashSet<string> direct=[];try{direct=Device().Value.Chemicals?.Select(x=>x.Id).ToHashSet()??[];}catch{}
        ReagentList.ItemsSource=catalog.Reagents.Where(r=>(r.Name+" "+r.Path).Contains(SearchBox.Text,StringComparison.OrdinalIgnoreCase))
            .Where(r=>FilterBox.SelectedIndex switch{1=>graph.Recipes(r.Path).Any(x=>x.Results[r.Path]>x.Inputs.GetValueOrDefault(r.Path)),2=>graph.Recipes(r.Path).Any(x=>!x.Zero("FermiChem")),3=>direct.Contains(r.Key),_=>true})
            .OrderBy(x=>x.Name,StringComparer.CurrentCultureIgnoreCase).ToArray();
        ReagentList.SelectedItem=(ReagentList.ItemsSource as Reagent[])?.FirstOrDefault(r=>r.Path==path);ControlsState();
    }
    void ReagentChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready)return;
        if(Selected is not {} r||catalog==null){TitleText.Text="Выберите реагент";PropertyText.Text="";DetailsText.Clear();RecipesText.Clear();DependencyTree.Items.Clear();ControlsState();return;}
        TitleText.Text=r.Name;PropertyText.Text=$"{r.Path}  |  pH {r.PH}  |  c {r.SpecificHeat}";
        DetailsText.Text=r.Description+"\n"+r.Source+"\n\n"+string.Join("\n",r.Fields.Select(x=>x.Key+" = "+x.Value))+"\n"+string.Join("\n",r.Diagnostics);
        var graph=new ReactionGraph(catalog);
        RecipesText.Text=string.Join("\n\n",graph.Recipes(r.Path).Select(x=>$"{x.Name} — {x.Path}\n{Format(x.Inputs)} → {Format(x.Results)}\nКатализаторы: {Format(x.Catalysts)}\n{x.Source}\n{string.Join("; ",x.Diagnostics)}\n"+(!x.Zero("FermiChem")?string.Join("; ",FermiSupport.Inspect(x).Reasons):"")));
        ShowDependencies();ControlsState();
    }
    static string Format(Dictionary<string,decimal> m)=>string.Join(", ",m.Select(x=>$"{x.Value:0.###} u {x.Key}"));
    void ShowDependencies()
    {
        if(catalog==null||Selected==null)return;DependencyTree.Items.Clear();
        try{var d=new ReactionGraph(catalog).Tree(Selected.Path,Num(AmountBox,1,10000),new HashSet<string>());
            TreeViewItem Node(Dependency dep){var n=new TreeViewItem{Header=$"{dep.Amount:0.###} u {dep.Reagent} [{dep.Status}]"};foreach(var a in dep.Alternatives){var b=new TreeViewItem{Header=a.Reaction};foreach(var x in a.Inputs.Concat(a.Catalysts))b.Items.Add(Node(x));n.Items.Add(b);}return n;}
            var root=Node(d);root.IsExpanded=true;DependencyTree.Items.Add(root);}catch(PlanningException){}
    }
    void ConnectClick(object sender,RoutedEventArgs e)
    {
        if(AppState.IsManaged){ModeBox.SelectedIndex=1;Work(Refresh);return;}
        var dialog=new ConnectionWindow(state){Owner=this};
        if(dialog.ShowDialog()==true){ModeBox.SelectedIndex=1;Work(Refresh);}
    }
    void RefreshClick(object sender,RoutedEventArgs e)=>Work(Refresh);
    async Task Refresh(CancellationToken ct)
    {
        using var client=new LiveClient(Connection());var devices=await client.ReadAsync(ct);
        try{targets=await client.TargetsAsync(ct);}catch(PlanningException){targets=[];}
        var old=(DeviceBox.SelectedItem as DeviceChoice)?.Device;
        var rows=devices.Select(d=>new DeviceChoice(d,d.Identity.StreamId+" · "+d.Value.BeakerVolume+"/"+d.Value.BeakerCapacity+" u")).ToArray();
        DeviceBox.ItemsSource=rows;DeviceBox.SelectedItem=rows.FirstOrDefault(x=>old?.Identity==x.Device.Identity&&old.Generation==x.Device.Generation)??rows.FirstOrDefault();UpdateInventory();
    }
    void PlanClick(object sender,RoutedEventArgs e)=>Work(ct=>Plan(false,ct));
    void RunClick(object sender,RoutedEventArgs e)=>Work(ct=>Plan(true,ct));
    async Task Plan(bool execute,CancellationToken ct)
    {
        var c=Catalog();var r=Reagent();var online=Online;var setup=online?null:Setup();var d=Device();var settings=online?Connection():null;
        var req=new PlanRequest(d.Identity,d.Generation,r.Path,Num(AmountBox,1,10000),ThermalBox.IsChecked==true,FermiBox.IsChecked==true,AdjustBox.IsChecked==true,Num(PurityBox,0,100)/100,OptimizeBox.IsChecked==true,RecoverBox.IsChecked==true,ReuseBox.IsChecked==true);
        if(online){using var client=new LiveClient(settings!);d=(await client.ReadAsync(ct)).SingleOrDefault(x=>x.Identity==req.Identity&&x.Generation==req.Generation)??throw new PlanningException("Раздатчик отключён.");if(execute)targets=await client.TargetsAsync(ct);}
        var plan=await Task.Run(()=>new SynthesisPlanner(c,d,req.AllowThermal,req.AllowFermi,req.AllowPHAdjustment).Plan(req.Reagent,req.Amount,req.MinimumPurity,req.OptimizePurity,req.ResumeExisting,ct),ct);
        if(setup!=null)plan=plan with{Warnings=[..plan.Warnings,..Lab.VesselWarnings(c,setup,plan.Steps)]};
        ShowPlan(plan);if(!execute)return;
        if(settings==null||!settings.CanAct||!targets.Any(t=>t.Identity==req.Identity&&t.Generation==req.Generation&&t.InterfaceName=="ChemDispenser"&&plan.Steps.All(s=>t.Actions.Contains(s.Action))))throw new PlanningException("Окно не поддерживает необходимые действия.");
        ct.ThrowIfCancellationRequested();state.Start(plan,settings,req);
    }
    void ShowPlan(SynthesisPlan p)
    {
        shown=p;PlanSummary.Text=$"Выход: {p.Expected} u | расчётная чистота: {p.EstimatedPurity:P2}\n"+string.Join("\n",p.Warnings);
        StepsGrid.ItemsSource=p.Steps.Select((s,i)=>new StepRow(i+1,s.Description,s.EstimatedTemperature?.ToString("0.##")??"?",s.EstimatedPH?.ToString("0.##")??"?",s.RemainingEnergy?.ToString("0.##")??"?",s)).ToArray();
    }
    void StepChanged(object sender,SelectionChangedEventArgs e)
    {
        if(StepsGrid.SelectedItem is not StepRow row)return;var s=row.Step;
        StepDetails.Text=$"{s.Description}\nЁмкость до: {Format(s.Before.Beaker)}\nПосле: {Format(s.After.Beaker)}\nХранилище: {Format(s.After.Storage)}\nРеакции: "+string.Join("\n",s.Reactions.Select(x=>x.Path))+(s.Fermi is {} f?"\nFermi: "+f.Ticks+" тиков; чистота "+f.EstimatedPurity.ToString("P2"):"");
    }
    void MixClick(object sender,RoutedEventArgs e)=>Work(async ct=>{
        var c=Catalog();var setup=Setup();var next=new LabAddition(Reagent().Path,Num(PortionBox,0.001m,10000),Num(TempBox,0,10000),Num(MixPurityBox,0,100)/100);
        var input=additions.Append(next).ToArray();var steps=await Task.Run(()=>new SynthesisPlanner(c,Lab.Create(c,setup),true,true).MixInOrder(input,ct),ct);additions.Add(next);
        MixText.Text=string.Join("\n",steps.Select(s=>$"{s.Description} | {s.EstimatedTemperature} K | pH {s.EstimatedPH}\n{Format(s.After.Beaker)}"))+"\n"+string.Join("\n",Lab.VesselWarnings(c,setup,steps));
    });
    void ClearMixClick(object sender,RoutedEventArgs e){if(job==null){additions.Clear();MixText.Clear();}}
    void StopClick(object sender,RoutedEventArgs e){job?.Cancel();state.Stop();}
    void TraceClick(object sender,RoutedEventArgs e){if(state.LastTrace is string p&&File.Exists(p))Process.Start(new ProcessStartInfo("explorer.exe"){UseShellExecute=true,ArgumentList={"/select,",p}});}
    async void Tick()
    {
        var s=state.Status;
        if(job==null&&s.State!="idle"&&!Equals(lastStatus,s)){
            lastStatus=s;Status.Text=$"{s.State} · {s.Completed}/{s.Total} · {s.Message}";
            Progress.Maximum=Math.Max(1,s.Total);Progress.Value=Math.Clamp(s.Completed,0,Progress.Maximum);
            if(state.CurrentPlan is {} p&&!ReferenceEquals(p,shown))ShowPlan(p);
        }
        ControlsState();
        if(!Online||polling||job!=null||Environment.TickCount-lastLivePoll<1500||DeviceBox.SelectedItem is not DeviceChoice selected)return;
        lastLivePoll=Environment.TickCount;polling=true;
        try{
            using var client=new LiveClient(Connection());
            var d=(await client.ReadAsync(CancellationToken.None)).SingleOrDefault(x=>x.Identity==selected.Device.Identity&&x.Generation==selected.Device.Generation);
            if(!Online||DeviceBox.SelectedItem is not DeviceChoice now||now.Device.Identity!=selected.Device.Identity||now.Device.Generation!=selected.Device.Generation)return;
            if(d is null){InventoryText.Text="Раздатчик отключён. Обновите список окон.";targets=[];ControlsState();return;}
            RenderInventory(d.Value);
        }catch(Exception e){InventoryText.Text="Связь: "+e.Message;}finally{polling=false;}
    }
}