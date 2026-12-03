#requires -Version 5.1
#requires -RunAsAdministrator
<#
.SYNOPSIS
    Provisions the local NodePilot desktop runtime: a loopback-only PostgreSQL cluster and service,
    the self-signed loopback TLS certificate, the rendered Production config, both Windows services
    (Postgres and API), the ACL-restricted DB connection string, and the handoff file the Electron
    shell reads (desktop.json).

.DESCRIPTION
    Invoked once by the Inno Setup installer's [Run] step (elevated). Idempotent: re-running
    against an existing cluster reuses it (initdb is skipped when the data directory is already
    populated) and refreshes services/config.

    Security model (see deploy/README.md and CLAUDE.md "Desktop"):
      - API service runs as LocalSystem (zero-config; local activities therefore run as SYSTEM).
      - Postgres service runs as NetworkService, bound to 127.0.0.1 only.
      - The DB password lives only in the ACL-restricted ConnectionStrings__Postgres service
        environment value, never in appsettings JSON.
      - The Electron shell trusts the loopback certificate through SHA-256 pinning (desktop.json),
        not by installing a system root CA.

.NOTES
    Reuses the restricted-file and registry-ACL patterns from deploy/Install-NodePilot.ps1.
    Not executed by Claude. Requires on-VM validation (see the Testplan in the desktop docs).
#>
[CmdletBinding()]
param(
    # Read-only binaries: <InstallPath>\app (API), <InstallPath>\pgsql (Postgres binaries).
    [Parameter(Mandatory)] [string] $InstallPath,
    # Writable data root: cluster, logs, keys, tokens, desktop.json.
    [string] $DataPath = (Join-Path $env:ProgramData 'NodePilot'),
    [string] $ApiServiceName = 'NodePilot',
    [string] $DbServiceName  = 'NodePilotDb',
    [string] $ApiServiceDisplayName = 'NodePilot',
    [string] $DbServiceDisplayName  = 'NodePilot Database',
    # Fixed, offline-safe port pools. A free port is picked from each range and persisted.
    [int]    $HttpsPortRangeStart = 47000,
    [int]    $HttpsPortRangeEnd   = 47049,
    [int]    $PgPortRangeStart    = 47100,
    [int]    $PgPortRangeEnd      = 47149,
    [string] $DbName = 'nodepilot',
    [string] $DbRole = 'nodepilot',
    # SID of the account that started setup before elevation. Inno launches the Electron shell as
    # that account ([Run] runasoriginaluser), so the first-run handoff goes to its %LOCALAPPDATA%.
    [string] $HandoffUserSid,
    # Overrides the handoff directory for a dev loop or a test.
    [string] $HandoffUserProfile
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Capture the full run, including any failing step and its error, to a log so a provisioning
# failure inside an otherwise hidden installer run can be inspected without re-running it.
$TranscriptPath = Join-Path $env:TEMP 'nodepilot-provision.log'
try { Start-Transcript -Path $TranscriptPath -Force | Out-Null } catch { }

# --- paths -----------------------------------------------------------------------------------
$PgBinPath   = Join-Path $InstallPath 'pgsql\bin'
$AppPath     = Join-Path $InstallPath 'app'
$PgData      = Join-Path $DataPath 'pgdata'
$SecretsDir  = Join-Path $DataPath 'secrets'
$LogsDir     = Join-Path $DataPath 'logs'
$KeyRingDir  = Join-Path $DataPath 'data-protection-keys'
$ArchiveDir  = Join-Path $DataPath 'archive'
$DesktopJson = Join-Path $DataPath 'desktop.json'
$ApiExe      = Join-Path $AppPath 'NodePilot.Api.exe'
$initdb      = Join-Path $PgBinPath 'initdb.exe'
$pg_ctl      = Join-Path $PgBinPath 'pg_ctl.exe'
$psql        = Join-Path $PgBinPath 'psql.exe'
$TemplatePath = Join-Path $PSScriptRoot 'appsettings.Desktop.json.template'
$RenderedConfig = Join-Path $AppPath 'appsettings.Production.json'

function Write-Step([string] $m) { Write-Host "==> $m" -ForegroundColor Cyan }

. (Join-Path $PSScriptRoot 'DesktopRuntime.ps1')
# Installed packages stage the shared read-only checks beside this script; source-tree
# execution finds the same file one directory above. Reuse its secret-safe psql plumbing.
$preflightPath = Join-Path $PSScriptRoot 'Preflight.ps1'
if (-not (Test-Path -LiteralPath $preflightPath)) {
    $preflightPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'Preflight.ps1'
}
. $preflightPath

foreach ($p in @($InstallPath, $PgBinPath, $AppPath, $ApiExe, $initdb, $pg_ctl, $psql, $TemplatePath)) {
    if (-not (Test-Path -LiteralPath $p)) { throw "Required path not found: $p" }
}

New-Item -ItemType Directory -Force -Path $DataPath, $PgData, $SecretsDir, $LogsDir, $KeyRingDir, $ArchiveDir | Out-Null

# --- helpers ---------------------------------------------------------------------------------

function New-RandomSecret([int] $bytes = 32) {
    $buf = New-Object byte[] $bytes
    # Windows PowerShell 5.1 runs on .NET Framework, which has no static RandomNumberGenerator.Fill
    # (that is .NET 5+). Use the instance API, which exists on both Framework and modern .NET.
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($buf) } finally { $rng.Dispose() }
    # URL/shell-safe base64 without padding-sensitive characters that complicate connection strings.
    return ([Convert]::ToBase64String($buf)) -replace '[+/=]', ''
}

