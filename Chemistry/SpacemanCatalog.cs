using System.Diagnostics;
using System.Text.Json;

namespace AutoChemMaster.Chemistry;
public sealed record DmmType(string Path,string? Parent,string Root,int Order,string Source,
    Dictionary<string,string> Fields,string[] Unresolved,Dictionary<string,string> Hooks);
public sealed record DmmExport(int Schema,string Parser,string[] Diagnostics,DmmType[] Types);

public static class SpacemanCatalog
{
    public static string ExporterPath => Environment.GetEnvironmentVariable("AUTOCHEM_DMM_EXPORTER") ??
        Path.Combine(AppContext.BaseDirectory,OperatingSystem.IsWindows()?"autochem-dmm-export.exe":"autochem-dmm-export");
    public static ChemistryCatalog Scan(string source,string revision,CancellationToken ct=default)
    {
        string input=Path.Combine(Path.GetFullPath(source),"tgstation.dme");
        if(!File.Exists(input))throw new FileNotFoundException("Expected tgstation.dme",input);
        var exporter=Path.GetFullPath(ExporterPath);
        if(!File.Exists(exporter))throw new InvalidOperationException("SpacemanDMM exporter missing. Install the complete desktop release or build tools/dmm-export.");
        string output=Path.Combine(Path.GetTempPath(),"autochem-"+Guid.NewGuid().ToString("N")+".json");
        try{
            var info=new ProcessStartInfo(exporter){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true,WorkingDirectory=Path.GetDirectoryName(input)!};
            info.ArgumentList.Add(input);info.ArgumentList.Add(output);
            using var process=Process.Start(info)??throw new InvalidOperationException("Unable to start SpacemanDMM.");
            var errors=process.StandardError.ReadToEndAsync();var stdout=process.StandardOutput.ReadToEndAsync();
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromMinutes(5));
            try{process.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();}
            catch(OperationCanceledException){if(!process.HasExited)process.Kill(entireProcessTree:true);throw;}
            var stderr=errors.GetAwaiter().GetResult();stdout.GetAwaiter().GetResult();
            if(process.ExitCode!=0||!File.Exists(output))throw new InvalidDataException("SpacemanDMM export failed: "+stderr[..Math.Min(stderr.Length,3000)]);
            var result=JsonSerializer.Deserialize<DmmExport>(File.ReadAllText(output),ChemistryCatalog.Json)??throw new InvalidDataException("Empty SpacemanDMM export.");
            ct.ThrowIfCancellationRequested();
            return new SourceScanner().ImportTree(source,revision,result);
        }finally{if(File.Exists(output))File.Delete(output);}
    }
}