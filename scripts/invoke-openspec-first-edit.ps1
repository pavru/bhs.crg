<#
.SYNOPSIS
Проверяет допуск OpenSpec и выполняет первую правку в том же вызове.

.DESCRIPTION
Card содержит step, planSha, baseSha, headSha, publishedAt и requiredPostgres из
опубликованной карточки. BaseRef должен указывать на уже обновлённую ссылку master.
Передай Checks, собранные после публикации карточки и не старше двух минут.
Группы predecessors, files, contracts, migrations и testResources содержат status
(clear, not-applicable, busy или unknown), checkedAt и evidence. Для predecessors
можно передать commits с SHA слияний, которые должны присутствовать в базе.
В Card.requiredPostgres явно укажи список обязательных подключений или @(), если их нет.
Для каждого подключения укажи host, port, database и user. Учётные данные получает
psql через настройки libpq, например PGPASSFILE. Пароли в карточку и Checks не входят.
Буферизуется только основной поток PowerShell (поток 1) из FirstEdit.
После завершения FirstEdit скрипт выдаёт накопленный вывод, затем запись allowed.

.EXAMPLE
& ./scripts/invoke-openspec-first-edit.ps1 -Card $card -Checks $checks -FirstEdit {
    git apply -- $preparedPatch
}
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [System.Collections.IDictionary]$Card,
    [Parameter(Mandatory)] [System.Collections.IDictionary]$Checks,
    [Parameter(Mandatory)] [scriptblock]$FirstEdit,
    [string]$BaseRef = 'refs/remotes/origin/master',
    [string]$PsqlPath = 'psql'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$shaPattern = '^(?:[0-9a-f]{40}|[0-9a-f]{64})$'
$groups = @('predecessors', 'files', 'contracts', 'migrations', 'testResources')
$maxCheckAge = [timespan]::FromMinutes(2)

function Assert-FreshChecks([datetimeoffset]$OldestCheck) {
    if ([datetimeoffset]::UtcNow - $OldestCheck -gt $maxCheckAge) {
        throw 'Сверка старше двух минут. Повтори проверку допуска перед первой правкой.'
    }
}

function Get-GitValue([string[]]$Arguments, [string]$Failure) {
    $result = & git -c core.fsmonitor=false @Arguments 2>$null
    if ($LASTEXITCODE -ne 0) { throw $Failure }
    return ([string]$result).Trim()
}

function Assert-CardRevision {
    $head = Get-GitValue @('rev-parse', '--verify', 'HEAD^{commit}') 'Не удалось прочитать HEAD.'
    if ($head -ne $Card.headSha) { throw 'HEAD изменился после публикации карточки.' }

    $base = Get-GitValue @('rev-parse', '--verify', "$BaseRef^{commit}") "Не удалось прочитать $BaseRef."
    if ($base -ne $Card.baseSha) { throw "База $BaseRef изменилась после публикации карточки." }
}

function Assert-Ancestor([string]$Commit, [string]$Revision, [string]$Failure) {
    & git -c core.fsmonitor=false merge-base --is-ancestor $Commit $Revision 2>$null
    if ($LASTEXITCODE -ne 0) { throw $Failure }
}

function ConvertTo-LibpqValue([string]$Value) {
    return "'" + $Value.Replace('\', '\\').Replace("'", "\'") + "'"
}

function Test-Postgres([System.Collections.IDictionary]$Database) {
    $server = [string]$Database.host
    $port = 0
    if ($server -notmatch '^[a-z0-9.:-]+$' -or
        -not [int]::TryParse([string]$Database.port, [ref]$port) -or $port -lt 1 -or $port -gt 65535 -or
        [string]::IsNullOrWhiteSpace($Database.database) -or [string]::IsNullOrWhiteSpace($Database.user)) {
        throw 'Для PostgreSQL укажи один адрес, порт, базу и пользователя.'
    }

    $psql = Get-Command $PsqlPath -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $psql) { throw 'Исполняемый файл psql не найден.' }

    $endpoint = "$($server):$port/$($Database.database)"
    $databaseName = ConvertTo-LibpqValue $Database.database
    $databaseUser = ConvertTo-LibpqValue $Database.user
    $connection = "host=$server port=$port dbname=$databaseName user=$databaseUser connect_timeout=3"
    $settings = [System.Diagnostics.ProcessStartInfo]::new($psql.Source)
    $settings.UseShellExecute = $false
    $settings.CreateNoWindow = $true
    $settings.RedirectStandardOutput = $true
    $settings.RedirectStandardError = $true
    [void]$settings.Environment.Remove('PGHOSTADDR')
    [void]$settings.Environment.Remove('PGSERVICE')
    foreach ($argument in @('-X', '-w', '-Atq', '-v', 'ON_ERROR_STOP=1', '-d', $connection, '-c', 'SELECT 1')) {
        $settings.ArgumentList.Add($argument)
    }

    $client = [System.Diagnostics.Process]::Start($settings)
    try {
        $stdout = $client.StandardOutput.ReadToEndAsync()
        $stderr = $client.StandardError.ReadToEndAsync()
        if (-not $client.WaitForExit(8000)) {
            $client.Kill()
            $client.WaitForExit()
            throw "PostgreSQL $endpoint не ответила за 8 секунд."
        }
        $stdoutText = $stdout.GetAwaiter().GetResult().Trim()
        [void]$stderr.GetAwaiter().GetResult()
        if ($client.ExitCode -ne 0 -or $stdoutText -ne '1') {
            throw "PostgreSQL $endpoint недоступна для тестов. SELECT 1 не подтверждён, код psql $($client.ExitCode)."
        }
    }
    finally {
        $client.Dispose()
    }

    return @{ endpoint = $endpoint; query = 'SELECT 1'; result = 1 }
}

