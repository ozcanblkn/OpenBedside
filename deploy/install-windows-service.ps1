# Installs the OpenBedside gateway as a Windows Service (run in an elevated PowerShell).
# The gateway calls UseWindowsService(), so the same binary runs as a console app or a service.
param(
    [string]$InstallDir = "C:\OpenBedside",
    [string]$Urls = "http://0.0.0.0:8080",
    [int]$SimulatedBeds = 0
)
$ErrorActionPreference = "Stop"
dotnet publish "$PSScriptRoot\..\src\OpenBedside.Gateway" -c Release -o $InstallDir
$exe = Join-Path $InstallDir "OpenBedside.Gateway.exe"
sc.exe create OpenBedside binPath= "`"$exe`" --urls $Urls --Gateway:EmbeddedSimulatorBeds=$SimulatedBeds" start= delayed-auto DisplayName= "OpenBedside Gateway"
sc.exe description OpenBedside "ICU device-integration gateway: monitors, ventilators, pumps -> HL7 / FHIR"
sc.exe failure OpenBedside reset= 86400 actions= restart/5000/restart/5000/restart/30000
New-NetFirewallRule -DisplayName "OpenBedside monitors (BSP)" -Direction Inbound -Protocol TCP -LocalPort 5600 -Action Allow | Out-Null
New-NetFirewallRule -DisplayName "OpenBedside ventilators (VNT)" -Direction Inbound -Protocol UDP -LocalPort 5601 -Action Allow | Out-Null
New-NetFirewallRule -DisplayName "OpenBedside ADT (MLLP)" -Direction Inbound -Protocol TCP -LocalPort 2575 -Action Allow | Out-Null
Start-Service OpenBedside
Write-Host "OpenBedside running: $Urls  (logs: Event Viewer > Windows Logs > Application)"
