param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/verifier')
)
$ErrorActionPreference = 'Stop'
$repository = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$output = [System.IO.Path]::GetFullPath($OutputDirectory)
$publish = Join-Path $output 'publish'
$archive = Join-Path $output 'SignalMiner.Verifier.zip'
New-Item -ItemType Directory -Path $publish -Force | Out-Null
dotnet publish (Join-Path $repository 'src/SignalMiner.Verifier/SignalMiner.Verifier.csproj') `
    --configuration Release --output $publish --no-restore -m:1 -nr:false -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw 'Verifier publish failed.' }
# Local settings and SMTP/database credentials must never be packaged.
if (Get-ChildItem -LiteralPath $publish -Filter 'appsettings.Local.json' -Recurse) { throw 'Local settings found in publish output.' }
Compress-Archive -Path (Join-Path $publish '*') -DestinationPath $archive -Force
Write-Output "Verifier deployment package: $archive"
