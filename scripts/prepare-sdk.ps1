$ErrorActionPreference = 'Stop'
Push-Location "$PSScriptRoot/.."
try {
    dotnet run --project scripts/Prepare.csproj -- @args
    if ($LASTEXITCODE -ne 0) { throw "SDK preparation failed ($LASTEXITCODE)" }
} finally { Pop-Location }
