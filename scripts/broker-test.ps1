# Run only against the local, otherwise idle, PayFlow distributed sandbox.
$ErrorActionPreference='Stop'
Set-Location "$PSScriptRoot/.."
function Read-PayFlowCount([string]$query){
    $value=docker compose exec -T postgres psql -U postgres -d payflow -Atc $query
    if($LASTEXITCODE){throw 'Postgres unavailable'}
    return [int]$value
}
$port=if($env:PAYFLOW_PORT){$env:PAYFLOW_PORT}else{5180}
$token=docker compose exec -T api dotnet PayFlow.Api.dll token shop1 merchant
if($LASTEXITCODE){throw 'Identity not available'}
$key=[guid]::NewGuid().ToString("N")
$headers=@{Authorization="Bearer $token";"Idempotency-Key"=$key}
$body=@{orderId="broker-$key";amountMinor=12500;currency='AED';paymentMethodToken='tok_demo_approved'}|ConvertTo-Json
docker compose --profile distributed pause kafka
if($LASTEXITCODE){throw "Start the distributed sandbox first"}
try{
    $result=Invoke-RestMethod -Uri http://127.0.0.1:$port/api/v1/payments -Headers $headers -Method Post -Body $body -ContentType application/json
    $id=[guid]$result.paymentId
    $deadline=(Get-Date).AddSeconds(50)
    while((Read-PayFlowCount "select count(*) from payments where id='$id' and status='Succeeded'") -ne 1){
        if((Get-Date) -gt $deadline){throw 'Payment did not settle during broker outage'}
        Start-Sleep -Milliseconds 500
    }
    if((Read-PayFlowCount "select count(*) from outbox where stream_id='$id' and published_at is null") -lt 2){throw 'Expected pending events'}
}finally{docker compose --profile distributed unpause kafka}
$deadline=(Get-Date).AddSeconds(120)
do{
    $converged=Read-PayFlowCount "select count(*) from projection where stream_id='$id' and version=2 and not exists(select 1 from outbox where stream_id='$id' and published_at is null)"
    if($converged -eq 1){break}
    Start-Sleep 1
}while((Get-Date) -lt $deadline)
if($converged -ne 1){throw "Stream not caught up"}
if((Read-PayFlowCount "select count(*) from movements join operations o on o.id=operation where o.payment='$id'") -ne 1){throw 'Capture count mismatch'}
"T19 broker pause and recovery passed for $id"
