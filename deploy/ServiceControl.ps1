<#
.SYNOPSIS
    Process-lifetime and start-diagnostic helpers shared by Install-NodePilot.ps1 and
    Update-NodePilot.ps1.

.DESCRIPTION
    A stopped Windows service does not mean a dead process: the SCM reports SERVICE_STOPPED while
    the hosting process is still unwinding, and its binaries stay mapped as image sections for a
    moment, so deleting a mapped DLL fails with "Access denied". These helpers wait for such
    processes to exit and only end what is still there after the grace period.

    Uninstall-NodePilot.ps1 keeps its own copy because it runs from inside the directory it scans
    and has to exclude its own process tree. Neither caller here runs from InstallPath.
#>

Set-StrictMode -Version 3.0

function Get-NodePilotProcessesUnderPath {
    <#
    .SYNOPSIS
        Processes whose executable lives under $Path. Never throws.
    .DESCRIPTION
        Process.Path throws for processes the caller cannot open, which is normal and no reason
        to abort an installation, so each process is guarded on its own instead of the pipeline.
    #>
    param([Parameter(Mandatory)][string]$Path)

    $prefix = $Path.TrimEnd('\') + '\'
    $result = @()
    foreach ($process in @(Get-Process -ErrorAction SilentlyContinue)) {
        $processPath = $null
        try { $processPath = $process.Path } catch { $processPath = $null }
        if (-not $processPath) { continue }
        if ($processPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            $result += $process
        }
    }
    return @($result)
}

function Wait-NodePilotProcessesUnderPath {
    <#
    .SYNOPSIS
        Waits for processes under $Path to exit and ends the stragglers if asked. Returns the
        processes still running, so the caller can decide to fail closed.
    .PARAMETER TimeoutSeconds
        How long a graceful exit is given before -Force applies.
    .PARAMETER Force
        Stop-Process the remainder after the timeout. Everything under an install directory is a
        NodePilot binary whose files are about to be replaced, so ending it is the caller's job.
        Without this switch the function only observes.
    #>
    param(
        [Parameter(Mandatory)][string]$Path,
        [int]$TimeoutSeconds = 30,
        [switch]$Force
    )

    $blocking = @(Get-NodePilotProcessesUnderPath -Path $Path)
    if ($blocking.Count -eq 0) { return @() }

    Write-Info "  Waiting up to $TimeoutSeconds s for $($blocking.Count) process(es) under '$Path' to exit."
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $blocking = @(Get-NodePilotProcessesUnderPath -Path $Path)
        if ($blocking.Count -eq 0) { return @() }
        Start-Sleep -Milliseconds 500
    }

    if (-not $Force) { return @($blocking) }

    foreach ($process in $blocking) {
        Write-Warn "  Still running after $TimeoutSeconds s: PID $($process.Id) $($process.ProcessName) - ending it."
        # A failure here is not fatal: the re-check below decides. A process that cannot be ended
        # is reported to the operator instead of aborting with an access error.
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
    }

    # A killed process needs a moment to leave the process table and drop its image sections.
    # Returning immediately would report it as un-endable when it is merely dying.
    $graceDeadline = (Get-Date).AddSeconds(5)
    while ((Get-Date) -lt $graceDeadline) {
        $blocking = @(Get-NodePilotProcessesUnderPath -Path $Path)
        if ($blocking.Count -eq 0) { return @() }
        Start-Sleep -Milliseconds 250
    }
    return @($blocking)
}

function Test-NodePilotServiceGaveUp {
    <#
    .SYNOPSIS
        Tells a readiness wait whether the service has finally failed to start. Never throws.
    .DESCRIPTION
        A stopped service is not final while it can still come up, so it is started again here,
        at most three times. It is final when the service reported a startup error, which a
        restart cannot fix, or when it is found stopped after the third restart.
    .PARAMETER Watch
        State the caller keeps across calls. Start with @{ Restarts = 0; ExitCodeIsCurrent = <bool> }.
        ExitCodeIsCurrent says whether the last start was accepted: only then does the exit code
        belong to this run and not to an earlier one.
    #>
    param(
        [Parameter(Mandatory)][string]$ServiceName,
        [Parameter(Mandatory)][hashtable]$Watch
    )

    $service = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'" -ErrorAction SilentlyContinue
    if (-not $service) { return $false }

    if ($service.State -ne 'Stopped') {
        $Watch.ExitCodeIsCurrent = $true
        return $false
    }

    # 1064 is EarlyWindowsService.BootFailureExitCode: startup failed before the host ran.
    if ($Watch.ExitCodeIsCurrent -and $service.ExitCode -eq 1064) {
        Write-Warn "  The '$ServiceName' service stopped with a startup error."
        return $true
    }
    if ($Watch.Restarts -ge 3) {
        Write-Warn "  The '$ServiceName' service is stopped again after $($Watch.Restarts) restarts."
        return $true
    }
    Write-Warn "  The '$ServiceName' service is stopped. Starting it again."
    $Watch.Restarts++
    & sc.exe start $ServiceName | Out-Null
    $Watch.ExitCodeIsCurrent = ($LASTEXITCODE -eq 0)
    return $false
}

