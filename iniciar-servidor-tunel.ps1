$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $RepoRoot

Write-Host "=====================================================" -ForegroundColor Magenta
Write-Host "  CORVUS SERVER + CLOUDFLARE TUNNEL (BANDA ILIMITADA)" -ForegroundColor Magenta
Write-Host "=====================================================" -ForegroundColor Magenta

$ToolsDir = Join-Path $RepoRoot "tools"
if (-not (Test-Path $ToolsDir)) {
    New-Item -ItemType Directory -Path $ToolsDir | Out-Null
}

# Chave HMAC persistente para os tokens de sessao de 30 dias continuarem validos entre reinicios
$SecretFile = Join-Path $ToolsDir "auth.secret"
if (-not (Test-Path $SecretFile)) {
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $secretBytes = New-Object byte[] 32
    $rng.GetBytes($secretBytes)
    $rng.Dispose()
    [Convert]::ToBase64String($secretBytes) | Set-Content -Path $SecretFile -Encoding ASCII
}
if (-not $env:CORVUS_AUTH_SECRET) {
    $env:CORVUS_AUTH_SECRET = (Get-Content -Path $SecretFile -Raw).Trim()
}

$CloudflaredExe = Join-Path $ToolsDir "cloudflared.exe"
if (-not (Test-Path $CloudflaredExe)) {
    Write-Host "[1/4] Baixando cloudflared.exe oficial da Cloudflare..." -ForegroundColor Cyan
    $DownloadUrl = "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe"
    Invoke-WebRequest -Uri $DownloadUrl -OutFile $CloudflaredExe -UseBasicParsing
}

$ServerProc = $null
$TunnelProc = $null

try {
    # Garante que PORT externa nao sobrescreva a porta local 5050 e habilita download/updates diretos pelo tunel
    $env:PORT = "5050"
    $env:CORVUS_PUBLIC_URL = ""
    $env:CORVUS_SERVE_LOCAL_ASSETS = "1"

    Write-Host "[2/4] Compilando e iniciando Corvus.Server local em http://localhost:5050 ..." -ForegroundColor Cyan
    $ServerProc = Start-Process -FilePath "dotnet" -ArgumentList "run --project `"$RepoRoot\Corvus.Server\Corvus.Server.csproj`" -c Release" -PassThru -NoNewWindow

    $ServerReady = $false
    for ($i = 0; $i -lt 60; $i++) {
        if ($ServerProc.HasExited) {
            throw "Corvus.Server encerrou inesperadamente durante a inicializacao."
        }
        try {
            $resp = Invoke-WebRequest -Uri "http://127.0.0.1:5050/health" -TimeoutSec 2 -UseBasicParsing
            if ($resp.StatusCode -eq 200) {
                $ServerReady = $true
                break
            }
        } catch {
        }
        Start-Sleep -Seconds 1
    }

    if (-not $ServerReady) {
        throw "Corvus.Server nao respondeu em http://127.0.0.1:5050/health apos 60 segundos."
    }

    $TunnelLog = Join-Path $ToolsDir "tunnel.log"
    if (Test-Path $TunnelLog) {
        Remove-Item $TunnelLog -Force
    }

    Write-Host "[3/4] Abrindo tunel HTTPS gratuito da Cloudflare..." -ForegroundColor Cyan
    $TunnelProc = Start-Process -FilePath $CloudflaredExe -ArgumentList "tunnel --url http://127.0.0.1:5050 --logfile `"$TunnelLog`"" -PassThru -WindowStyle Hidden

    $TunnelHost = $null
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 1
        if ($TunnelProc.HasExited) {
            break
        }
        if (Test-Path $TunnelLog) {
            $Content = Get-Content $TunnelLog -Raw -ErrorAction SilentlyContinue
            if ($Content -match "https://([a-z0-9\-]+\.trycloudflare\.com)") {
                $TunnelHost = $Matches[1]
                break
            }
        }
    }

    if (-not $TunnelHost) {
        throw "Nao foi possivel detectar a URL do tunel em 30 segundos. Verifique tools\tunnel.log."
    }

    Write-Host ""
    Write-Host "=====================================================" -ForegroundColor Green
    Write-Host "  SERVIDOR ONLINE EM: https://$TunnelHost" -ForegroundColor Green
    Write-Host "  PAGINA DE DOWNLOAD: https://$TunnelHost/baixar" -ForegroundColor Green
    Write-Host "=====================================================" -ForegroundColor Green

    $ServersJsonPath = Join-Path $RepoRoot "servers.json"
    $Manifest = @{
        primary = $TunnelHost
        fallbacks = @(
            $TunnelHost,
            "corvus-v51b.onrender.com",
            "localhost:5050"
        )
    } | ConvertTo-Json -Depth 3

    Set-Content -Path $ServersJsonPath -Value $Manifest -Encoding UTF8
    Write-Host "[4/4] Atualizando servers.json no GitHub para todos os clientes conectarem automaticamente..." -ForegroundColor Cyan

    git add servers.json
    if ($LASTEXITCODE -ne 0) { throw "Falha ao rodar git add servers.json." }

    git commit --only servers.json -m "chore(server): atualizar URL ativa do servidor em servers.json ($TunnelHost)"
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Aviso: Nenhuma alteracao nova em servers.json ou falha ao criar commit." -ForegroundColor Yellow
    } else {
        git push origin main
        if ($LASTEXITCODE -ne 0) {
            Write-Host "Aviso: Commit local criado, mas git push falhou (rode 'git push origin main' manualmente)." -ForegroundColor Yellow
        } else {
            Write-Host "Pronto! Todos os aplicativos Corvus ja encontram este servidor automaticamente!" -ForegroundColor Green
        }
    }

    Write-Host ""
    Write-Host "Pressione Ctrl+C para encerrar o servidor e o tunel quando terminar." -ForegroundColor Gray
    Wait-Process -Id $ServerProc.Id
} finally {
    if ($TunnelProc -and -not $TunnelProc.HasExited) { Stop-Process -Id $TunnelProc.Id -Force -ErrorAction SilentlyContinue }
    if ($ServerProc -and -not $ServerProc.HasExited) { Stop-Process -Id $ServerProc.Id -Force -ErrorAction SilentlyContinue }
}
