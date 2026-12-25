# Cross-check independent PostgreSQL databases without exposing credentials.
$ErrorActionPreference='Stop'
Set-Location "$PSScriptRoot/.."
function Read-LabRows([string]$Database,[string]$Query){
    $rows=docker compose exec -T postgres psql -U postgres -d $Database -v ON_ERROR_STOP=1 -Atc $Query
    if($LASTEXITCODE){throw "Cannot read PayFlow sandbox database $Database"}
    return $rows
}
$seen=[Collections.Generic.HashSet[string]]::new()
foreach($db in @('atlas','nova')){
    $ids=Read-LabRows $db "select id from ledger where effect and account like 'shop2-%' and notice::jsonb->>'kind'='Capture'"
    foreach($id in $ids){if(!$seen.Add($id)){throw "Operation repeated across providers"}}
}
$internal=Read-LabRows 'payflow' "select m.operation from movements m join operations o on o.id=m.operation where o.merchant='shop2' and m.kind='Capture'"
foreach($id in $internal){if(!$seen.Remove($id)){throw "Missing external operation"}}
if($seen.Count){throw "$($seen.Count) external operations without internal movements"}
$counts=Read-LabRows 'payflow' "select count(*) from (select payment from attempts where state='Succeeded' group by payment having count(*)>1) d"
if([int]$counts){throw 'Duplicate captures'}
$invalid=Read-LabRows 'payflow' "select count(*) from payments where reserved+refunded>captured or reserved<0 or refunded<0 or captured not in (0,amount)"
if([int]$invalid){throw 'Invalid financial bounds'}
"Matched $(@($internal).Count) shop2 captures. No duplicate payments or invalid balances."
Read-LabRows 'payflow' "select left(order_id,37),status,count(*),round(percentile_cont(0.95) within group(order by extract(epoch from updated_at-created_at))::numeric,3) from payments where order_id like 'load-%' group by 1,2 order by 1,2"