function Show-NodePilotServiceStartDiagnostics {
    <#
    .SYNOPSIS
        Prints recent Application/System errors and the tail of the NodePilot log file when
        Start-Service or the health probe fails. Never throws.
    .DESCRIPTION
        Shared so both entry points name a cause. The SCM's own message ("The service cannot be
        started on computer .") names none, and an update that fails on it leaves the operator
        with a rolled-back installation and no reason for it.
    .PARAMETER DataPath
        The installation's data directory; its logs subdirectory holds the Serilog output.
    #>
    param([Parameter(Mandatory)][string]$DataPath)

    Write-Host ""
    Write-Warn "  Service-Start-Diagnose:"
    Write-Host ""
    # Filtered by the provider, not afterwards. -MaxEvents takes the newest N of the WHOLE log
    # first, so on a busy server the events being looked for are out of the window before the
    # Where-Object ever sees them. Level is the numeric field (1 Critical, 2 Error, 3 Warning):
    # LevelDisplayName is localised, and comparing it against 'Error' matches nothing on a
    # German or French Windows - the section then renders empty and looks like "no errors".
    $since = (Get-Date).AddMinutes(-3)
    try {
        $appEvents = @(Get-WinEvent -FilterHashtable @{
            LogName = 'Application'; StartTime = $since; Level = @(1, 2)
        } -MaxEvents 25 -ErrorAction Stop)
        if ($appEvents) {
            Write-Host "  --- Application-Log (letzte 3 Min, Errors) ---" -ForegroundColor Yellow
            foreach ($e in $appEvents | Select-Object -First 6) {
                Write-Host ("  [{0:HH:mm:ss}] {1} (id {2})" -f $e.TimeCreated, $e.ProviderName, $e.Id) -ForegroundColor Yellow
                $msg = $e.Message
                if ($msg.Length -gt 600) { $msg = $msg.Substring(0, 600) + ' [..gekürzt]' }
                $msg -split "`n" | Select-Object -First 12 | ForEach-Object { Write-Host "    $_" }
                Write-Host ""
            }
        }
    } catch { Write-Host "  (Application-Log nicht lesbar: $($_.Exception.Message))" }

    try {
        $sysEvents = @(Get-WinEvent -FilterHashtable @{
            LogName = 'System'; ProviderName = 'Service Control Manager'
            StartTime = $since; Level = @(1, 2, 3)
        } -MaxEvents 15 -ErrorAction Stop)
        if ($sysEvents) {
            Write-Host "  --- System-Log / SCM (letzte 3 Min) ---" -ForegroundColor Yellow
            foreach ($e in $sysEvents | Select-Object -First 4) {
                # The whole message, flattened: event 7000 carries its reason on the second line,
                # and printing only the first one ends the sentence at a colon.
                $text = ((@("$($e.Message)" -split "`r?`n") | ForEach-Object { $_.Trim() } |
                    Where-Object { $_ }) -join ' ') -replace '\s+', ' '
                Write-Host ("  [{0:HH:mm:ss}] SCM event {1}: {2}" -f $e.TimeCreated, $e.Id, $text) -ForegroundColor Yellow
            }
            Write-Host ""
        }
    } catch { Write-Host "  (System-Log nicht lesbar: $($_.Exception.Message))" }

    $logDir = Join-Path $DataPath 'logs'
    if (Test-Path $logDir) {
        $latestLog = Get-ChildItem (Join-Path $logDir 'nodepilot-*.log') -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($latestLog) {
            Write-Host "  --- $($latestLog.Name) (Tail) ---" -ForegroundColor Yellow
            Get-Content $latestLog.FullName -Tail 25 | ForEach-Object { Write-Host "  $_" }
        } else {
            Write-Host "  (Keine nodepilot-*.log Datei in $logDir - der Service crashte vor dem Serilog-Init.)" -ForegroundColor Yellow
        }
    }
    Write-Host ""
}
