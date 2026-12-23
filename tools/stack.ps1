# PowerShell 7. Build on the host and copy only published assets into the runtime image.
[CmdletBinding()]
param([string]$NpmCli, [switch]$SkipBuild, [switch]$Stop)
$ErrorActionPreference = 'Stop'
$previousSql = $env:TF_SQL_PASSWORD
$previousApp = $env:TF_APP_PASSWORD
$previousAnalytics = $env:NG_CLI_ANALYTICS
Push-Location (Join-Path $PSScriptRoot '..')
try {
    $compose = @('compose','-f','compose.yaml','-f','compose.stack.yaml')
    function Assert-TradeFlowExit {
        if ($LASTEXITCODE -ne 0) { throw "Process failed with exit code $LASTEXITCODE" }
    }
    function Invoke-TradeFlowNpm {
        if ($NpmCli) { node $NpmCli --prefix web @args }
        else { npm --prefix web @args }
        Assert-TradeFlowExit
    }
    if (!$env:TF_SQL_PASSWORD -and !$env:TF_APP_PASSWORD) {
        $file = '.tradeflow.local'
        if (!(Test-Path -LiteralPath $file)) {
            if ($Stop) { throw 'No local credentials. Supply the original environment or .tradeflow.local.' }
            $passwords = 1..2 | ForEach-Object { 'Tf9!' + [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(20)) }
            Set-Content -LiteralPath $file -Value $passwords
        }
        $env:TF_SQL_PASSWORD, $env:TF_APP_PASSWORD = Get-Content -LiteralPath $file
    }
    foreach ($password in @($env:TF_SQL_PASSWORD, $env:TF_APP_PASSWORD)) {
        if ($password -cnotmatch '^[A-Za-z0-9!_@#-]{16,100}$') { throw 'Set two strong alphanumeric passwords (16-100 characters, ! _ @ # - allowed).' }
    }
    if ($Stop) {
        docker @compose stop
        Assert-TradeFlowExit
        return
    }
    if (!$SkipBuild) {
        $env:NG_CLI_ANALYTICS='false'
        Invoke-TradeFlowNpm ci --no-fund --no-audit
        Invoke-TradeFlowNpm run build
        dotnet publish src/TradeFlow.Api -c Release -p:UseAppHost=false -o .artifacts/api
        Assert-TradeFlowExit
    }
    if (!(Test-Path .artifacts/api/wwwroot/trading/index.html)) { throw 'Publish the Angular dashboard before building the image.' }
    docker @compose up -d --wait sql rabbitmq redis
    Assert-TradeFlowExit
    Get-Content tools/bootstrap.sql -Raw | docker @compose exec -T -e "APP_PASSWORD=$env:TF_APP_PASSWORD" sql sh -c 'export SQLCMDPASSWORD="$MSSQL_SA_PASSWORD"; exec /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b'
    Assert-TradeFlowExit
    docker @compose up -d --build app
    Assert-TradeFlowExit
    $port = $env:TF_PORT ?? '5080'
    $url = "http://127.0.0.1:$port"
    for ($i=0; $i -lt 60; $i++) {
        try {
            $status = Invoke-RestMethod "$url/health" -TimeoutSec 2
            if ($status.status -eq 'ready' -and (Invoke-WebRequest "$url/" -TimeoutSec 3).Content.Contains('<trade-root')) {
                Write-Host "TradeFlow ready at $url/"
                return
            }
        } catch { Write-Verbose $_ }
        Start-Sleep -Seconds 1
    }
    throw 'TradeFlow failed its readiness check. Inspect the app container logs.'
} finally {
    Pop-Location
    $env:TF_SQL_PASSWORD = $previousSql
    $env:TF_APP_PASSWORD = $previousApp
    $env:NG_CLI_ANALYTICS = $previousAnalytics
}
