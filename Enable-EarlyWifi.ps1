#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $Profile,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $Interface
)
$ErrorActionPreference = 'Stop'
if ($Profile -match '[*?"]' -or $Interface -match '[*?"]') {
    throw 'Specify one exact profile and interface.'
}
if ($PSCmdlet.ShouldProcess("$Interface / $Profile", 'Start WLAN AutoConfig at boot and enable automatic connection')) {
    $service = Get-Service -Name WlanSvc
    if ($service.StartType -eq 'Disabled') { throw 'WLAN AutoConfig is disabled. Check system policy.' }
    Start-Service -Name WlanSvc
    $netsh = Join-Path $env:SystemRoot 'System32/netsh.exe'
    & $netsh wlan show profile "name=$Profile" "interface=$Interface" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Saved profile not found on this interface.' }
    Set-Service -Name WlanSvc -StartupType Automatic
    & $netsh wlan set profileparameter "name=$Profile" "interface=$Interface" connectionmode=auto
    if ($LASTEXITCODE -ne 0) { throw 'Could not enable automatic connection. Check profile permissions.' }
}