# SID of the user signed in at the console, or $null when there is none.
function Get-DesktopConsoleUserSid {
    try {
        $userName = (Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop).UserName
        if ([string]::IsNullOrWhiteSpace($userName)) { return $null }
        return (New-Object System.Security.Principal.NTAccount($userName)).Translate(
            [System.Security.Principal.SecurityIdentifier]).Value
    } catch {
        Write-Warning "Could not resolve the console user: $($_.Exception.Message)"
        return $null
    }
}

# Where the first-run handoff goes and which SID may read it.
#
# Inno launches the shell with `runasoriginaluser`, as the account that started setup before UAC
# elevation. That account is identified by setup and passed as -HandoffUserSid; neither this
# process (possibly another administrator) nor the console user (wrong for RDP and switched
# users) is a substitute. The exception is setup run as SYSTEM or another service account by
# software distribution: no shell runs as that account, so the console user gets the handoff,
# or this process's profile when nobody is signed in. The profile comes from the ProfileList
# registry, so redirected or renamed profiles still resolve. -HandoffUserProfile is the dev-loop
# override. Throws when the account is unknown or has no profile.
function Resolve-DesktopHandoffTarget {
    param([string] $HandoffUserProfile, [string] $HandoffUserSid)
    if (-not [string]::IsNullOrWhiteSpace($HandoffUserProfile)) {
        return [pscustomobject]@{
            LocalAppData = $HandoffUserProfile
            Sid          = ([System.Security.Principal.WindowsIdentity]::GetCurrent()).User
            Source       = '-HandoffUserProfile'
        }
    }
    if ([string]::IsNullOrWhiteSpace($HandoffUserSid)) {
        throw ('The account that started setup is unknown, so the first-run setup token was not handed ' +
               'over. Run setup again, or pass -HandoffUserSid. See docs/desktop-troubleshooting.md.')
    }
    try {
        $sid = New-Object System.Security.Principal.SecurityIdentifier($HandoffUserSid)
    } catch {
        throw "-HandoffUserSid '$HandoffUserSid' is not a SID."
    }
    if (@('S-1-5-18', 'S-1-5-19', 'S-1-5-20') -contains $sid.Value) {
        $consoleSid = Get-DesktopConsoleUserSid
        if (-not $consoleSid) {
            Write-Warning ('Setup ran as a service account and nobody is signed in, so the first-run setup ' +
                           'token stays with this account. See docs/desktop-troubleshooting.md.')
            return [pscustomobject]@{
                LocalAppData = $env:LOCALAPPDATA
                Sid          = ([System.Security.Principal.WindowsIdentity]::GetCurrent()).User
                Source       = 'this process (setup ran as a service account, nobody signed in)'
            }
        }
        $sid = New-Object System.Security.Principal.SecurityIdentifier($consoleSid)
    }
    $profileKey = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$($sid.Value)"
    try {
        $profilePath = (Get-ItemProperty -Path $profileKey -Name 'ProfileImagePath' -ErrorAction Stop).ProfileImagePath
    } catch {
        throw "No profile directory is registered for $($sid.Value), the account that started setup."
    }
    # ProfileImagePath is commonly a REG_EXPAND_SZ holding %SystemDrive%\Users\<name>.
    $profilePath = [Environment]::ExpandEnvironmentVariables($profilePath)
    if ([string]::IsNullOrWhiteSpace($profilePath) -or -not (Test-Path -LiteralPath $profilePath)) {
        throw "Profile directory '$profilePath' of $($sid.Value), the account that started setup, does not exist."
    }
    return [pscustomobject]@{
        LocalAppData = (Join-Path $profilePath 'AppData\Local')
        Sid          = $sid
        Source       = if ($sid.Value -eq $HandoffUserSid) { "setup user $($sid.Value)" } else { "console user $($sid.Value), setup ran as $HandoffUserSid" }
    }
}

function Get-FreePort([int] $start, [int] $end) {
    for ($port = $start; $port -le $end; $port++) {
        $listener = $null
        try {
            $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $port)
            $listener.Start()
            return $port
        } catch {
            continue
        } finally {
            if ($listener) { $listener.Stop() }
        }
    }
    throw "No free port available in range $start-$end."
}

