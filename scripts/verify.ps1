$ErrorActionPreference='Stop'
Set-Location "$PSScriptRoot/.."
docker compose exec -T api dotnet PayFlow.Api.dll verify
if($LASTEXITCODE){throw 'PayFlow verify failed'}
