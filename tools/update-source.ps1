param([string]$Revision = 'master')
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path -Parent $PSScriptRoot)
$source = Join-Path (Get-Location) 'source'
function Git {
    & git @args
    if ($LASTEXITCODE -ne 0) { throw "Git failed: $args" }
}
if (-not (Test-Path (Join-Path $source '.git'))) {
    Git clone --filter=blob:none --no-checkout --depth 1 https://github.com/BlueMoon-Labs/BlueMoon-Station.git $source
    Git -C $source sparse-checkout init --no-cone
    Git -C $source sparse-checkout set --no-cone '*.dm' '*.dme'
}
Git -C $source fetch --depth 1 origin $Revision
Git -C $source checkout --detach FETCH_HEAD
$sha = (& git -C $source rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0) { throw "Unable to identify source revision" }
dotnet run --project AutoChemMaster.csproj -- catalog $source $sha (Join-Path (Get-Location) 'catalog.json')
if ($LASTEXITCODE -ne 0) { throw 'Catalog generation failed' }