function Set-RestrictedAcl([string] $path, [string[]] $extraReadPrincipals = @(), [switch] $NoCurrentUser, [switch] $ExtraReadNoInheritance) {
    # SYSTEM + Administrators FullControl, inheritance disabled; optional extra read grants.
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    if (-not (Test-Path -LiteralPath $path -PathType Container)) {
        $acl = New-Object System.Security.AccessControl.FileSecurity
    }
    $acl.SetAccessRuleProtection($true, $false)
    $rights = [System.Security.AccessControl.FileSystemRights]::FullControl
    $inherit = if (Test-Path -LiteralPath $path -PathType Container) {
        [System.Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'
    } else { [System.Security.AccessControl.InheritanceFlags]::None }
    $prop = [System.Security.AccessControl.PropagationFlags]::None
    $allow = [System.Security.AccessControl.AccessControlType]::Allow
    # SYSTEM + Administrators always. The installing user is added too (unless -NoCurrentUser):
    # initdb and postgres re-exec under a restricted token that drops the Administrators group, so
    # only the user SID survives and needs the grant on pgdata/pwfile. -NoCurrentUser covers the
    # JWT / data-protection key parent (DataPath), whose boot check fails closed if any other
    # principal can mutate it.
    $fullSids = [System.Collections.ArrayList]@('S-1-5-18', 'S-1-5-32-544')
    if (-not $NoCurrentUser) { [void]$fullSids.Add(([System.Security.Principal.WindowsIdentity]::GetCurrent()).User.Value) }
    foreach ($sid in $fullSids) {
        $id = New-Object System.Security.Principal.SecurityIdentifier($sid)
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($id, $rights, $inherit, $prop, $allow)))
    }
    foreach ($principal in $extraReadPrincipals) {
        # Accept well-known SID strings (locale-invariant) or account names. Names like
        # "BUILTIN\Users" do not resolve on non-English Windows, so callers pass SIDs.
        $id = if ($principal -match '^S-\d-') {
            New-Object System.Security.Principal.SecurityIdentifier($principal)
        } else {
            New-Object System.Security.Principal.NTAccount($principal)
        }
        # The data-root grant is non-inheriting and covers traversal and listing only, so Explorer
        # opens the folder without offering "Continue", which would add a personal FullControl ACE
        # and fail the backend's key-directory check. Other callers (desktop.json) receive
        # ordinary read access on that one non-secret file.
        $read = if ($ExtraReadNoInheritance) {
            [System.Security.AccessControl.FileSystemRights]'Traverse, ListDirectory, ReadAttributes, Synchronize'
        } else {
            [System.Security.AccessControl.FileSystemRights]'ReadAndExecute'
        }
        $readInherit = if ($ExtraReadNoInheritance) { [System.Security.AccessControl.InheritanceFlags]::None } else { $inherit }
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($id, $read, $readInherit, $prop, $allow)))
    }
    Set-Acl -LiteralPath $path -AclObject $acl
}

function Write-RestrictedText([string] $path, [string] $content) {
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    New-Item -ItemType File -Path $path | Out-Null
    Set-RestrictedAcl -path $path
    [System.IO.File]::WriteAllText($path, $content, (New-Object System.Text.UTF8Encoding($false)))
}

