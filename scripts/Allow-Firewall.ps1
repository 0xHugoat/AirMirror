# AirMirror - autorise le moteur AirPlay dans le pare-feu Windows (profil Prive).
# A executer en administrateur, ou via le bouton "Autoriser le pare-feu" de l'application.

$ErrorActionPreference = 'Stop'

$engine = Join-Path (Split-Path -Parent $PSScriptRoot) 'engine\uxplay.exe'

if (-not (Test-Path $engine)) {
    Write-Host "Moteur introuvable : $engine" -ForegroundColor Red
    Read-Host "Entree pour fermer"
    exit 1
}

Get-NetFirewallRule -DisplayName 'AirMirror (UxPlay)' -ErrorAction SilentlyContinue |
    Remove-NetFirewallRule -ErrorAction SilentlyContinue

New-NetFirewallRule `
    -DisplayName 'AirMirror (UxPlay)' `
    -Direction Inbound `
    -Program $engine `
    -Action Allow `
    -Profile Private `
    -Protocol Any | Out-Null

Write-Host "Regle creee pour : $engine" -ForegroundColor Green
Write-Host "Les connexions AirPlay depuis le iPhone sont autorisees sur le profil Prive."
Start-Sleep -Seconds 2
