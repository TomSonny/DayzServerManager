param([switch]$Publish)
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    dotnet build DayzServerManager.sln -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $LASTEXITCODE" }
    dotnet run --project checks/DayzServerManager.Checks.csproj -c Release --no-build -- artifacts/checks
    if ($LASTEXITCODE -ne 0) { throw "Checks failed: $LASTEXITCODE" }
    if ($Publish) {
        dotnet publish DayzServerManager/DayzServerManager.csproj -c Release -r win-x64 --self-contained true -p:PublishTrimmed=false -o dist/DayzServerManager-win-x64 --nologo
        if ($LASTEXITCODE -ne 0) { throw "Publish failed: $LASTEXITCODE" }
    }
}
finally { Pop-Location }
