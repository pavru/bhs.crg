$ErrorActionPreference = 'Stop'
$watcher = Join-Path $PSScriptRoot 'wait-ci.ps1'
$watcherOptions = @{ PollSeconds = 1 }
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('bhs-ci-' + [guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $scratch)
$previousLocalAppData = $env:LOCALAPPDATA
$env:LOCALAPPDATA = $scratch

function Assert-Equal($Expected, $Actual) {
    if ($Expected -ne $Actual) { throw "Expected <$Expected>, got <$Actual>" }
}

function Assert-Throws($Pattern, [scriptblock]$Action) {
    try { & $Action | Out-Null }
    catch {
        if ($_.Exception.Message -like $Pattern) { return }
        throw
    }
    throw "Expected an error matching <$Pattern>"
}

function gh {
    $fixture.requests++
    if (-not $fixture.responses.Count) { throw "Unexpected GitHub request: $args" }
    $response = $fixture.responses.Dequeue()
    if ($response.pattern) {
        Assert-Equal $true ($args[-1] -match $response.endpoint)
    } else {
        Assert-Equal $response.endpoint $args[-1]
    }
    $global:LASTEXITCODE = $response.code
    $response.output
}

function codex {
    $fixture.modelCalls++
    $fixture.modelArgs = @($args)
    $fixture.prompt = $input -join [Environment]::NewLine
    $global:LASTEXITCODE = $fixture.modelExit
    'delivered'
}

function Add-Response($Endpoint, $Output, $Code = 0, [switch]$Pattern) {
    $fixture.responses.Enqueue(@{ endpoint = $Endpoint; output = $Output; code = $Code; pattern = $Pattern })
}

function Reset-Fixture {
    $fixture.responses.Clear()
    $fixture.requests = 0
    $fixture.modelCalls = 0
    $fixture.modelExit = 0
}

$fixture = @{ responses = [System.Collections.Queue]::new(); requests = 0; modelCalls = 0; modelExit = 0 }
$api = 'repos/pavru/bhs.crg'
$runPath = "$api/actions/runs/101"
$pending = '{"id":101,"run_attempt":1,"status":"in_progress","conclusion":null,"pull_requests":[]}'
$complete = '{"id":101,"run_attempt":1,"status":"completed","conclusion":"success","pull_requests":[]}'
$skippedJob = '{"id":202,"run_id":101,"run_attempt":2,"status":"completed","conclusion":"skipped","steps":[]}'

try {
    Reset-Fixture
    Add-Response $runPath $pending
    Add-Response $runPath $pending
    Add-Response $runPath $complete
    $result = & $watcher @watcherOptions -RunId 101 -AfterState '1/in_progress' | ConvertFrom-Json
    Assert-Equal '1/completed/success' $result.state
    Assert-Equal 3 $fixture.requests

    Reset-Fixture
    Add-Response $runPath $pending
    $result = & $watcher @watcherOptions -RunId 101 -AfterState '1/queued' | ConvertFrom-Json
    Assert-Equal '1/in_progress' $result.state
    Assert-Equal 1 $fixture.requests

    Reset-Fixture
    Add-Response $runPath $complete
    Add-Response $runPath '{"id":101,"run_attempt":2,"status":"queued","conclusion":null,"pull_requests":[]}'
    $result = & $watcher @watcherOptions -RunId 101 -AfterState '1/completed/success' | ConvertFrom-Json
    Assert-Equal '2/queued' $result.state
    Assert-Equal 2 $fixture.requests

    Reset-Fixture
    $listPattern = '^repos/pavru/bhs\.crg/actions/workflows/ci\.yml/runs\?created='
    Add-Response ($listPattern + '2026-10-20T00%3A00%3A00Z\.\.') @'
{"total_count":3,"workflow_runs":[
    {"id":101,"run_attempt":1,"status":"completed","conclusion":"failure","created_at":"2026-12-24T00:05:00Z","updated_at":"2026-12-24T00:15:00Z","pull_requests":[]},
    {"id":102,"run_attempt":2,"status":"completed","conclusion":"success","created_at":"2026-12-20T00:00:00Z","updated_at":"2026-12-24T00:17:00Z","pull_requests":[]},
    {"id":103,"run_attempt":1,"status":"completed","conclusion":"failure","created_at":"2026-12-23T23:51:00Z","updated_at":"2026-12-23T23:59:00Z","pull_requests":[]}
]}
'@ -Pattern
    Add-Response "$api/actions/runs/102/attempts/1" '{"id":102,"run_attempt":1,"status":"completed","conclusion":"failure","updated_at":"2026-12-24T00:12:00Z","pull_requests":[{"number":42,"head":{"sha":"a"},"base":{"sha":"b"}}]}'
    $result = & $watcher @watcherOptions -Since '2026-12-24T00:00:00Z' | ConvertFrom-Json
    Assert-Equal 102 $result.run_id
    Assert-Equal 1 $result.attempt
    Assert-Equal 42 $result.pull_requests[0]

    Reset-Fixture
    Add-Response $listPattern '{"total_count":1001,"workflow_runs":[]}' -Pattern
    Add-Response $listPattern '{"total_count":0,"workflow_runs":[]}' -Pattern
    Add-Response $listPattern '{"total_count":101,"workflow_runs":[]}' -Pattern
    Add-Response ($listPattern + '.*&page=2$') '{"total_count":101,"workflow_runs":[{"id":105,"run_attempt":1,"status":"completed","conclusion":"failure","updated_at":"2026-12-24T00:15:00Z","pull_requests":[]}]}' -Pattern
    $result = & $watcher @watcherOptions -Since '2026-12-24T00:00:00Z' | ConvertFrom-Json
    Assert-Equal 105 $result.run_id
    Assert-Equal 4 $fixture.requests

    Reset-Fixture
    $jobPath = "$api/actions/jobs/202"
    $job = '{"id":202,"run_id":101,"run_attempt":2,"status":"completed","conclusion":"failure"}'
    Add-Response $jobPath $job
    Add-Response "$jobPath/logs" 'gh: Not Found (HTTP 404)' 1
    Add-Response $jobPath $job
    Add-Response "$jobPath/logs" @('<Error><Code>BlobNotFound</Code></Error>', 'gh: HTTP 404') 1
    Add-Response $jobPath $job
    Add-Response "$jobPath/logs" @('line one', 'line two')
    $log = Join-Path $scratch 'test.log'
    $result = & $watcher @watcherOptions -JobId 202 -LogPath $log | ConvertFrom-Json
    Assert-Equal 'log_ready' $result.event
    Assert-Equal 2 $result.attempt
    Assert-Equal 6 $fixture.requests
    Assert-Equal 'line one|line two' ((Get-Content -LiteralPath $log) -join '|')
    Assert-Equal $false (Test-Path -LiteralPath "$log.event.json.pending")

    # Simulate a process stopping after it moved the log and before it published the receipt.
    Reset-Fixture
    Move-Item -LiteralPath "$log.event.json" -Destination "$log.event.json.pending"
    $result = & $watcher @watcherOptions -JobId 202 -LogPath $log | ConvertFrom-Json
    Assert-Equal 'log_ready' $result.event
    Assert-Equal 0 $fixture.requests
    Assert-Equal $true (Test-Path -LiteralPath "$log.event.json")
    Assert-Equal $false (Test-Path -LiteralPath "$log.event.json.pending")

    # Receipts from before -Repo was added still work for the original repository.
    Reset-Fixture
    $legacyReceipt = Get-Content -Raw -LiteralPath "$log.event.json" | ConvertFrom-Json -AsHashtable
    [void]$legacyReceipt.Remove('repo')
    $legacyReceipt | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath "$log.event.json"
    $result = & $watcher @watcherOptions -JobId 202 -LogPath $log | ConvertFrom-Json
    Assert-Equal 'log_ready' $result.event
    Assert-Equal 0 $fixture.requests

    Reset-Fixture
    $otherJobPath = 'repos/example/other-project/actions/jobs/202'
    $otherLog = Join-Path $scratch 'other-repo.log'
    Add-Response $otherJobPath $job
    Add-Response "$otherJobPath/logs" 'other repository evidence'
    $result = & $watcher @watcherOptions -Repo example/other-project -JobId 202 -LogPath $otherLog | ConvertFrom-Json
    Assert-Equal 'log_ready' $result.event
    Assert-Equal 2 $fixture.requests
    Assert-Throws 'Saved log does not match*' {
        & $watcher @watcherOptions -JobId 202 -LogPath $otherLog
    }
    Assert-Equal 2 $fixture.requests

    Reset-Fixture
    $repoThread = [guid]::NewGuid()
    Add-Response 'repos/example/other-project/actions/runs/101' $complete
    Add-Response $runPath $complete
    Assert-Equal 'delivered' (& $watcher @watcherOptions -Repo example/other-project -RunId 101 -ResumeThreadId $repoThread)
    Assert-Equal 'delivered' (& $watcher @watcherOptions -RunId 101 -ResumeThreadId $repoThread)
    Assert-Equal 2 $fixture.modelCalls

    Reset-Fixture
    Add-Response $jobPath $skippedJob
    $result = & $watcher @watcherOptions -JobId 202 -LogPath (Join-Path $scratch 'skipped.log') | ConvertFrom-Json
    Assert-Equal 'log_unavailable' $result.event
    Assert-Equal 'job_skipped' $result.reason
    Assert-Equal 1 $fixture.requests

    Reset-Fixture
    for ($attempt = 1; $attempt -le 6; $attempt++) {
        Add-Response $jobPath $job
        Add-Response "$jobPath/logs" 'gh: HTTP 404' 1
    }
    $result = & $watcher @watcherOptions -JobId 202 -LogPath (Join-Path $scratch 'missing.log') | ConvertFrom-Json
    Assert-Equal 'log_unavailable' $result.event
    Assert-Equal 'publication_timeout' $result.reason
    Assert-Equal 12 $fixture.requests

    Reset-Fixture
    $thread = '9b83a243-f7b3-4c25-9fbf-f3e710a9e240'
    $retryLog = Join-Path $scratch 'retry.log'
    $fixture.modelExit = 1
    Add-Response $jobPath $job
    Add-Response "$jobPath/logs" 'saved evidence'
    Assert-Throws 'Codex could not deliver the CI event*' {
        & $watcher @watcherOptions -JobId 202 -LogPath $retryLog -ResumeThreadId $thread
    }
    Assert-Equal 'saved evidence' (Get-Content -LiteralPath $retryLog)
    Assert-Equal 1 $fixture.modelCalls
    $fixture.modelExit = 0
    Assert-Equal 'delivered' (& $watcher @watcherOptions -JobId 202 -LogPath $retryLog -ResumeThreadId $thread)
    & $watcher @watcherOptions -JobId 202 -LogPath $retryLog -ResumeThreadId $thread
    Assert-Equal 2 $fixture.requests
    Assert-Equal 2 $fixture.modelCalls
    Assert-Throws 'Saved log does not match*' {
        & $watcher @watcherOptions -JobId 203 -LogPath $retryLog -ResumeThreadId $thread
    }
    Add-Content -LiteralPath $retryLog -Value 'changed'
    Assert-Throws 'Saved log does not match*' {
        & $watcher @watcherOptions -JobId 202 -LogPath $retryLog -ResumeThreadId $thread
    }
    Assert-Equal 2 $fixture.modelCalls

    Reset-Fixture
    Add-Response $runPath $pending
    Add-Response $runPath $pending
    Add-Response $runPath $complete
    Assert-Equal 'delivered' (& $watcher @watcherOptions -RunId 101 -ResumeThreadId $thread)
    Assert-Equal 3 $fixture.requests
    Assert-Equal 1 $fixture.modelCalls
    Assert-Equal $thread $fixture.modelArgs[-2]
    Assert-Equal $true $fixture.prompt.Contains('"state":"1/completed/success"')

    Reset-Fixture
    $runOptions = @{ RunId = 101; AfterState = '1/in_progress'; ResumeThreadId = $thread }
    Add-Response $runPath $complete
    Assert-Equal 0 @(& $watcher @watcherOptions @runOptions).Count
    Add-Response $runPath ($complete.Replace('[]', '[{"number":42}]'))
    Assert-Equal 0 @(& $watcher @watcherOptions @runOptions).Count
    Assert-Equal 0 $fixture.modelCalls

    Add-Response $runPath $complete
    $result = @(& $watcher @watcherOptions -RunId 101 -AfterState '1/in_progress')
    Assert-Equal 1 $result.Count
    Assert-Equal '1/completed/success' ($result[0] | ConvertFrom-Json).state

    $nextRun = $complete.Replace('"run_attempt":1', '"run_attempt":2')
    $fixture.modelExit = 1
    Add-Response $runPath $nextRun
    Assert-Throws 'Codex could not deliver the CI event*' { & $watcher @watcherOptions @runOptions }
    $fixture.modelExit = 0
    Add-Response $runPath $nextRun
    Assert-Equal 'delivered' (& $watcher @watcherOptions @runOptions)
    Assert-Equal $true $fixture.prompt.Contains('"state":"2/completed/success"')
    Add-Response $runPath $nextRun
    Assert-Equal 0 @(& $watcher @watcherOptions @runOptions).Count
    Assert-Equal 2 $fixture.modelCalls

    Add-Response $runPath $nextRun
    $runOptions.ResumeThreadId = [guid]::NewGuid()
    Assert-Equal 'delivered' (& $watcher @watcherOptions @runOptions)
    Assert-Equal 3 $fixture.modelCalls

    Reset-Fixture
    $logOptions = @{ JobId = 202; LogPath = (Join-Path $scratch 'unavailable.log'); ResumeThreadId = $thread }
    $fixture.modelExit = 1
    Add-Response $jobPath $skippedJob
    Assert-Throws 'Codex could not deliver the CI event*' { & $watcher @watcherOptions @logOptions }
    $fixture.modelExit = 0
    Add-Response $jobPath $skippedJob
    Assert-Equal 'delivered' (& $watcher @watcherOptions @logOptions)
    Assert-Equal $true $fixture.prompt.Contains('"reason":"job_skipped"')
    Add-Response $jobPath $skippedJob
    Assert-Equal 0 @(& $watcher @watcherOptions @logOptions).Count
    Assert-Equal 2 $fixture.modelCalls

    Add-Response $jobPath $skippedJob
    $result = @(& $watcher @watcherOptions -JobId 202 -LogPath $logOptions.LogPath)
    Assert-Equal 1 $result.Count
    Assert-Equal 'job_skipped' ($result[0] | ConvertFrom-Json).reason
    Assert-Equal $false (Test-Path -LiteralPath $logOptions.LogPath)

    for ($attempt = 1; $attempt -le 6; $attempt++) {
        Add-Response $jobPath $job
        Add-Response "$jobPath/logs" 'gh: HTTP 404' 1
    }
    Assert-Equal 'delivered' (& $watcher @watcherOptions @logOptions)
    Assert-Equal $true $fixture.prompt.Contains('"reason":"publication_timeout"')

    Add-Response $jobPath $job
    Add-Response "$jobPath/logs" 'available after publication timeout'
    Assert-Equal 'delivered' (& $watcher @watcherOptions @logOptions)
    Assert-Equal $true $fixture.prompt.Contains('"event":"log_ready"')
    Assert-Equal 0 @(& $watcher @watcherOptions @logOptions).Count
    Assert-Equal 4 $fixture.modelCalls
    'wait-ci: all cases passed'
}
finally {
    $env:LOCALAPPDATA = $previousLocalAppData
    $resolvedScratch = (Resolve-Path -LiteralPath $scratch).ProviderPath
    if ($resolvedScratch -ne $scratch) { throw "Unexpected test directory: $resolvedScratch" }
    Remove-Item -LiteralPath $resolvedScratch -Recurse
}
