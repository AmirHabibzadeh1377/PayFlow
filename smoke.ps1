$ErrorActionPreference = 'Stop'
$url = 'http://localhost:5080/payments'
$key = [guid]::NewGuid()
function Test-Charge($amount, $expected) {
    $payload = @{key=$key; cents=$amount} | ConvertTo-Json
    $response = Invoke-WebRequest $url -Method Post -ContentType application/json -Body $payload -SkipHttpErrorCheck
    if ($response.StatusCode -ne $expected) { throw "Expected $expected" }
}
Test-Charge 0 400
Test-Charge 4900 201
Test-Charge 4900 200
Test-Charge 5000 409
1..2 | ForEach-Object {
    if ((Invoke-RestMethod "$url/$key/refund" -Method Post).status -ne 'Refunded') { throw 'Refund failed' }
}
Test-Charge 4900 200
if ((Invoke-RestMethod "$url/$key").status -ne 'Refunded') { throw 'Replay reversed refund' }
'Passed'
