param(
    [Parameter(Mandatory = $true)]
    [string]$Cs2Managed
)

$ErrorActionPreference = 'Stop'
$managedPath = (Resolve-Path -LiteralPath $Cs2Managed).Path
if (-not (Test-Path -LiteralPath (Join-Path $managedPath 'Game.dll') -PathType Leaf)) {
    throw 'Select the Cities2_Data/Managed directory from your Cities: Skylines II installation.'
}
$dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop).Source

$projects = [ordered]@{
    Cargo3Briar = 'src/Cargo3Briar/Cargo3Briar.csproj'
    MSAStockTools = 'src/MSAStockTools/StockTools.csproj'
}
foreach ($module in $projects.Keys) {
    $project = Join-Path $PSScriptRoot $projects[$module]
    & $dotnet build $project -c Release "-p:Cs2Managed=$managedPath"
    if ($LASTEXITCODE -ne 0) {
        throw "The Release build failed for $module."
    }
}

$content = Join-Path $PSScriptRoot 'artifacts/Content'
New-Item -ItemType Directory -Force -Path $content | Out-Null
foreach ($module in $projects.Keys) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "src/$module/bin/Release/netstandard2.1/$module.dll") -Destination $content
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ui/Cargo3.mjs') -Destination $content
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'mod.json') -Destination $content
Write-Host "Built mod files in $content"
