using System.Diagnostics;

namespace AutoChemMaster.Chemistry;
public static class FolderPicker
{
    // Fixed script only: no user text is passed to the PowerShell command.
    private const string Script="""
Add-Type -AssemblyName System.Windows.Forms
$dialog = New-Object System.Windows.Forms.FolderBrowserDialog
$dialog.Description = 'Select the SS13 source folder containing tgstation.dme'
$dialog.ShowNewFolderButton = $false
$owner = New-Object System.Windows.Forms.Form
$owner.TopMost = $true
$owner.ShowInTaskbar = $false
$owner.Opacity = 0
$owner.Show()
try {
    if ($dialog.ShowDialog($owner) -eq [System.Windows.Forms.DialogResult]::OK) {
        [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
        [Console]::WriteLine($dialog.SelectedPath)
    }
} finally { $dialog.Dispose(); $owner.Dispose() }
""";
    public static async Task<string?> PickAsync(CancellationToken ct)
    {
        if(!OperatingSystem.IsWindows())throw new PlanningException("On this OS, enter the local folder path manually.");
        var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe")){
            UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true,
            StandardOutputEncoding=System.Text.Encoding.UTF8};
        foreach(var key in start.Environment.Keys.Where(k=>k.StartsWith("BM_TOOLS_",StringComparison.OrdinalIgnoreCase)||
            k.StartsWith("Interceptor__",StringComparison.OrdinalIgnoreCase)).ToArray())start.Environment.Remove(key);
        foreach(var arg in new[]{"-NoLogo","-NoProfile","-STA","-Command",Script})start.ArgumentList.Add(arg);
        using var process=Process.Start(start)??throw new PlanningException("Cannot open folder dialog.");
        try{
            var output=process.StandardOutput.ReadToEndAsync(ct);
            var errors=process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            var path=(await output).Trim();
            if(process.ExitCode!=0)throw new PlanningException("Folder dialog failed: "+await errors);
            return string.IsNullOrWhiteSpace(path)?null:path;
        }catch(OperationCanceledException){if(!process.HasExited)process.Kill();throw;}
    }
}
