$ErrorActionPreference='Stop'
Set-Location "$PSScriptRoot/.."
docker compose exec -T api dotnet PayFlow.Api.dll demo
if($LASTEXITCODE){throw 'PayFlow demo failed'}