$decision = [ordered]@{
    step = $Card.step
    planSha = $Card.planSha
    baseSha = $Card.baseSha
    headSha = $Card.headSha
    baseRef = $BaseRef
    checks = [ordered]@{}
    postgres = @()
}
$firstEditOutput = [System.Collections.Generic.List[object]]::new()

try {
    if ([string]::IsNullOrWhiteSpace($Card.step) -or $BaseRef -notmatch '^refs/(heads|remotes)/' -or
        $Card.planSha -notmatch $shaPattern -or $Card.baseSha -notmatch $shaPattern -or
        $Card.headSha -notmatch $shaPattern -or -not $Card.publishedAt) {
        throw 'Нужна опубликованная карточка с этапом, временем, SHA плана, базы и HEAD.'
    }

    $publishedAt = [datetimeoffset]$Card.publishedAt
    $now = [datetimeoffset]::UtcNow
    $oldestCheck = $now
    foreach ($group in $groups) {
        $check = $Checks[$group]
        if ($check -isnot [System.Collections.IDictionary] -or
            [string]::IsNullOrWhiteSpace($check.evidence) -or -not $check.checkedAt) {
            throw "Для $group требуется источник сверки, выполненной после публикации карточки."
        }
        $checkedAt = [datetimeoffset]$check.checkedAt
        if ($checkedAt -lt $publishedAt -or $checkedAt -gt $now) {
            throw "Для $group требуется источник сверки, выполненной после публикации карточки."
        }
        if ($checkedAt -lt $oldestCheck) { $oldestCheck = $checkedAt }
        $decision.checks[$group] = @{ status = $check.status; checkedAt = $check.checkedAt; evidence = $check.evidence }
        if ($check.status -notin @('clear', 'not-applicable')) {
            throw "Группа $group не допущена, статус: $($check.status)."
        }
    }
    Assert-FreshChecks $oldestCheck

    if ($Card.requiredPostgres -isnot [array]) {
        throw 'В опубликованной карточке явно перечисли требуемые PostgreSQL или передай пустой массив requiredPostgres.'
    }
    if ($Checks.testResources.status -eq 'not-applicable' -and $Card.requiredPostgres.Count -gt 0) {
        throw 'Сверка тестовых ресурсов обязательна для PostgreSQL, указанных в карточке.'
    }

    $repoRoot = Get-GitValue @('rev-parse', '--show-toplevel') 'Не удалось определить рабочую копию Git.'
    Assert-CardRevision
    [void](Get-GitValue @('rev-parse', '--verify', "$($Card.planSha)^{commit}") 'SHA плана отсутствует в Git.')
    Assert-Ancestor $Card.baseSha $Card.headSha 'Текущая ветка не включает базу из карточки.'
    if ($Checks.predecessors.Contains('commits')) {
        foreach ($commit in $Checks.predecessors.commits) {
            if ($commit -notmatch $shaPattern) { throw 'Для слияния предшественника нужен полный SHA.' }
            Assert-Ancestor $commit $Card.baseSha "В базе отсутствует слияние предшественника $commit."
        }
    }

    foreach ($database in $Card.requiredPostgres) {
        if ($database -isnot [System.Collections.IDictionary]) { throw 'Требуется описание подключения PostgreSQL.' }
        $decision.postgres += Test-Postgres $database
    }
    Assert-CardRevision

    Push-Location -LiteralPath $repoRoot
    try {
        Assert-FreshChecks $oldestCheck
        $decision.status = 'allowed'
        $decision.checkedAt = [datetimeoffset]::UtcNow.ToString('o')
        $PSNativeCommandUseErrorActionPreference = $true
        & $FirstEdit | ForEach-Object { $firstEditOutput.Add($_) }
    }
    finally {
        Pop-Location
    }
}
catch {
    if ($decision.status -ne 'allowed') {
        $decision.status = 'blocked'
        $decision.checkedAt = [datetimeoffset]::UtcNow.ToString('o')
        $decision.reason = $_.Exception.Message
    }
    throw
}
finally {
    # Внешний обработчик конвейера получает вывод только после завершения правки.
    foreach ($item in $firstEditOutput) {
        $PSCmdlet.WriteObject($item)
    }
    Write-Output ($decision | ConvertTo-Json -Depth 6 -Compress)
}
