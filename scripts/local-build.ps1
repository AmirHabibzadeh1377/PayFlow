$ErrorActionPreference='Stop'
Set-Location "$PSScriptRoot/.."
./scripts/bootstrap.ps1
New-Item .local/runtime -ItemType Directory -Force | Out-Null
Copy-Item deploy/Runtime.Dockerfile .local/runtime/Dockerfile
dotnet restore --locked-mode --source https://api.nuget.org/v3/index.json
if($LASTEXITCODE){throw 'Restore failed'}
foreach($project in 'Api','Worker','ProviderSimulator'){
    dotnet publish "src/PayFlow.$project" -c Release --no-restore -o ".local/runtime/$project"
    if($LASTEXITCODE){throw 'Publish failed'}
}
docker build --tag payflow-lab:local .local/runtime
if($LASTEXITCODE){throw 'Image build failed'}
docker compose up -d --no-build --wait
if($LASTEXITCODE){throw 'Compose failed'}
