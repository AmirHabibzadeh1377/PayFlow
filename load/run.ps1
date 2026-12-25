param([ValidateSet('healthy','duplicate','lost')][string]$Mode='healthy',[string]$Binary='k6',[switch]$Docker)
$ErrorActionPreference='Stop'
Set-Location "$PSScriptRoot/.."
New-Item .local -ItemType Directory -Force | Out-Null
$env:RUN=[guid]::NewGuid().ToString('N')
$env:MODE=$Mode
$env:TOKEN=(docker compose exec -T api dotnet PayFlow.Api.dll token shop2 merchant | Select-Object -Last 1)
if(!$env:TOKEN){throw 'Missing sandbox identity'}
$prefix=".local/$Mode-$env:RUN"
try{
  if($Docker){
    $network=if($env:COMPOSE_PROJECT_NAME){"$($env:COMPOSE_PROJECT_NAME)_default"}else{"payflow_default"}
    $reportDir=New-Item -ItemType Directory -Force ".local/k6-results"
    $source=(Resolve-Path load).Path
    docker run --rm --network $network -e TOKEN -e RUN -e MODE -e URL=http://api:8080 --mount "type=bind,source=$source,target=/load,readonly" --mount "type=bind,source=$($reportDir.FullName),target=/results" grafana/k6:1.2.3 run --quiet --summary-export "/results/$Mode-$env:RUN.json" /load/payments.js
    $result=$LASTEXITCODE
    Copy-Item "$reportDir/$Mode-$env:RUN.json" "$prefix.json"

  }else{
    & $Binary run --quiet --summary-export "$prefix.json" load/payments.js
    $result=$LASTEXITCODE
  }
}finally{Remove-Item Env:TOKEN}
$until=(Get-Date).AddMinutes(15)
do{
  $pending=docker compose exec -T postgres psql -U postgres -d payflow -Atc "select count(*) from payments where order_id like 'load-$env:RUN-%' and status not in ('Succeeded','Failed','NeedsReview')"
  if(!$LASTEXITCODE -and $pending -eq '0'){break}
  Start-Sleep 5
}while((Get-Date) -lt $until)
docker compose exec -T postgres psql -U postgres -d payflow -c "select status,count(*) as resources,count(m.operation) as captures,count(distinct p.id) as distinct_ids,percentile_cont(.95) within group(order by p.updated_at-p.created_at) as final_p95 from payments p left join attempts a on a.payment=p.id left join movements m on m.operation=a.id where order_id like 'load-$env:RUN-%' group by status" | Tee-Object "$prefix.txt"
$expected=(Get-Content "$prefix.json" -Raw | ConvertFrom-Json).metrics.accepted.count
$actual=docker compose exec -T postgres psql -U postgres -d payflow -Atc "select count(*) from payments where order_id like 'load-$env:RUN-%'"
if($Mode -eq 'duplicate'){
    if([int]$actual -lt [math]::Ceiling($expected/5) -or [int]$actual -gt [math]::Ceiling($expected/5)+3){throw 'Duplicate count mismatch'}
}elseif([int]$actual -ne $expected){throw 'Acceptance count mismatch'}
$bad=docker compose exec -T postgres psql -U postgres -d payflow -Atc "select count(*) from payments p where order_id like 'load-$env:RUN-%' and (case when status='Succeeded' then captured<>amount or (select count(*) from movements m join attempts a on a.id=m.operation where a.payment=p.id)<>1 else '$Mode'<>'lost' or status<>'Failed' or exists(select from operations where payment=p.id) end)"
if($LASTEXITCODE -or $bad -ne '0'){throw 'Invalid financial outcome'}
if($pending -ne '0' -or $result){throw 'Load targets or drain check failed'}
