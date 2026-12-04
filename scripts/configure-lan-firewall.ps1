<#
.SYNOPSIS
    Checks or configures Windows Defender Firewall inbound rules required for RemoteX LAN testing.
.PARAMETER Port
    TCP port used by RemoteX TLS LAN signaling (default: 47920).
.PARAMETER Apply
    When specified (requires elevated Administrator PowerShell), creates inbound rules for TCP signaling and RemoteX UDP media.
#>
param(
    [int]$Port = 47920,
    [switch]$Apply
)

$ErrorActionPreference = "Stop"

Write-Host "=== RemoteX LAN Firewall & Network Diagnostic ==="
Get-NetConnectionProfile | Format-Table Name, InterfaceAlias, NetworkCategory -AutoSize
Get-NetFirewallProfile | Format-Table Name, Enabled, DefaultInboundAction, DefaultOutboundAction -AutoSize

$existing = Get-NetFirewallRule -DisplayName "RemoteX*" -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Existing RemoteX firewall rules:"
    $existing | Format-Table DisplayName, Enabled, Direction, Profile, Action -AutoSize
} else {
    Write-Host "No RemoteX Windows Firewall rules are currently installed."
}

if (-not $Apply) {
    Write-Host ""
    Write-Host "To apply rules for physical LAN testing (run as Administrator):"
    Write-Host "  powershell -ExecutionPolicy Bypass -File scripts/configure-lan-firewall.ps1 -Apply -Port $Port"
    exit 0
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    throw "Administrator privileges are required when using -Apply."
}

$tcpRuleName = "RemoteX LAN Signaling (TCP $Port)"
$udpRuleName = "RemoteX WebRTC Media (UDP)"

if (-not (Get-NetFirewallRule -DisplayName $tcpRuleName -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule `
        -DisplayName $tcpRuleName `
        -Direction Inbound `
        -Action Allow `
        -Protocol TCP `
        -LocalPort $Port `
        -Profile Private,Domain `
        -Description "Allows inbound TLS signaling to RemoteX LAN Host on TCP port $Port." | Out-Null
    Write-Host "Created rule: $tcpRuleName (Profiles: Private, Domain)"
}

if (-not (Get-NetFirewallRule -DisplayName $udpRuleName -ErrorAction SilentlyContinue)) {
    $desktopExe = Join-Path $PSScriptRoot "..\apps\desktop\RemoteX.Desktop\bin\Debug\net10.0\RemoteX.Desktop.exe"
    if (Test-Path $desktopExe) {
        New-NetFirewallRule `
            -DisplayName $udpRuleName `
            -Direction Inbound `
            -Action Allow `
            -Protocol UDP `
            -Program (Resolve-Path $desktopExe).Path `
            -Profile Private,Domain `
            -Description "Allows WebRTC DTLS-SRTP/ICE UDP media for RemoteX.Desktop.exe." | Out-Null
        Write-Host "Created rule: $udpRuleName for $desktopExe (Profiles: Private, Domain)"
    } else {
        Write-Warning "RemoteX.Desktop.exe not found at $desktopExe; build first or allow dotnet.exe / UDP ephemeral ports manually."
    }
}
