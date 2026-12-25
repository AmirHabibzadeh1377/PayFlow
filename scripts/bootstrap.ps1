param([switch]$Distributed)
$ErrorActionPreference='Stop'
Set-Location "$PSScriptRoot/.."
if(!(Test-Path .env)){
    Get-Content .env.example | ForEach-Object {
        if($_ -match '^(JWT|HOOK_.*|.*PASSWORD)='){
            $bytes=New-Object byte[] 32
            [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
            $_+[BitConverter]::ToString($bytes).Replace('-','')
        }else{$_}
    } | Set-Content .env -Encoding ascii
}
if($Distributed){(Get-Content .env) -replace '^BROKER=.*','BROKER=kafka:9092' | Set-Content .env -Encoding ascii}
