<#
.SYNOPSIS
    Configura Firewall de Windows y reserva URLACL para que WinCast reciba conexiones
    Miracast, Google Cast (mDNS/TLS 8009) y el Puente Universal QR (HTTP/WS 8088) desde la LAN
    sin necesidad de ejecutar la aplicación como Administrador.
#>

#Requires -RunAsAdministrator

Write-Host "Configurando reglas de red para WinCast..." -ForegroundColor Cyan

# 1. Permitir acceso LAN al servidor HTTP/WebSocket del Puente QR (puerto 8088) para usuarios estándar
netsh http delete urlacl url=http://+:8088/ 2>$null | Out-Null
netsh http add urlacl url=http://+:8088/ sddl="D:(A;;GX;;;WD)"

# 2. Eliminar posibles reglas de bloqueo en perfil Publico (Wi-Fi Direct Miracast usa perfil Publico)
Get-NetFirewallRule | Where-Object { $_.DisplayName -match '^WinCast$' -and $_.Action -eq 'Block' } | Remove-NetFirewallRule -ErrorAction SilentlyContinue

# 3. Reglas de Firewall entrantes (Perfil Privado)
$rules = @(
    @{ Name = "WinCast - mDNS (UDP 5353)"; Protocol = "UDP"; Port = 5353 },
    @{ Name = "WinCast - SSDP DIAL/DLNA (UDP 1900)"; Protocol = "UDP"; Port = 1900 },
    @{ Name = "WinCast - DIAL/DLNA (TCP 8008)"; Protocol = "TCP"; Port = 8008 },
    @{ Name = "WinCast - Google Cast TLS (TCP 8009)"; Protocol = "TCP"; Port = 8009 },
    @{ Name = "WinCast - Puente Universal QR (TCP 8088)"; Protocol = "TCP"; Port = 8088 }
)

foreach ($r in $rules) {
    Remove-NetFirewallRule -DisplayName $r.Name -ErrorAction SilentlyContinue
    New-NetFirewallRule `
        -DisplayName $r.Name `
        -Direction Inbound `
        -Action Allow `
        -Protocol $r.Protocol `
        -LocalPort $r.Port `
        -Profile Private | Out-Null
    Write-Host "  [OK] $($r.Name)" -ForegroundColor Green
}

Write-Host "`nListo. Ya puedes ejecutar WinCast normalmente." -ForegroundColor Green
