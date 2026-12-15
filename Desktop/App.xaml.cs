using System.IO;
using System.Windows;
using AutoChemMaster.Chemistry;
namespace AutoChemMaster.Desktop;
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string directory=AppContext.BaseDirectory;
        if(AppState.IsManaged){
            directory=Environment.GetEnvironmentVariable("BM_TOOLS_DATA_DIRECTORY")??"";
            if(!Path.IsPathFullyQualified(directory))throw new InvalidOperationException("Managed data directory required.");
        }
        Directory.CreateDirectory(directory);
        var window=new MainWindow(new AppState(directory));
        MainWindow=window;
        if(e.Args.Contains("--smoke-test"))
        {
            window.ContentRendered+=async(_,_)=>
            {
                try{await window.SmokeTestAsync();Shutdown(0);}
                catch(Exception ex){File.WriteAllText(Path.Combine(directory,"smoke-error.txt"),ex.ToString());Shutdown(1);}
            };
        }
        else if(AppState.IsManaged&&Console.IsInputRedirected)
            _=Task.Run(async()=>{try{await Console.In.ReadLineAsync();}catch(IOException){}await window.Dispatcher.InvokeAsync(window.Close);});
        window.Show();
    }
}