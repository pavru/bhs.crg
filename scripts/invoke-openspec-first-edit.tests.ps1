[CmdletBinding()]
param(
    [string]$PsqlPath = 'psql',
    [int]$AvailablePostgresPort = 0
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$gate = Join-Path $PSScriptRoot 'invoke-openspec-first-edit.ps1'
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('bhs-oa-' + [guid]::NewGuid().ToString('N').Substring(0, 16))
$checkout = Join-Path $scratch 'checkout'
$tracked = Join-Path $checkout 'tracked.txt'
$marker = Join-Path $checkout 'first-edit-started'

function Invoke-FixtureGit {
    & git -C $checkout -c core.longpaths=true -c core.fsmonitor=false -c core.hooksPath=$scratch @args
}

function New-Checks([hashtable[]]$Postgres = @()) {
    $checks = @{}
    foreach ($group in @('predecessors', 'files', 'contracts', 'migrations', 'testResources')) {
        $checks[$group] = @{
            checkedAt = [datetimeoffset]::UtcNow
            status = 'clear'
            evidence = 'Изолированное рабочее дерево теста.'
        }
    }
    $checks.predecessors.commits = @($sha)
    $checks.testResources.postgres = $Postgres
    return $checks
}

$firstEdit = {
    Set-Content -LiteralPath 'first-edit-started' -Value 'invoked'
    Set-Content -LiteralPath 'tracked.txt' -Value 'after'
}

function Assert-Blocked([hashtable]$Card, [hashtable]$Checks, [string]$ReasonPattern) {
    $before = (Get-FileHash -LiteralPath $tracked).Hash
    $records = [System.Collections.Generic.List[string]]::new()
    $errorMessage = $null
    try {
        & $gate -Card $Card -Checks $Checks -PsqlPath $PsqlPath -FirstEdit $firstEdit |
            ForEach-Object { $records.Add($_) }
    }
    catch {
        $errorMessage = $_.Exception.Message
    }

    if ($errorMessage -notmatch $ReasonPattern -or $records.Count -ne 1) {
        throw "Ожидался отказ по $ReasonPattern. Получено: $errorMessage."
    }
    $decision = $records[0] | ConvertFrom-Json
    if ($decision.status -ne 'blocked' -or $decision.reason -ne $errorMessage) {
        throw "Некорректный результат допуска: $($records[0])."
    }
    if ((Test-Path -LiteralPath $marker) -or (Get-FileHash -LiteralPath $tracked).Hash -ne $before -or
        (Invoke-FixtureGit status --porcelain)) {
        throw 'После отказа обнаружена правка тестовой рабочей копии.'
    }
    Write-Output "OK: $errorMessage Первая правка не вызвана, рабочая копия чистая."
}

[void](New-Item -ItemType Directory -Path $checkout -Force)
$scratchPath = (Resolve-Path -LiteralPath $scratch).ProviderPath
try {
    Invoke-FixtureGit -c init.defaultBranch=master init --quiet --template=
    Invoke-FixtureGit config core.longpaths true
    Set-Content -LiteralPath $tracked -Value 'before'
    Invoke-FixtureGit add -- tracked.txt
    Invoke-FixtureGit -c user.name='Fixture' -c user.email='fixture@example.invalid' -c commit.gpgSign=false commit -qm base
    $sha = Invoke-FixtureGit rev-parse HEAD
    Invoke-FixtureGit update-ref refs/remotes/origin/master $sha
    $card = @{
        step = 'test#01'
        publishedAt = [datetimeoffset]::UtcNow
        planSha = $sha
        baseSha = $sha
        headSha = $sha
    }

    Push-Location -LiteralPath $checkout
    try {
        $socket = [System.Net.Sockets.Socket]::new('InterNetwork', 'Stream', 'Tcp')
        try {
            $socket.ExclusiveAddressUse = $true
            $socket.Bind([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0))
            $database = @{ host = '127.0.0.1'; port = $socket.LocalEndPoint.Port; database = 'postgres'; user = 'postgres' }
            Assert-Blocked $card (New-Checks -Postgres @($database)) 'SELECT 1 не подтверждён, код psql [1-9]'
        }
        finally {
            $socket.Dispose()
        }

        $busy = New-Checks
        $busy.migrations.status = 'busy'
        Assert-Blocked $card $busy 'Группа migrations не допущена'
        $unknown = New-Checks
        $unknown.testResources.status = 'unknown'
        Assert-Blocked $card $unknown 'Группа testResources не допущена'
        $missing = New-Checks
        $missing.testResources.Remove('postgres')
        Assert-Blocked $card $missing 'явно перечисли требуемые PostgreSQL'
        $early = New-Checks
        $early.files.checkedAt = $card.publishedAt.AddSeconds(-1)
        Assert-Blocked $card $early 'Для files требуется источник сверки'
        $stale = $card.Clone()
        $stale.baseSha = '1' * $sha.Length
        Assert-Blocked $stale (New-Checks) 'База .* изменилась'

        $allowed = New-Checks
        $allowed.testResources.status = 'not-applicable'
        if ($AvailablePostgresPort -gt 0) {
            $allowed.testResources.status = 'clear'
            $allowed.testResources.postgres = @(@{
                host = '127.0.0.1'; port = $AvailablePostgresPort; database = 'postgres'; user = 'postgres'
            })
        }

        $decision = & $gate -Card $card -Checks $allowed -PsqlPath $PsqlPath -FirstEdit $firstEdit | ConvertFrom-Json
        if ($decision.status -ne 'allowed' -or -not (Test-Path -LiteralPath $marker) -or
            (Get-Content -Raw -LiteralPath $tracked).Trim() -ne 'after') {
            throw 'После допуска первая правка не выполнена.'
        }
        if ($AvailablePostgresPort -gt 0 -and
            ($decision.postgres.Count -ne 1 -or $decision.postgres[0].result -ne 1)) {
            throw 'В результате допуска отсутствует ответ PostgreSQL.'
        }
        Write-Output 'OK: после допуска первая правка выполнена.'
    }
    finally {
        Pop-Location
    }
}
finally {
    if ((Resolve-Path -LiteralPath $scratch).ProviderPath -eq $scratchPath) {
        Remove-Item -LiteralPath $scratchPath -Recurse -Force
    }
}
