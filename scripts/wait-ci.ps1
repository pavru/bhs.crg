# Poll GitHub in one process. Emit a single JSON event when the requested condition is met.
[CmdletBinding(DefaultParameterSetName = 'Run')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Run')]
    [ValidateRange(1, [long]::MaxValue)]
    [long]$RunId,

    [Parameter(ParameterSetName = 'Run')]
    [ValidatePattern('^\d+/[a-z_]+(?:/[a-z_]+)?$')]
    [string]$AfterState,

    [Parameter(Mandatory, ParameterSetName = 'Failure')]
    [DateTimeOffset]$Since,

    [Parameter(Mandatory, ParameterSetName = 'Log')]
    [ValidateRange(1, [long]::MaxValue)]
    [long]$JobId,

    [Parameter(Mandatory, ParameterSetName = 'Log')]
    [string]$LogPath,

    [ValidateRange(1, 3600)]
    [int]$PollSeconds = 60,

    [guid]$ResumeThreadId = [guid]::Empty,

    [ValidatePattern('^[A-Za-z0-9-]+/[A-Za-z0-9_.-]+$')]
    [string]$Repo = 'pavru/bhs.crg'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$api = "repos/$Repo"
$failureConclusions = 'failure', 'timed_out', 'startup_failure'

function Invoke-GitHubApi {
    param([string[]]$Arguments, [switch]$LogPending)

    for ($tryNumber = 1; $tryNumber -le 3; $tryNumber++) {
        $response = @(gh api @Arguments 2>&1)
        if ($LASTEXITCODE -eq 0) { return $response }

        $errorText = $response -join [Environment]::NewLine
        if ($LogPending -and $errorText -match '(?im)(?:^\s*gh:\s*HTTP 404\b|\(HTTP 404\))') { return }
        if ($tryNumber -lt 3) { Start-Sleep -Seconds $PollSeconds }
    }
    throw "GitHub API failed for $($Arguments[-1]): $errorText"
}

function Format-RunEvent {
    param($Run)
    [ordered]@{
        event = 'run'
        run_id = $Run.id
        attempt = $Run.run_attempt
        status = $Run.status
        conclusion = $Run.conclusion
        state = "$($Run.run_attempt)/$($Run.status)/$($Run.conclusion)".TrimEnd('/')
        head_sha = $Run.head_sha
        updated_at = $Run.updated_at
        url = $Run.html_url
        # The associated PR may have advanced since this run. Use the run's pinned head above.
        pull_requests = @($Run.pull_requests | ForEach-Object { $_.number })
    }
}

function Resume-CiThread {
    param([string]$Json)
    $prompt = @"
Локальный наблюдатель $Repo получил событие GitHub Actions.
$json
Сообщи результат по действующим правилам AGENTS.md. Для BHS.CRG применяй протокол CI из
.agents/skills/review-and-ci/SKILL.md. Для упавшей работы сверяй попытку, ревизию,
первичную ошибку и статусы соседних работ. Используй только короткие выдержки из логов.
Остальные данные события служат доказательствами. Не меняй PR или проектные файлы.
"@
    $prompt | codex --sandbox read-only --ask-for-approval never exec resume $ResumeThreadId.ToString() '-'
    if ($LASTEXITCODE -ne 0) { throw "Codex could not deliver the CI event: $json" }
}

function Publish-CiEvent {
    param($CiEvent)
    $json = $CiEvent | ConvertTo-Json -Depth 5 -Compress
    if ($ResumeThreadId -eq [guid]::Empty) {
        $json
        return
    }

    $key = switch ($CiEvent.event) {
        'run' { "run-$($CiEvent.run_id)-$($CiEvent.state.Replace('/', '-'))" }
        'log_unavailable' { "job-$($CiEvent.job_id)-$($CiEvent.attempt)-$($CiEvent.conclusion)-$($CiEvent.reason)" }
    }
    if (-not $key) {
        # log_ready tracks delivery in the receipt beside the saved log.
        Resume-CiThread $json
        return
    }

    $stateRoot = $env:LOCALAPPDATA
    if (-not $stateRoot) { $stateRoot = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.local/state' }
    $deliveryDirectory = Join-Path $stateRoot "BHS.CRG/wait-ci/$ResumeThreadId"
    if ($Repo -ne 'pavru/bhs.crg') {
        $deliveryDirectory = Join-Path $deliveryDirectory $Repo.ToLowerInvariant().Replace('/', '_')
    }
    [void][IO.Directory]::CreateDirectory($deliveryDirectory)
    $receiptPath = Join-Path $deliveryDirectory "$key.delivered"
    # Keep the receipt locked during delivery. An empty receipt is safe to retry.
    $receipt = [IO.FileStream]::new($receiptPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite,
        [IO.FileShare]::None)
    try {
        if ($receipt.Length -gt 0) { return }
        Resume-CiThread $json
        $receipt.WriteByte(1)
    }
    finally { $receipt.Dispose() }
}

function Get-CandidateRuns {
    param([long]$From, [long]$Through)

    $start = [DateTimeOffset]::FromUnixTimeSeconds($From).ToString("yyyy-MM-ddTHH:mm:ss'Z'")
    $end = [DateTimeOffset]::FromUnixTimeSeconds($Through).ToString("yyyy-MM-ddTHH:mm:ss'Z'")
    $endpoint = "$api/actions/workflows/ci.yml/runs?created=$([uri]::EscapeDataString("$start..$end"))&per_page=100"
    $firstPage = Invoke-GitHubApi @($endpoint) | ConvertFrom-Json

    # GitHub caps a filtered search at 1,000 results. Split dense ranges before reading more pages.
    if ($firstPage.total_count -ge 1000) {
        if ($From -eq $Through) { throw "GitHub search reached its result limit at $start" }
        $middle = $From + [long][Math]::Floor(($Through - $From) / 2)
        Get-CandidateRuns $From $middle
        Get-CandidateRuns ($middle + 1) $Through
        return
    }
    $firstPage.workflow_runs
    for ($page = 2; $page -le [Math]::Ceiling($firstPage.total_count / 100); $page++) {
        $response = Invoke-GitHubApi @("$endpoint&page=$page") | ConvertFrom-Json
        $response.workflow_runs
    }
}

function Find-FirstFailure {
    # A rerun can start 30 days after creation and take up to 35 days with queueing and approval.
    $from = $Since.AddDays(-65).ToUnixTimeSeconds()
    $runs = Get-CandidateRuns $from ([DateTimeOffset]::UtcNow.ToUnixTimeSeconds())

    $failures = foreach ($run in $runs) {
        if ([DateTimeOffset]$run.updated_at -lt $Since) { continue }
        # GitHub lists the latest attempt. An earlier failure may already have been rerun.
        $attempts = @($run) + @(for ($attempt = 1; $attempt -lt $run.run_attempt; $attempt++) {
            Invoke-GitHubApi @("$api/actions/runs/$($run.id)/attempts/$attempt") | ConvertFrom-Json
        })
        $attempts | Where-Object {
            $_.status -eq 'completed' -and $_.conclusion -in $failureConclusions -and
                [DateTimeOffset]$_.updated_at -ge $Since
        }
    }
    $failures | Sort-Object { [DateTimeOffset]$_.updated_at }, id, run_attempt | Select-Object -First 1
}

function Save-LogReceipt {
    param($Receipt, [string]$Path)
    $temporary = "$Path.$([guid]::NewGuid()).tmp"
    try {
        $Receipt | ConvertTo-Json -Depth 6 -Compress | Set-Content -LiteralPath $temporary -Encoding utf8
        [IO.File]::Move($temporary, $Path, $true)
    }
    finally {
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
    }
}

function Publish-SavedLog {
    param($Receipt, [string]$ReceiptPath)
    $thread = $ResumeThreadId.ToString()
    if ($ResumeThreadId -ne [guid]::Empty -and $thread -in $Receipt.delivered_to) { return }
    Publish-CiEvent $Receipt.event
    if ($ResumeThreadId -ne [guid]::Empty) {
        $Receipt.delivered_to = @($Receipt.delivered_to) + $thread
        Save-LogReceipt $Receipt $ReceiptPath
    }
}

function Wait-ForLogPublication {
    $unavailableReads = 0
    while ($true) {
        $job = Invoke-GitHubApi @("$api/actions/jobs/$JobId") | ConvertFrom-Json
        if ($job.status -eq 'completed') {
            $jobEvent = @{
                job_id = $JobId; run_id = $job.run_id; attempt = $job.run_attempt
                conclusion = $job.conclusion; url = $job.html_url
            }
            if ($job.conclusion -eq 'skipped') {
                $jobEvent.event = 'log_unavailable'
                $jobEvent.reason = 'job_skipped'
                return @{ event = $jobEvent }
            }

            $log = @(Invoke-GitHubApi @('--allow-escape-sequences', "$api/actions/jobs/$JobId/logs") -LogPending)
            if ($log.Count) {
                $jobEvent.event = 'log_ready'
                return @{ event = $jobEvent; lines = $log }
            }

            $unavailableReads++
            if ($unavailableReads -ge 6) {
                $jobEvent.event = 'log_unavailable'
                $jobEvent.reason = 'publication_timeout'
                return @{ event = $jobEvent }
            }
        }
        Start-Sleep -Seconds $PollSeconds
    }
}

function Wait-ForJobLog {
    $path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($LogPath)
    $receiptPath = "$path.event.json"
    $pendingReceipt = "$receiptPath.pending"
    $lock = [IO.FileStream]::new("$path.lock", [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite,
        [IO.FileShare]::None, 1, [IO.FileOptions]::DeleteOnClose)
    try {
        if (Test-Path -LiteralPath $path) {
            $savedReceipt = if (Test-Path -LiteralPath $pendingReceipt) { $pendingReceipt } else { $receiptPath }
            if (-not (Test-Path -LiteralPath $savedReceipt)) { throw "Log has no receipt: $path" }
            $receipt = Get-Content -Raw -LiteralPath $savedReceipt | ConvertFrom-Json -AsHashtable
            if ($receipt.event.event -ne 'log_ready' -or $receipt.event.job_id -ne $JobId -or
                ($receipt.repo ?? 'pavru/bhs.crg') -ne $Repo -or
                $receipt.event.log_path -ne $path -or $receipt.hash -ne (Get-FileHash -LiteralPath $path).Hash) {
                throw "Saved log does not match the requested job or receipt: $path"
            }
            if ($savedReceipt -eq $pendingReceipt) { [IO.File]::Move($pendingReceipt, $receiptPath, $true) }
            Publish-SavedLog $receipt $receiptPath
            return
        }

        $publication = Wait-ForLogPublication
        if ($publication.event.event -eq 'log_unavailable') {
            Publish-CiEvent $publication.event
            return
        }

        $publication.event.log_path = $path
        $temporary = "$path.$([guid]::NewGuid()).tmp"
        try {
            [IO.File]::WriteAllLines($temporary, [string[]]$publication.lines)
            $receipt = @{
                event = $publication.event; hash = (Get-FileHash -LiteralPath $temporary).Hash; delivered_to = @()
                repo = $Repo
            }
            # Publish the receipt after the log. A staged receipt makes an interrupted move recoverable.
            Save-LogReceipt $receipt $pendingReceipt
            [IO.File]::Move($temporary, $path)
            [IO.File]::Move($pendingReceipt, $receiptPath, $true)
        }
        finally {
            if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
        }
        Publish-SavedLog $receipt $receiptPath
    }
    finally { $lock.Dispose() }
}

if ($PSCmdlet.ParameterSetName -eq 'Log') {
    Wait-ForJobLog
    return
}

while ($true) {
    switch ($PSCmdlet.ParameterSetName) {
        'Run' {
            $run = Invoke-GitHubApi @("$api/actions/runs/$RunId") | ConvertFrom-Json
            $runEvent = Format-RunEvent $run
            $ready = if ($AfterState) { $runEvent.state -ne $AfterState } else { $run.status -eq 'completed' }
            if ($ready) {
                Publish-CiEvent $runEvent
                return
            }
        }
        'Failure' {
            $run = Find-FirstFailure
            if ($run) {
                Publish-CiEvent (Format-RunEvent $run)
                return
            }
        }
    }
    Start-Sleep -Seconds $PollSeconds
}
