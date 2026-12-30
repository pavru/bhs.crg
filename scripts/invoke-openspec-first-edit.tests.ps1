[CmdletBinding()]
param(
    [string]$PsqlPath = 'psql',
    [int]$AvailablePostgresPort = 0
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:OPENSPEC_TELEMETRY = '0'
$projectRoot = Split-Path -Parent $PSScriptRoot
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('bhs-oa-' + [guid]::NewGuid().ToString('N').Substring(0, 16))
$checkout = Join-Path $scratch 'checkout'
$tracked = Join-Path $checkout 'tracked.txt'
$marker = Join-Path $checkout 'first-edit-started'

function Invoke-FixtureGit {
    & git -C $checkout -c core.longpaths=true -c core.fsmonitor=false -c core.hooksPath=$scratch @args
}

function New-Checks {
    $checks = @{}
    foreach ($group in @('predecessors', 'files', 'contracts', 'migrations', 'testResources')) {
        $checks[$group] = @{
            checkedAt = [datetimeoffset]::UtcNow
            status = 'clear'
            evidence = 'Изолированное рабочее дерево теста.'
        }
    }
    $checks.predecessors.commits = @($sha)
    return $checks
}

function Get-ApplyBeforeAction {
    $instructions = & openspec instructions apply --change first-edit-fixture --json | ConvertFrom-Json
    $actions = @($instructions.lifecycle.before | Where-Object id -eq 'first-edit-admission')
    if ($instructions.state -ne 'ready' -or $instructions.lifecycleError -or
        $actions.Count -ne 1 -or $actions[0].mode -ne 'auto') {
        throw 'OpenSpec Apply не вернул автоматический допуск перед первой правкой.'
    }

    $expectedCommand = '& ./scripts/invoke-openspec-first-edit.ps1 -Card $card -Checks $checks -PsqlPath $psqlPath -FirstEdit $firstEdit'
    $command = ($actions[0].instructions -split '\r?\n').Where({ $_ -ceq $expectedCommand })
    if ($command.Count -ne 1) { throw 'Изменена команда допуска в OpenSpec Apply.' }
    return [scriptblock]::Create($command[0])
}

$firstEdit = {
    Write-Output 'Начало правки.'
    Set-Content -LiteralPath 'first-edit-started' -Value ([datetimeoffset]::UtcNow.ToString('o'))
    Set-Content -LiteralPath 'tracked.txt' -Value 'after'
    Write-Output 'Конец правки.'
}

function Assert-Blocked([hashtable]$Card, [hashtable]$Checks, [string]$ReasonPattern) {
    $before = (Get-FileHash -LiteralPath $tracked).Hash
    $records = [System.Collections.Generic.List[string]]::new()
    $errorMessage = $null
    try {
        & $applyBefore | ForEach-Object { $records.Add($_) }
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
    $plan = Join-Path $checkout 'openspec/changes/first-edit-fixture'
    $fixtureScripts = Join-Path $checkout 'scripts'
    [void](New-Item -ItemType Directory -Path $plan, $fixtureScripts -Force)
    Copy-Item -LiteralPath (Join-Path $projectRoot 'openspec/config.yaml') -Destination (Join-Path $checkout 'openspec/config.yaml')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'invoke-openspec-first-edit.ps1') -Destination $fixtureScripts
    Set-Content -LiteralPath (Join-Path $plan 'tasks.md') -Value @('# Tasks', '', '## 1. Fixture', '', '- [ ] 1.1 Make the first edit')

    Invoke-FixtureGit -c init.defaultBranch=master init --quiet --template=
    Invoke-FixtureGit config core.longpaths true
    Set-Content -LiteralPath $tracked -Value 'before'
    Invoke-FixtureGit add -- tracked.txt openspec scripts
    Invoke-FixtureGit -c user.name='Fixture' -c user.email='fixture@example.invalid' -c commit.gpgSign=false commit -qm base
    $sha = Invoke-FixtureGit rev-parse HEAD
    Invoke-FixtureGit update-ref refs/remotes/origin/master $sha
    $card = @{
        step = 'test#01'
        publishedAt = [datetimeoffset]::UtcNow
        planSha = $sha
        baseSha = $sha
        headSha = $sha
        requiredPostgres = @()
    }

    Push-Location -LiteralPath $checkout
    try {
        $applyBefore = Get-ApplyBeforeAction
        $socket = [System.Net.Sockets.Socket]::new('InterNetwork', 'Stream', 'Tcp')
        try {
            $socket.ExclusiveAddressUse = $true
            $socket.Bind([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0))
            $database = @{ host = '127.0.0.1'; port = $socket.LocalEndPoint.Port; database = 'postgres'; user = 'postgres' }
            $databaseCard = $card.Clone()
            $databaseCard.requiredPostgres = @($database)
            Assert-Blocked $databaseCard (New-Checks) 'SELECT 1 не подтверждён, код psql [1-9]'
            $emptyProbes = New-Checks
            $emptyProbes.testResources.postgres = @()
            Assert-Blocked $databaseCard $emptyProbes 'SELECT 1 не подтверждён, код psql [1-9]'
            $inapplicable = New-Checks
            $inapplicable.testResources.status = 'not-applicable'
            Assert-Blocked $databaseCard $inapplicable 'Сверка тестовых ресурсов обязательна'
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
        $missing = $card.Clone()
        $missing.Remove('requiredPostgres')
        Assert-Blocked $missing (New-Checks) 'В опубликованной карточке явно перечисли'
        $early = New-Checks
        $early.files.checkedAt = $card.publishedAt.AddSeconds(-1)
        Assert-Blocked $card $early 'Для files требуется источник сверки'
        $oldCard = $card.Clone()
        $oldCard.publishedAt = $card.publishedAt.AddDays(-2)
        $expired = New-Checks
        $expired.files.checkedAt = $oldCard.publishedAt.AddMinutes(1)
        Assert-Blocked $oldCard $expired 'Сверка старше двух минут'
        $stale = $card.Clone()
        $stale.baseSha = '1' * $sha.Length
        Assert-Blocked $stale (New-Checks) 'База .* изменилась'

        if ($AvailablePostgresPort -gt 0) {
            $card.requiredPostgres = @(@{
                host = '127.0.0.1'; port = $AvailablePostgresPort; database = 'postgres'; user = 'postgres'
            })
        }
        $card.publishedAt = [datetimeoffset]::UtcNow.AddMinutes(-3)
        $checks = New-Checks
        if ($AvailablePostgresPort -eq 0) { $checks.testResources.status = 'not-applicable' }
        $checks.files.checkedAt = [datetimeoffset]::UtcNow.AddSeconds(-105)
        $checkExpiresAt = $checks.files.checkedAt.AddMinutes(2)

        $output = @(& $applyBefore | ForEach-Object {
            $remaining = $checkExpiresAt - [datetimeoffset]::UtcNow
            if ($remaining.TotalMilliseconds -gt 0) {
                Start-Sleep -Milliseconds ([math]::Ceiling($remaining.TotalMilliseconds) + 50)
            }
            $_
        })
        if ($output.Count -ne 3 -or $output[0] -ne 'Начало правки.' -or $output[1] -ne 'Конец правки.') {
            throw 'Вывод FirstEdit потерян или поступил в конвейер в неверном порядке.'
        }
        $decision = $output[2] | ConvertFrom-Json
        if ($decision.status -ne 'allowed' -or -not (Test-Path -LiteralPath $marker) -or
            (Get-Content -Raw -LiteralPath $tracked).Trim() -ne 'after') {
            throw 'После допуска первая правка не выполнена.'
        }
        $firstEditStartedAt = [datetimeoffset](Get-Content -LiteralPath $marker -Raw)
        if ($firstEditStartedAt -ge $checkExpiresAt -or [datetimeoffset]::UtcNow -lt $checkExpiresAt) {
            throw 'Задержка получателя вывода FirstEdit повлияла на время начала первой правки.'
        }
        if ($AvailablePostgresPort -gt 0 -and
            ($decision.postgres.Count -ne 1 -or $decision.postgres[0].result -ne 1)) {
            throw 'В результате допуска отсутствует ответ PostgreSQL.'
        }
        Write-Output 'OK: первая правка началась до истечения сверки. Конвейер получил вывод FirstEdit и запись допуска.'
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
