# Zeus lisans sunucusunu Cloudflare Workers'a yeniden yukler (kod degisikliklerinden sonra).
# Ilk kurulum 2026-11-23'te yapildi: https://zeus-lisans.zeusproxy.workers.dev (D1 veritabani: zeus-lisans).
# Gerekenler: Node.js ve Cloudflare girisi (gerekirse tarayicida acilir).
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$env:CI = '1'   # wrangler soru sormasin

if (-not (Test-Path node_modules)) { npm install --no-audit --no-fund | Out-Null }
node keygen.mjs

$who = npx wrangler whoami 2>&1 | Out-String
if ($who -match 'not authenticated|You are not') {
    Remove-Item Env:CI
    Write-Host 'Tarayicida Cloudflare girisi acilacak; izin verip bu pencereye donun.'
    npx wrangler login
    $env:CI = '1'
}

# Tablo (varsa dokunmaz), gizli anahtarlar ve yayin.
npx wrangler d1 execute zeus-lisans --remote --file schema.sql | Out-Null
$bulk = Join-Path $PSScriptRoot 'secrets\bulk.json'
@{ SIGNING_KEY = (Get-Content secrets\signing-key.json -Raw).Trim(); ADMIN_TOKEN = (Get-Content secrets\admin-token.txt -Raw).Trim() } |
    ConvertTo-Json -Compress | Set-Content -LiteralPath $bulk -Encoding ascii
try { npx wrangler secret bulk $bulk | Out-Null } finally { Remove-Item -LiteralPath $bulk }
npx wrangler deploy

Write-Host ''
Write-Host 'Yonetim paneli: https://zeus-lisans.zeusproxy.workers.dev/admin'
Write-Host 'Yonetici anahtari: license-server\secrets\admin-token.txt (kimseyle paylasmayin)'
