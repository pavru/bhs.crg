$ErrorActionPreference = 'Stop'
$watcher = Join-Path $PSScriptRoot 'wait-ci.ps1'
$watcherOptions = @{ PollSeconds = 1 }
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('bhs-ci-' + [guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $scratch)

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

    Reset-Fixture
    Add-Response $jobPath '{"id":202,"run_id":101,"run_attempt":2,"status":"completed","conclusion":"skipped","steps":[]}'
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
    'wait-ci: 10 cases passed'
}
finally {
    Get-ChildItem -LiteralPath $scratch -File | ForEach-Object { Remove-Item -LiteralPath $_.FullName }
    Remove-Item -LiteralPath $scratch
}
