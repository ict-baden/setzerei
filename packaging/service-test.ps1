# SPDX-License-Identifier: MIT
<#
  Richtet Server und Agent auf einem Windows-Rechner als Dienst ein und wartet, bis sie laufen. Der Rechner wird danach weggeworfen (CI).
    packaging/service-test.ps1 -Server publish\win-x64 -Agent publish\agent-win-x64
  Braucht Administratorrechte und legt echte Dienste an.
#>
param(
    [Parameter(Mandatory)] [string] $Server,
    [Parameter(Mandatory)] [string] $Agent
)
$ErrorActionPreference = 'Stop'
$company = Join-Path $env:ProgramData 'ICT-Baden'
$data = Join-Path $company 'Setzerei'
$agentData = Join-Path $company 'Setzerei Agent'
$programs = Join-Path $env:ProgramFiles 'Setzerei-Probe'
$url = 'http://127.0.0.1:9320'

function Step([string] $text) { Write-Host "== $text" }
function Assert($condition, [string] $text) { if (-not $condition) { throw "Nicht erfüllt: $text" } }
function Invoke-Program([string] $file, [string[]] $arguments) {
    & $file @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$(Split-Path $file -Leaf) $($arguments[0]) endet mit $LASTEXITCODE." }
}
function Get-Events([string] $source) { Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = $source } -ErrorAction SilentlyContinue }
function Show-Logs {
    Get-CimInstance Win32_Service -Filter "Name LIKE 'Setzerei%'" | ForEach-Object { Write-Host "$($_.Name): $($_.State), Ende $($_.ExitCode)" }
    foreach ($folder in $data, $agentData) { Get-ChildItem (Join-Path $folder 'logs') -ErrorAction SilentlyContinue | Get-Content -Tail 30 | Write-Host }
    foreach ($source in 'Setzerei', 'SetzereiAgent') { Get-Events $source | Select-Object -First 5 | ForEach-Object { Write-Host "$source $($_.LevelDisplayName): $($_.Message)" } }
}
function Wait-Ready {
    foreach ($i in 1..40) {
        try { if ((Invoke-WebRequest "$url/health/ready" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200) { return } } catch { Start-Sleep -Seconds 1 }
    }
    throw 'Der Server wird nicht bereit.'
}
function Assert-Service([string] $name) {
    $service = Get-CimInstance Win32_Service -Filter "Name='$name'"
    Assert ($service.State -eq 'Running') "$name läuft"
    Assert ($service.StartName -eq "NT SERVICE\$name") "$name hat sein eigenes Konto (ist: $($service.StartName))"
}
function Send([string] $path, $body) {
    Invoke-RestMethod "$url/api/v1$path" -Method Post -Headers @{ 'X-Setzerei' = '1' } -WebSession $script:session -ContentType 'application/json' -Body ($body | ConvertTo-Json -Depth 4)
}

foreach ($path in $data, $agentData, $programs) { Assert (-not (Test-Path $path)) "Vor der Prüfung gibt es $path nicht" }
Assert (-not (Get-Service 'Setzerei*')) 'Vor der Prüfung gibt es keinen Dienst'

try {
    $null = New-Item $programs -ItemType Directory
    Copy-Item $Server (Join-Path $programs 'server') -Recurse
    Copy-Item $Agent (Join-Path $programs 'agent') -Recurse
    $serverProgram = Join-Path $programs 'server\setzerei.exe'
    $agentProgram = Join-Path $programs 'agent\setzerei-agent.exe'

    Step 'Server mit service install'
    Invoke-Program $serverProgram 'service', 'install'
    Wait-Ready
    Assert-Service 'Setzerei'
    Assert (@(Get-ChildItem (Join-Path $data 'logs')).Count -gt 0) 'Der Dienst schreibt sein Protokoll'
    $code = (Get-Content (Join-Path $data 'einrichtungscode.txt') -Raw).Trim()
    Assert $code 'Den Einrichtungscode gibt es'
    Assert (-not (Get-Events 'Setzerei' | Where-Object { $_.ToXml().Contains($code) })) 'Der Einrichtungscode steht nicht in der Ereignisanzeige'

    Step 'Eine Sicherung des Administrators stört den Dienst nicht'
    Invoke-Program $serverProgram 'backup'
    $rights = (Get-Acl (Join-Path $data 'backup')).Access | Where-Object { $_.IdentityReference.Value -eq 'NT SERVICE\Setzerei' }
    Assert $rights 'Der Dienst kommt in den Ordner der Sicherungen'

    Step 'Ein Startfehler steht in der Ereignisanzeige'
    Stop-Service Setzerei
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 9320)
    $listener.Start()
    $null = sc.exe start Setzerei
    foreach ($i in 1..20) { $failure = Get-Events 'Setzerei' | Where-Object { $_.Level -eq 2 } | Select-Object -First 1; if ($failure) { break }; Start-Sleep -Seconds 1 }
    $listener.Stop()
    Assert $failure 'Der Grund steht in der Ereignisanzeige'
    Start-Service Setzerei
    Wait-Ready

    Step 'Agent mit connect --service'
    $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $password = 'Probe-' + [guid]::NewGuid().ToString('N')
    $null = Send '/setup' @{ code = $code; instanceName = 'Probe'; language = 'de'; timeZone = 'Europe/Berlin'; admin = @{ userName = 'admin'; displayName = 'Probe'; password = $password } }
    $id = (Send '/computers' @{ name = 'PC-1' }).id
    $agentCode = (Send "/computers/$id/code" @{ hours = 1 }).code
    Invoke-Program $agentProgram 'connect', '--server', $url, '--code', $agentCode, '--allow-http', '--service'
    foreach ($i in 1..30) {
        $state = (Invoke-RestMethod "$url/api/v1/computers/$id" -WebSession $session).state
        if ($state -eq 'connected') { break }
        Start-Sleep -Seconds 1
    }
    Assert ($state -eq 'connected') "Der Agent verbindet sich (ist: $state)"
    Assert-Service 'SetzereiAgent'
    Assert (@(Get-ChildItem (Join-Path $agentData 'logs')).Count -gt 0) 'Der Agent schreibt sein Protokoll'

    Step 'Entfernen'
    Invoke-Program $agentProgram 'service', 'uninstall'
    Invoke-Program $serverProgram 'service', 'uninstall'
    foreach ($source in 'Setzerei', 'SetzereiAgent') { Assert (-not (Test-Path "HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$source")) "Die Quelle $source ist weg" }
    Assert (Test-Path (Join-Path $data 'setzerei.db')) 'Die Daten bleiben'
} catch {
    Show-Logs
    throw
}
Write-Host 'Dienst bestanden.'
