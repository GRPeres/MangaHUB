# Staging only. Forward local port 15089 before running.
$ErrorActionPreference = 'Stop'
$credential = Import-Clixml "$env:LOCALAPPDATA/MangaHub/Lab/admin.xml"
Push-Location "$PSScriptRoot/../.."
try {
    @{username=$credential.UserName; password=$credential.GetNetworkCredential().Password} |
        ConvertTo-Json -Compress | python -X utf8 scripts/ocr/benchmark.py @args
    exit $LASTEXITCODE
} finally {
    Pop-Location
}