function Protect-RestrictedTree([string] $path) {
    # A moved tree keeps every descendant's descriptor. Secure descendants explicitly before the
    # root, and fail closed on reparse points rather than following them outside the intended tree.
    $root = Get-Item -LiteralPath $path -Force -ErrorAction Stop
    if (($root.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Refusing to secure protected-tree reparse point: $path"
    }
    $children = @(Get-ChildItem -LiteralPath $path -Recurse -Force -ErrorAction Stop |
        Sort-Object { $_.FullName.Length } -Descending)
    foreach ($child in $children) {
        if (($child.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to secure reparse point in protected tree: $($child.FullName)"
        }
        Set-RestrictedAcl -path $child.FullName -NoCurrentUser
    }
    Set-RestrictedAcl -path $path -NoCurrentUser
}

function Move-DesktopRuntimeOverridesToSecrets {
    # Moves runtime settings and their rollback copies out of the legacy locations (directly below
    # DataPath, or beside the installed application) into the protected secrets directory. An
    # existing protected primary is kept, and colliding legacy copies are retained as backups.
    # Lock the target first, then reset each DACL explicitly: a same-volume Move-Item preserves
    # the source ACL instead of inheriting the destination directory ACL.
    Set-RestrictedAcl -path $SecretsDir -NoCurrentUser

    # DataPath holds the authoritative override, so process it first and let the install-root copy
    # land as a collision-safe backup.
    foreach ($legacyRoot in @($DataPath, $AppPath)) {
        $legacyFiles = @(Get-ChildItem -LiteralPath $legacyRoot -Filter 'appsettings.runtime.json*' -File)
        foreach ($legacy in $legacyFiles) {
            $destination = Join-Path $SecretsDir $legacy.Name
            if (Test-Path -LiteralPath $destination) {
                # Keep both copies instead of replacing a protected primary. The runtime writer
                # treats the extra file as a normal backup and ages it out on later writes.
                $suffix = [Guid]::NewGuid().ToString('N')
                $destinationName = if ($legacy.Name -ieq 'appsettings.runtime.json') {
                    "appsettings.runtime.json.bak.legacy.$suffix"
                } else {
                    "$($legacy.Name).legacy.$suffix"
                }
                $destination = Join-Path $SecretsDir $destinationName
            }

            Move-Item -LiteralPath $legacy.FullName -Destination $destination
            # A same-volume move preserves the source DACL. Restrict this copy before handling
            # the next file, so a later failure cannot leave a migrated file exposed.
            Set-RestrictedAcl -path $destination -NoCurrentUser
        }
    }

    # Normalise both migrated files and any files already present from a prior partial run.
    foreach ($protectedFile in @(Get-ChildItem -LiteralPath $SecretsDir -Filter 'appsettings.runtime.json*' -File)) {
        Set-RestrictedAcl -path $protectedFile.FullName -NoCurrentUser
    }
}

function Reset-CompromisedDataProtectionKeyRing {
    if (-not (Test-Path -LiteralPath $KeyRingDir -PathType Container)) { return }
    $broadSids = @('S-1-5-32-545', 'S-1-5-11', 'S-1-1-0')
    $readableRights = [System.Security.AccessControl.FileSystemRights]'Read,ReadAndExecute,FullControl,Modify'
    $keyRingRoot = Get-Item -LiteralPath $KeyRingDir -Force
    if (($keyRingRoot.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Refusing to inspect data-protection key-ring reparse point: $KeyRingDir"
    }
    $keyRingEntries = @($keyRingRoot) + @(Get-ChildItem -LiteralPath $KeyRingDir -Recurse -Force -ErrorAction Stop)
    $untrusted = @($keyRingEntries | ForEach-Object {
        $entry = $_
        if (($entry.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to inspect reparse point in data-protection key ring: $($entry.FullName)"
        }
        (Get-Acl -LiteralPath $entry.FullName).Access | Where-Object {
            if ($_.AccessControlType -ne 'Allow' -or ($_.FileSystemRights -band $readableRights) -eq 0) {
                return $false
            }
            try {
                $sid = $_.IdentityReference.Translate([System.Security.Principal.SecurityIdentifier]).Value
                return $broadSids -contains $sid
            } catch {
                return $false
            }
        }
    })
    if ($untrusted.Count -eq 0) {
        Protect-RestrictedTree -path $KeyRingDir
        return
    }

    # The LocalMachine-DPAPI keys here are readable by local users. Quarantine the ring for
    # SYSTEM and Administrators only, so a rollback still has it, then force a fresh key ring.
    $quarantine = Join-Path $SecretsDir ('data-protection-keys.compromised.' + [Guid]::NewGuid().ToString('N'))
    Move-Item -LiteralPath $KeyRingDir -Destination $quarantine
    Protect-RestrictedTree -path $quarantine
    New-Item -ItemType Directory -Force -Path $KeyRingDir | Out-Null
    Set-RestrictedAcl -path $KeyRingDir -NoCurrentUser
}

function Invoke-Native([string] $exe, [string[]] $arguments, [hashtable] $env = @{}) {
    $old = @{}
    foreach ($k in $env.Keys) { $old[$k] = [Environment]::GetEnvironmentVariable($k); [Environment]::SetEnvironmentVariable($k, $env[$k]) }
    try {
        & $exe @arguments
        if ($LASTEXITCODE -ne 0) { throw "$exe exited with code $LASTEXITCODE (args: $($arguments -join ' '))." }
    } finally {
        foreach ($k in $env.Keys) { [Environment]::SetEnvironmentVariable($k, $old[$k]) }
    }
}

function Initialize-DesktopDatabase {
    param(
        [Parameter(Mandatory)][string]$PsqlPath,
        [Parameter(Mandatory)][int]$Port,
        [Parameter(Mandatory)][string]$SuperSecret,
        [Parameter(Mandatory)][string]$Role,
        [Parameter(Mandatory)][string]$RoleSecret,
        [Parameter(Mandatory)][string]$Database
    )

    $arguments = @('-X', '-w', '-h', '127.0.0.1', '-p', "$Port", '-U', 'postgres',
        '-d', 'postgres', '-v', 'ON_ERROR_STOP=1', '-tA')
    # Desktop's database is deliberately loopback-only without TLS. Secrets belong only
    # to the child's environment/stdin, never the installer environment or command line.
    $connectionEnvironment = @{ PGPASSWORD = $SuperSecret; PGSSLMODE = 'disable'; PGCONNECT_TIMEOUT = '10' }
    $quotedRole = '"' + $Role.Replace('"', '""') + '"'
    $quotedDatabase = '"' + $Database.Replace('"', '""') + '"'
    $roleLiteral = "'" + $Role.Replace("'", "''") + "'"
    $databaseLiteral = "'" + $Database.Replace("'", "''") + "'"
    $passwordLiteral = "'" + $RoleSecret.Replace("'", "''") + "'"

    function Invoke-DesktopStatement([string]$Statement, [string]$Operation) {
        $result = Invoke-NodePilotPsql -PsqlPath $PsqlPath -Arguments $arguments `
            -Sql $Statement -Environment $connectionEnvironment
        if (-not $result.Succeeded) {
            # PostgreSQL may echo the failing statement (including PASSWORD) in stderr.
            # Do not forward either stream into the installer transcript or its exception.
            throw "Desktop database provisioning failed during $Operation. PostgreSQL output was withheld because statements may contain credentials."
        }
        return $result.Output
    }

    $roleExists = Invoke-DesktopStatement "SELECT 1 FROM pg_roles WHERE rolname=$roleLiteral;" 'role lookup'
    if ($roleExists -eq '1') {
        $null = Invoke-DesktopStatement "ALTER ROLE $quotedRole LOGIN PASSWORD $passwordLiteral;" 'role password update'
    } else {
        $null = Invoke-DesktopStatement "CREATE ROLE $quotedRole LOGIN PASSWORD $passwordLiteral;" 'role creation'
    }
    $databaseExists = Invoke-DesktopStatement "SELECT 1 FROM pg_database WHERE datname=$databaseLiteral;" 'database lookup'
    if ($databaseExists -ne '1') {
        $null = Invoke-DesktopStatement "CREATE DATABASE $quotedDatabase OWNER $quotedRole;" 'database creation'
    }
}

# --- 0. idempotency: remove any prior NodePilot services -------------------------------------
# A re-run or upgrade must not collide with a running postmaster on the reused data directory,
# and must free the old binaries. Both services are registered again under the same names below,
# so they must be fully gone, not merely marked for deletion. A no-op on a clean install.
Write-Step 'Removing any prior NodePilot services'
Stop-DesktopRuntime -InstallPath $InstallPath -DataPath $DataPath `
    -ApiServiceName $ApiServiceName -DbServiceName $DbServiceName -RemoveServices

Write-Step 'Securing runtime overrides and backups'
Move-DesktopRuntimeOverridesToSecrets
Reset-CompromisedDataProtectionKeyRing
# Development configuration has no place in a production installation. Remove any copy after the
# service has stopped and before the new API starts.
$legacyDevelopmentSettings = Join-Path $AppPath 'appsettings.Development.json'
if (Test-Path -LiteralPath $legacyDevelopmentSettings -PathType Leaf) {
    Remove-Item -LiteralPath $legacyDevelopmentSettings -Force
}

# --- 1. ports --------------------------------------------------------------------------------
Write-Step 'Selecting free loopback ports'
$HttpsPort = Get-FreePort $HttpsPortRangeStart $HttpsPortRangeEnd
$PgPort    = Get-FreePort $PgPortRangeStart $PgPortRangeEnd
Write-Host "    HTTPS=$HttpsPort  Postgres=$PgPort"

# --- 2. postgres cluster ---------------------------------------------------------------------
$superSecretFile = Join-Path $SecretsDir 'pg-superuser.secret'
$roleSecretFile  = Join-Path $SecretsDir 'pg-nodepilot.secret'

$clusterInitialized = Test-Path -LiteralPath (Join-Path $PgData 'PG_VERSION')
if (-not $clusterInitialized) {
    Write-Step 'Initializing PostgreSQL cluster (initdb)'
    # Grant the installing user (plus SYSTEM and Administrators) FullControl on the still-empty
    # data directory before initdb runs: PostgreSQL re-execs under a restricted token that drops
    # Administrators, so it writes the cluster as the bare user SID and must own this directory.
    # NetworkService, which the runtime service needs, is added after init below.
    Set-RestrictedAcl -path $PgData
    $superPw = New-RandomSecret
    $pwFile = Join-Path $SecretsDir 'initdb.pw'
    try {
        Write-RestrictedText -path $pwFile -content $superPw
        Invoke-Native $initdb @(
            '-D', $PgData, '-U', 'postgres', '-E', 'UTF8',
            '--auth-host=scram-sha-256', '--auth-local=scram-sha-256',
            "--pwfile=$pwFile"
        )
    } finally {
        if (Test-Path -LiteralPath $pwFile) { Remove-Item -LiteralPath $pwFile -Force }
    }
    Write-RestrictedText -path $superSecretFile -content $superPw

    # Loopback-only, own port. Append to postgresql.conf (initdb defaults are otherwise fine).
    $confAppend = @"

# --- NodePilot desktop overrides ---
listen_addresses = '127.0.0.1'
port = $PgPort
ssl = off
"@
    Add-Content -LiteralPath (Join-Path $PgData 'postgresql.conf') -Value $confAppend -Encoding utf8

    # Minimal pg_hba: scram over loopback only (Windows ignores "local" lines).
    $hba = @"
# NodePilot desktop - loopback only, scram-sha-256
host    all             all             127.0.0.1/32            scram-sha-256
host    all             all             ::1/128                 scram-sha-256
"@
    [System.IO.File]::WriteAllText((Join-Path $PgData 'pg_hba.conf'), $hba, (New-Object System.Text.UTF8Encoding($false)))
} else {
    Write-Step 'Reusing existing PostgreSQL cluster'
    if (-not (Test-Path -LiteralPath $superSecretFile)) {
        throw "Cluster exists at $PgData but $superSecretFile is missing - cannot manage roles. Re-install with a clean DataPath."
    }
    $superPw = [System.IO.File]::ReadAllText($superSecretFile).Trim()
    # Ensure the port override reflects the (possibly re-selected) port.
    $confPath = Join-Path $PgData 'postgresql.conf'
    $conf = Get-Content -LiteralPath $confPath -Raw
    if ($conf -notmatch "(?m)^\s*port\s*=\s*$PgPort\b") {
        Add-Content -LiteralPath $confPath -Value "`n# NodePilot desktop re-provision`nport = $PgPort`nlisten_addresses = '127.0.0.1'`nssl = off" -Encoding utf8
    }
}

# NetworkService needs Modify on the data dir to run the cluster.
Set-RestrictedAcl -path $PgData -extraReadPrincipals @()
$pgAcl = Get-Acl -LiteralPath $PgData
$svcRule = New-Object System.Security.AccessControl.FileSystemAccessRule(
    (New-Object System.Security.Principal.SecurityIdentifier('S-1-5-20')),
    [System.Security.AccessControl.FileSystemRights]::Modify,
    [System.Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit',
    [System.Security.AccessControl.PropagationFlags]::None,
    [System.Security.AccessControl.AccessControlType]::Allow)
$pgAcl.AddAccessRule($svcRule)
Set-Acl -LiteralPath $PgData -AclObject $pgAcl

# --- 3. role + database (transient start) ----------------------------------------------------
Write-Step 'Ensuring role and database'
$dbSecret = if (Test-Path -LiteralPath $roleSecretFile) {
    [System.IO.File]::ReadAllText($roleSecretFile).Trim()
} else {
    $s = New-RandomSecret; Write-RestrictedText -path $roleSecretFile -content $s; $s
}

Invoke-Native $pg_ctl @('-D', $PgData, '-o', "-p $PgPort -c listen_addresses=127.0.0.1", '-w', 'start')
try {
    Initialize-DesktopDatabase -PsqlPath $psql -Port $PgPort -SuperSecret $superPw `
        -Role $DbRole -RoleSecret $dbSecret -Database $DbName
} finally {
    Invoke-Native $pg_ctl @('-D', $PgData, '-w', 'stop')
}

# --- 4. postgres windows service (NetworkService, boot-start) --------------------------------
Write-Step "Registering Postgres service '$DbServiceName'"
Remove-DesktopService -Name $DbServiceName
Invoke-Native $pg_ctl @('register', '-N', $DbServiceName, '-D', $PgData,
    '-U', 'NT AUTHORITY\NetworkService', '-S', 'auto', '-o', "-p $PgPort")
& sc.exe config $DbServiceName DisplayName= "$DbServiceDisplayName" | Out-Null
& sc.exe failure $DbServiceName reset= 86400 actions= restart/5000/restart/5000/restart/60000 | Out-Null

# --- 5. loopback certificate (self-signed, pinned by Electron - no root CA install) ----------
Write-Step 'Creating self-signed loopback certificate'
$existing = Get-ChildItem -Path Cert:\LocalMachine\My -ErrorAction SilentlyContinue |
    Where-Object { $_.FriendlyName -eq 'NodePilot Desktop Local' -and $_.NotAfter -gt (Get-Date) } |
    Select-Object -First 1
$cert = if ($existing) { $existing } else {
    New-SelfSignedCertificate -DnsName 'localhost', '127.0.0.1' `
        -CertStoreLocation 'Cert:\LocalMachine\My' `
        -FriendlyName 'NodePilot Desktop Local' `
        -KeyExportPolicy NonExportable `
        -KeyUsage DigitalSignature, KeyEncipherment `
        -NotAfter (Get-Date).AddYears(10)
}
$certThumbprint = $cert.Thumbprint
# SHA-256 over the DER certificate, uppercase hex without separators. That matches Node's
# fingerprint256 with the colons stripped, which is what the Electron shell pins against.
# Computed by hand because GetCertHashString(HashAlgorithmName) needs .NET Framework 4.8+.
$sha = [System.Security.Cryptography.SHA256]::Create()
try { $certSha256 = (($sha.ComputeHash($cert.RawData)) | ForEach-Object { $_.ToString('X2') }) -join '' }
finally { $sha.Dispose() }
Write-Host "    Thumbprint=$certThumbprint"

# --- 6. render Production config -------------------------------------------------------------
Write-Step 'Rendering appsettings.Production.json'
$dataEscaped = $DataPath -replace '\\', '\\'
$template = Get-Content -LiteralPath $TemplatePath -Raw
$rendered = $template `
    -replace '\{\{DATA_PATH_ESCAPED\}\}', $dataEscaped `
    -replace '\{\{HTTPS_PORT\}\}', "$HttpsPort" `
    -replace '\{\{CERT_THUMBPRINT\}\}', $certThumbprint
# Strip the leading "//" documentation key so the file is strict JSON.
$rendered = ($rendered -split "`n" | Where-Object { $_ -notmatch '^\s*"//"\s*:' }) -join "`n"
Write-RestrictedText -path $RenderedConfig -content $rendered
# API service (LocalSystem) must read it.
$cfgAcl = Get-Acl -LiteralPath $RenderedConfig
$cfgAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
    (New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')),
    [System.Security.AccessControl.FileSystemRights]::Read,
    [System.Security.AccessControl.AccessControlType]::Allow)))
Set-Acl -LiteralPath $RenderedConfig -AclObject $cfgAcl

# --- 7. API windows service (LocalSystem, boot-start, depends on DB) --------------------------
Write-Step "Registering API service '$ApiServiceName'"
Remove-DesktopService -Name $ApiServiceName
# New-Service rather than sc.exe create: the .NET SCM API stores the quoted binary path and its
# arguments verbatim in ImagePath, so an install path containing spaces is handled correctly.
# sc.exe's `binPath= <value>` loses that quoting through PowerShell native-argument handling and
# fails silently. New-Service runs as LocalSystem by default and throws on failure.
$binPath = "`"$ApiExe`" --contentRoot `"$AppPath`""
New-Service -Name $ApiServiceName -BinaryPathName $binPath -DisplayName $ApiServiceDisplayName `
    -Description 'NodePilot workflow orchestrator (desktop, loopback).' `
    -StartupType Automatic -DependsOn $DbServiceName | Out-Null
# Delayed auto-start + recovery actions (no binPath involved, so sc.exe is safe here).
& sc.exe config $ApiServiceName start= delayed-auto | Out-Null
& sc.exe failure $ApiServiceName reset= 86400 actions= restart/5000/restart/5000/restart/60000 | Out-Null

# Service environment: ASPNETCORE_ENVIRONMENT + the ACL-protected DB connection string.
$connString = "Host=127.0.0.1;Port=$PgPort;Database=$DbName;Username=$DbRole;Password=$dbSecret;SSL Mode=Disable;Maximum Pool Size=50;Minimum Pool Size=2;Connection Idle Lifetime=60;Application Name=NodePilot"
$svcRegPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$ApiServiceName"
$envValue = @(
    'ASPNETCORE_ENVIRONMENT=Production',
    'DOTNET_PRINT_TELEMETRY_MESSAGE=false',
    "ConnectionStrings__Postgres=$connString"
)
# Protect the key before publishing any credentials. Also remove explicit grants from a
# previously existing key; disabling inheritance alone does not remove those grants.
$regAcl = Get-Acl -Path $svcRegPath
$regAcl.SetAccessRuleProtection($true, $false)
foreach ($rule in @($regAcl.GetAccessRules($true, $false, [System.Security.Principal.SecurityIdentifier]))) {
    $regAcl.RemoveAccessRuleSpecific($rule)
}
foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
    $id = New-Object System.Security.Principal.SecurityIdentifier($sid)
    $regAcl.AddAccessRule((New-Object System.Security.AccessControl.RegistryAccessRule(
        $id, [System.Security.AccessControl.RegistryRights]::FullControl,
        [System.Security.AccessControl.InheritanceFlags]'ContainerInherit',
        [System.Security.AccessControl.PropagationFlags]::None,
        [System.Security.AccessControl.AccessControlType]::Allow)))
}
Set-Acl -Path $svcRegPath -AclObject $regAcl
New-ItemProperty -Path $svcRegPath -Name 'Environment' -PropertyType MultiString -Value $envValue -Force | Out-Null

# --- 8. installer -> Electron handoff (non-secret) -------------------------------------------
Write-Step 'Writing desktop.json handoff'
$handoff = [ordered]@{
    schemaVersion     = 1
    origin            = "https://localhost:$HttpsPort"
    certificateSha256 = $certSha256
    serviceName       = $ApiServiceName
}
[System.IO.File]::WriteAllText($DesktopJson, ($handoff | ConvertTo-Json -Depth 4), (New-Object System.Text.UTF8Encoding($false)))
Set-RestrictedAcl -path $DesktopJson -extraReadPrincipals @('S-1-5-32-545') -NoCurrentUser

# Lock DataPath (the JWT / data-protection key parent) before the API starts: SYSTEM and
# Administrators only, plus a non-inheriting Users traverse-and-list grant so the Electron shell
# can reach desktop.json and Explorer opens the folder without a prompt. The installing user gets
# no write access, or the backend's key-directory security check fails the boot closed.
Set-RestrictedAcl -path $SecretsDir -NoCurrentUser
# Standard users may traverse and list the data root; only desktop.json receives an explicit read
# ACE above. Users access must not inherit into logs, key material or archives.
Set-RestrictedAcl -path $DataPath -extraReadPrincipals @('S-1-5-32-545') -NoCurrentUser -ExtraReadNoInheritance
foreach ($protectedDir in @($KeyRingDir, $LogsDir, $ArchiveDir)) {
    Protect-RestrictedTree -path $protectedDir
}

# --- 9. start services + health poll ---------------------------------------------------------
Write-Step 'Starting services'
& sc.exe start $DbServiceName | Out-Null
# Windows ends a service that has not connected to the service manager within 30 seconds, and the
# API connects only after it has loaded its binaries, waited for the database and migrated it.
# Reading the binaries once here moves the cold file cache and the antivirus scan of a fresh
# install out of that window; starting only once PostgreSQL accepts connections does the same for
# the database wait.
Write-Step 'Warming up the application files'
foreach ($binary in @(Get-ChildItem -LiteralPath $AppPath -Recurse -File -Include '*.dll', '*.exe')) {
    [void][System.IO.File]::ReadAllBytes($binary.FullName)
}
$pgIsReady = Join-Path $PgBinPath 'pg_isready.exe'
for ($i = 0; $i -lt 60; $i++) {
    & $pgIsReady -h 127.0.0.1 -p $PgPort -q
    if ($LASTEXITCODE -eq 0) { break }
    Start-Sleep -Seconds 1
}

Write-Step 'Waiting for readiness'
$ready = $false
$origin = "https://localhost:$HttpsPort"
# Windows PowerShell 5.1 defaults to legacy TLS and negotiates poorly against Kestrel's HTTPS
# endpoint, so Invoke-WebRequest can fail against a perfectly healthy API. Force TLS 1.2 and fall
# back to curl.exe (ships with Windows 10+) before concluding the API is down.
[System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12
[System.Net.ServicePointManager]::ServerCertificateValidationCallback = { param($s,$certArg,$chain,$errs) $certArg.Thumbprint -eq $certThumbprint }
$curlExe = Join-Path $env:SystemRoot 'System32\curl.exe'
# The first start after an install can still miss the 30-second window on a slow machine: every
# binary is cold and scanned by antivirus, and the empty database gets its whole schema. A second
# start finds the binaries cached and the migrations already committed.
$apiStartAttempts = 0
for ($i = 0; $i -lt 90; $i++) {
    $apiState = (Get-CimInstance -ClassName Win32_Service -Filter "Name='$ApiServiceName'").State
    if ($apiState -eq 'Stopped') {
        if ($apiStartAttempts -ge 5) { break }
        if ($apiStartAttempts -gt 0) {
            Write-Warning "The '$ApiServiceName' service stopped while starting. Starting it again."
        }
        $apiStartAttempts++
        & sc.exe start $ApiServiceName | Out-Null
    }
    try {
        $resp = Invoke-WebRequest -Uri "$origin/healthz/ready" -UseBasicParsing -TimeoutSec 3
        if ($resp.StatusCode -eq 200) { $ready = $true; break }
    } catch { }
    if (Test-Path -LiteralPath $curlExe) {
        $code = (& $curlExe -sk --http1.1 -o NUL -w '%{http_code}' "$origin/healthz/ready" 2>$null)
        if ("$code".Trim() -eq '200') { $ready = $true; break }
    }
    Start-Sleep -Seconds 2
}
[System.Net.ServicePointManager]::ServerCertificateValidationCallback = $null

# --- 10. admin bootstrap handoff (first run only) --------------------------------------------
# NOTE: this runs even when the readiness probe failed. Without the handoff the Electron shell
# cannot show the first-run "create administrator" page, and the normal login form cannot send
# the required X-Setup-Token header.
# The API writes a SYSTEM-owned one-shot setup token under DataPath on first boot. Copy it into
# the interactive user's profile, the one Inno starts the shell as, restricted to that user and
# SYSTEM. No-op on re-install, where the token is absent once users exist.
Write-Step 'Writing admin setup handoff'
# Copies from an earlier installation carry a token the server no longer accepts, or none is due
# at all because an administrator exists. Either way the shell would open a setup page that fails.
Remove-DesktopSetupHandoffs
$tokenPath = Join-Path $DataPath 'admin-setup.token'
if (Test-Path -LiteralPath $tokenPath) {
    # The API (LocalSystem) creates the token with an owner-only ACL, so an elevated Administrator
    # can neither read it nor change its DACL. Take ownership for BUILTIN\Administrators, then
    # grant that group read. The new owner and every remaining ACE stay inside the backend's
    # trusted set (RestrictedFileWriter.BuildTrustedSids) and the ACL stays protected, so the
    # token still passes AdminBootstrap.Validate.
    & takeown.exe /f $tokenPath /a | Out-Null
    & icacls.exe $tokenPath /grant '*S-1-5-32-544:(R)' | Out-Null

    $handoffTarget = Resolve-DesktopHandoffTarget -HandoffUserProfile $HandoffUserProfile -HandoffUserSid $HandoffUserSid
    $handoffBase     = $handoffTarget.LocalAppData
    $handoffOwnerSid = $handoffTarget.Sid
    Write-Host "    Handoff target: $($handoffTarget.Source)"

    $handoffDir = Join-Path $handoffBase 'NodePilot'
    New-Item -ItemType Directory -Force -Path $handoffDir | Out-Null
    $handoffPath = Join-Path $handoffDir 'admin-setup.handoff'
    $tokenValue = [System.IO.File]::ReadAllText($tokenPath)
    # Never leave an empty handoff behind: the shell would show the setup page and then fail on
    # an empty setup token instead of falling back to the normal login.
    if ([string]::IsNullOrWhiteSpace($tokenValue)) {
        throw "Bootstrap token at $tokenPath could not be read (empty). First-run setup cannot be prepared."
    }
    $userSid = $handoffOwnerSid
    if (Test-Path -LiteralPath $handoffPath) { Remove-Item -LiteralPath $handoffPath -Force }
    New-Item -ItemType File -Path $handoffPath | Out-Null
    $hacl = New-Object System.Security.AccessControl.FileSecurity
    $hacl.SetAccessRuleProtection($true, $false)
    $hacl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
        $userSid, [System.Security.AccessControl.FileSystemRights]::FullControl,
        [System.Security.AccessControl.AccessControlType]::Allow)))
    $hacl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
        (New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')),
        [System.Security.AccessControl.FileSystemRights]::FullControl,
        [System.Security.AccessControl.AccessControlType]::Allow)))
    Set-Acl -LiteralPath $handoffPath -AclObject $hacl
    [System.IO.File]::WriteAllText($handoffPath, $tokenValue, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "    First-run handoff written to $handoffPath"
}

if (-not $ready) {
    Write-Warning "API did not report /healthz/ready within the timeout. Check $LogsDir and the '$ApiServiceName' service."
    exit 1
}

Write-Host "NodePilot desktop runtime provisioned. Origin: $origin" -ForegroundColor Green
exit 0
