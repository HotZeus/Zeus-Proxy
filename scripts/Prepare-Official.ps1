[CmdletBinding()]
param([switch]$Start, [switch]$OpenSslFrontend)
# "Zeus Resmi Baglanti" kisayolu: bekleyen yeni surumu kurar ve Zeus'u acar. Sunucu bilgisi,
# sertifika, yerel TLS katmani ve hosts yonlendirmesi artik Zeus'un kendi icinde yapiliyor.
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$releaseExe = Join-Path $repoRoot 'dist\ZeusProxy\ZeusProxy.exe'
$existingProxy = Get-Process ZeusProxy -ErrorAction SilentlyContinue | Where-Object { $_.Path -ieq $releaseExe }
if ($existingProxy) { Write-Output 'Zeus zaten acik. Mevcut oturum kullanilmaya devam ediyor.'; return }
$pendingExe = Join-Path $repoRoot 'artifacts\diagnostic-build\ZeusProxy.exe'
if (Test-Path -LiteralPath $pendingExe) { Copy-Item -LiteralPath $pendingExe -Destination $releaseExe -Force }
Start-Process -FilePath $releaseExe -WorkingDirectory (Split-Path -Parent $releaseExe) | Out-Null
