#requires -Version 5.1
<#
.SYNOPSIS
    Verifies security-critical contracts in the deployment templates.
.DESCRIPTION
    This is a fast, dependency-free repository check. It does not replace
    `haproxy -c` against the fully rendered production configuration.
#>

[CmdletBinding()]
param(
    [string]$HaproxyTemplatePath,
    [string]$AppSettingsTemplatePath,
    [string]$InstallerPath,
    [string]$SsoDocumentationPath,
    [string]$BuildScriptPath,
    [string]$BuildPropsPath,
    [string]$UpdateScriptPath,
    [string]$PreflightScriptPath,
    [string]$UninstallScriptPath,
    [string]$SetupAdapterPath,
    [string]$SetupContractPath,
    [string]$ArtifactSecurityPath,
    [string]$ServerIssPath,
    [string]$RuntimePayloadScriptPath,
    [string]$PostgresProvisionScriptPath,
    [string]$ServerBuildScriptPath,
    [string]$PublishSettingsHygienePath,
    [string]$DesktopBuildScriptPath,
    [string]$DesktopIssPath,
    [string]$DesktopProvisionScriptPath,
    [string[]]$PackageLockPaths,
    [string[]]$ChecksumDocPaths,
    [string]$CiWorkflowPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0

# Windows PowerShell 5.1 evaluates parameter default expressions before $PSScriptRoot is
# populated when a script is launched via -File. Resolve defaults after parameter binding
# so this repository check works in both powershell.exe and pwsh.
$scriptDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrWhiteSpace($HaproxyTemplatePath)) {
    $HaproxyTemplatePath = Join-Path $scriptDirectory 'templates\haproxy.cfg.template'
}
if ([string]::IsNullOrWhiteSpace($AppSettingsTemplatePath)) {
    $AppSettingsTemplatePath = Join-Path $scriptDirectory 'templates\appsettings.Production.json.template'
}
if ([string]::IsNullOrWhiteSpace($InstallerPath)) {
    $InstallerPath = Join-Path $scriptDirectory 'Install-NodePilot.ps1'
}
if ([string]::IsNullOrWhiteSpace($SsoDocumentationPath)) {
    $SsoDocumentationPath = Join-Path $scriptDirectory '..\docs\ldap-windows-sso.md'
}
if ([string]::IsNullOrWhiteSpace($BuildScriptPath)) {
    $BuildScriptPath = Join-Path $scriptDirectory 'Build-Artifact.ps1'
}
if ([string]::IsNullOrWhiteSpace($BuildPropsPath)) {
    $BuildPropsPath = Join-Path $scriptDirectory '..\Directory.Build.props'
}
if ([string]::IsNullOrWhiteSpace($UpdateScriptPath)) {
    $UpdateScriptPath = Join-Path $scriptDirectory 'Update-NodePilot.ps1'
}
if ([string]::IsNullOrWhiteSpace($PreflightScriptPath)) {
    $PreflightScriptPath = Join-Path $scriptDirectory 'Preflight.ps1'
}
if ([string]::IsNullOrWhiteSpace($UninstallScriptPath)) {
    $UninstallScriptPath = Join-Path $scriptDirectory 'Uninstall-NodePilot.ps1'
}
if ([string]::IsNullOrWhiteSpace($SetupAdapterPath)) {
    $SetupAdapterPath = Join-Path $scriptDirectory 'Invoke-NodePilotSetup.ps1'
}
if ([string]::IsNullOrWhiteSpace($SetupContractPath)) {
    $SetupContractPath = Join-Path $scriptDirectory 'SetupContract.ps1'
}
if ([string]::IsNullOrWhiteSpace($ArtifactSecurityPath)) {
    $ArtifactSecurityPath = Join-Path $scriptDirectory 'ArtifactSecurity.ps1'
}
if ([string]::IsNullOrWhiteSpace($ServerIssPath)) {
    $ServerIssPath = Join-Path $scriptDirectory 'server\NodePilotServer.iss'
}
if ([string]::IsNullOrWhiteSpace($RuntimePayloadScriptPath)) {
    $RuntimePayloadScriptPath = Join-Path $scriptDirectory 'Get-DotnetRuntimePayload.ps1'
}
if ([string]::IsNullOrWhiteSpace($PostgresProvisionScriptPath)) {
    $PostgresProvisionScriptPath = Join-Path $scriptDirectory 'Provision-NodePilotPostgres.ps1'
}
if ([string]::IsNullOrWhiteSpace($ServerBuildScriptPath)) {
    $ServerBuildScriptPath = Join-Path $scriptDirectory 'server\Build-ServerInstaller.ps1'
}
if ([string]::IsNullOrWhiteSpace($PublishSettingsHygienePath)) {
    $PublishSettingsHygienePath = Join-Path $scriptDirectory 'Assert-PublishSettingsHygiene.ps1'
}
if ([string]::IsNullOrWhiteSpace($DesktopBuildScriptPath)) {
    $DesktopBuildScriptPath = Join-Path $scriptDirectory 'desktop\Build-DesktopInstaller.ps1'
}
if ([string]::IsNullOrWhiteSpace($DesktopIssPath)) {
    $DesktopIssPath = Join-Path $scriptDirectory 'desktop\NodePilot.iss'
}
if ([string]::IsNullOrWhiteSpace($DesktopProvisionScriptPath)) {
    $DesktopProvisionScriptPath = Join-Path $scriptDirectory 'desktop\Provision-LocalDb.ps1'
}
if ($null -eq $PackageLockPaths -or $PackageLockPaths.Count -eq 0) {
    $PackageLockPaths = @(
        (Join-Path $scriptDirectory '..\src\nodepilot-ui\package-lock.json')
        (Join-Path $scriptDirectory '..\src\nodepilot-desktop\package-lock.json')
        (Join-Path $scriptDirectory '..\src\nodepilot-docs-ui\package-lock.json')
    )
}
if ([string]::IsNullOrWhiteSpace($CiWorkflowPath)) {
    $CiWorkflowPath = Join-Path $scriptDirectory '..\.github\workflows\ci.yml'
}
if ($null -eq $ChecksumDocPaths -or $ChecksumDocPaths.Count -eq 0) {
    $ChecksumDocPaths = @(
        (Join-Path $scriptDirectory '..\README.md')
        (Join-Path $scriptDirectory '..\docs\deployment-guide.md')
        (Join-Path $scriptDirectory 'README.md')
        (Join-Path $scriptDirectory 'desktop\README.md')
        # The doc site is bilingual, so the checksum wording is asserted in both translations.
        (Join-Path $scriptDirectory '..\src\nodepilot-docs-ui\content\en\deployment\production.md')
        (Join-Path $scriptDirectory '..\src\nodepilot-docs-ui\content\en\deployment\desktop.md')
        (Join-Path $scriptDirectory '..\src\nodepilot-docs-ui\content\en\getting-started\installation.md')
        (Join-Path $scriptDirectory '..\src\nodepilot-docs-ui\content\de\deployment\production.md')
        (Join-Path $scriptDirectory '..\src\nodepilot-docs-ui\content\de\deployment\desktop.md')
        (Join-Path $scriptDirectory '..\src\nodepilot-docs-ui\content\de\getting-started\installation.md')
    )
}

function Assert-TextMatches {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Text,
        [Parameter(Mandatory)][string]$Pattern
    )

    if (-not [regex]::IsMatch($Text, $Pattern, [Text.RegularExpressions.RegexOptions]::IgnoreCase)) {
        throw "Deployment template check failed: $Name"
    }
}

function Assert-TextDoesNotMatch {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Text,
        [Parameter(Mandatory)][string]$Pattern
    )

    if ([regex]::IsMatch($Text, $Pattern, [Text.RegularExpressions.RegexOptions]::IgnoreCase)) {
        throw "Deployment template check failed: $Name"
    }
}

function Remove-CommentLines {
    <#
      Strips whole-line comments before a contract looks at the source.

      This is not a nicety. Four separate checks in this file have been written against text that
      also appears in the comment explaining the rule - the build-script signing order, the update
      success path, the uninstall ordering, and the adapter's HttpsPort rule - and every one of
      them passed or failed for the wrong reason until the comments were removed. A contract that
      matches its own explanation measures nothing.
    #>
    param([Parameter(Mandatory)][string]$Text, [string]$CommentPrefix = '#')
    # Block comments first - the comment-based help at the top of these scripts states the rules
    # in prose, using the very identifiers the contracts search for.
    $withoutBlocks = [regex]::Replace($Text, '(?s)<#.*?#>', '')
    return (($withoutBlocks -split "`r?`n" | Where-Object {
        $_.TrimStart() -notlike "$CommentPrefix*"
    }) -join "`n")
}

foreach ($path in @($HaproxyTemplatePath, $AppSettingsTemplatePath, $InstallerPath, $SsoDocumentationPath, $BuildScriptPath, $BuildPropsPath, $UpdateScriptPath, $PreflightScriptPath, $UninstallScriptPath, $SetupAdapterPath, $SetupContractPath, $ArtifactSecurityPath, $ServerIssPath, $RuntimePayloadScriptPath, $PublishSettingsHygienePath, $DesktopBuildScriptPath, $DesktopIssPath, $DesktopProvisionScriptPath)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Deployment template check failed: missing file '$path'."
    }
}

# The final-stage guard is shared by the server zip and desktop installer builds. Exercise it on
# synthetic stages so the contract proves filenames recursively, not only today's script text.
. $PublishSettingsHygienePath
$publishSettingsTestRoot = Join-Path ([IO.Path]::GetTempPath()) ("nodepilot-publish-settings-test-" + [Guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $publishSettingsTestRoot | Out-Null
    [IO.File]::WriteAllText(
        (Join-Path $publishSettingsTestRoot 'appsettings.json'),
        '{}',
        (New-Object Text.UTF8Encoding($false)))

    Assert-NodePilotPublishSettingsHygiene -RootPath $publishSettingsTestRoot

    foreach ($forbiddenName in @('appsettings.Development.json', 'appsettings.runtime.json')) {
        $nested = Join-Path $publishSettingsTestRoot 'nested'
        New-Item -ItemType Directory -Path $nested -Force | Out-Null
        $forbiddenPath = Join-Path $nested $forbiddenName
        [IO.File]::WriteAllText($forbiddenPath, '{}', (New-Object Text.UTF8Encoding($false)))
        $rejected = $false
        try {
            Assert-NodePilotPublishSettingsHygiene -RootPath $publishSettingsTestRoot
        } catch {
            $rejected = $_.Exception.Message -match [regex]::Escape($forbiddenName)
        }
        if (-not $rejected) {
            throw "Deployment template check failed: final-stage guard accepted $forbiddenName."
        }
        Remove-Item -LiteralPath $forbiddenPath -Force
    }

    Remove-Item -LiteralPath (Join-Path $publishSettingsTestRoot 'appsettings.json') -Force
    $missingBaseRejected = $false
    try {
        Assert-NodePilotPublishSettingsHygiene -RootPath $publishSettingsTestRoot
    } catch {
        $missingBaseRejected = $_.Exception.Message -match 'appsettings\.json'
    }
    if (-not $missingBaseRejected) {
        throw 'Deployment template check failed: final-stage guard accepted a stage without appsettings.json.'
    }
} finally {
    if (Test-Path -LiteralPath $publishSettingsTestRoot) {
        Remove-Item -LiteralPath $publishSettingsTestRoot -Recurse -Force
    }
}

$haproxy = Get-Content -LiteralPath $HaproxyTemplatePath -Raw
$requiredHaproxyContracts = [ordered]@{
    'HTTP/1.1 keep-alive is enabled' = '(?m)^\s*option\s+http-keep-alive\s*$'
    'backend connections are private per frontend session' = '(?m)^\s*http-reuse\s+never\s*$'
    'frontend ALPN is pinned to HTTP/1.1' = '(?m)^\s*bind\s+.*\balpn\s+http/1\.1\s*$'
    'backend ALPN is pinned to HTTP/1.1' = '(?m)^\s*default-server\s+.*\balpn\s+http/1\.1\s*$'
    'backend certificate verification is mandatory' = '(?m)^\s*default-server\s+.*\bverify\s+required\b.*\bca-file\s+\{\{BACKEND_CA_FILE\}\}'
    'node A has explicit SNI and hostname verification' = '(?m)^\s*server\s+node-a\s+.*\bsni\s+str\(\{\{BACKEND_TLS_SERVER_NAME\}\}\).*\bcheck-sni\s+\{\{BACKEND_TLS_SERVER_NAME\}\}.*\bverifyhost\s+\{\{BACKEND_TLS_SERVER_NAME\}\}'
    'node B has explicit SNI and hostname verification' = '(?m)^\s*server\s+node-b\s+.*\bsni\s+str\(\{\{BACKEND_TLS_SERVER_NAME\}\}\).*\bcheck-sni\s+\{\{BACKEND_TLS_SERVER_NAME\}\}.*\bverifyhost\s+\{\{BACKEND_TLS_SERVER_NAME\}\}'
    'client Forwarded header is removed' = '(?m)^\s*http-request\s+del-header\s+Forwarded\s*$'
    'client X-Forwarded-For is removed' = '(?m)^\s*http-request\s+del-header\s+X-Forwarded-For\s*$'
    'client X-Forwarded-Proto is removed' = '(?m)^\s*http-request\s+del-header\s+X-Forwarded-Proto\s*$'
    'HAProxy generates X-Forwarded-For' = '(?m)^\s*option\s+forwardfor\s+header\s+X-Forwarded-For\s*$'
    'HAProxy sets the trusted scheme' = '(?m)^\s*http-request\s+set-header\s+X-Forwarded-Proto\s+https\s*$'
}

foreach ($contract in $requiredHaproxyContracts.GetEnumerator()) {
    Assert-TextMatches -Name $contract.Key -Text $haproxy -Pattern $contract.Value
}

Assert-TextDoesNotMatch -Name 'http-server-close must not break the Negotiate handshake' `
    -Text $haproxy -Pattern '(?m)^\s*option\s+http-server-close\b'
Assert-TextDoesNotMatch -Name 'backend TLS verification must never be disabled' `
    -Text $haproxy -Pattern '\bverify\s+none\b'

$appSettingsTemplate = Get-Content -LiteralPath $AppSettingsTemplatePath -Raw
Assert-TextMatches -Name 'appsettings exposes the trusted-proxy placeholder' `
    -Text $appSettingsTemplate -Pattern '"KnownProxies"\s*:\s*\{\{KNOWN_PROXIES_JSON\}\}'

function Render-AppSettingsTemplate {
    param([Parameter(Mandatory)][string]$KnownProxiesJson)

    $rendered = $appSettingsTemplate
    $replacements = [ordered]@{
        '{{DB_PROVIDER}}' = 'sqlserver'
        '{{SQLSERVER_CONNECTION_STRING}}' = 'Server=db;Database=NodePilot'
        '{{POSTGRES_CONNECTION_STRING}}' = ''
        '{{JWT_ISSUER}}' = 'nodepilot:test'
        '{{JWT_AUDIENCE}}' = 'nodepilot:test'
        '{{CERT_THUMBPRINT}}' = '0000000000000000000000000000000000000000'
        '{{HTTPS_PORT}}' = '443'
        '{{HTTP_PORT}}' = '80'
        '{{BIND_HTTP_JSON}}' = 'true'
        '{{DATA_PATH_ESCAPED}}' = 'C:\\ProgramData\\NodePilot'
        '{{EXTERNAL_TRIGGER_API_KEY}}' = 'test-key'
        '{{BOOTSTRAP_ADMIN_USERNAME}}' = ''
        '{{SEED_BACKUP_PATH}}' = ''
        '{{ALLOWED_HOSTS}}' = 'nodepilot.example.test'
        '{{KNOWN_PROXIES_JSON}}' = $KnownProxiesJson
    }

    foreach ($replacement in $replacements.GetEnumerator()) {
        $rendered = $rendered.Replace($replacement.Key, $replacement.Value)
    }

    Assert-TextDoesNotMatch -Name 'rendered appsettings has no unresolved placeholders' `
        -Text $rendered -Pattern '\{\{[^}]+\}\}'
    return $rendered | ConvertFrom-Json
}

$emptySettings = Render-AppSettingsTemplate -KnownProxiesJson '[]'
if (@($emptySettings.ForwardedHeaders.KnownProxies).Count -ne 0) {
    throw 'Deployment template check failed: an empty trusted-proxy list did not render as an empty JSON array.'
}
if (-not [string]::IsNullOrEmpty([string]$emptySettings.ConnectionStrings.Postgres)) {
    throw 'Deployment template check failed: the Postgres secret must not be rendered into production JSON.'
}

$databaseOutageDefaults = [ordered]@{
    'Database.ConnectTimeoutSeconds' = $emptySettings.Database.ConnectTimeoutSeconds
    'Database.AuthReadTimeoutSeconds' = $emptySettings.Database.AuthReadTimeoutSeconds
    'Database.ReadinessProbeTimeoutSeconds' = $emptySettings.Database.ReadinessProbeTimeoutSeconds
    'Database.Probe.ConnectTimeoutSeconds' = $emptySettings.Database.Probe.ConnectTimeoutSeconds
    'Database.Probe.CommandTimeoutSeconds' = $emptySettings.Database.Probe.CommandTimeoutSeconds
    'Database.Probe.CleanupTimeoutSeconds' = $emptySettings.Database.Probe.CleanupTimeoutSeconds
    'Database.Probe.IdleIntervalSeconds' = $emptySettings.Database.Probe.IdleIntervalSeconds
    'Database.Probe.OutageIntervalSeconds' = $emptySettings.Database.Probe.OutageIntervalSeconds
    'Database.Probe.SuccessesToRecover' = $emptySettings.Database.Probe.SuccessesToRecover
    'Database.Probe.FailureThreshold' = $emptySettings.Database.Probe.FailureThreshold
}
foreach ($databaseOutageDefault in $databaseOutageDefaults.GetEnumerator()) {
    if ([int]$databaseOutageDefault.Value -le 0) {
        throw "Deployment template check failed: $($databaseOutageDefault.Key) must be present and positive."
    }
}

$proxySettings = Render-AppSettingsTemplate -KnownProxiesJson '["10.0.1.5","2001:db8::5"]'
$renderedProxies = @($proxySettings.ForwardedHeaders.KnownProxies)
if ($renderedProxies.Count -ne 2 -or
    $renderedProxies[0] -ne '10.0.1.5' -or
    $renderedProxies[1] -ne '2001:db8::5') {
    throw 'Deployment template check failed: trusted IPv4/IPv6 proxy addresses did not round-trip through JSON.'
}

$installer = Get-Content -LiteralPath $InstallerPath -Raw
# DbConnectionStringBuilder's indexer rejects a PSObject, and cmdlet output (Join-Path) is one.
# An uncast path failed every PostgreSQL installation while rendering appsettings.
Assert-TextMatches -Name 'the Postgres root certificate path is cast before it enters the builder' `
    -Text $installer -Pattern "\`$postgresBuilder\['Root Certificate'\]\s*=\s*\[string\]"
# The installer's own pre-flight is the only one an unattended run gets. Without the root
# certificate it cannot check the Postgres server certificate's revocation status.
Assert-TextMatches -Name 'the installer pre-flight receives the Postgres root certificate' `
    -Text $installer -Pattern "(?s)Invoke-NodePilotPreflight\s*``[\s\S]{0,900}-PostgresRootCertificate \`$PostgresRootCertificate"
Assert-TextMatches -Name 'installer accepts trusted proxy IPs' `
    -Text $installer -Pattern '\[string\[\]\]\$KnownProxyIps\s*=\s*@\(\)'
Assert-TextMatches -Name 'installer renders the trusted-proxy placeholder' `
    -Text $installer -Pattern "Replace\('\{\{KNOWN_PROXIES_JSON\}\}'"
Assert-TextMatches -Name 'installer validates trusted proxy addresses' `
    -Text $installer -Pattern 'IPAddress\]::TryParse\(\$proxyIp'
# Emptying the install directory kills the GUI setup's uninstaller, which lives in it. Sparing that
# file is not an option - Assert-NodePilotExtractedFiles requires the directory to hold exactly the
# signed artifact - so the Add/Remove Programs entry it leaves behind is removed instead, or Windows
# keeps an entry it can neither run nor clear.
Assert-TextMatches -Name 'a ZIP install clears the uninstall entry it just invalidated' `
    -Text $installer `
    -Pattern '(?s)CurrentVersion\\Uninstall[\s\S]{0,1400}Remove-Item -LiteralPath \$entry\.PSPath'
# Both halves matter: an entry pointing somewhere else, or one whose uninstaller still exists, is
# somebody else's. Without either test this silently becomes "delete every uninstall entry".
Assert-TextMatches -Name 'and only one whose uninstaller lived in the emptied directory' `
    -Text $installer -Pattern '\$uninstallTarget\.StartsWith\(\$deadEntryPrefix'
Assert-TextMatches -Name 'and only one whose uninstaller is really gone' `
    -Text $installer -Pattern '(?s)if \(Test-Path -LiteralPath \$uninstallTarget\) \{ continue \}'

Assert-TextMatches -Name 'installer keeps the Postgres secret in the service-scoped environment' `
    -Text $installer -Pattern 'ConnectionStrings__Postgres=\$postgresServiceConnStr'
Assert-TextMatches -Name 'installer protects the service registry key before writing the Postgres secret' `
    -Text $installer -Pattern '(?s)Set-ServiceRegistryAclForSecrets\s+-Path\s+\$envRegPath.*ConnectionStrings__Postgres=\$postgresServiceConnStr'

# --- release build contracts ------------------------------------------------------------------
# The release drop must stay reproducible from one script and one version number. These guard the
# three properties that silently rot: the version source, the SPA being built twice, and the
# desktop step being allowed to abort a server build.
$buildScript = Get-Content -LiteralPath $BuildScriptPath -Raw
$desktopBuildScript = Get-Content -LiteralPath $DesktopBuildScriptPath -Raw
$requiredBuildContracts = [ordered]@{
    'build script accepts the desktop-installer switch' = '\[switch\]\$IncludeDesktopInstaller'
    'build script accepts the Postgres binaries path' = '\[string\]\$PgBinariesPath'
    'build script accepts an Inno Setup override' = '\[string\]\$IsccPath'
    'version defaults to Directory.Build.props instead of a timestamp' = "Directory\.Build\.props"
    'version is parsed from the <Version> element' = "'<Version>"
    'the desktop build inherits the same version' = '(?s)\$desktopArgs\s*=\s*@\{[^}]*Version\s*=\s*\$Version'
    'the SPA is not rebuilt for the desktop payload' = '(?s)\$desktopArgs\s*=\s*@\{[^}]*SkipSpaBuild\s*=\s*\$true'
    'the produced installer is copied next to the server zip' = 'NodePilot-Desktop-Setup-\$Version\.exe'
    # The exact name, not the substring: the download guides name this file for the operator, and
    # while the check only looked for "SHA256SUMS" they were free to say "SHA256SUMS.txt" - a file
    # that has never existed on any release. Pinning the emitted name here is what makes the
    # documentation check below meaningful.
    'a checksum file is written under the versioned name' = '"NodePilot-\$Version\.SHA256SUMS\.txt"'
    'checksums are SHA256' = "Get-FileHash[^`r`n]*-Algorithm SHA256"
    'missing desktop prerequisites warn instead of failing' = '(?s)\$desktopSkipReasons\.Count -eq 0.*?else\s*\{\s*Write-Warning'
    'the installers can be Authenticode-signed by the build' = '\[string\]\$InstallerSigningCertificateThumbprint'
    'signing is verified rather than trusted to signtool exit code' = 'Get-AuthenticodeSignature'
    'build script accepts the server-setup switch' = '\[switch\]\$IncludeServerInstaller'
    'the produced server setup is copied next to the server zip' = 'NodePilot-Server-Setup-\$Version\.exe'
    'the switcher is published self-contained' = '(?s)dotnet publish \$SwitcherCsproj.*?--self-contained true'
    'the switcher is published as a single file' = '(?s)dotnet publish \$SwitcherCsproj.*?PublishSingleFile=true'
    'the standalone switcher is covered by release checksums' = '(?s)\$artifacts\s*=\s*@\([^\r\n]*\$standaloneSwitcher'
    # The switcher reads switcher.json from next to itself. Shipping the bare exe left a
    # machine without a NodePilot installation with no template to take, which is the whole point
    # of the standalone drop.
    'the standalone switcher ships as a zip' = '\$standaloneSwitcher\s*=\s*Join-Path \$OutDir "NodePilot-Switcher-\$Version-win-x64\.zip"'
    'the standalone switcher zip carries the configuration template' = '(?s)Compress-Archive -Path \$switcherExe,\s*\$switcherTemplate -DestinationPath \$standaloneSwitcher'
    # One signing loop covering every installer, not a hand-maintained block per target: a second
    # copy is how the two drift apart, and the ordering check below only pins one place.
    'signing iterates over every installer this run produced' = '(?s)foreach \(\$target in \$installersToSign\)'
}

# Signing rewrites the .exe, so it must happen BEFORE the checksums are computed. Getting this
# backwards produces a SHA256SUMS that declares the shipped installer corrupt - and it is exactly
# the order the script had while signing was still a manual follow-up step.
# Anchored on code, not on prose: the phrase "Authenticode-sign" also appears in the .PARAMETER
# help at the top of the script, and matching that would make this check pass no matter where the
# signing step actually sits.
$signIndex = $buildScript.IndexOf('$signTool.FullName sign')
$checksumIndex = $buildScript.IndexOf('$checksumLines')
if ($signIndex -lt 0 -or $checksumIndex -lt 0) {
    throw 'Deployment template check failed: could not locate the signing and checksum steps in the build script.'
}
if ($signIndex -gt $checksumIndex) {
    throw 'Deployment template check failed: the installer is signed after the checksums are written, which invalidates them.'
}

foreach ($contract in $requiredBuildContracts.GetEnumerator()) {
    Assert-TextMatches -Name $contract.Key -Text $buildScript -Pattern $contract.Value
}

Assert-TextMatches -Name 'development settings are excluded from the production source snapshot' `
    -Text (Remove-CommentLines -Text $buildScript) `
    -Pattern "git[\s\S]+archive[\s\S]+HEAD\s+--\s+\.[\s\S]+\(exclude\)src/NodePilot\.Api/appsettings\.Development\.json"
Assert-TextMatches -Name 'server build imports the final-stage settings guard' `
    -Text (Remove-CommentLines -Text $buildScript) `
    -Pattern '\.\s+\$PublishSettingsHygieneScript'
Assert-TextMatches -Name 'server build validates the complete stage' `
    -Text (Remove-CommentLines -Text $buildScript) `
    -Pattern 'Assert-NodePilotPublishSettingsHygiene\s+-RootPath\s+\$StageDir'
Assert-TextMatches -Name 'desktop build imports the final-stage settings guard' `
    -Text (Remove-CommentLines -Text $desktopBuildScript) `
    -Pattern '\.\s+\$PublishSettingsHygieneScript'
Assert-TextMatches -Name 'desktop build validates the complete stage and required app config' `
    -Text (Remove-CommentLines -Text $desktopBuildScript) `
    -Pattern "Assert-NodePilotPublishSettingsHygiene\s+-RootPath\s+\`$Stage\s+-RequiredBaseSettingsPath\s+'app\\appsettings\.json'"

$serverSettingsGateIndex = $buildScript.IndexOf('Assert-NodePilotPublishSettingsHygiene -RootPath $StageDir')
$serverManifestIndex = $buildScript.IndexOf('New-NodePilotExtractedFileManifest -RootPath $StageDir')
if ($serverSettingsGateIndex -lt 0 -or $serverManifestIndex -lt 0 -or $serverSettingsGateIndex -gt $serverManifestIndex) {
    throw 'Deployment template check failed: server settings guard must run after staging and before the extracted-file manifest is generated.'
}
$desktopSettingsGateIndex = $desktopBuildScript.IndexOf('Assert-NodePilotPublishSettingsHygiene -RootPath $Stage')
$desktopCompileIndex = $desktopBuildScript.IndexOf("Write-Step 'Compiling installer (Inno Setup)'")
if ($desktopSettingsGateIndex -lt 0 -or $desktopCompileIndex -lt 0 -or $desktopSettingsGateIndex -gt $desktopCompileIndex) {
    throw 'Deployment template check failed: desktop settings guard must run after staging and before the installer is compiled.'
}

# Every guide that tells an operator to fetch and verify a release must name the file the build
# actually emits. The download instructions said "SHA256SUMS.txt" while the build has always
# written "NodePilot-<version>.SHA256SUMS.txt", so anyone following them looked for an asset that
# does not exist on any release - and the checksum step is exactly where a reader is least willing
# to improvise. A bare occurrence is one not preceded by the version dot.
foreach ($docPath in $ChecksumDocPaths) {
    if (-not (Test-Path -LiteralPath $docPath)) {
        throw "Deployment template check failed: checksum documentation not found at $docPath"
    }

    Assert-TextDoesNotMatch -Name ("{0} must name the versioned checksum file" -f (Split-Path -Leaf $docPath)) `
        -Text (Get-Content -LiteralPath $docPath -Raw) -Pattern '(?<!\.)SHA256SUMS\.txt'
}

# A missing Inno Setup or Postgres distribution must never abort the server artifact, so the
# pre-flight block that decides this may not contain a throw.
$desktopPreflight = [regex]::Match($buildScript, '(?s)if \(\$IncludeDesktopInstaller\) \{.*?\r?\n\}')
if (-not $desktopPreflight.Success) {
    throw 'Deployment template check failed: could not locate the desktop pre-flight block in the build script.'
}
Assert-TextDoesNotMatch -Name 'desktop pre-flight must not throw on missing prerequisites' `
    -Text $desktopPreflight.Value -Pattern '\bthrow\b'

$serverPreflight = [regex]::Match($buildScript, '(?s)if \(\$IncludeServerInstaller\) \{.*?\r?\n\}')
if (-not $serverPreflight.Success) {
    throw 'Deployment template check failed: could not locate the server-setup pre-flight block in the build script.'
}
Assert-TextDoesNotMatch -Name 'server-setup pre-flight must not throw on missing prerequisites' `
    -Text $serverPreflight.Value -Pattern '\bthrow\b'

# --- lockfile integrity ------------------------------------------------------------------------
# Cutting a release bumps the version in three package.json/package-lock.json pairs. Doing that as
# a blanket text replace of '"version": "<old>"' also rewrites every TRANSITIVE dependency pin that
# happens to sit at the same version, leaving an entry whose "version" no longer matches the
# tarball its "resolved" points at. That shipped on 1.1.2 (abbrev, object-keys, picocolors, cookie)
# and is invisible in review because only the version line changes. `npm ci` reconstructs the tree
# from the lockfile and cross-checks the tarball's own version, so the damage surfaces at install
# time on someone else's machine. Bump only the top-level version; this check enforces the result.
foreach ($lockPath in $PackageLockPaths) {
    if (-not (Test-Path -LiteralPath $lockPath)) {
        throw "Deployment template check failed: package lock not found at $lockPath"
    }

    # npm keys the root project as "" inside "packages". Windows PowerShell 5.1 cannot build a
    # PSCustomObject with an empty property name and fails the whole parse, so rename that one key
    # first. The root entry carries no "resolved" and is skipped below either way.
    $lockJson = (Get-Content -LiteralPath $lockPath -Raw) -replace '(?m)^(\s*)"":\s*\{', '$1"(root)": {'
    $lock = $lockJson | ConvertFrom-Json
    if (-not $lock.PSObject.Properties['packages']) {
        throw "Deployment template check failed: $lockPath has no 'packages' section (lockfileVersion too old?)."
    }

    foreach ($package in $lock.packages.PSObject.Properties) {
        $entry = $package.Value
        if (-not $entry.PSObject.Properties['resolved'] -or -not $entry.PSObject.Properties['version']) { continue }

        $resolved = [string]$entry.resolved
        # Git and file dependencies carry no version in the URL and are out of scope here.
        if (-not $resolved.EndsWith('.tgz')) { continue }

        if (-not $resolved.EndsWith(('-{0}.tgz' -f $entry.version))) {
            $lockName = Split-Path -Leaf (Split-Path -Parent $lockPath)
            throw ("Deployment template check failed: {0} pins '{1}' at version {2} but resolves {3}. " +
                'The version was rewritten without its tarball - bump only the top-level version.') -f
                $lockName, $package.Name, $entry.version, $resolved
        }
    }
}

# CI runs `npm ci` with third-party install scripts. The workflow token is read-only by default,
# and no checkout leaves it in .git/config where such a script could read it.
if (-not (Test-Path -LiteralPath $CiWorkflowPath -PathType Leaf)) {
    throw "Deployment template check failed: CI workflow not found at $CiWorkflowPath"
}
$ciWorkflow = Get-Content -LiteralPath $CiWorkflowPath -Raw
Assert-TextMatches -Name 'ci.yml grants a read-only token workflow-wide' `
    -Text $ciWorkflow -Pattern '(?m)^permissions:[ \t]*\r?\n[ \t]+contents:[ \t]*read[ \t]*\r?\n(?![ \t]+\S)'
$ciLines = @($ciWorkflow -split "`r?`n")
$ciCheckoutSteps = 0
for ($i = 0; $i -lt $ciLines.Count; $i++) {
    $stepMatch = [regex]::Match($ciLines[$i], '^(\s*)-\s+uses:\s+actions/checkout@')
    if (-not $stepMatch.Success) { continue }
    $ciCheckoutSteps++
    $stepIndent = $stepMatch.Groups[1].Value.Length
    $tokenPersisted = $true
    for ($j = $i + 1; $j -lt $ciLines.Count; $j++) {
        if ($ciLines[$j].Trim() -eq '') { continue }
        if (($ciLines[$j].Length - $ciLines[$j].TrimStart().Length) -le $stepIndent) { break }
        if ($ciLines[$j] -match '^\s*persist-credentials:\s*false\s*$') { $tokenPersisted = $false }
    }
    if ($tokenPersisted) {
        throw "Deployment template check failed: ci.yml line $($i + 1) checks out without persist-credentials: false."
    }
}
# Every checkout has to be written as `- uses:`, or the loop above would not see it.
if ($ciCheckoutSteps -eq 0 -or $ciCheckoutSteps -ne ([regex]::Matches($ciWorkflow, 'actions/checkout@')).Count) {
    throw 'Deployment template check failed: ci.yml has a checkout step the persist-credentials check cannot see.'
}
Write-Host "  OK  ci.yml uses a read-only token and none of its $ciCheckoutSteps checkouts persists it" -ForegroundColor DarkGray

# The setup embeds the signed zip and verifies it at install time, so an unsigned development
# artifact would produce an installer that refuses its own payload. Skip, do not attempt.
Assert-TextMatches -Name 'the server setup is not built from an unsigned artifact' `
    -Text $serverPreflight.Value -Pattern '\$AllowUnsignedDevelopmentArtifact'

# Both installers must be in $artifacts before the checksums are computed, or SHA256SUMS ships
# describing a drop it does not cover.
$serverArtifactIndex = $buildScript.IndexOf('$artifacts += $serverInstaller')
if ($serverArtifactIndex -lt 0) {
    throw 'Deployment template check failed: the server setup is never added to the checksum list.'
}
if ($serverArtifactIndex -gt $checksumIndex) {
    throw 'Deployment template check failed: the server setup is added to the checksum list after the checksums are written.'
}

# The version regex in the build script must actually match the props file it reads. A renamed or
# conditioned <Version> element would otherwise only surface when someone cuts a release.
$buildProps = Get-Content -LiteralPath $BuildPropsPath -Raw
$versionMatch = [regex]::Match($buildProps, '<Version>\s*([^<\s]+)\s*</Version>')
if (-not $versionMatch.Success) {
    throw "Deployment template check failed: no <Version> element in '$BuildPropsPath' - Build-Artifact.ps1 could not derive a default version."
}
if ($versionMatch.Groups[1].Value -notmatch '^\d+\.\d+\.\d+') {
    throw "Deployment template check failed: <Version> '$($versionMatch.Groups[1].Value)' is not a three-part product version."
}

# --- update contract -----------------------------------------------------------------------
# A successful update must leave the service running. Failure restores the prior state.
$updateScript = Get-Content -LiteralPath $UpdateScriptPath -Raw

$successStart = $updateScript.IndexOf("Write-Ok '/healthz/ready returned 200 OK'")
$catchStart = $updateScript.IndexOf("`n    catch {", $(if ($successStart -ge 0) { $successStart } else { 0 }))
if ($successStart -lt 0 -or $catchStart -lt 0) {
    throw 'Deployment template check failed: could not delimit the success path in Update-NodePilot.ps1.'
}
$successPath = $updateScript.Substring($successStart, $catchStart - $successStart)

# Comments are stripped first. The block carries an explanation that names Stop-ServiceAndVerify,
# and matching prose would fail the check no matter what the code does - the same way an earlier
# version of the build-script ordering check passed no matter where the signing step sat.
$successCode = ($successPath -split "`n" | Where-Object { $_.TrimStart() -notmatch '^#' }) -join "`n"

Assert-TextDoesNotMatch -Name 'a successful update must not stop the service again' `
    -Text $successCode -Pattern 'Stop-ServiceAndVerify'

# Script-driven updates must refresh the version marker consumed by the setup wizard.
Assert-TextMatches -Name 'a successful update refreshes the installation marker' `
    -Text $successCode `
    -Pattern "(?s)SOFTWARE\\NodePilot\\Server[\s\S]{0,700}New-ItemProperty[^\r\n]*-Name 'Version'"
# The marker is one machine-wide key, so on a host with a second instance it may well describe a
# different installation. Stamping this update's version onto that one is worse than leaving it
# stale.
Assert-TextMatches -Name 'and only when the marker describes this installation' `
    -Text $successCode -Pattern '\$markerInstallPath\.TrimEnd\([^)]*\) -eq \$InstallPath\.TrimEnd\('

# The rollback path is the one place the prior state still governs.
$rollbackPath = $updateScript.Substring($catchStart)
Assert-TextMatches -Name 'a failed update still restores the pre-update state' `
    -Text $rollbackPath -Pattern '(?s)\$serviceWasRunning\s+-and.*?Start-Service'

# Comment-stripped, because the explanation of the rule below necessarily names the things the
# rule forbids. Anchored on the whole script rather than on $successCode: the start-type fix runs
# before the health probe, and $successCode covers only what happens after it returned 200.
$updateCode = Remove-CommentLines -Text $updateScript
# Without this the delayed-auto fix reaches fresh installations only, and every upgraded host
# keeps idling roughly two minutes past each boot waiting for something the new binaries now do
# themselves. An upgrade that leaves the old start type behind looks exactly like no fix at all.
Assert-TextMatches -Name 'an update normalises the service start type' `
    -Text $updateCode -Pattern 'sc\.exe\s+config\s+\$ServiceName\s+start=\s+auto\b'
# The update's contract is binaries only. Identity, dependencies and recovery actions belong to
# the installer; reconfiguring them from here would change a service the operator asked us only
# to update, and would do it without ever saying so.
Assert-TextDoesNotMatch -Name 'an update must not reconfigure identity, dependencies or recovery' `
    -Text $updateCode -Pattern 'sc\.exe\s+(failure|managedaccount)|sc\.exe\s+config[^\r\n]*\b(obj|depend)='

# The wizard shows its readiness page on the install path only, so an update is the one route onto
# a host where nothing has established that the new binaries can run there. The artifact is
# framework-dependent: built against a newer runtime than the host carries, it dies at the apphost
# with no managed exception and nothing in the event log.
Assert-TextMatches -Name 'an update dot-sources the shared pre-flight helper' `
    -Text $updateScript -Pattern "Join-Path\s+\`$PSScriptRoot\s+'Preflight\.ps1'"
Assert-TextMatches -Name 'an update matches the runtime against the artifact in hand' `
    -Text $updateCode -Pattern 'Test-NodePilotArtifactRuntime'

# Index comparison rather than a proximity regex: what makes this check worth having is the
# ORDER. A gate that runs after the service is stopped or the binaries are backed up still fails
# the update, but it fails it having already taken the installation apart.
$runtimeGateIndex = $updateCode.IndexOf('Test-NodePilotArtifactRuntime')
$backupIndex = $updateCode.IndexOf('Backing up current install')
# The invocation, not the name: Stop-ServiceAndVerify is declared near the top of the script, so
# a bare name match would compare the gate against a function definition and always fail.
$stopIndex = $updateCode.IndexOf('Stop-ServiceAndVerify -Name $ServiceName')
if ($runtimeGateIndex -lt 0 -or $backupIndex -lt 0 -or $stopIndex -lt 0) {
    throw 'Deployment template check failed: could not locate the runtime gate, the backup or the service stop in Update-NodePilot.ps1.'
}
if ($runtimeGateIndex -gt $backupIndex -or $runtimeGateIndex -gt $stopIndex) {
    throw 'Deployment template check failed: the update checks the runtime after it has already begun changing the installation.'
}

# On the failing path the rollback wipes the new binaries, so a diagnostic that runs after it has
# nothing left to read. The operator would be back to the SCM's own message, which names no cause.
Assert-TextMatches -Name 'a failed update start is diagnosed' `
    -Text $updateCode -Pattern 'Show-NodePilotServiceStartDiagnostics'
$diagnosticsIndex = $updateScript.IndexOf('Show-NodePilotServiceStartDiagnostics')
if ($diagnosticsIndex -lt 0 -or $diagnosticsIndex -gt $catchStart) {
    throw 'Deployment template check failed: the update diagnoses a failed start only after the rollback.'
}

# An older artifact needs -AllowDowngrade. The comparison runs on real version strings, and the
# guard has to sit before the first change to the installation, the install-root ACL repair.
Assert-TextMatches -Name 'the updater declares the -AllowDowngrade switch' `
    -Text $updateScript -Pattern '\[switch\]\$AllowDowngrade\b'
Assert-TextMatches -Name 'the updater reads the installed version from VERSION.txt' `
    -Text $updateCode -Pattern "Join-Path \`$InstallPath 'VERSION\.txt'"
Assert-TextMatches -Name 'an older artifact without -AllowDowngrade stops the update' `
    -Text $updateCode -Pattern '(?s)\$artifactVersion -lt \$installedVersion\)\s*\{\s*if \(-not \$AllowDowngrade\)\s*\{\s*throw'
$downgradeGuardIndex = $updateCode.IndexOf('if (-not $AllowDowngrade)')
$firstInstallChangeIndex = $updateCode.IndexOf('Assert-NodePilotInstallRootHardenedOrRepair -Path $InstallPath')
if ($downgradeGuardIndex -lt 0 -or $firstInstallChangeIndex -lt 0 -or $downgradeGuardIndex -gt $firstInstallChangeIndex) {
    throw 'Deployment template check failed: the downgrade guard does not run before the update changes the installation.'
}
& {
    $updateParseErrors = $null
    $updateAst = [System.Management.Automation.Language.Parser]::ParseInput(
        $updateScript, [ref]$null, [ref]$updateParseErrors)
    if ($updateParseErrors.Count) { throw 'Deployment template check failed: Update-NodePilot.ps1 does not parse.' }
    $versionFunction = $updateAst.Find({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'ConvertTo-NodePilotComparableVersion'
    }, $false)
    if (-not $versionFunction) {
        throw 'Deployment template check failed: ConvertTo-NodePilotComparableVersion was not found in Update-NodePilot.ps1.'
    }
    . ([scriptblock]::Create($versionFunction.Extent.Text))
    foreach ($pair in @(@('1.5.0', '1.5.1'), @('1.9.9', '1.10.0'), @('2026.04.23', '2026.10.1'), @('1.2.13-audit1', '1.3.0'))) {
        if (-not ((ConvertTo-NodePilotComparableVersion -Text $pair[0]) -lt (ConvertTo-NodePilotComparableVersion -Text $pair[1]))) {
            throw "Deployment template check failed: the updater does not treat $($pair[0]) as older than $($pair[1])."
        }
    }
    foreach ($pair in @(@('1.5', '1.5.0'), @('1.2.13-audit1', '1.2.13'))) {
        if ((ConvertTo-NodePilotComparableVersion -Text $pair[0]) -ne (ConvertTo-NodePilotComparableVersion -Text $pair[1])) {
            throw "Deployment template check failed: the updater treats $($pair[0]) and $($pair[1]) as different versions."
        }
    }
    foreach ($unreadable in @('', 'dev')) {
        if ($null -ne (ConvertTo-NodePilotComparableVersion -Text $unreadable)) {
            throw "Deployment template check failed: the updater reads a version out of '$unreadable'."
        }
    }
}
Write-Host '  OK  the updater refuses an older artifact without -AllowDowngrade, before it changes anything' -ForegroundColor DarkGray

# The readiness probe pins the configured certificate through the installer's transport. Only when
# the configuration names none does it skip the pin, for that one GET through the same transport;
# a process-wide trust-all policy would also cover every other request of the process.
Assert-TextMatches -Name 'the updater dot-sources the pinned loopback transport' `
    -Text $updateScript -Pattern "Join-Path\s+\`$PSScriptRoot\s+'LocalServerHttp\.ps1'"
Assert-TextMatches -Name 'the update probe uses the pinned transport' `
    -Text $updateCode -Pattern 'Invoke-NodePilotLocalHttps\s+-Uri\s+\$probeUrl\s+-CertificateThumbprint\s+\$CertificateThumbprint'
Assert-TextDoesNotMatch -Name 'the update probe never relaxes certificate validation process-wide' `
    -Text $updateCode -Pattern 'ServerCertificateValidationCallback|CertificatePolicy|TrustAllCerts|Invoke-WebRequest[^\r\n]*-SkipCertificateCheck'
$probeCalls = @([regex]::Matches($updateCode, 'Wait-NodePilotReady\s+-Port\s+\$HttpsPort[^\r\n]*'))
if ($probeCalls.Count -ne 2 -or @($probeCalls | Where-Object { $_.Value -notmatch '-CertificateThumbprint \$probeThumbprint -SkipCertificateCheck:\$probeUnpinned\b' }).Count -ne 0) {
    throw 'Deployment template check failed: both update probes (after the swap and after a rollback) must pin $probeThumbprint, or skip the pin only as $probeUnpinned says.'
}
# An unreadable configuration warns instead of stopping the update.
Assert-TextMatches -Name 'an unreadable probe configuration falls back to an unpinned probe' `
    -Text $updateCode -Pattern '\$probeUnpinned\s*=\s*\$true'
# Read before the service is stopped: a configuration the probe cannot use must not cost downtime.
$probeSettingsIndex = $updateCode.IndexOf('Get-NodePilotProbeSettings -SettingsBytes $settingsBytes')
if ($probeSettingsIndex -lt 0 -or $probeSettingsIndex -gt $stopIndex) {
    throw 'Deployment template check failed: the update must read the probe certificate before it stops the service.'
}

# The artifact carries neither the GUI setup's uninstaller nor deploy\. They come back only after
# the directory has been verified to hold exactly the artifact, and before the service starts.
$verifyInstallIndex = $updateCode.IndexOf('Assert-NodePilotExtractedFiles -RootPath $InstallPath')
$setupFilesIndex = $updateCode.IndexOf('Restore-NodePilotSetupFiles -Backup $backup -InstallPath $InstallPath')
$updateStartIndex = $updateCode.IndexOf('Start-Service -Name $ServiceName -ErrorAction Stop')
if ($verifyInstallIndex -lt 0 -or $setupFilesIndex -lt $verifyInstallIndex -or
    $updateStartIndex -lt 0 -or $setupFilesIndex -gt $updateStartIndex) {
    throw 'Deployment template check failed: the update must restore the setup uninstaller after verifying the artifact and before starting the service.'
}
Write-Host '  OK  the update probe pins the configured certificate and the setup uninstaller survives the swap' -ForegroundColor DarkGray

# --- pre-flight extraction contracts ----------------------------------------------------------
# The readiness checks live in Preflight.ps1 so the setup wizard can run the same set behind a
# "re-check" button. That shared use is the entire reason for the split, and it only holds while
# the file stays free of side effects.
$preflightScript = Get-Content -LiteralPath $PreflightScriptPath -Raw
# Several contracts below are worded exactly like the comments that explain the rule they enforce -
# "must not parse --info", for one - so they have to look at code only.
$preflightStripped = Remove-CommentLines -Text $preflightScript

# Preflight must not execute database bootstrap changes such as READ_COMMITTED_SNAPSHOT.
#
# Checked over the parsed AST, not with a regex over the source. A regex cannot tell "executes
# New-NetFirewallRule" from "prints New-NetFirewallRule as the fix for a red row" - and this file
# is full of the latter on purpose, including CREATE LOGIN / CREATE DATABASE / sc.exe. In the AST
# a remediation string is a StringConstantExpression and simply is not a command, so the check
# becomes exact instead of heuristic.
$preflightParseErrors = $null
$preflightAst = [System.Management.Automation.Language.Parser]::ParseFile(
    $PreflightScriptPath, [ref]$null, [ref]$preflightParseErrors)
if ($preflightParseErrors -and $preflightParseErrors.Count -gt 0) {
    throw "Deployment template check failed: '$PreflightScriptPath' does not parse: $($preflightParseErrors[0].Message)"
}

$forbiddenPreflightCommands = @(
    'New-Item', 'New-ItemProperty', 'Set-ItemProperty', 'Remove-Item', 'Remove-ItemProperty'
    'Set-Acl', 'icacls', 'secedit'
    'New-Service', 'Set-Service', 'Start-Service', 'Stop-Service', 'Restart-Service', 'sc.exe'
    'New-NetFirewallRule', 'Remove-NetFirewallRule', 'Set-NetFirewallRule'
    'New-SelfSignedCertificate', 'Import-PfxCertificate', 'Import-Certificate'
    'Invoke-CimMethod', 'Install-ADServiceAccount'
    'Out-File', 'Set-Content', 'Add-Content', 'Copy-Item', 'Move-Item', 'Expand-Archive'
    'Enable-SqlReadCommittedSnapshot'
)
$invokedCommands = @(
    $preflightAst.FindAll(
        { param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true) |
        ForEach-Object { $_.GetCommandName() } |
        Where-Object { $_ } |
        Sort-Object -Unique
)
$mutatingCommands = @($invokedCommands | Where-Object { $forbiddenPreflightCommands -contains $_ })
if ($mutatingCommands.Count -gt 0) {
    throw ("Deployment template check failed: Preflight.ps1 invokes mutating command(s) " +
           "'$($mutatingCommands -join "', '")'. Readiness checks run behind the setup wizard's " +
           're-check button and must have no side effects; move install-time work to Install-NodePilot.ps1.')
}

# ExecuteNonQuery is the single gate every ADO.NET mutation passes through, and it is a method
# call rather than a command, so it needs its own pass over the AST.
$invokedMethods = @(
    $preflightAst.FindAll(
        { param($node) $node -is [System.Management.Automation.Language.InvokeMemberExpressionAst] }, $true) |
        ForEach-Object { [string]$_.Member.Value } |
        Where-Object { $_ } |
        Sort-Object -Unique
)
if ($invokedMethods -contains 'ExecuteNonQuery') {
    throw ('Deployment template check failed: Preflight.ps1 calls ExecuteNonQuery. ' +
           'Readiness probes may read, never write.')
}

# Every check must report rather than throw, or it cannot be rendered as a traffic-light row.
Assert-TextMatches -Name 'preflight checks return result objects' `
    -Text $preflightScript -Pattern 'function\s+New-NodePilotPreflightResult'
Assert-TextMatches -Name 'preflight exposes a collect-only entry point' `
    -Text $preflightScript -Pattern 'function\s+Invoke-NodePilotPreflight'
Assert-TextMatches -Name 'preflight exposes an asserting entry point' `
    -Text $preflightScript -Pattern 'function\s+Assert-NodePilotPreflight'

# A process that just installed the runtime still carries the PATH it started with, so a
# PATH-only lookup keeps failing after a successful install. Losing this fallback would make the
# wizard's "install the runtime for me" action look broken.
Assert-TextMatches -Name 'the dotnet probe falls back to the machine-wide install location' `
    -Text $preflightScript -Pattern 'dotnet\\dotnet\.exe'

# NodePilot publishes --runtime win-x64 and installs an apphost that a 32-bit runtime cannot host,
# so the row has to establish the architecture rather than accept whichever dotnet answers first.
# The architecture comes out of the PE machine field, NOT out of 'dotnet --info': that command does
# report the host architecture, but its labels are localised, so a parse of the English text would
# silently find nothing on a German server and every machine would look 32-bit - or, worse, be
# waved through.
Assert-TextMatches -Name 'the dotnet probe reads the PE machine type for x64' `
    -Text $preflightStripped -Pattern '0x8664'
Assert-TextDoesNotMatch -Name 'the dotnet probe must not parse localisable CLI text for the architecture' `
    -Text $preflightStripped -Pattern '--info'
# Taking only the first PATH hit is how a machine with both runtimes installed gets the wrong
# answer - in either direction, depending on PATH order. Banning 'Select-Object -First 1' is not
# enough: without -All, Get-Command itself returns only the first PATH match for an application.
Assert-TextDoesNotMatch -Name 'the dotnet probe must not settle for the first PATH hit' `
    -Text $preflightStripped -Pattern '(?s)Get-Command dotnet[\s\S]{0,200}Select-Object -First 1'
Assert-TextMatches -Name 'the dotnet probe enumerates every PATH hit via -All' `
    -Text $preflightStripped -Pattern 'Get-Command\s+dotnet\s+-CommandType\s+Application\s+-All\b'
# And the version question must be put to the host that was established as 64-bit, not to any other.
# Anchored on the invocation itself: a proximity match would be satisfied by the enclosing
# "if ($x64Path)" and would still pass with a bare "& dotnet --list-runtimes" inside it.
Assert-TextMatches -Name 'the runtime list is read from the resolved 64-bit host' `
    -Text $preflightStripped -Pattern '&\s+\$x64Path\s+--list-runtimes'

$installerScript = Get-Content -LiteralPath $InstallerPath -Raw
Assert-TextMatches -Name 'installer dot-sources the shared pre-flight helper' `
    -Text $installerScript -Pattern "Join-Path\s+\`$PSScriptRoot\s+'Preflight\.ps1'"
# A re-forked copy inside the installer would drift from the one the wizard runs, silently.
Assert-TextDoesNotMatch -Name 'installer must not re-declare the extracted pre-flight checks' `
    -Text $installerScript `
    -Pattern '(?m)^\s*function\s+(Test-NodePilot(DotNetRuntime|SqlReachable|SqlTds8Support|PostgresReachable|TlsCertificate|Gmsa)|Test-DotNet10Runtime|Test-SqlReachable|Assert-SqlServerTds8Support|Test-PostgresReachable)\b'
# RCSI is install-time work and must stay on the installer side of the split.
Assert-TextMatches -Name 'RCSI stays with the installer, not the pre-flight' `
    -Text $installerScript -Pattern 'function\s+Enable-SqlReadCommittedSnapshot'

# Ordering, anchored on code rather than on the section comment: a pre-flight that ran after the
# artifact was staged would have already mutated the target before it could refuse to.
$assertIndex = $installerScript.IndexOf('Assert-NodePilotPreflight -Results')
$stagingIndex = $installerScript.IndexOf('Expand-NodePilotArtifactToStaging')
if ($assertIndex -lt 0 -or $stagingIndex -lt 0) {
    throw 'Deployment template check failed: could not locate the pre-flight assertion and the staging step in the installer.'
}
if ($assertIndex -gt $stagingIndex) {
    throw 'Deployment template check failed: the installer stages the artifact before asserting the pre-flight results.'
}

# The API validates the OWNER of every directory on the way to its bootstrap token, not just the
# access rules. A data directory that survived a previous installation carries whoever last took
# ownership of it - and the uninstaller's own -PurgeData takes ownership by design, to delete
# owner-only files. Repairing the ACEs and leaving that owner behind produced an installation that
# looked perfect, showed its token, and could never create a first admin: every correct token was
# refused because the directory holding it had an untrusted owner.
# Set-DirectoryAclForService lives in ArtifactSecurity.ps1 because the updater applies the same
# DACL the installer applies, and both dot-source that file.
$artifactSecurityRaw = Get-Content -LiteralPath $ArtifactSecurityPath -Raw
$aclFunctionStart = $artifactSecurityRaw.IndexOf('function Set-DirectoryAclForService')
$aclFunctionEnd = $artifactSecurityRaw.IndexOf('function Assert-NodePilotInstallRootHardened', $aclFunctionStart)
if ($aclFunctionStart -lt 0 -or $aclFunctionEnd -le $aclFunctionStart) {
    throw 'Deployment template check failed: could not delimit Set-DirectoryAclForService in ArtifactSecurity.ps1.'
}
Assert-TextMatches -Name 'the data directory gets a trusted owner, not just trusted ACEs' `
    -Text $artifactSecurityRaw.Substring($aclFunctionStart, $aclFunctionEnd - $aclFunctionStart) `
    -Pattern 'SetOwner\('

# Applying the ACL and assuming it landed is not the same as the service being able to use it. A
# leftover ACE from an installation that ran under a different service identity survives into the
# new install, and the API - not the installer - discovers it, at the first service start, with
# "grants mutation rights to an untrusted principal" and a rollback that the comment at the catch
# block records as capable of failing on its own. Reported from the field on 1.2.3. The installer
# therefore asks the same question itself, and it has to ask it BEFORE the artifact is extracted,
# so a give-up costs nothing.
Assert-TextMatches -Name 'the installer verifies the data directory the way the service will' `
    -Text $installerScript `
    -Pattern '(?s)Set-DirectoryAclForService -Path \$DataPath[\s\S]{0,2000}Assert-ServiceDirectoryAclUsable -Path \$DataPath'
Assert-TextMatches -Name 'data ACL verification runs before verified files are copied' `
    -Text $installerScript `
    -Pattern '(?s)Assert-ServiceDirectoryAclUsable -Path \$DataPath[\s\S]{0,4000}Write-Step "Copying verified artifact"'
# Repair-then-recheck, not repair-and-hope: the second verdict is what decides.
$assertFunctionStart = $artifactSecurityRaw.IndexOf('function Assert-ServiceDirectoryAclUsable')
$assertFunctionEnd = $artifactSecurityRaw.IndexOf('function Assert-NodePilotInstallRootHardened', $assertFunctionStart)
if ($assertFunctionStart -lt 0 -or $assertFunctionEnd -le $assertFunctionStart) {
    throw 'Deployment template check failed: could not delimit Assert-ServiceDirectoryAclUsable in ArtifactSecurity.ps1.'
}
$assertFunction = $artifactSecurityRaw.Substring($assertFunctionStart, $assertFunctionEnd - $assertFunctionStart)
Assert-TextMatches -Name 'the ACL repair is re-verified and gives up loudly' `
    -Text $assertFunction `
    -Pattern '(?s)Set-DirectoryAclForService[\s\S]{0,600}Test-ServiceDirectoryAclTrust[\s\S]{0,600}throw'
# The trusted set has to match BuildTrustedSids() in RestrictedFileWriter.cs, or the installer
# blesses a directory the service then rejects - the exact failure this whole check exists for.
foreach ($trustedSid in @('S-1-5-18', 'S-1-5-32-544', 'S-1-3-0', 'S-1-3-4')) {
    Assert-TextMatches -Name "the installer's trusted set carries $trustedSid, like the API's" `
        -Text $artifactSecurityRaw `
        -Pattern ([regex]::Escape($trustedSid))
}

# The updater is the other route onto a host with a stale ACE, and it used to repair only the
# install directory. It has to run the same check on the data directory, before it extracts or
# stops anything.
Assert-TextMatches -Name 'the updater verifies the data directory before it extracts the artifact' `
    -Text $updateScript `
    -Pattern '(?s)Assert-ServiceDirectoryAclUsable -Path \$DataPath[\s\S]{0,6000}Write-Step ''Extracting artifact'''

# The list-only ACE for BUILTIN\Users keeps Explorer from offering "Continue" on the data root,
# which would add a personal FullControl ACE and stop the next service start. The repair inside
# Assert-ServiceDirectoryAclUsable wipes every ACE, so the grant follows the check.
foreach ($dataAclRoute in @(
        @{ Name = 'installer'; Text = $installerScript },
        @{ Name = 'updater'; Text = $updateScript })) {
    Assert-TextMatches -Name "the $($dataAclRoute.Name) lets Users list the data root after the ACL check" `
        -Text $dataAclRoute.Text `
        -Pattern '(?s)Assert-ServiceDirectoryAclUsable -Path \$DataPath[\s\S]{0,300}Grant-NodePilotDataRootListAccess -Path \$DataPath'
}

# The privileged service image directory must reject untrusted writes. Validate its location,
# apply a protected DACL, and verify it after copying files. The rollback copy lands beside the
# install root, so the location is validated before that copy as well as before the root itself.
$installerCodeOnly = Remove-CommentLines -Text $installerScript
$safeRootIndex = $installerCodeOnly.IndexOf('Assert-SafeInstallRoot -Path $InstallPath')
$rollbackCopyIndex = $installerCodeOnly.IndexOf("New-NodePilotBinaryBackup -InstallPath `$InstallPath -Kind 'rollback'")
$prepareIndex = $installerCodeOnly.IndexOf('Write-Step "Preparing directories"')
if ($safeRootIndex -lt 0 -or $rollbackCopyIndex -lt 0 -or $prepareIndex -lt 0) {
    throw 'Deployment template check failed: could not locate the install-root validation, the rollback copy or the directory preparation in the installer.'
}
if ($safeRootIndex -gt $rollbackCopyIndex -or $safeRootIndex -gt $prepareIndex) {
    throw 'Deployment template check failed: the installer creates the rollback copy or the install root before validating the location.'
}

Assert-TextMatches -Name 'the install root rejects non-ACL file systems' `
    -Text $installerScript `
    -Pattern "(?s)function Assert-SafeInstallRoot[\s\S]{0,4000}FileSystemType -notin @\('NTFS', 'ReFS'\)"

Assert-TextMatches -Name 'the install root rejects reparse points on the way to it' `
    -Text $installerScript `
    -Pattern '(?s)function Assert-SafeInstallRoot[\s\S]{0,4000}FileAttributes\]::ReparsePoint'

Assert-TextMatches -Name 'the install directory gets a protected, read-only-for-service DACL' `
    -Text $installerScript `
    -Pattern '(?s)Set-DirectoryAclForService -Path \$InstallPath[\s\S]{0,200}-ReadOnlyForService'

Assert-TextMatches -Name 'the install directory is re-verified after the artifact is copied in' `
    -Text $installerScript `
    -Pattern '(?s)Assert-NodePilotExtractedFiles -RootPath \$InstallPath[\s\S]{0,500}Assert-NodePilotInstallRootHardened -Path \$InstallPath -RequireProtectedRules'

# An installation predating the hardening keeps its inherited ACL forever unless the updater looks.
Assert-TextMatches -Name 'the updater re-verifies the install directory it just refilled' `
    -Text $updateScript `
    -Pattern '(?s)Assert-NodePilotExtractedFiles -RootPath \$InstallPath[\s\S]{0,900}Assert-NodePilotInstallRootHardenedOrRepair -Path \$InstallPath'

# Verifying without repairing turns a fixable ACE into a dead end, and it does so after the
# binaries have already been replaced - so the operator gets a rollback instead of an update.
Assert-TextMatches -Name 'the updater repairs the install-directory ACL instead of giving up' `
    -Text $updateScript `
    -Pattern 'Assert-NodePilotInstallRootHardenedOrRepair -Path \$InstallPath -ServiceAccount \$svcAccount'

# The optional source snapshot is dropped only AFTER the manifest check. Removing it earlier would
# fail that check, which requires the directory to hold exactly the signed contents - so the
# ordering is what keeps the opt-out from weakening the trust chain.
Assert-TextMatches -Name 'the installer drops the source snapshot only after the manifest check' `
    -Text $installerScript `
    -Pattern '(?s)Assert-NodePilotExtractedFiles -RootPath \$InstallPath[\s\S]{0,900}if \(\$OmitSourceSnapshot\)[\s\S]{0,200}Remove-NodePilotSourceSnapshot'

Assert-TextMatches -Name 'the updater drops the source snapshot only after the manifest check' `
    -Text $updateScript `
    -Pattern '(?s)Assert-NodePilotExtractedFiles -RootPath \$InstallPath[\s\S]{0,1800}Remove-NodePilotSourceSnapshot'

# An update must not hand back a snapshot the operator chose not to have. The state has to be read
# while the old installation is still on disk - the wipe below would otherwise erase the answer.
$snapshotProbeAt = $updateScript.IndexOf('Test-NodePilotSourceSnapshotPresent -InstallPath $InstallPath')
$installWipeAt = $updateScript.IndexOf("Write-Step 'Installing verified artifact'")
if ($snapshotProbeAt -lt 0) { throw "Deployment template check failed: the updater never reads the existing snapshot state" }
if ($installWipeAt -lt 0) { throw "Deployment template check failed: cannot locate the updater's install step" }
if ($snapshotProbeAt -gt $installWipeAt) {
    throw "Deployment template check failed: the updater reads the snapshot state after wiping the directory"
}
Write-Host "  OK  the updater reads the existing snapshot state before wiping the directory" -ForegroundColor DarkGray

Assert-TextMatches -Name 'the setup offers the source snapshot and ticks it by default' `
    -Text (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'server\NodePilotServer.iss') -Raw) `
    -Pattern '(?s)ContentPage\.Add\(''Install the product source code[\s\S]{0,400}ContentPage\.Values\[0\] := True'

Assert-TextMatches -Name 'the setup writes the source-snapshot choice into the answer file' `
    -Text (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'server\NodePilotServer.iss') -Raw) `
    -Pattern '(?s)if ContentPage\.Values\[0\] then[\s\S]{0,200}"includeSourceSnapshot": false'

# Absent has to keep meaning "include", or an older answer file would silently start dropping it.
Assert-TextMatches -Name 'the setup adapter only omits the snapshot on an explicit false' `
    -Text (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Invoke-NodePilotSetup.ps1') -Raw) `
    -Pattern "(?s)Contains\('includeSourceSnapshot'\) -and -not \[bool\]\`$answers\['includeSourceSnapshot'\][\s\S]{0,200}OmitSourceSnapshot"

Assert-TextMatches -Name 'the install-root check refuses write access by untrusted principals' `
    -Text (Get-Content -LiteralPath $ArtifactSecurityPath -Raw) `
    -Pattern '(?s)function Assert-NodePilotInstallRootHardened \{[\s\S]{0,4000}trusted -notcontains \$sid'

# The repair is only a hardening step because a second check follows it. Without that check it
# would be a way to walk past the gate, so the order repair -> verify is the contract.
Assert-TextMatches -Name 'the ACL repair is followed by a second check, not trusted blindly' `
    -Text (Get-Content -LiteralPath $ArtifactSecurityPath -Raw) `
    -Pattern '(?s)function Assert-NodePilotInstallRootHardenedOrRepair[\s\S]{0,2000}Set-DirectoryAclForService -Path \$Path[\s\S]{0,400}Assert-NodePilotInstallRootHardened -Path \$Path'

# Everything the SERVICE writes at runtime has to live under DataPath, or the read-only install
# DACL above turns into an outage on first save. These four are the ones that would break.
foreach ($runtimeWritten in @('KeyPath', 'KeyRingPath', 'AdminSetupTokenPath', 'RuntimeOverridesPath')) {
    Assert-TextMatches -Name "$runtimeWritten points at DataPath, not the read-only install directory" `
        -Text $appSettingsTemplate `
        -Pattern ('"{0}": "\{{\{{DATA_PATH_ESCAPED\}}\}}' -f $runtimeWritten)
}

# The unattended path never shows the readiness page - with /ANSWERFILE every wizard page is
# skipped, so nothing calls the probe. The port check reaches a silent installation only through
# THIS call, and only if it is handed the ports actually being installed. Dropping these two
# arguments would leave the pre-flight checking the parameter defaults (443 and 80) while the
# install proceeds on 8443, which passes and then fails at service start - the exact failure the
# check exists to prevent, restored in the one mode where nobody is watching.
Assert-TextMatches -Name 'the installer pre-flights the ports it is installing on' `
    -Text $installerScript `
    -Pattern '(?s)Invoke-NodePilotPreflight[\s\S]{0,600}-HttpsPort \$HttpsPort[\s\S]{0,80}-HttpPort \$HttpPort'

# UseHostFiltering answers 400 to any Host outside AllowedHosts, and the installer's own health
# probe is a request to https://localhost:<port>/healthz/ready. An AllowedHosts of just the public
# name therefore fails the probe and rolls the installation back - after the database has been
# migrated - leaving "did not report /healthz/ready within 180s" as the only clue. Measured on a
# lab host 2026-08-04, on an answer file that was correct in every other respect.
Assert-TextMatches -Name 'the rendered AllowedHosts always admits localhost' `
    -Text $installerScript -Pattern 'AllowedHosts = Resolve-NodePilotAllowedHosts -PublicHostname \$PublicHostname -AllowedHosts \$AllowedHosts'

# --- changing the service identity ---------------------------------------------------------------
# jwt-secret.key and admin-setup.token are written by the SERVICE, owned by whoever it was at the
# time, protected, with one ACE. A fresh install with a different identity leaves both unreadable:
# the new identity has no access and the old one no longer runs. Reproduced in the lab 2026-08-05
# (LocalSystem, then gMSA): "the file, its owner, or its ACL could not be verified".
# Sliced to the install path on purpose: the rollback below runs the same helper over the same two
# names, so a file-wide search would go on passing with the install-time handover deleted.
$installAclStart = $installerScript.IndexOf('Set-DirectoryAclForService -Path $DataPath')
$installAclEnd = $installerScript.IndexOf('# Provisioning seed', $installAclStart)
if ($installAclStart -lt 0 -or $installAclEnd -le $installAclStart) {
    throw 'Deployment template check failed: could not delimit the data-directory ACL step.'
}
$installAclBlock = $installerScript.Substring($installAclStart, $installAclEnd - $installAclStart)
Assert-TextMatches -Name 'the installer hands identity-bound secrets to the new identity' `
    -Text $installAclBlock `
    -Pattern "(?s)'jwt-secret\.key', 'admin-setup\.token'[\s\S]{0,400}Set-NodePilotServiceOwnedFileAcl -Path \`$secretPath -ServiceAccount \`$AclIdentity"
# Deleting them instead would be cheaper and wrong: the JWT key signs live sessions and the setup
# token is the only way into a not-yet-provisioned instance.
Assert-TextDoesNotMatch -Name 'identity-bound secrets are handed over, never deleted' `
    -Text $installAclBlock -Pattern 'Remove-Item'

# The data directory's ACL is part of what an install changes, and leaving the new identity's ACE
# behind does not merely fail - it takes the installation being replaced down with it, because
# from the restored identity's point of view that ACE is an untrusted principal with mutation
# rights on the JWT key's parent. The lab run reported exactly that: "ROLLBACK ALSO FAILED".
# Delimited from the guard rather than from the first message in it: the rollback now decides which
# story to tell before it tells it, and anchoring on one of the two messages put that decision
# outside the block being checked.
$rollbackStart = $installerScript.IndexOf('if ($installMutationStarted)')
$rollbackEnd = $installerScript.IndexOf('Previous installation restored', $rollbackStart)
if ($rollbackStart -lt 0 -or $rollbackEnd -le $rollbackStart) {
    throw 'Deployment template check failed: could not delimit the install rollback.'
}
$rollbackBlock = $installerScript.Substring($rollbackStart, $rollbackEnd - $rollbackStart)
Assert-TextMatches -Name 'the rollback puts the data directory ACL back' `
    -Text $rollbackBlock -Pattern '(?s)Set-DirectoryAclForService[\s\S]{0,200}\$previousAclIdentity'
Assert-TextMatches -Name 'the rollback keeps the list-only ACE on the data root' `
    -Text $rollbackBlock `
    -Pattern '(?s)Set-DirectoryAclForService[\s\S]{0,200}\$previousAclIdentity[\s\S]{0,200}Grant-NodePilotDataRootListAccess -Path \$DataPath'
# A first installation that fails has nothing to put back - it has something to undo. Narrating it
# as a restore told an operator whose machine had never held NodePilot that the installer had found
# an installation, stopped it and put it back. The distinction already exists in the code as
# $previousService; it just was not spoken.
Assert-TextMatches -Name 'the rollback knows whether there was anything to go back to' `
    -Text $rollbackBlock -Pattern '\$hadPreviousInstallation = \[bool\]\$previousService'
Assert-TextMatches -Name 'a failed first install is narrated as an undo' `
    -Text $rollbackBlock -Pattern 'Undoing this installation - nothing was here before'
# And the service removal says which service it is removing and why, instead of borrowing the
# wording written for an upgrade.
Assert-TextMatches -Name 'the rollback names the service it registered itself' `
    -Text $rollbackBlock -Pattern "FoundMessage `"Removing the service '\`$ServiceName' that this run registered\.`""
# The install root carries the execute grant for the service identity. A failed gMSA A-to-B
# reinstall restored A's binaries under B's DACL, so A could not start them.
Assert-TextMatches -Name 'the installer snapshots the install root DACL before changing it' `
    -Text $installerScript -Pattern '(?s)\$previousInstallRootAccess = Get-NodePilotDirectoryAccessSnapshot -Path \$InstallPath.*?\$installRootAclApplied = \$true\s*\r?\nSet-DirectoryAclForService -Path \$InstallPath'
Assert-TextMatches -Name 'the rollback restores install root access before the binaries and the service' `
    -Text $rollbackBlock -Pattern '(?s)Restore-NodePilotDirectoryAccessSnapshot -Snapshot \$previousInstallRootAccess.*?Restore-NodePilotBinaryBackup -Backup \$installRollback.*?Restore-ServiceRollbackSnapshot -Snapshot \$previousService'
& {
    . $ArtifactSecurityPath
    $root = Join-Path ([IO.Path]::GetTempPath()) ('nodepilot-installroot-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $root | Out-Null
    # LocalService and NetworkService stand in for gMSA A and gMSA B.
    $identityA = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-19')
    $identityB = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-20')
    $me = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
    $setRootAcl = {
        param($ServiceIdentity)
        $acl = New-Object System.Security.AccessControl.DirectorySecurity
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($grant in @(@($me, 'FullControl'), @($ServiceIdentity, 'ReadAndExecute'))) {
            $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
                $grant[0], $grant[1], 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
        }
        Set-Acl -LiteralPath $root -AclObject $acl
    }
    $grantsTo = {
        param($Path, $Sid)
        @((Get-Acl -LiteralPath $Path).Access | Where-Object {
            $_.IdentityReference.Translate([System.Security.Principal.SecurityIdentifier]) -eq $Sid -and
            ($_.FileSystemRights -band [System.Security.AccessControl.FileSystemRights]::ExecuteFile)
        }).Count -gt 0
    }
    try {
        & $setRootAcl $identityA
        $snapshot = Get-NodePilotDirectoryAccessSnapshot -Path $root
        & $setRootAcl $identityB
        Restore-NodePilotDirectoryAccessSnapshot -Snapshot $snapshot
        [IO.File]::WriteAllText((Join-Path $root 'NodePilot.Api.exe'), 'restored binary')
        $restored = Join-Path $root 'NodePilot.Api.exe'
        if (-not (& $grantsTo $restored $identityA) -or (& $grantsTo $restored $identityB)) {
            throw 'Deployment template check failed: a restored binary must be executable by the previous identity only.'
        }
        if ($null -ne (Get-NodePilotDirectoryAccessSnapshot -Path (Join-Path $root 'absent'))) {
            throw 'Deployment template check failed: an absent install root has no access snapshot.'
        }
    }
    finally { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Host '  OK  a failed identity change gives the previous identity its install root access back' -ForegroundColor DarkGray
}
Assert-TextMatches -Name 'the rollback hands the secrets back to the previous identity too' `
    -Text $rollbackBlock -Pattern '(?s)Set-NodePilotServiceOwnedFileAcl[\s\S]{0,200}\$previousAclIdentity'
# Guarded, so a failure before the ACL was ever touched does not rewrite a directory this run had
# nothing to do with.
Assert-TextMatches -Name 'the ACL rollback only runs when this install changed it' `
    -Text $rollbackBlock -Pattern '\$dataAclApplied'

# The descriptor has to be the one the service writes for itself: owner AND a protected single
# ACE. The validator checks the owner separately from the rules, so setting only the rules leaves
# a file the service still refuses.
$artifactSecurity = Remove-CommentLines -Text (Get-Content -LiteralPath $ArtifactSecurityPath -Raw)
$handoverFunctionStart = $artifactSecurity.IndexOf('function Set-NodePilotServiceOwnedFileAcl')
if ($handoverFunctionStart -lt 0) {
    throw 'Deployment template check failed: the identity-bound secret handover helper is missing.'
}
$handoverFunction = $artifactSecurity.Substring($handoverFunctionStart, 1800)
Assert-TextMatches -Name 'the handover sets the owner, not just the rules' `
    -Text $handoverFunction -Pattern '\$security\.SetOwner\(\$identity\)'
Assert-TextMatches -Name 'the handover protects the file from inheritance' `
    -Text $handoverFunction -Pattern 'SetAccessRuleProtection\(\$true, \$false\)'
# BUILTIN\Administrators and NT AUTHORITY\SYSTEM do not resolve on a German Windows.
Assert-TextMatches -Name 'LocalSystem is resolved by well-known SID, not by name' `
    -Text $handoverFunction -Pattern "SecurityIdentifier\]::new\('S-1-5-18'\)"

# --- artifact signature: what replaced the certificate chain --------------------------------------
# The chain is deliberately no longer validated: the publisher is self-signed, so its trust anchor
# is the signing certificate itself and the thumbprint comparison already establishes what the chain
# would confirm - at the price of a permanent, machine-wide import on every target. Requiring it
# made the first installation on any untouched host fail.
Assert-TextMatches -Name 'the signature is verified without the certificate chain' `
    -Text $artifactSecurity -Pattern '\$cms\.CheckSignature\(\$true\)'
Assert-TextDoesNotMatch -Name 'nothing brings the chain requirement back' `
    -Text $artifactSecurity -Pattern '\$cms\.CheckSignature\(\$false\)'
# The three that must survive the chain going away, because they are what the chain also enforced.
# Dropping the chain without these would be a straight weakening, and the pin is what makes the
# whole model work - it is the one line this change stands or falls on.
Assert-TextMatches -Name 'the pinned signer is still compared' `
    -Text $artifactSecurity -Pattern '\$actualSigner -ne \$expectedSigner'
Assert-TextMatches -Name 'the signer validity window is checked explicitly' `
    -Text $artifactSecurity -Pattern '(?s)\$signerCertificate\.NotBefore[\s\S]{0,600}\$signerCertificate\.NotAfter'
Assert-TextMatches -Name 'the signer key usage is checked explicitly' `
    -Text $artifactSecurity -Pattern 'X509KeyUsageFlags\]::DigitalSignature -bor'
# The readiness row repeats those checks rather than dot-sourcing the security layer behind a file
# that both the installer and the setup adapter load on its own. Cheap, but only if both sides keep
# checking the same things - hardening one and forgetting the other is exactly the drift to catch.
Assert-TextMatches -Name 'the readiness row checks the code-signing purpose too' `
    -Text $preflightScript -Pattern "1\.3\.6\.1\.5\.5\.7\.3\.3"
Assert-TextMatches -Name 'the readiness row checks the key usage too' `
    -Text $preflightScript -Pattern 'X509KeyUsageFlags\]::DigitalSignature -bor'
# And only a failure that is exclusively about the missing trust anchor may be optional. An expired
# certificate reported as a yellow, skippable line would promise an installation that then aborts.
Assert-TextMatches -Name 'only a missing trust anchor makes the publisher row optional' `
    -Text $preflightScript -Pattern '(?s)X509ChainStatusFlags\]::UntrustedRoot[\s\S]{0,200}PartialChain'

# The marker is how any later tool finds this installation. Leaving it behind on uninstall makes
# every subsequent fresh install look like an upgrade.
Assert-TextMatches -Name 'installer records a machine-wide installation marker' `
    -Text $installerScript -Pattern 'HKLM:\\SOFTWARE\\NodePilot\\Server'

# --- process-wait contracts ---------------------------------------------------------------------
# The host can keep unwinding after SCM reports SERVICE_STOPPED. Scripts must wait for or end it.
Assert-TextMatches -Name 'the update waits for the stopped service process instead of blaming it' `
    -Text $updateCode -Pattern 'Wait-NodePilotProcessesUnderPath[^\r\n]*-Force'
Assert-TextMatches -Name 'the installer waits for the stopped service process too' `
    -Text $installerScript -Pattern 'Wait-NodePilotProcessesUnderPath[^\r\n]*-Force'
# The snapshot-and-throw is what produced the dead end. Its distinguishing feature is testing
# Path.StartsWith inline instead of going through the shared helper.
Assert-TextDoesNotMatch -Name 'the update must not re-add an unwaited process snapshot' `
    -Text $updateCode -Pattern 'Get-Process[\s\S]{0,120}Path\.StartsWith'
# Deleting the service before its process exits orphans it: nothing can address it through the
# SCM afterwards, and the file replacement then rips DLLs out from under a live process.
$installWaitIndex = $installerScript.IndexOf('Wait-NodePilotProcessesUnderPath')
$installDeleteIndex = $installerScript.IndexOf('& sc.exe delete $Name')
if ($installWaitIndex -lt 0 -or $installDeleteIndex -lt 0) {
    throw 'Deployment template check failed: could not locate the installer process wait and service delete.'
}
if ($installWaitIndex -gt $installDeleteIndex) {
    throw 'Deployment template check failed: the installer deletes the service before waiting for its process.'
}
# Both callers share one implementation; a re-forked copy would drift from the one that was fixed.
$serviceControlScript = Get-Content -LiteralPath (Join-Path $scriptDirectory 'ServiceControl.ps1') -Raw
Assert-TextMatches -Name 'the shared process helper exists' `
    -Text $serviceControlScript -Pattern 'function\s+Wait-NodePilotProcessesUnderPath'
Assert-TextDoesNotMatch -Name 'installer and update do not re-declare the shared process helper' `
    -Text ($installerScript + $updateScript) `
    -Pattern '(?m)^\s*function\s+(Wait|Get)-NodePilotProcessesUnderPath\b'
# It has to ship, or the copy of Update-NodePilot.ps1 the setup lays down cannot dot-source it
# and every update through the wizard dies on a missing helper.
Assert-TextMatches -Name 'the shared process helper ships with the setup' `
    -Text (Get-Content -LiteralPath (Join-Path $scriptDirectory 'server\Build-ServerInstaller.ps1') -Raw) `
    -Pattern "'ServiceControl\.ps1'"

# The start diagnostics are the difference between "the service cannot be started" and a cause.
# They belonged to the installer alone, which is why the update path was a black box.
Assert-TextMatches -Name 'the shared start diagnostics exist' `
    -Text $serviceControlScript -Pattern 'function\s+Show-NodePilotServiceStartDiagnostics'
Assert-TextDoesNotMatch -Name 'installer and update do not re-declare the start diagnostics' `
    -Text ($installerScript + $updateScript) `
    -Pattern '(?m)^\s*function\s+Show-\w*ServiceStartDiagnostics\b'
# Update-NodePilot.ps1 dot-sources it, so the setup's copy dies on a missing helper without it.
Assert-TextMatches -Name 'the shared pre-flight helper ships with the setup' `
    -Text (Get-Content -LiteralPath (Join-Path $scriptDirectory 'server\Build-ServerInstaller.ps1') -Raw) `
    -Pattern "'Preflight\.ps1'"

# --- service start-type contracts ---------------------------------------------------------------
# Scoped to the registration section, because Restore-ServiceRollbackSnapshot legitimately still
# writes start= delayed-auto: it restores whatever the service it replaced had. A file-wide check
# would either fail on that correct code or be weakened until it proves nothing.
$registrationStart = $installerScript.IndexOf('Write-Step "Registering Windows Service"')
$registrationEnd = $installerScript.IndexOf('Write-Step ', $registrationStart + 40)
if ($registrationStart -lt 0 -or $registrationEnd -lt 0) {
    throw 'Deployment template check failed: could not delimit the service registration section in the installer.'
}
# Comment-stripped: the block below explains at length why delayed-auto is wrong, and that prose
# quotes the exact token the contract forbids.
$registrationCode = Remove-CommentLines -Text $installerScript.Substring(
    $registrationStart, $registrationEnd - $registrationStart)

Assert-TextMatches -Name 'the service is registered as plain automatic start' `
    -Text $registrationCode -Pattern 'sc\.exe\s+config\s+\$ServiceName\s+start=\s+auto\b'
# Delayed-auto was a two-minute timer standing in for a database wait the API did not have. The
# API waits for connectivity itself now; reintroducing the delay would restore both failure modes
# (idle for two minutes when the database is ready in eight seconds, still too early when it is
# not) and would do so invisibly, because the service does eventually come up either way.
Assert-TextDoesNotMatch -Name 'the service start type must not fall back to a fixed delay' `
    -Text $registrationCode -Pattern 'delayed-auto'
# A gMSA logon needs a DC before the process exists, so no in-process wait can cover it.
Assert-TextMatches -Name 'a gMSA service depends on Netlogon' `
    -Text $registrationCode -Pattern 'sc\.exe\s+config\s+\$ServiceName\s+depend=\s+Netlogon'

Assert-TextMatches -Name 'rollback restores the replaced service dependencies' `
    -Text $installerScript -Pattern '\$Snapshot\.DependOnService\s+-join'
# Comment-stripped, like the adapter and runtime scripts. Every contract below anchors on code,
# and the comments explaining those rules necessarily quote the very things the rules forbid.
$uninstallScript = Remove-CommentLines -Text (Get-Content -LiteralPath $UninstallScriptPath -Raw)
Assert-TextMatches -Name 'uninstaller removes the installation marker' `
    -Text $uninstallScript -Pattern "(?s)Remove-Item[^\r\n]*\`$markerPath"

# Observed on the lab host: the SCM reports 'Stopped' as soon as the service acknowledges the
# control code, but the process kept running for 31 more seconds. Deleting the service in that
# window ORPHANS it - nothing can stop it through the SCM afterwards - and the file deletion then
# rips DLLs out from under a live process, leaving a half-deleted install directory. The wait has
# to sit before sc.exe delete, so the operator still holds a supported way to stop the thing.
#
# Comments are stripped before the indices are taken, and the anchors are code-shaped rather than
# prose-shaped. Both, because the explanatory comment above the wait names 'sc.exe delete' itself -
# and the first version of this check duly failed on correct code.
$uninstallCode = ($uninstallScript -split "`r?`n" | Where-Object { $_.TrimStart() -notmatch '^#' }) -join "`n"
$processWaitIndex = $uninstallCode.IndexOf('$blocking = @(Get-ProcessesUnderPath -Path $InstallPath)')
$serviceDeleteIndex = $uninstallCode.IndexOf('& sc.exe delete $ServiceName')
if ($processWaitIndex -lt 0 -or $serviceDeleteIndex -lt 0) {
    throw 'Deployment template check failed: could not locate the process wait and the service deletion in the uninstaller.'
}
if ($processWaitIndex -gt $serviceDeleteIndex) {
    throw 'Deployment template check failed: the uninstaller deletes the service before waiting for its process to exit, which orphans a running process.'
}
Assert-TextMatches -Name 'uninstaller fails closed while processes still run from the install path' `
    -Text $uninstallScript -Pattern '(?s)Still running: PID.*?\bthrow\b'

# The GUI setup registers its uninstaller as <InstallPath>\unins000.exe and calls this script from
# there, so the uninstaller is itself a process running out of the watched directory - and this
# script's own grandparent. Without excluding its own process tree the guard waits out the full
# timeout and then refuses to uninstall anything, blaming the process doing the uninstalling.
Assert-TextMatches -Name 'the running-process guard ignores the uninstaller that invoked it' `
    -Text $uninstallScript -Pattern '(?s)function Get-ProcessesUnderPath.*?ownTree -contains \$_\.Id'

# sc.exe delete leaves the service key behind while a handle is open, and that key holds the
# Postgres connection string including its password.
Assert-TextMatches -Name 'uninstaller clears the service environment holding the DB secret' `
    -Text $uninstallScript -Pattern "Remove-ItemProperty[^\r\n]*-Name\s+'Environment'"

# The installer writes jwt-secret.key and admin-setup.token owner-only to the SERVICE account, so
# an administrator cannot delete them either. Without taking ownership first, -PurgeData gets
# partway through and throws: measured on the lab host as 12 of 17 entries gone and an aborted run.
$purgeBlockStart = $uninstallScript.IndexOf('if ($PurgeData) {')
if ($purgeBlockStart -lt 0) {
    throw 'Deployment template check failed: could not locate the data purge block in the uninstaller.'
}
$purgeBlock = $uninstallScript.Substring($purgeBlockStart)
Assert-TextMatches -Name 'purging takes ownership before deleting owner-only files' `
    -Text $purgeBlock -Pattern '(?s)Grant-NodePilotPurgeAccess -Path \$DataPath.*?Remove-Item -LiteralPath \$DataPath'
$purgeAccessStart = $uninstallScript.IndexOf('function Grant-NodePilotPurgeAccess')
if ($purgeAccessStart -lt 0) {
    throw 'Deployment template check failed: could not locate the purge ownership helper in the uninstaller.'
}
$purgeAccess = $uninstallScript.Substring($purgeAccessStart,
    $uninstallScript.IndexOf("`nWrite-Step", $purgeAccessStart) - $purgeAccessStart)
# "BUILTIN\Administrators" does not resolve on a non-English Windows, and takeown /D expects a
# localized answer (Y on English, J on German Windows). /A names the group without either.
Assert-TextMatches -Name 'ownership goes to Administrators without a localized name' `
    -Text $purgeAccess -Pattern 'takeown\.exe /F \$ItemPath /A'
Assert-TextDoesNotMatch -Name 'takeown is never given a localized confirmation answer' `
    -Text $uninstallScript -Pattern 'takeown[^\r\n]*/D\b'
Assert-TextMatches -Name 'the ownership grant uses the well-known SID, not a localised group name' `
    -Text $purgeAccess -Pattern 'S-1-5-32-544'
Assert-TextDoesNotMatch -Name 'the ownership grant must not use a localised group name' `
    -Text $purgeAccess -Pattern 'BUILTIN\\Administrators'
# (OI) and (CI) are CONTAINER inheritance flags. Applied to a leaf file, icacls drops them, reports
# "Successfully processed 1 files" and adds no ACE whatsoever - so the grant looks like it worked
# and the file stays undeletable. Measured on the lab host against jwt-secret.key.
Assert-TextDoesNotMatch -Name 'the grant must not carry container inheritance flags' `
    -Text $purgeAccess -Pattern 'icacls[^\r\n]*\(OI\)'

# A failed native step leaves the data in place and fails the uninstall instead of deleting part
# of a tree it could not open.
Assert-TextMatches -Name 'ownership failures stop the purge before anything is deleted' `
    -Text $purgeBlock -Pattern '(?s)if \(\$ownershipFailures\.Count -gt 0\) \{.*?\$dataPathRemaining = \$true.*?\}\s*else \{\s*try \{\s*Remove-Item -LiteralPath \$DataPath'

# The helper against a real tree with a folder this account cannot list until its "ownership" is
# taken, which is what an owner-only directory looks like to an administrator.
& {
    $uninstallErrors = $null
    $uninstallAst = [System.Management.Automation.Language.Parser]::ParseFile(
        $UninstallScriptPath, [ref]$null, [ref]$uninstallErrors)
    if ($uninstallErrors.Count) { throw 'Uninstaller contains PowerShell syntax errors.' }
    $helper = $uninstallAst.Find({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Grant-NodePilotPurgeAccess'
    }, $false)
    . ([scriptblock]::Create($helper.Extent.Text))
    $fixture = Join-Path ([IO.Path]::GetTempPath()) ('nodepilot-purge-' + [Guid]::NewGuid().ToString('N'))
    $locked = Join-Path $fixture 'keys'
    New-Item -ItemType Directory -Path (Join-Path $locked 'inner') -Force | Out-Null
    foreach ($file in @('jwt-secret.key', 'keys\key-1.xml', 'keys\inner\key-2.xml')) {
        [IO.File]::WriteAllText((Join-Path $fixture $file), 'fixture')
    }
    $me = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
    $deny = New-Object System.Security.AccessControl.FileSystemAccessRule($me, 'ListDirectory', 'Deny')
    $lockedAcl = Get-Acl -LiteralPath $locked
    $lockedAcl.AddAccessRule($deny)
    Set-Acl -LiteralPath $locked -AclObject $lockedAcl
    $calls = New-Object 'System.Collections.Generic.List[string]'
    $unlock = {
        param($ItemPath)
        $calls.Add("own:$ItemPath")
        if ($ItemPath -eq $locked) {
            $acl = Get-Acl -LiteralPath $locked
            [void]$acl.RemoveAccessRule($deny)
            Set-Acl -LiteralPath $locked -AclObject $acl
        }
        0
    }
    try {
        $failures = @(Grant-NodePilotPurgeAccess -Path $fixture -TakeOwnership $unlock `
            -GrantAdministrators { param($ItemPath) $calls.Add("grant:$ItemPath"); 0 })
        $expected = @($fixture, (Join-Path $fixture 'jwt-secret.key'), $locked, (Join-Path $locked 'inner'),
            (Join-Path $locked 'key-1.xml'), (Join-Path $locked 'inner\key-2.xml'))
        $missing = @($expected | Where-Object {
            $calls.IndexOf("own:$_") -lt 0 -or $calls.IndexOf("grant:$_") -lt $calls.IndexOf("own:$_") })
        if ($failures.Count -ne 0 -or $missing.Count -ne 0) {
            throw "Deployment template check failed: purge ownership must reach every item behind an unlistable folder (missing: $($missing -join ', '))."
        }

        $calls.Clear()
        $failures = @(Grant-NodePilotPurgeAccess -Path $fixture `
            -TakeOwnership { param($ItemPath) $calls.Add("own:$ItemPath"); if ($ItemPath -like '*jwt-secret.key') { 1 } else { 0 } } `
            -GrantAdministrators { param($ItemPath) $calls.Add("grant:$ItemPath"); 0 })
        if ($failures.Count -ne 1 -or $failures[0] -notmatch 'takeown exited with 1' -or
            $calls.Contains("grant:$(Join-Path $fixture 'jwt-secret.key')")) {
            throw 'Deployment template check failed: a failed takeown must be reported and must skip the grant.'
        }
    }
    finally {
        $acl = Get-Acl -LiteralPath $locked
        [void]$acl.RemoveAccessRule($deny)
        Set-Acl -LiteralPath $locked -AclObject $acl
        Remove-Item -LiteralPath $fixture -Recurse -Force -ErrorAction SilentlyContinue
    }
    Write-Host '  OK  purge ownership is taken item by item without a localized answer and reports native failures' -ForegroundColor DarkGray
}

# A failed cleanup must stay repeatable: the marker and deploy\ are removed only after everything
# else is gone, and both setup uninstallers abort before Inno removes anything.
Assert-TextMatches -Name 'the uninstaller keeps the marker and its scripts while anything is left' `
    -Text $uninstallScript -Pattern '(?s)if \(\$installPathRemaining -or \$backupsRemaining -or \$dataPathRemaining\) \{.*?exit 1\s*\}.*?Remove-Item -LiteralPath \$recoveryHelperPath.*?Remove-Item -LiteralPath \$markerPath'
Assert-TextMatches -Name 'the uninstaller defers deploy\ while it empties the install directory' `
    -Text $uninstallScript -Pattern "\`$entry\.Name -eq \`$recoveryHelperName\) \{ continue \}"
Assert-TextMatches -Name 'a failed service deletion stops the uninstall before files are removed' `
    -Text $uninstallScript -Pattern '(?s)\$deleteExit -ne 0 -and \$deleteExit -ne 1072\) \{\s*throw'
# The setup runs the script hidden, so a stopped uninstall is diagnosable only from its transcript.
Assert-TextMatches -Name 'the uninstaller keeps a transcript until a clean run deletes it' `
    -Text $uninstallScript -Pattern '(?s)\$TranscriptPath = Join-Path \$env:TEMP ''nodepilot-server-uninstall\.log''\s*\r?\ntry \{ Start-Transcript -Path \$TranscriptPath.*?Write-Ok "Uninstall complete\."\s*\r?\ntry \{ Stop-Transcript \| Out-Null \} catch \{ \}\s*\r?\nRemove-Item -LiteralPath \$TranscriptPath'

# --- server setup wizard contracts -------------------------------------------------------------
# The Pascal side has no unit-test story at all, so what CAN be pinned statically is pinned here
# and the residual gap is written down in deploy/server/README.md rather than left implied.
$serverIss = Get-Content -LiteralPath $ServerIssPath -Raw

# [Run] cannot inspect an exit code, so provisioning must run from [Code].
Assert-TextDoesNotMatch -Name 'the server setup must not use a [Run] section' `
    -Text $serverIss -Pattern '(?mi)^\s*\[Run\]'
Assert-TextMatches -Name 'every Exec result is inspected' `
    -Text $serverIss -Pattern '(?m)ResultCode\s*<>\s*0'
# Abort in usUninstall is the one place Inno stops an uninstall before it removes files and the
# Apps & Features entry, with a non-zero exit code for /SILENT callers.
$serverUninstallStep = [regex]::Match($serverIss,
    '(?s)procedure CurUninstallStepChanged\(CurUninstallStep: TUninstallStep\);.*?\r?\nend;').Value
Assert-TextMatches -Name 'a failed server cleanup aborts the uninstall' `
    -Text $serverUninstallStep -Pattern '(?s)else if ResultCode <> 0 then\s*begin.*?Abort;\s*end;'
Assert-TextMatches -Name 'a failed server cleanup names the uninstall transcript' `
    -Text $serverUninstallStep -Pattern "(?s)else if ResultCode <> 0 then\s*begin.*?GetEnv\('TEMP'\) \+ '\\nodepilot-server-uninstall\.log'.*?Abort;"
Assert-TextMatches -Name 'a server cleanup that cannot start aborts the uninstall' `
    -Text $serverUninstallStep -Pattern "(?s)if not Exec\('powershell\.exe', Arguments.*?then\s*begin.*?Abort;\s*end"
Assert-TextMatches -Name 'a missing server cleanup script aborts while the installation marker exists' `
    -Text $serverUninstallStep -Pattern "(?s)if not FileExists\(ScriptPath\) then\s*begin\s*//[^\r\n]*\r?\n\s*//[^\r\n]*\r?\n\s*if not RegKeyExists\(HKLM64, 'SOFTWARE\\NodePilot\\Server'\) then Exit;.*?Abort;"

# Windows Server 2022 is build 20348. Copying the desktop installer's 22000 would make the SERVER
# setup refuse to run on the only operating system it targets.
Assert-TextMatches -Name 'the server setup runs on Windows Server 2022' `
    -Text $serverIss -Pattern '(?m)^MinVersion=10\.0\.20348\s*$'
Assert-TextDoesNotMatch -Name 'the server setup must not inherit the desktop Windows 11 floor' `
    -Text $serverIss -Pattern '(?m)^MinVersion=10\.0\.22000'
Assert-TextMatches -Name 'a failed setup leaves a log behind' `
    -Text $serverIss -Pattern '(?m)^SetupLogging=yes\s*$'
Assert-TextMatches -Name 'the setup requires elevation' `
    -Text $serverIss -Pattern '(?m)^PrivilegesRequired=admin\s*$'
Assert-TextMatches -Name 'the server setup installs a Start Menu shortcut for the switcher' `
    -Text $serverIss -Pattern '(?m)^Name:\s*"\{group\}\\NodePilot Switcher";\s*Filename:\s*"\{app\}\\tools\\switcher\\NodePilot\.Switcher\.exe"'
# The controls on the network and prerequisites pages are positioned once, at wizard construction,
# and carry no anchors. A resizable window would grow around them - the picker would stay where it
# was while the page around it got taller.
Assert-TextDoesNotMatch -Name 'the wizard window must not be resizable' `
    -Text $serverIss -Pattern '(?m)^WizardResizable=yes'

# Wizard branding. Both setups carry the NodePilot logo on the welcome/finished banner and in the
# header of the inner pages. The bitmaps are generated into the stage directory at build time, so
# the .iss reference and the build script's generator call have to stay together - a missing file
# is an Inno compile error, but a build script that stopped asking for them would be silent.
foreach ($branding in @(
    @{ Name = 'server'; Text = $serverIss },
    @{ Name = 'desktop'; Text = (Get-Content -LiteralPath $DesktopIssPath -Raw) })) {
    Assert-TextMatches -Name "the $($branding.Name) setup shows the logo on the welcome banner" `
        -Text $branding.Text -Pattern '(?m)^WizardImageFile=.+wizard-image-164x314\.bmp,'
    Assert-TextMatches -Name "the $($branding.Name) setup shows the logo in the page header" `
        -Text $branding.Text -Pattern '(?m)^WizardSmallImageFile=.+wizard-small-55x55\.bmp,'
}
Assert-TextMatches -Name 'the icon generator can write the wizard bitmaps' `
    -Text (Get-Content -LiteralPath (Join-Path (Split-Path -Parent $scriptDirectory) 'scripts\generate-desktop-icons.ps1') -Raw) `
    -Pattern '(?m)^\s*\[string\] \$WizardImageDirectory'
Assert-TextMatches -Name 'the server build generates the wizard bitmaps' `
    -Text (Get-Content -LiteralPath (Join-Path $scriptDirectory 'server\Build-ServerInstaller.ps1') -Raw) `
    -Pattern "'-WizardImageDirectory', \`$stage"
Assert-TextMatches -Name 'the desktop build generates the wizard bitmaps' `
    -Text (Get-Content -LiteralPath (Join-Path $scriptDirectory 'desktop\Build-DesktopInstaller.ps1') -Raw) `
    -Pattern '-WizardImageDirectory \$Stage'
# Measured on Inno 6.7.3: in ssPostInstall neither RaiseException nor Abort changes the exit code -
# a failed installation still reports 0. Under SCCM that is a deployment claiming success having
# installed nothing, which is the same silent-failure class the [Run] ban above exists to prevent.
# PrepareToInstall returns a message and exits 7.
Assert-TextMatches -Name 'the installation runs where failure can be signalled' `
    -Text $serverIss -Pattern '(?s)function PrepareToInstall.*-Mode Apply'
Assert-TextDoesNotMatch -Name 'the installation must not run in a step that swallows failures' `
    -Text $serverIss -Pattern '(?s)ssPostInstall[^;]*-Mode Apply'
# Everything used at runtime is extracted to {tmp}: the readiness page and PrepareToInstall both
# run before Inno has copied a single file, and 11 MB of redistributable has no business staying
# on the target afterwards either.
Assert-TextMatches -Name 'the runtime payload and artifact are temporary, never installed' `
    -Text $serverIss -Pattern '(?m)^Source:[^\r\n]*payload\\\*"[^\r\n]*dontcopy'
# Inno deduplicates identical source files, so a dontcopy entry and a DestDir entry pointing at
# the same file collapse into one and the dontcopy variant disappears. Keeping the two staging
# trees apart is what prevents that; a dontcopy entry reading from deploy\ would reintroduce it.
Assert-TextDoesNotMatch -Name 'the temporary payload must not share a source tree with the installed scripts' `
    -Text $serverIss -Pattern '(?m)^Source:[^\r\n]*deploy\\[^\r\n]*dontcopy'
# Measured on the lab host: Inno evaluates {code:...} in [UninstallRun] parameters at INSTALL time
# and freezes the result into unins000.dat, so an uninstall-time choice such as /PURGEDATA=1 can
# never reach the script through it - and like [Run] it cannot inspect an exit code either.
Assert-TextDoesNotMatch -Name 'the server setup must not use an [UninstallRun] section' `
    -Text $serverIss -Pattern '(?mi)^\s*\[UninstallRun\]'
Assert-TextMatches -Name 'uninstalling runs the deployment uninstaller from code' `
    -Text $serverIss -Pattern '(?s)usUninstall.*Uninstall-NodePilot\.ps1'
Assert-TextMatches -Name 'the purge switch is built at uninstall time' `
    -Text $serverIss -Pattern '(?s)usUninstall.*UninstallPurgeData then Switches'

# Everything below reads the Pascal with its comments removed. The rules these contracts pin are
# each stated, in words, in a comment a few lines above the code that implements them - and a
# contract that matches its own explanation measures nothing. Same trap Remove-CommentLines was
# written for; Pascal just spells the prefix '//'.
$serverIssCode = Remove-CommentLines -Text $serverIss -CommentPrefix '//'

# The uninstaller must remove the INSTALLATION, not merely the bookkeeping that says it exists.
# It ran with GetServiceName('') - which resolves to the literal 'NodePilot' in the uninstaller
# process, because ExistingServiceName is only ever set by DetectExistingInstallation() in Setup -
# and with {app}, which is where Inno put the uninstaller and NOT installPath when /ANSWERFILE
# supplied one. An install with a non-default service name or path was therefore "uninstalled"
# with exit 0 while the service, its firewall rule and every program file stayed put. -DataPath
# was not passed at all, so -PurgeData wiped the default directory or nothing.
# Patterns avoid quote characters entirely - the Pascal they match is full of them, and escaping
# both layers is how a contract ends up matching nothing.
Assert-TextMatches -Name 'the uninstall reads the installed service name from the marker' `
    -Text $serverIssCode `
    -Pattern '(?s)usUninstall[\s\S]*RegQueryStringValue\(HKLM64,[^)]*ServiceName'
Assert-TextMatches -Name 'the uninstall reads the installed path from the marker' `
    -Text $serverIssCode `
    -Pattern '(?s)usUninstall[\s\S]*RegQueryStringValue\(HKLM64,[^)]*InstallPath'
Assert-TextMatches -Name 'the uninstall passes the installed data path through' `
    -Text $serverIssCode -Pattern '(?s)usUninstall[\s\S]*-DataPath[\s\S]{0,40}InstalledDataPath'
Assert-TextDoesNotMatch -Name 'the uninstall must not pass the wizard default as the service name' `
    -Text $serverIssCode -Pattern '-ServiceName[\s\S]{0,24}GetServiceName'
Assert-TextDoesNotMatch -Name 'the uninstall must not pass {app} as the install path' `
    -Text $serverIssCode -Pattern '-InstallPath[\s\S]{0,24}ExpandConstant'

# Apps & Features must name the directory NodePilot is in, not the one the uninstaller landed in.
# With /ANSWERFILE the directory page never runs, so {app} keeps DefaultDirName while the adapter
# installs to the answer file's installPath - and Inno fills InstallLocation with {app}.
Assert-TextMatches -Name 'the ARP entry is corrected to the real install path' `
    -Text $serverIssCode `
    -Pattern '(?s)ssPostInstall[\s\S]{0,900}RegWriteStringValue\(HKLM64,[\s\S]{0,200}InstallLocation'
Assert-TextMatches -Name 'and it takes that path from the installer marker' `
    -Text $serverIssCode `
    -Pattern '(?s)ssPostInstall[\s\S]{0,600}RegQueryStringValue\(HKLM64,[^)]*InstallPath'

# /ANSWERFILE skips the mode page, so IsUpdateSelected() reads ModePage's hard default of 0
# ('update') and AnswerMode contradicts a file that says "mode": "install". Gating the silent
# provisioning run on AnswerMode alone therefore dropped every provisioning key - database, login,
# generated certificate, runtime - on any host that already carried a NodePilot installation.
Assert-TextMatches -Name 'an answer file reaches provisioning regardless of the unshown mode page' `
    -Text $serverIssCode `
    -Pattern '(?s)WizardSilent\(\) and \(\(AnswerFileOverride <> ..\)[\s\S]{0,40}AnswerMode = .install.'
Assert-TextDoesNotMatch -Name 'the silent provisioning gate must not rest on AnswerMode alone' `
    -Text $serverIssCode -Pattern 'WizardSilent\(\) and \(AnswerMode'

# A failed database provisioning exits 0 and reports itself inside provision.ini. The readiness
# page has always read that value and stopped; the silent path walked on to Apply and died in the
# SQL pre-flight instead, telling the operator to have a DBA create a login that was never the
# problem.
Assert-TextMatches -Name 'the silent path reads the provisioning verdict, not just the exit code' `
    -Text $serverIssCode `
    -Pattern '(?s)-Mode Provision[\s\S]{0,900}?GetIniString\([^)]*provision\.database[^)]*status'
# Uninstall preserves databases, including those provisioned by setup.
Assert-TextDoesNotMatch -Name 'the setup must not offer to drop the database' `
    -Text $serverIss -Pattern 'DROPDATABASE|DropDatabase|DROP DATABASE'
Assert-TextMatches -Name 'the uninstall says the database is left alone' `
    -Text $serverIss -Pattern '(?s)InitializeUninstall[\s\S]*?database is kept either way, including databases created by setup'
# Removal has to be offered where an operator lands, not only under Apps & Features. The mode
# page is the only screen a second run of the setup reliably shows, so the option lives there.
Assert-TextMatches -Name 'the mode page offers removal' `
    -Text $serverIss -Pattern "ModePage\.Add\('Remove NodePilot from this computer"

# --- readiness page presentation ----------------------------------------------------------------
Assert-TextDoesNotMatch -Name 'the setup script stays pure ASCII' -Text $serverIss -Pattern '[^\x00-\x7F]'
Assert-TextMatches -Name 'checks use a scrolling keyboard-accessible list' -Text $serverIss -Pattern 'CheckList := TNewListBox.Create'
Assert-TextMatches -Name 'checks have text status independent of colour' -Text $serverIss -Pattern "Mark := 'Needs attention'"
Assert-TextMatches -Name 'full details remain available for the selected check' -Text $serverIss -Pattern 'ExpandNewlines\(CheckDetails\[Index\]\)'
Assert-TextMatches -Name 'remediation is selectable and read-only' -Text $serverIss -Pattern 'RemediationBox.ReadOnly := True'
Assert-TextMatches -Name 'long remediation can scroll' -Text $serverIss -Pattern 'RemediationBox.ScrollBars := ssVertical'
Assert-TextMatches -Name 'fixes have their own explicit action' -Text $serverIss -Pattern 'ApplyButton.OnClick := @ApplyFixesClick'
Assert-TextMatches -Name 'unresolved blocking checks disable Next' -Text $serverIss -Pattern 'NextButton.Enabled := ProbeRan and \(not ProbeBlocking\)'
$nextStart = $serverIss.IndexOf('function NextButtonClick(')
$nextEnd = $serverIss.IndexOf('function OpenProcess(', $nextStart)
Assert-TextDoesNotMatch -Name 'Next never provisions the computer' -Text $serverIss.Substring($nextStart, $nextEnd - $nextStart) -Pattern '-Mode Provision'
# A ticked fix that Next would drop silently must stop the wizard on the readiness page.
$readinessNext = $serverIss.Substring($nextStart, $nextEnd - $nextStart)
$readinessNext = $readinessNext.Substring($readinessNext.IndexOf('if CurPageID = ReadinessPage.ID then'))
Assert-TextMatches -Name 'Next is blocked while an enabled fix is still ticked' -Text $readinessNext `
    -Pattern '(?s)if CheckFixes\[I\]\.Enabled and CheckFixes\[I\]\.Checked then.*?Apply the selected fixes first or clear them.*?Result := False;'


# --- certificate picker ---------------------------------------------------------------------------
$certComboStart = $serverIss.IndexOf('procedure CertComboChange(')
$loaderStart = $serverIss.IndexOf('procedure LoadCertificateList(')
$loaderEnd = $serverIss.IndexOf('procedure ApplyFixesClick(')
if ($certComboStart -lt 0 -or $loaderStart -le $certComboStart -or $loaderEnd -le $loaderStart) {
    throw 'Deployment template check failed: could not delimit the certificate picker.'
}
$certComboCode = $serverIss.Substring($certComboStart, $loaderStart - $certComboStart)
$loaderCode = $serverIss.Substring($loaderStart, $loaderEnd - $loaderStart)
Assert-TextMatches -Name 'certificate selection has a dedicated page' -Text $serverIss -Pattern 'CertificatePage := CreateInputQueryPage\(NetworkPage.ID'
Assert-TextMatches -Name 'picking a certificate fills the authoritative thumbprint' -Text $certComboCode -Pattern 'CertificatePage.Values\[0\] := CertThumbprints'
Assert-TextMatches -Name 'the certificate inventory reloads on the certificate page' -Text $serverIss -Pattern '(?s)CurPageID = CertificatePage.ID then.{0,120}LoadCertificateList'
$loaderCalls = @([regex]::Matches($serverIss, '(?m)^[ \t]+LoadCertificateList\(\);'))
if ($loaderCalls.Count -ne 1) { throw 'Certificate inventory must load once per page visit, never during silent setup.' }
Assert-TextDoesNotMatch -Name 'inventory failure preserves manual entry' -Text $loaderCode -Pattern 'MsgBox|RaiseException'
Assert-TextMatches -Name 'malformed inventory entries are not offered' -Text $loaderCode -Pattern 'Length\(Thumbprint\) <> 40'
Assert-TextMatches -Name 'certificate choices include their thumbprint' -Text $loaderCode -Pattern 'Entry := Subject \+ [^\r\n]*Thumbprint'


# --- the publisher of the artifact ----------------------------------------------------------------
# The page checked nine things and the installation died on a tenth: Install-NodePilot.ps1 verifies
# the artifact signature with the certificate chain included, so on a host that does not know the
# publisher every row went green and the install then failed at CheckSignature with exit code 4 and
# a rollback. The row has to exist, and the fix that has been sitting in the adapter all along has
# to be reachable from it.
Assert-TextMatches -Name 'the readiness page has a row for the artifact publisher' `
    -Text $serverIss -Pattern "CheckIds\[9\] := 'signer';"
Assert-TextMatches -Name 'the check array has room for that row' `
    -Text $serverIss -Pattern 'CheckCount = 10;'
# The answer file must preserve the operator's publisher-trust selection.
Assert-TextMatches -Name 'trusting the publisher follows the tick, not a constant' `
    -Text $serverIss -Pattern 'trustArtifactSigner[^\r\n]*JsonBool\(IsFixRequested\(''signer''\)\)'
Assert-TextDoesNotMatch -Name 'the publisher fix is not hard-wired off' `
    -Text $serverIss -Pattern '"trustArtifactSigner": false'
# The certificate was extracted in PrepareToInstall - after the readiness page had already run. A
# row that reads a file which does not exist yet reports a broken setup on every host.
# The page does not scroll, and the tenth row is the longest. Without a floor the fix checkbox of a
# wrapped row lands behind "Check again" - present, captioned, and impossible to tick, which is how
# the publisher fix reached the first machine that needed it.
Assert-TextMatches -Name 'a fix checkbox is never pushed below the buttons' `
    -Text $serverIss -Pattern 'CheckFixes\[I\].Top := CheckList.Top \+ CheckList.Height \+ ScaleY\(8\)'
# Counted first, because the guarantee is about the last box: N boxes need N strips above the
# buttons, and clamping them all to the same line would hide all but one.
Assert-TextMatches -Name 'the floor accounts for every fix that will be shown' `
    -Text $serverIss -Pattern 'CheckFixes\[I\].Visible := \(I = Index\) and CheckFixes\[I\].Enabled'
# The publisher row is a note now, not a gate - and a checkbox limited to red rows would have
# disappeared with the red. canAutoFix and the label stay the gate, so no row grows a box that has
# no fix behind it.
Assert-TextMatches -Name 'a yellow row can still carry its fix' `
    -Text $serverIss -Pattern "\(\(Status = 'Fail'\) or \(Status = 'Warn'\)\) and"
Assert-TextMatches -Name 'the publisher certificate is extracted before the readiness page' `
    -Text $serverIss `
    -Pattern "(?s)ExtractTemporaryFiles\('\*\.ps1'\)[\s\S]{0,500}ExtractTemporaryFile\('nodepilot-release-signing\.cer'\)"

# An empty field means "I have none yet", which is the answer a fresh host gives and the one the
# answer file has always accepted (Invoke-NodePilotSetup treats a thumbprint that is not 40 hex
# characters as "use the certificate the Provision step generated"). The page demanded 40
# characters unconditionally while its own error text said to leave the field as it is, so the
# prerequisite page that offers to create one could only be reached by inventing a thumbprint.
Assert-TextMatches -Name 'the TLS page lets an empty thumbprint through' `
    -Text $serverIss -Pattern "\(Thumbprint <> ''\) and \(Length\(Thumbprint\) <> 40\)"
# Nothing is waved through: the value still has to be a thumbprint if one is given at all, and the
# prerequisite page fails the certificate row - required, so Next stays blocked - either way.
Assert-TextMatches -Name 'a thumbprint that is given is still checked for length' `
    -Text $serverIss -Pattern "A certificate thumbprint must contain 40 hexadecimal characters"
Assert-TextMatches -Name 'having none selected is its own verdict, not a missing certificate' `
    -Text $preflightScript -Pattern "(?s)IsNullOrWhiteSpace\(\`$Thumbprint\)[\s\S]{0,600}No certificate selected"

# --- finish page ---------------------------------------------------------------------------------
# The adapter has written url / adminSetupToken / externalTriggerApiKey into result.ini since the
# wizard existed, and nothing ever read them back: the finish page showed Inno's stock "Setup has
# finished" and the operator was left without an address, a first-login token, or the API key -
# which is generated by the adapter, omitted from install-report.txt by design, and unrecoverable.
Assert-TextMatches -Name 'the finish page shows the address' `
    -Text $serverIss -Pattern "GetIniString\('result', 'url'"
Assert-TextMatches -Name 'the finish page shows the first-login token' `
    -Text $serverIss -Pattern "GetIniString\('result', 'adminSetupToken'"
Assert-TextMatches -Name 'the finish page shows the external-trigger API key' `
    -Text $serverIss -Pattern "GetIniString\('result', 'externalTriggerApiKey'"
# An unattended install creates the account itself; those credentials exist in the result file and
# in one ACL-protected file on disk, and nowhere else an operator would think to look.
Assert-TextMatches -Name 'the finish page shows the generated credentials' `
    -Text $serverIss -Pattern "GetIniString\('bootstrap', 'password'"
# Word wrap is off so the labelled columns line up, which makes a 64-character API key wider than
# the memo. Without a horizontal bar it is cut at the right edge and reads as a shorter key.
Assert-TextMatches -Name 'the finish memo can scroll to the end of a long value' `
    -Text $serverIss -Pattern 'FinishMemo\.ScrollBars := ssVertical'
Assert-TextMatches -Name 'the finish memo wraps long values without changing the saved summary' `
    -Text $serverIss -Pattern 'FinishMemo\.WordWrap := True'
# Measured, not assumed: a fixed offset below the label put the memo underneath the caption's last
# line as soon as the caption wrapped one line further than the author had in mind.
Assert-TextMatches -Name 'the finish memo is placed below the caption it follows' `
    -Text $serverIss -Pattern 'FinishMemo\.Top := WizardForm\.FinishedLabel\.Top \+ WizardForm\.FinishedLabel\.Height'
# The summary is assembled while result.ini still exists - DeinitializeSetup wipes the session
# directory, so reading it from the page handler would find nothing. Which FUNCTION each step
# lives in is the invariant; comparing file offsets would only measure declaration order, and
# CurPageChanged is declared above PrepareToInstall regardless of when either runs.
$prepareStart = $serverIss.IndexOf('function PrepareToInstall(')
$prepareEnd = $serverIss.IndexOf('function InitializeUninstall(', $prepareStart)
if ($prepareStart -lt 0 -or $prepareEnd -lt 0) {
    throw 'Deployment template check failed: could not delimit PrepareToInstall in the server setup.'
}
$prepareCode = $serverIss.Substring($prepareStart, $prepareEnd - $prepareStart)

Assert-TextMatches -Name 'the finish summary is built while the session still exists' `
    -Text $prepareCode -Pattern 'BuildFinishSummary\(ResultIni\)'

# A rolled-back run must never present values as if it had succeeded. Inside one function offsets
# do reflect execution order, so: the failure branch comes first, and it leaves. Anchored on the
# branch itself rather than on the first Exit; in the function - PrepareToInstall opens with an
# early Exit; for the session check, which would satisfy a naive ordering test without proving
# anything about the failure path.
$failBranchIndex = $prepareCode.IndexOf('if ResultCode <> 0 then')
$buildIndex = $prepareCode.IndexOf('BuildFinishSummary(ResultIni)')
if ($failBranchIndex -lt 0 -or $buildIndex -lt 0 -or $buildIndex -lt $failBranchIndex) {
    throw 'Deployment template check failed: the finish summary is built before the failure branch runs.'
}
Assert-TextMatches -Name 'a failed run leaves before the finish summary is built' `
    -Text $prepareCode.Substring($failBranchIndex, $buildIndex - $failBranchIndex) -Pattern '(?m)^\s*Exit;\s*$'

$pageChangedStart = $serverIss.IndexOf('procedure CurPageChanged(')
$pageChangedEnd = $serverIss.IndexOf('function ValidatePort(', $pageChangedStart)
if ($pageChangedStart -lt 0 -or $pageChangedEnd -lt 0) {
    throw 'Deployment template check failed: could not delimit CurPageChanged in the server setup.'
}
Assert-TextDoesNotMatch -Name 'the finish page reads no file of its own' `
    -Text $serverIss.Substring($pageChangedStart, $pageChangedEnd - $pageChangedStart) `
    -Pattern 'GetIniString'
# Sliced to the removal branch exactly, rather than bounded by a character count. A window wide
# enough to cover the branch also reaches the /FULLREINSTALL confirmation that follows it, and
# PowerShell's -match is case-insensitive, so a bounded pattern for "must not ask about purging"
# also matched the branch's own help text naming the -PurgeData switch. Both are false positives
# about neighbouring text rather than statements about this branch.
$removalStart = $serverIss.IndexOf('ModePage.SelectedValueIndex = 2')
$removalEnd = $serverIss.IndexOf('ModePage.SelectedValueIndex = 1', $removalStart)
if ($removalStart -lt 0 -or $removalEnd -lt 0) {
    throw 'Deployment template check failed: could not delimit the removal branch in the server setup.'
}
$removalBranch = $serverIss.Substring($removalStart, $removalEnd - $removalStart)

Assert-TextMatches -Name 'choosing removal hands off to the registered uninstaller' `
    -Text $removalBranch -Pattern 'Exec\(UninstPath'
# The uninstaller owns the keep-or-delete-the-data-directory question. A second yes/no here would
# put two prompts behind one decision, which is how operators learn to click prompts away.
Assert-TextDoesNotMatch -Name 'the removal branch must not ask its own yes/no question' `
    -Text $removalBranch -Pattern 'MB_YESNO'
# Without this the handoff pops "are you sure you want to cancel?" for an abort nobody requested.
Assert-TextMatches -Name 'the uninstall handoff suppresses the cancel confirmation' `
    -Text $serverIss -Pattern '(?s)procedure CancelButtonClick[\s\S]{0,400}UninstallHandoff then[\s\S]{0,80}Confirm := False'
# Silently pinning a publisher the operator never saw would be worse than today's explicit
# -TrustedArtifactSignerThumbprint parameter.
Assert-TextMatches -Name 'the pinned signer thumbprint is compiled in' `
    -Text $serverIss -Pattern '\{#SignerThumbprint\}'
# A full re-setup issues a NEW External-Trigger API key and the old one is unrecoverable. That
# needs a confirmation, not a line of body text.
# Bounded, not (?s).* - the file grew a second mbConfirmation for the uninstall question, and an
# unbounded pattern happily spanned to that one, so the check passed even with this confirmation
# downgraded to an OK box. Caught by the mutation harness, which is the point of it.
Assert-TextMatches -Name 'a full re-setup warns that the API key changes' `
    -Text $serverIss -Pattern 'External-Trigger API key[\s\S]{0,400}mbConfirmation, MB_YESNO\) = IDYES'
# The answer file holds the database password; a cancelled wizard must not leave it behind.
Assert-TextMatches -Name 'cancelling the wizard still cleans up the session' `
    -Text $serverIss -Pattern '(?s)procedure DeinitializeSetup.*-Mode Cleanup'
# Unattended deployment (SCCM, GPO) is one of the three reasons the answer file is a file rather
# than a command line - a [SecureString] password cannot be passed as an argument at all.
Assert-TextMatches -Name 'the wizard accepts an externally supplied answer file' `
    -Text $serverIss -Pattern '\{param:ANSWERFILE\|\}'

# The readiness page and PrepareToInstall both run BEFORE [Files] is copied, so an adapter path
# under {app} does not exist yet. Observed on the lab host as a bare "PrepareToInstall failed".
$adapterPathFunction = [regex]::Match($serverIss, '(?s)function AdapterPath\(\).*?\bend;')
if (-not $adapterPathFunction.Success) {
    throw 'Deployment template check failed: could not locate AdapterPath() in the server setup script.'
}
Assert-TextMatches -Name 'the adapter is run from the temporary extraction directory' `
    -Text $adapterPathFunction.Value -Pattern "ExpandConstant\('\{tmp\}"
Assert-TextDoesNotMatch -Name 'the adapter path must not point into the not-yet-installed app directory' `
    -Text $adapterPathFunction.Value -Pattern '\{app\}'
Assert-TextMatches -Name 'the scripts are extracted before the wizard uses them' `
    -Text $serverIss -Pattern "ExtractTemporaryFiles\('\*\.ps1'\)"

# Inno inserts a wizard page directly AFTER the ID it is anchored to, so two pages sharing an
# anchor come out in reverse creation order - and any page anchored to the earlier of the two then
# lands in front of the later one. Anchoring both the SQL and the PostgreSQL page to the provider
# page produced Provider -> Postgres -> Network -> Prerequisites -> Sql: the SQL page sat after the
# page that reads its values, so it was never shown and its fields kept their defaults. Every page
# must therefore be anchored to a DISTINCT predecessor.
$pageAnchors = @([regex]::Matches($serverIss, 'Create(?:InputQuery|InputOption|Custom)Page\(\s*([A-Za-z0-9_]+(?:\.ID)?)') |
    ForEach-Object { $_.Groups[1].Value })
$duplicateAnchors = @($pageAnchors | Group-Object | Where-Object { $_.Count -gt 1 })
if ($duplicateAnchors.Count -gt 0) {
    throw ("Deployment template check failed: wizard pages share an anchor (" +
           ($duplicateAnchors.Name -join ', ') +
           '). Inno inserts each page directly after its anchor, so sharing one silently reorders ' +
           'the wizard - anchor every page to the one created before it.')
}

# An input page offers 309 pixels of surface and each label+edit pair costs 54, so the sixth field
# is laid out at 337 and simply is not drawn. Measured, not estimated. The page does not scroll and
# gives no indication that anything is missing: the PostgreSQL page's root-certificate field was
# invisible, and setup then failed on a value the operator was never shown a box for.
$queryPageNames = @([regex]::Matches($serverIss, '(?m)^\s*([A-Za-z0-9_, ]+):\s*TInputQueryWizardPage;') |
    ForEach-Object { $_.Groups[1].Value -split ',' } |
    ForEach-Object { $_.Trim() } |
    Where-Object { $_ })
if ($queryPageNames.Count -eq 0) {
    throw 'Deployment template check failed: could not find any TInputQueryWizardPage declarations in the server setup script.'
}
$fieldCounts = @{}
foreach ($match in [regex]::Matches($serverIss, '(?m)^\s*([A-Za-z0-9_]+)\.Add\(')) {
    $pageName = $match.Groups[1].Value
    if ($queryPageNames -notcontains $pageName) { continue }
    if (-not $fieldCounts.ContainsKey($pageName)) { $fieldCounts[$pageName] = 0 }
    $fieldCounts[$pageName]++
}
$overfullPages = @($fieldCounts.GetEnumerator() | Where-Object { $_.Value -gt 5 })
if ($overfullPages.Count -gt 0) {
    throw ('Deployment template check failed: wizard input page(s) with more than five fields (' +
           (($overfullPages | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ', ') +
           '). Only five label+edit pairs fit on an Inno input page; the rest are laid out below ' +
           'the visible surface and the page does not scroll. Split the page.')
}

# --- listen-port pre-flight ------------------------------------------------------------------
# Added after a lab install died on it: Kestrel could not bind port 80, which HTTP.SYS reserves on
# any host running IIS, so the service crashed at startup and the operator watched a 180-second
# health probe expire followed by a rollback. The checks covered .NET, the certificate, the gMSA and
# the database - everything except whether the thing could listen.
Assert-TextMatches -Name 'the pre-flight checks whether the ports can be bound' `
    -Text $preflightStripped -Pattern '(?s)function Invoke-NodePilotPreflight[\s\S]*?Test-NodePilotListenPorts'
# 10013 is not "in use" - Windows returns it for a reservation with no listener behind it, so a
# message about a busy port would send the operator hunting a process that does not exist.
Assert-TextMatches -Name 'a reserved port is told apart from an occupied one' `
    -Text $preflightStripped -Pattern 'SocketError\]::AccessDenied'
# The other face of the same reservation, and the one the lab host actually shows: HTTP.SYS holds
# the listener in the kernel, so it surfaces as PID 4 rather than as a bind failure. "In use by
# System (PID 4)" is true and sends the operator after a process nobody can stop.
Assert-TextMatches -Name 'a kernel-held port is not reported as an ordinary process' `
    -Text $preflightStripped -Pattern 'OwningProcess -le 4'
# Kestrel binds the wildcard address - the crash came out of AnyIPListenOptions.BindAsync. Probing
# loopback would pass on a port that is reserved on 0.0.0.0.
Assert-TextMatches -Name 'the port probe binds the address Kestrel binds' `
    -Text $preflightStripped -Pattern 'IPAddress\]::Any'
# A probe, not a change: it runs again on every click of "Check again".
Assert-TextMatches -Name 'the port probe releases what it binds' `
    -Text $preflightStripped -Pattern 'try \{ \$probe\.Start\(\) \} finally \{ \$probe\.Stop\(\) \}'
# The wizard reads a fixed list of check ids; a check the adapter reports and the page never asks
# for is invisible, which is indistinguishable from not having written it.
Assert-TextMatches -Name 'the readiness page asks for the port check' `
    -Text $serverIss -Pattern "CheckIds\[\d\] := 'ports';"

# --- certificate validity and naming -------------------------------------------------------------
# A certificate outside its validity window is reported, not refused: Kestrel binds by thumbprint
# and never reads NotAfter, so the service starts either way and the certificate can be swapped
# afterwards with a store import and a restart.
# Sliced to the TLS verdict, because the publisher certificate is checked for validity too and an
# expired SIGNING certificate must keep aborting - the signature would be rejected and nothing would
# install. A pattern matched against the whole file would relax that one by accident.
$certVerdictStart = $preflightStripped.IndexOf('function New-NodePilotCertificateVerdict')
$certVerdictEnd = if ($certVerdictStart -ge 0) {
    $preflightStripped.IndexOf("`nfunction ", $certVerdictStart + 40)
} else { -1 }
if ($certVerdictStart -lt 0 -or $certVerdictEnd -le $certVerdictStart) {
    throw 'Deployment template check failed: could not delimit New-NodePilotCertificateVerdict.'
}
$certVerdict = $preflightStripped.Substring($certVerdictStart, $certVerdictEnd - $certVerdictStart)
# '$Now)' and not '$Now', so these do not also match the expiring-soon branch in the same function,
# which compares against $Now.AddDays(30) and must keep passing.
Assert-TextMatches -Name 'an expired certificate warns without blocking the install' `
    -Text $certVerdict -Pattern "(?s)NotAfter -lt \`$Now\)[\s\S]{0,300}Status 'Warn'"
Assert-TextMatches -Name 'a certificate that is not valid yet warns too' `
    -Text $certVerdict -Pattern "(?s)NotBefore -gt \`$Now\)[\s\S]{0,300}Status 'Warn'"
# Only Fail plus Required aborts, so what must not come back here is Fail. -Required stays on both,
# as on every other branch of this check.
Assert-TextDoesNotMatch -Name 'neither validity branch aborts the install any more' `
    -Text $certVerdict -Pattern "(?s)Not(After -lt|Before -gt) \`$Now\)[\s\S]{0,300}Status 'Fail'"
# The publisher certificate is the opposite case and must not drift with it.
Assert-TextMatches -Name 'an out-of-date publisher certificate still aborts' `
    -Text $preflightStripped `
    -Pattern "(?s)NotBefore -gt \`$now\b[\s\S]{0,400}Status 'Fail' -Required \`$true"
# X509Extension.Format() renders "DNS Name=" in the machine's UI language. A parser built on it
# works on an English host and silently finds nothing on a German one - which would report every
# certificate as naming nothing. PowerShell's certificate provider hands over the decoded list.
Assert-TextMatches -Name 'the name check reads DnsNameList, not the formatted extension' `
    -Text $preflightStripped -Pattern 'DnsNameList'
Assert-TextDoesNotMatch -Name 'the name check never parses a localised extension dump' `
    -Text $preflightStripped -Pattern 'Extensions[\s\S]{0,80}\.Format\('
# Both callers have to hand the name over or the comparison silently has nothing to compare to
# and every certificate passes.
Assert-TextMatches -Name 'the installer tells the pre-flight which host name it is installing for' `
    -Text $installerScript -Pattern '(?s)Invoke-NodePilotPreflight[\s\S]{0,400}-PublicHostname \$PublicHostname'

# --- the PostgreSQL row and its fix ---------------------------------------------------------------
# The TCP probe could only ever report that the port answered. On SQL Server the gap is covered by
# Windows auth - the pre-flight connects as somebody real - but PostgreSQL has no such fallback, so
# a missing role or a mistyped password looked exactly like a healthy install right up to the point
# where the service started and the installer rolled it back 180 seconds later.
Assert-TextMatches -Name 'the Postgres row logs in rather than only probing the port' `
    -Text $preflightStripped -Pattern 'Invoke-NodePilotPsqlLogin'
# Same TLS shape as the runtime. A login that succeeds over a laxer path is a success the service
# cannot repeat - the reason the SQL probe pins the certificate host name too.
Assert-TextMatches -Name 'the Postgres login probe verifies the server certificate' `
    -Text $preflightStripped -Pattern "PGSSLMODE\s*=\s*'verify-full'"
# Determine missing roles and databases from the catalog because psql messages are localized.
Assert-TextMatches -Name 'the Postgres cause comes from the catalogue' `
    -Text $preflightStripped -Pattern '(?s)pg_roles WHERE rolname[\s\S]{0,200}pg_database WHERE datname'
Assert-TextDoesNotMatch -Name 'the Postgres cause is never parsed out of a localised message' `
    -Text $preflightStripped -Pattern '\$psqlError\s+-match'
# "Could not find out" is a different answer from "they are not there": offering to create a role
# because the superuser password was wrong is the worse of the two mistakes.
Assert-TextMatches -Name 'an unusable superuser connection reports nothing rather than guessing' `
    -Text $preflightStripped -Pattern '(?s)if \(-not \$result\.Succeeded\) \{ return \$null \}'
# The statement goes in on stdin. CREATE ROLE carries the new role's password, and an argument is
# readable in the process list by every user on the machine for as long as the call runs.
Assert-TextMatches -Name 'psql reads its statement from stdin' `
    -Text $preflightStripped -Pattern '\$startInfo\.RedirectStandardInput = \$true'
Assert-TextDoesNotMatch -Name 'no SQL is ever passed to psql as an argument' `
    -Text $preflightStripped -Pattern "'-c',|'-tAc'"
# The password must not travel on the command line, where the process list exposes it to anyone on
# the machine for the lifetime of the call. It goes into the child process's own environment block,
# which also keeps it out of this process where anything else could read it back.
Assert-TextMatches -Name 'the Postgres password travels in the environment, not the argument list' `
    -Text $preflightStripped -Pattern 'PGPASSWORD\s*=\s*\$Secret'
Assert-TextMatches -Name 'the secret goes to the child process only' `
    -Text $preflightStripped -Pattern '\$startInfo\.EnvironmentVariables\[\$name\]'
Assert-TextDoesNotMatch -Name 'psql secrets never touch the installing process environment' `
    -Text $preflightStripped -Pattern "\[Environment\]::SetEnvironmentVariable\('PG"
# NOTHING IN Preflight.ps1 MAY MUTATE. That rule does not stop at PowerShell cmdlets: a psql -c
# with DDL in it would sail past the AST check above, and it would run again on every click of
# "Check again".
$psqlLoginStart = $preflightStripped.IndexOf('function Invoke-NodePilotPsqlLogin')
if ($psqlLoginStart -lt 0) {
    throw 'Deployment template check failed: could not locate the Postgres login probe.'
}
Assert-TextDoesNotMatch -Name 'the Postgres probe issues no DDL' `
    -Text $preflightStripped.Substring($psqlLoginStart) `
    -Pattern 'CREATE\s+(ROLE|DATABASE|USER)|ALTER\s+(ROLE|DATABASE)|DROP\s+'

$postgresProvision = Remove-CommentLines -Text (Get-Content -LiteralPath $PostgresProvisionScriptPath -Raw)
# Degrade before mutating, not during: without CREATEROLE and CREATEDB the script hands over the
# statements instead of half-applying them. Enforced by position, because a gate that runs after
# the first CREATE is not a gate.
$gateIndex = $postgresProvision.IndexOf('rolcreaterole')
$firstCreate = $postgresProvision.IndexOf('CREATE ROLE')
if ($gateIndex -lt 0 -or $firstCreate -lt 0 -or $gateIndex -gt $firstCreate) {
    throw ('Deployment template check failed: the PostgreSQL provisioning runs a CREATE before it ' +
           'checks whether it may. Nothing must be changed on a server the credentials cannot act on.')
}
# Through the shared builder, which the contract above pins to verify-full. A fix that reaches the
# server over a laxer TLS path than the runtime will use has proven nothing about the runtime.
Assert-TextMatches -Name 'the PostgreSQL provisioning connects the way the runtime does' `
    -Text $postgresProvision -Pattern 'Get-NodePilotPsqlEnvironment'
Assert-TextDoesNotMatch -Name 'the provisioning does not build its own connection settings' `
    -Text $postgresProvision -Pattern "SetEnvironmentVariable\('PG|PGSSLMODE\s*="
Assert-TextMatches -Name 'psql is never allowed to prompt' -Text $postgresProvision -Pattern "'-w'"
Assert-TextMatches -Name 'a failing statement is an exit code, not a message' `
    -Text $postgresProvision -Pattern "ON_ERROR_STOP=1"
# Resetting an existing role's password would hide the operator's typo AND lock out anything else
# using that role. A password that does not authenticate is reported, never healed.
Assert-TextDoesNotMatch -Name 'an existing role keeps the password the server already has' `
    -Text $postgresProvision -Pattern 'ALTER\s+ROLE[^\r\n]*PASSWORD'
# Same for a database that exists and belongs to somebody else.
Assert-TextDoesNotMatch -Name 'an existing database keeps its owner' `
    -Text $postgresProvision -Pattern 'ALTER\s+DATABASE[^\r\n]*OWNER'
# CREATE ROLE carries the new role's password. As an argument it would sit in the process list for
# every user on the machine to read for as long as the call runs.
Assert-TextDoesNotMatch -Name 'the new role password never appears in an argument list' `
    -Text $postgresProvision -Pattern "'-c'"
Assert-TextMatches -Name 'the provisioning sends its statements on stdin' `
    -Text $postgresProvision -Pattern '-Sql "\$Sql;"'

$serverBuild = Remove-CommentLines -Text (Get-Content -LiteralPath $ServerBuildScriptPath -Raw)
Assert-TextMatches -Name 'server installer rejects a pre-fetched runtime below 10.0.11' `
    -Text $serverBuild -Pattern "MinimumRuntimeVersion\s*=\s*\[version\]'10\.0\.11'"
Assert-TextMatches -Name 'server installer validates the staged runtime filename version' `
    -Text $serverBuild -Pattern '\$stagedVersion\s+-lt\s+\$MinimumRuntimeVersion'
# Both packages are staged and both are checked. aspnetcore-runtime-*.exe carries only
# Microsoft.AspNetCore.App; shipping it alone is what left a bare server with no dotnet host while
# the provisioning run reported success.
Assert-TextMatches -Name 'the server installer stages the .NET host as well' `
    -Text $serverBuild -Pattern "Pattern = 'dotnet-runtime-\*\.exe'"
Assert-TextMatches -Name 'the server installer stages the ASP.NET Core framework as well' `
    -Text $serverBuild -Pattern "Pattern = 'aspnetcore-runtime-\*\.exe'"
Assert-TextMatches -Name 'both staged runtime file names reach the compiler' `
    -Text $serverBuild -Pattern '/DHostRuntimeFileName='
# The client, not the distribution: a stock bin folder is 57 MB, of which 27 MB is ICU and 8 MB is
# wxWidgets for pgAdmin, none of it reachable from psql. The seven files come off psql's own import
# table.
Assert-TextMatches -Name 'the build stages the psql client rather than the whole bin folder' `
    -Text $serverBuild -Pattern "(?s)pgClientFiles = @\([\s\S]{0,400}'LIBPQ\.dll'"
Assert-TextDoesNotMatch -Name 'the build does not sweep in the whole PostgreSQL bin folder' `
    -Text $serverBuild -Pattern "Join-Path \`$pgBin '\*'|bin\\\\\*"
# Optional, unlike the desktop build. Without it the installer is built exactly as before and the
# readiness page says the fix is unavailable, rather than the build failing on a machine that has
# no EDB distribution on it.
Assert-TextMatches -Name 'the PostgreSQL binaries stay an optional build input' `
    -Text $serverBuild -Pattern '(?s)IsNullOrWhiteSpace\(\$PgBinariesPath\)[\s\S]{0,200}skipped'

# --- the service identity's access to the database -----------------------------------------------
# This was a caveat printed unconditionally: correct advice, no information, and shown just as
# loudly on the hosts where the grant was already in place. A sentence nobody can act on trains
# people to skip the page. It is a query now.
$serviceLoginStart = $preflightStripped.IndexOf('function Test-NodePilotSqlServiceLogin')
$serviceLoginEnd = $preflightStripped.IndexOf('function Test-NodePilotSqlTds8Support', $serviceLoginStart)
if ($serviceLoginStart -lt 0 -or $serviceLoginEnd -le $serviceLoginStart) {
    throw 'Deployment template check failed: could not delimit Test-NodePilotSqlServiceLogin.'
}
$serviceLoginCode = $preflightStripped.Substring($serviceLoginStart, $serviceLoginEnd - $serviceLoginStart)
Assert-TextMatches -Name 'the service-login check actually asks the server' `
    -Text $serviceLoginCode -Pattern 'ExecuteReader\(\)'
Assert-TextMatches -Name 'the service-login check resolves the login through to db_owner' `
    -Text $serviceLoginCode -Pattern "(?s)sys\.server_principals[\s\S]{0,400}sys\.database_principals[\s\S]{0,400}IS_ROLEMEMBER"
# The principal comes from the caller's answer file. Interpolating it into the batch would put a
# text box on the far side of a SQL parser; the read path has no reason to go near that.
Assert-TextMatches -Name 'the probed principal is a parameter, not interpolated' `
    -Text $serviceLoginCode -Pattern "Parameters\.Add\('@principal'"
# Both identities, not just LocalSystem. The 503 this predicts does not care whether the service
# runs as a computer account or as a gMSA, and while this was a printed caveat there was nothing
# useful to say about a gMSA that the gMSA check had not already said.
Assert-TextMatches -Name 'the service-login check runs for the gMSA as well' `
    -Text $preflightStripped `
    -Pattern '(?s)Test-NodePilotSqlServiceLogin -Principal \$SqlPrincipal'
# Auto-fixes are looked up by check id, never by position. Reading CheckFixes[5] for the database
# fix was correct until the port check was inserted at index 2 and pushed every later row down by
# one: the tick then landed on a row that offers no fix, the answer file said false, provisioning
# did nothing and exited 0, and the wizard re-probed to the same red line. Nothing failed, so
# nothing was reported - "I tick it, I press Next, nothing happens".
# Checked against the code with the '//' comments removed - the comment explaining this rule names
# the very expression it bans, which is the trap this file has fallen into four times before.
Assert-TextDoesNotMatch -Name 'auto-fixes are never read by position' `
    -Text (Remove-CommentLines -Text $serverIss -CommentPrefix '//') -Pattern 'CheckFixes\[\d'
# The other half of the same trap: a mistyped id silently answers "not requested", which looks
# exactly like an operator who ticked nothing.
$referencedFixIds = @([regex]::Matches($serverIss, "IsFixRequested\('([^']+)'\)") |
    ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique)
if ($referencedFixIds.Count -eq 0) {
    throw 'Deployment template check failed: no auto-fix is looked up by id; the wizard cannot request one.'
}
foreach ($fixId in $referencedFixIds) {
    if ($serverIss -notmatch [regex]::Escape("] := '$fixId';")) {
        throw ("Deployment template check failed: the wizard asks for auto-fix '$fixId', which is " +
               'not one of the check ids. The lookup would answer "not requested" and the fix ' +
               'would never run.')
    }
}

# A provisioning run that changes nothing exits 0 like a successful one, and a run that declines to
# act (no sysadmin) does too - the outcome is in the result file, not the exit code. Without both of
# these the wizard re-probes to the same red line and says nothing, which is what made the fixed
# index above invisible for a whole build.
$fixStart = $serverIss.IndexOf('if WantsFix then')
$fixEnd = $serverIss.IndexOf('// Never assume a fix worked.', $fixStart)
if ($fixStart -lt 0 -or $fixEnd -le $fixStart) {
    throw 'Deployment template check failed: could not delimit the auto-fix branch in the server setup.'
}
$fixBranch = $serverIss.Substring($fixStart, $fixEnd - $fixStart)
Assert-TextMatches -Name 'a provisioning run that changed nothing says so' `
    -Text $fixBranch -Pattern "(?s)actionsPerformed[\s\S]{0,200}MsgBox"
Assert-TextMatches -Name 'a database that could not be prepared says why' `
    -Text $fixBranch -Pattern "(?s)GetIniString\('provision\.database', 'status'[\s\S]{0,400}MsgBox"
# A tick is spent by the attempt, not by its success. Left set, a fix that keeps failing - no
# permission on the SQL Server is the realistic one - runs again on every Next and returns to this
# page every time, and the only way forward is to spot the box and clear it by hand.
Assert-TextMatches -Name 'a provisioning run clears the ticks it acted on' `
    -Text $fixBranch -Pattern 'CheckFixes\[I\]\.Checked := False'

# Granting the service identity access to a database that already exists is part of installing, so
# that one row arrives ticked and Next does it. Applied ONCE per run: the probe runs again after
# every attempt, and a default that came back each time would re-tick a box the operator had just
# cleared - Next would run the same failing fix again and never leave the page.
Assert-TextMatches -Name 'a pre-ticked fix is defaulted only once' `
    -Text $serverIss -Pattern '(?s)not CheckFixDefaulted\[I\][\s\S]{0,300}CheckFixDefaulted\[I\] := True'
Assert-TextMatches -Name 'the pre-tick comes from the adapter, not from the wizard' `
    -Text $serverIss -Pattern "'autoFixDefault', '0', Ini\) = '1'"
# Two rows can ask for the same provisioning run. Provision-NodePilotDatabase.ps1 is
# existence-guarded end to end, so one run covers "nothing exists yet" and "everything exists
# except the service identity's grant" without being told which it is - but only if the wizard
# actually forwards the second row's tick.
Assert-TextMatches -Name 'either database row can request the provisioning run' `
    -Text $serverIss -Pattern "IsFixRequested\('database'\) or IsFixRequested\('databaseServiceLogin'\)"

# The probe file carries no fix flags - it is a question, not an instruction - but it MUST carry
# the PostgreSQL superuser, because whether those credentials exist is what decides if the row may
# offer a fix at all. Without them the probe reports "role missing" and never shows the checkbox
# that would create it.
Assert-TextMatches -Name 'the probe knows whether Postgres provisioning is even possible' `
    -Text $serverIss -Pattern "(?s)if ForProbe and \(not IsSqlServerSelected\(\)\)[\s\S]{0,400}postgresSuperUser"
# Extraction is lazy - eight megabytes an installation onto SQL Server never touches - so every
# path that needs the client has to ask for it. Missing on any one of them, the adapter finds no
# psql and silently degrades to the old TCP-only answer.
Assert-TextMatches -Name 'the readiness probe extracts the Postgres client first' `
    -Text $serverIss -Pattern '(?s)if not IsSqlServerSelected\(\) then EnsurePgClient\(\);[\s\S]{0,200}WriteAnswerFile\(.install., True\)'
Assert-TextMatches -Name 'the auto-fix run extracts it too' `
    -Text $serverIss -Pattern '(?s)if WantsFix then[\s\S]{0,200}EnsurePgClient\(\)'
Assert-TextMatches -Name 'and so does the unattended path, which never sees a page' `
    -Text $serverIss -Pattern '(?s)WizardSilent\(\) and \(\(AnswerFileOverride[\s\S]{0,400}EnsurePgClient\(\)'
# ExtractTemporaryFiles matches against the full destination path: a bare 'psql.exe' finds nothing,
# and the surrounding try/except turned that into a setup that never had a client.
Assert-TextMatches -Name 'the Postgres client is extracted with a leading wildcard' `
    -Text $serverIss -Pattern "ExtractTemporaryFiles\('\*psql\.exe'\)"
Assert-TextDoesNotMatch -Name 'no ExtractTemporaryFiles call uses a bare file name' `
    -Text $serverIss -Pattern "ExtractTemporaryFiles\('[^*'][^']*'\)"

# The runtime fix is offered on the readiness page, before PrepareToInstall has extracted the
# dontcopy payload. Checking only that the runtime is extracted somewhere misses that ordering bug:
# the adapter can be asked to install a file that does not exist in {tmp} yet. Pin both provisioning
# call sites to an extraction in their own execution path and before the adapter is launched.
$interactiveProvisionStart = $serverIss.IndexOf('if WantsFix then')
$interactiveProvisionEnd = $serverIss.IndexOf("DbStatus := GetIniString('provision.database'", $interactiveProvisionStart)
if ($interactiveProvisionStart -lt 0 -or $interactiveProvisionEnd -lt 0) {
    throw 'Deployment template check failed: could not locate the interactive provisioning block.'
}

$interactiveProvisionBlock = $serverIss.Substring(
    $interactiveProvisionStart,
    $interactiveProvisionEnd - $interactiveProvisionStart)
$interactiveRuntimeIndex = $interactiveProvisionBlock.IndexOf('EnsureRuntimePayload();')
$interactiveRunIndex = $interactiveProvisionBlock.IndexOf("RunAdapterWithProgress('-Mode Provision")
if ($interactiveRuntimeIndex -lt 0 -or $interactiveRunIndex -lt 0 -or
    $interactiveRuntimeIndex -gt $interactiveRunIndex) {
    throw ('Deployment template check failed: the interactive auto-fix does not extract the ' +
           'bundled runtime before launching provisioning.')
}

$silentProvisionStart = $serverIss.IndexOf(
    "if WizardSilent() and ((AnswerFileOverride <> '') or (AnswerMode = 'install')) then")
$silentProvisionEnd = $serverIss.IndexOf("Arguments := '-Mode Apply'", $silentProvisionStart)
if ($silentProvisionStart -lt 0 -or $silentProvisionEnd -lt 0) {
    throw 'Deployment template check failed: could not locate the silent provisioning block.'
}
$silentProvisionBlock = $serverIss.Substring(
    $silentProvisionStart,
    $silentProvisionEnd - $silentProvisionStart)
$silentRuntimeIndex = $silentProvisionBlock.IndexOf('EnsureRuntimePayload();')
$silentRunIndex = $silentProvisionBlock.IndexOf("RunPowerShell('-Mode Provision")
if ($silentRuntimeIndex -lt 0 -or $silentRunIndex -lt 0 -or $silentRuntimeIndex -gt $silentRunIndex) {
    throw ('Deployment template check failed: silent provisioning does not extract the bundled ' +
           'runtime before launching the adapter.')
}

# The readiness page is the ONLY thing that ever ran that provisioning, and /ANSWERFILE skips every
# wizard page. Without a silent equivalent the provisioning keys are dead weight in an unattended
# file - accepted, validated, then ignored - which is how a fleet rollout ends up with a service
# that starts and answers 503 because the computer account was never granted db_owner.
Assert-TextMatches -Name 'a silent install runs the provisioning its answer file asks for' `
    -Text $serverIss -Pattern '(?s)WizardSilent\(\) and \(\(AnswerFileOverride[\s\S]{0,700}-Mode Provision'
# Before the install, not after it: everything provisioning does - the runtime, the certificate,
# the database grant - is a precondition of the install rather than a follow-up to it.
$silentProvisionIndex = $serverIss.IndexOf("WizardSilent() and ((AnswerFileOverride <> '')")
$applyIndex = $serverIss.IndexOf("Arguments := '-Mode Apply'")
if ($silentProvisionIndex -lt 0 -or $applyIndex -lt 0 -or $silentProvisionIndex -gt $applyIndex) {
    throw ('Deployment template check failed: the silent provisioning step does not run before ' +
           'the install it is a precondition of.')
}

$declaredCheckCount = [int]([regex]::Match($serverIss, 'CheckCount\s*=\s*(\d+)').Groups[1].Value)
$assignedCheckIds = @([regex]::Matches($serverIss, "CheckIds\[\d+\] := '")).Count
if ($declaredCheckCount -ne $assignedCheckIds) {
    throw ("Deployment template check failed: CheckCount is $declaredCheckCount but $assignedCheckIds " +
           'check ids are assigned. The array is fixed-size, so a mismatch either drops the last ' +
           'check from the page or reads past the end of the array.')
}

# --- installation progress -------------------------------------------------------------------
$progressHelper = Get-Content -LiteralPath (Join-Path $scriptDirectory 'DeploymentProgress.ps1') -Raw
foreach ($entryPoint in @($installerScript, (Get-Content -LiteralPath $UpdateScriptPath -Raw))) {
    Assert-TextMatches -Name 'deployment reports progress through a structured callback' -Text $entryPoint -Pattern 'Send-NodePilotProgress -Callback \$ProgressCallback'
    Assert-TextMatches -Name 'deployment copy reports measured progress' -Text $entryPoint -Pattern 'Copy-NodePilotDirectoryWithProgress -Source \$artifactStage -Destination \$InstallPath -ProgressCallback \$ProgressCallback'
}
Assert-TextMatches -Name 'large files report progress while copying' -Text $progressHelper -Pattern '\$copied \+= \$read'
Assert-TextMatches -Name 'progress updates are throttled' -Text $progressHelper -Pattern 'ElapsedMilliseconds -ge 250'
Assert-TextMatches -Name 'the wizard asks the adapter for progress' -Text $serverIss -Pattern '(?s)-Mode Apply.{0,400}-ProgressFile'
Assert-TextMatches -Name 'all long operations use the asynchronous runner' -Text $serverIss -Pattern '(?s)RunAdapterWithProgress\(''-Mode Probe.{0,300}-ProgressFile'
Assert-TextMatches -Name 'fixes report progress asynchronously' -Text $serverIss -Pattern '(?s)RunAdapterWithProgress\(''-Mode Provision.{0,300}-ProgressFile'
$startStart = $serverIss.IndexOf('function StartPowerShell(')
$startEnd = $serverIss.IndexOf('function StripBom(', $startStart)
$startCode = $serverIss.Substring($startStart, $startEnd - $startStart)
Assert-TextMatches -Name 'the worker starts without blocking the interface' -Text $startCode -Pattern 'ewNoWait'
Assert-TextDoesNotMatch -Name 'the worker start must not wait' -Text $startCode -Pattern 'ewWaitUntilTerminated'
Assert-TextMatches -Name 'result exit codes determine success' -Text $serverIss -Pattern "GetIniString\('summary', 'exitCode'"
Assert-TextMatches -Name 'unknown durations use an activity indicator' -Text $serverIss -Pattern 'ProgressBar.Style := npbstMarquee'
Assert-TextMatches -Name 'the interface refreshes every poll' -Text $serverIss -Pattern 'ProgressPage.SetProgress\(Shown, 100\)'
Assert-TextMatches -Name 'the wait is bounded' -Text $serverIss -Pattern 'until Elapsed >= AdapterTimeoutMs'
Assert-TextMatches -Name 'worker termination is detected' -Text $serverIss -Pattern 'WaitForSingleObject\(ProcessHandle, 0\)'
Assert-TextMatches -Name 'a timed-out worker retains its protected session' -Text $serverIss -Pattern "if \(SessionDir <> ''\) and \(not AdapterTimedOut\) then"


# --- setup adapter contracts ---------------------------------------------------------------------
$setupAdapter = Remove-CommentLines -Text (Get-Content -LiteralPath $SetupAdapterPath -Raw)

# The failures that never reach managed code - a missing shared framework, a logon failure, a
# start timeout - write no .NET Runtime event, so a lookup limited to that provider hands the
# wizard an empty string and the operator reads the SCM's "cannot be started" and nothing else.
$crashReasonStart = $setupAdapter.IndexOf('function Get-NodePilotServiceCrashReason')
if ($crashReasonStart -lt 0) {
    throw 'Deployment template check failed: could not locate the crash-reason lookup in the setup adapter.'
}
$crashReasonEnd = $setupAdapter.IndexOf("`nfunction ", $crashReasonStart + 40)
if ($crashReasonEnd -lt 0) { $crashReasonEnd = $setupAdapter.Length }
$crashReason = $setupAdapter.Substring($crashReasonStart, $crashReasonEnd - $crashReasonStart)
foreach ($provider in @('\.NET Runtime', 'Application Error', 'Service Control Manager')) {
    Assert-TextMatches -Name "the crash-reason lookup consults '$provider'" `
        -Text $crashReason -Pattern $provider
}
# The apphost's "You must install or update .NET" event carries no Exception Info line, so a
# lookup that reads only that line throws away the one event that named the cause.
Assert-TextMatches -Name 'the crash-reason lookup reads a framework failure too' `
    -Text $crashReason -Pattern "(?s)'Message:\*'[\s\S]{0,400}'Framework:\*'"

# Update-NodePilot.ps1 derives the probe port from the installed Kestrel configuration. Passing the
# 443 default rolled back a healthy 8443 installation in the lab on 2026-08-01; the adapter must
# not reintroduce that by being helpful.
$updateBranchStart = $setupAdapter.IndexOf('function Invoke-SetupUpdate')
if ($updateBranchStart -lt 0) {
    throw 'Deployment template check failed: could not locate the update path in the setup adapter.'
}
# Bounded at the invocation, not at the end of the file. What matters is the splat handed to
# Update-NodePilot.ps1; after the call the adapter legitimately READS the installed
# Kestrel:Https:HttpsPort to compose the address for the finish page, and a file-wide ban on the
# word could not tell that apart from passing it.
$updateInvokeIndex = $setupAdapter.IndexOf("'Update-NodePilot.ps1'", $updateBranchStart)
if ($updateInvokeIndex -lt 0) {
    throw 'Deployment template check failed: could not locate the updater invocation in the setup adapter.'
}
$updateBranch = $setupAdapter.Substring($updateBranchStart, $updateInvokeIndex - $updateBranchStart)
# Matched without the leading hyphen on purpose: the adapter splats, so the realistic way this
# regresses is a bare `HttpsPort = 443` hashtable key, not a `-HttpsPort` argument. The first
# version of this check only looked for the hyphenated form and a mutation walked straight past it.
Assert-TextDoesNotMatch -Name 'the adapter must not pass a HTTPS port to the updater' `
    -Text $updateBranch -Pattern '\bHttpsPort\b'

# The provisioning connection is subject to the same TLS name check as the runtime one, so the
# certificate host name has to travel with the server name. Without it the provisioner derived the
# name from -Server, and the entirely normal 'localhost' against a SQL Server whose certificate
# names the FQDN failed with "The target principal name is incorrect" - leaving no database, and
# an install that then died in the SQL pre-flight blaming a missing login.
$provisionDbIndex = $setupAdapter.IndexOf("'Provision-NodePilotDatabase.ps1'")
if ($provisionDbIndex -lt 0) {
    throw 'Deployment template check failed: could not locate the database provisioning call in the setup adapter.'
}
# Bounded to the invocation itself: the adapter reads database.sqlCertificateHostName elsewhere
# (the preflight splat), and a file-wide match would pass on that alone.
$provisionDbCall = $setupAdapter.Substring($provisionDbIndex,
    [Math]::Min(400, $setupAdapter.Length - $provisionDbIndex))
Assert-TextMatches -Name 'database provisioning is given the certificate host name' `
    -Text $provisionDbCall -Pattern '-CertificateHostName'

# powershell.exe -File returns 0 for a script that merely wrote errors, so an implicit
# fall-through would report a failed installation as success.
Assert-TextMatches -Name 'the adapter exits explicitly' `
    -Text $setupAdapter -Pattern '(?m)^exit \$exitCode\s*$'
Assert-TextMatches -Name 'the answer file is shredded in a finally block' `
    -Text $setupAdapter -Pattern '(?s)finally \{.*Remove-NodePilotAnswerFile'
# The answer file carries the database password in clear text for the duration of the run.
Assert-TextDoesNotMatch -Name 'the adapter must not log the password' `
    -Text $setupAdapter -Pattern 'Write-(Host|Output|Information)[^\r\n]*[Pp]assword'

# The wizard calls this from the TLS page - before an answer file exists, before anything has
# created the session directory, and while the operator is waiting on a page to finish drawing.
# Requiring either input would make the picker fail precisely where it is meant to help, and
# folding it into Probe would make it wait on a database connection to list a local store.
$certificateModeStart = $setupAdapter.IndexOf("'Certificates' {")
if ($certificateModeStart -lt 0) {
    throw 'Deployment template check failed: the setup adapter has no Certificates mode for the wizard to call.'
}
$certificateModeEnd = $setupAdapter.IndexOf("'Provision' {", $certificateModeStart)
if ($certificateModeEnd -lt 0) {
    throw 'Deployment template check failed: could not delimit the Certificates mode in the setup adapter.'
}
Assert-TextDoesNotMatch -Name 'listing certificates needs no answer file' `
    -Text $setupAdapter.Substring($certificateModeStart, $certificateModeEnd - $certificateModeStart) `
    -Pattern 'Read-NodePilotAnswerFile|Invoke-NodePilotPreflight'

# The probe can only check the ports it is told about. Without this the readiness page would report
# on the 443 default while the operator installs on 8443.
Assert-TextMatches -Name 'the configured ports reach the pre-flight' `
    -Text $setupAdapter -Pattern "(?s)function ConvertTo-NodePilotPreflightParameters[\s\S]*?HttpsPort\s*=\s*\[int\]\`$Answers\['network\.httpsPort'\]"

# The other half of the certificate name check: without this the comparison has nothing to
# compare against, and then every certificate passes it.
Assert-TextMatches -Name 'the wizard tells the pre-flight which host name it is installing for' `
    -Text $setupAdapter -Pattern "PublicHostname\s*=\s*\[string\]\`$Answers\['network\.publicHostname'\]"

# Which fixes arrive ticked is the adapter's call, not the wizard's - the wizard has no idea what
# any of these checks mean. Unpublished, the flag never reaches the page and the pre-tick silently
# stops happening.
Assert-TextMatches -Name 'the adapter publishes which fixes arrive ticked' `
    -Text $setupAdapter -Pattern "Name 'autoFixDefault'"

# A certificate generated moments ago has a thumbprint no answer file can contain. The wizard
# writes it back onto its own TLS page; the unattended path has no page, so the adapter carries it
# across - otherwise a silent run that asks for one creates it, orphans it in LocalMachine\My, and
# installs against whatever thumbprint the answer file happened to hold.
Assert-TextMatches -Name 'a generated certificate reaches the unattended install' `
    -Text $setupAdapter -Pattern "(?s)provision\.ini[\s\S]{0,500}\`$splat\['CertThumbprint'\] ="
# Only when the answer file named none of its own. A file that names a thumbprint has made a
# choice, and so has an operator who generated one on the readiness page and then went back and
# typed a different one.
Assert-TextMatches -Name 'a thumbprint the answer file names is never overwritten' `
    -Text $setupAdapter -Pattern "\`$splat\['CertThumbprint'\] -notmatch"

# "Service did not report /healthz/ready within 180s" names a symptom. The cause is one line in the
# Application log, and without it the operator is left with a rollback and no reason for it.
Assert-TextMatches -Name 'a failed install reports why the service would not start' `
    -Text $setupAdapter -Pattern '(?s)catch \{[\s\S]{0,400}Get-NodePilotServiceCrashReason'
# Scoped to this run: an exception left in the log by an earlier attempt would otherwise be
# presented as the reason for this one.
Assert-TextMatches -Name 'the crash lookup is bounded to the current run' `
    -Text $setupAdapter -Pattern '(?s)function Get-NodePilotServiceCrashReason[\s\S]*?StartTime = \$Since'
# A diagnostic that throws would replace the real failure with its own. Each source is wrapped on
# its own so a failing one falls through to the next instead of ending the lookup, and the function
# ends on the empty answer when none of them knows.
Assert-TextDoesNotMatch -Name 'the crash lookup cannot itself fail the run' `
    -Text $crashReason -Pattern 'throw\b'
Assert-TextMatches -Name 'and ends on the empty answer when no source knows' `
    -Text $crashReason -Pattern "(?m)^\s*return ''\s*$"
# 7038 is the event that names the account and the error behind a refused logon; 7000 only says a
# logon failed, and it says it on its second line. Without 7038 the operator got the preamble.
Assert-TextMatches -Name 'the SCM lookup asks for the event that names the account' `
    -Text (Get-Content -LiteralPath $SetupContractPath -Raw) `
    -Pattern '\$script:NodePilotScmFailureEventIds = @\(7038, 7041, 7000'
# The interpretation is pure and lives beside the other contract helpers, or it could not be tested
# at all: the adapter runs as a process with a mandatory -Mode.
Assert-TextMatches -Name 'the SCM reason is decided where a test can reach it' `
    -Text $setupAdapter -Pattern 'Resolve-NodePilotScmFailureReason -Events'

# A diagnostic that swallows its own failure is a diagnostic nobody can trust. The SCM block used
# to end on an empty catch, so a failure to read the log looked exactly like a quiet machine.
$serviceControlCode = Remove-CommentLines -Text $serviceControlScript -CommentPrefix '#'
Assert-TextDoesNotMatch -Name 'the start diagnostics never swallow a read failure' `
    -Text $serviceControlCode -Pattern '\}\s*catch\s*\{\s*\}'
# Filtered by the provider, not afterwards: -MaxEvents takes the newest N of the whole log first,
# so on a busy server the events being looked for never reach the Where-Object.
Assert-TextMatches -Name 'the start diagnostics filter in the query, not after it' `
    -Text $serviceControlScript -Pattern "(?s)Get-WinEvent -FilterHashtable[\s\S]{0,200}ProviderName = 'Service Control Manager'"
# LevelDisplayName is localised. Comparing it against 'Error' matches nothing on a German Windows,
# and the section then renders empty and reads as "no errors".
Assert-TextDoesNotMatch -Name 'the start diagnostics do not compare a localised level name' `
    -Text $serviceControlCode -Pattern 'LevelDisplayName'

# The finish page is the only place the bootstrap token is ever shown, and a plain read of it always
# fails: the service writes the file with a single ACE for its own identity, and the installing
# admin
# is not that identity for either LocalSystem or a gMSA. Test-Path still returns true -
# Administrators
# own the directory - so the naive version reported no error and simply produced no token. The
# operator then went looking for the file by hand, and granting themselves access on the folder is
# what stops the server accepting any setup token at all.
$installBranchStart = $setupAdapter.IndexOf('function Invoke-SetupInstall')
$installBranchEnd = $setupAdapter.IndexOf('function Invoke-SetupUpdate', $installBranchStart)
if ($installBranchStart -lt 0 -or $installBranchEnd -le $installBranchStart) {
    throw 'Deployment template check failed: could not delimit the install path in the setup adapter.'
}
$installBranch = $setupAdapter.Substring($installBranchStart, $installBranchEnd - $installBranchStart)
Assert-TextMatches -Name 'the token is read through the helper that can actually read it' `
    -Text $installBranch -Pattern 'Get-NodePilotBootstrapToken'
Assert-TextDoesNotMatch -Name 'the token is never read with a plain Get-Content' `
    -Text $installBranch -Pattern "Get-Content[^\r\n]*admin-setup\.token"
# Backup semantics are the mechanism; without /B the helper is just a slower plain read.
$contractScript = Get-Content -LiteralPath $SetupContractPath -Raw
Assert-TextMatches -Name 'the token read uses backup semantics' `
    -Text $contractScript -Pattern "(?s)function Get-NodePilotBootstrapToken[\s\S]*?robocopy\.exe[^\r\n]*/B"
# The fallback puts a live credential on disk. It has to come off again on every path out of the
# function, including the ones that throw - which is why this is a finally and not a trailing line.
# Not assertable from the behavioural test: a readable token returns before the fallback runs.
Assert-TextMatches -Name 'the staged token copy is shredded in a finally' `
    -Text $contractScript `
    -Pattern "(?s)function Get-NodePilotBootstrapToken[\s\S]*?finally \{[\s\S]*?Remove-NodePilotAnswerFile[\s\S]*?Remove-Item"

# The TLS page letting an empty field through is worth nothing if the answer file it then writes is
# rejected for the same emptiness. That is what happened on the first real run: the probe died with
# "missing required key 'certificate.thumbprint'" before the page that offers to create one was
# ever drawn. Required still means the key must be present; for this one key it no longer means the
# value must be filled.
Assert-TextMatches -Name 'the answer file accepts an empty certificate thumbprint' `
    -Text $contractScript -Pattern "\`$mayBeEmpty = @\('certificate\.thumbprint'\)"
# Empty is valid, but a supplied thumbprint must have the expected shape.
Assert-TextMatches -Name 'a thumbprint that is present is still checked for shape' `
    -Text $contractScript -Pattern "40 hexadecimal characters, or empty"
# An install that arrives with no certificate at all binds an empty string to a mandatory
# parameter; the operator then reads PowerShell's argument-binding wording instead of the choice
# they actually have.
Assert-TextMatches -Name 'installing without any certificate names both ways out' `
    -Text $setupAdapter -Pattern 'No TLS certificate to install with'

# Both readers of the publisher certificate - the readiness row and the fix - take the path from one
# function. They drifted once: the fix looked under 'signer\', a folder the build never creates
# (payload files are extracted flat, [Files] uses dontcopy without recursesubdirs), so it answered
# "no publisher certificate found in the payload" for a file sitting right next to it.
Assert-TextMatches -Name 'the publisher certificate path has one definition' `
    -Text $setupAdapter -Pattern "function Get-NodePilotSignerCertificatePath"
Assert-TextDoesNotMatch -Name 'nothing looks for the certificate in a folder the build never makes' `
    -Text $setupAdapter -Pattern "signer\\nodepilot-release-signing\.cer"
Assert-TextMatches -Name 'the bundled runtimes are resolved from the flat temporary payload' `
    -Text $contractScript -Pattern 'Get-ChildItem -LiteralPath \$PayloadRoot -Filter \$package\.Pattern'
Assert-TextDoesNotMatch -Name 'nothing looks for the runtime in a folder the installer never extracts' `
    -Text $setupAdapter -Pattern 'Join-Path \$PayloadRoot ''runtime'''
# 1638 means a bundle declined because a newer one is registered. It is not success - but it is not
# a reason to stop either, or a machine that already carries a newer .NET runtime and needs only the
# ASP.NET Core half would be refused. The readiness re-check decides; the exit code never does.
Assert-TextMatches -Name 'only a real install counts as an installed runtime' `
    -Text $contractScript -Pattern '\$script:NodePilotRuntimeAcceptedExitCodes = @\(0, 3010\)'
Assert-TextDoesNotMatch -Name 'a bundle that refused to run is not a success' `
    -Text $contractScript -Pattern 'NodePilotRuntimeAcceptedExitCodes = @\([^)]*1638'
# The whole point of the fix: an exit code is not evidence. The adapter re-runs the readiness check
# and that verdict, not the installer, decides what goes into provision.runtime.
Assert-TextMatches -Name 'the provisioning run re-checks the machine instead of trusting exit codes' `
    -Text $setupAdapter -Pattern '\$verification = Test-NodePilotDotNetRuntime'
Assert-TextMatches -Name 'the provision mode can reach the readiness check' `
    -Text $setupAdapter -Pattern "(?s)'Provision' \{[\s\S]{0,400}Preflight\.ps1"
# Position, not proximity: a regex could be satisfied by the wrong occurrence.
$provisionRuntimeStart = $setupAdapter.IndexOf('function Invoke-ProvisionRuntime')
$provisionRuntimeEnd = $setupAdapter.IndexOf("`nfunction ", $provisionRuntimeStart + 40)
if ($provisionRuntimeStart -lt 0 -or $provisionRuntimeEnd -le $provisionRuntimeStart) {
    throw 'Deployment template check failed: could not delimit Invoke-ProvisionRuntime.'
}
$provisionRuntime = $setupAdapter.Substring($provisionRuntimeStart, $provisionRuntimeEnd - $provisionRuntimeStart)
# LastIndexOf, because the payload-error branch writes a status of its own before any installer
# runs; the verification only has to precede the verdict that closes the function.
if ($provisionRuntime.IndexOf('Test-NodePilotDotNetRuntime') -gt $provisionRuntime.LastIndexOf('-Name ''status''')) {
    throw 'Deployment template check failed: the runtime verification runs after the status is written.'
}
# Every step runs. Breaking out on a bad exit code would refuse the machine that only needed the
# second package.
Assert-TextDoesNotMatch -Name 'a declining installer does not skip the one after it' `
    -Text $provisionRuntime -Pattern '(?m)^\s*break\s*$'
# The verdict is only worth writing if somebody reads it. These two sections were written by the
# adapter and read by nobody, so a fix that failed looked exactly like a fix that worked.
Assert-TextMatches -Name 'the wizard reads back the runtime verdict it asked for' `
    -Text $serverIssCode -Pattern "ProvisionSectionProblem\([^)]*'provision\.runtime'"
Assert-TextMatches -Name 'the wizard reads back the publisher verdict it asked for' `
    -Text $serverIssCode -Pattern "ProvisionSectionProblem\([^)]*'provision\.signer'"
# Both paths, not just the interactive one: an unattended rollout whose runtime install failed used
# to walk on to Apply and fail in the pre-flight instead.
Assert-TextMatches -Name 'the silent path reads the other provisioning verdicts too' `
    -Text $serverIssCode `
    -Pattern "(?s)if WizardSilent\(\)[\s\S]{0,1600}ProvisionSectionProblem[\s\S]{0,400}Arguments := '-Mode Apply'"
# A dialog is not a reason to leave the page with the tick still set: the attempt spends it, or the
# next Next runs the same failing fix again.
Assert-TextDoesNotMatch -Name 'a failed provisioning run does not skip the tick clearing' `
    -Text (Remove-CommentLines -Text ($serverIss.Substring(
        $serverIss.IndexOf('if WantsFix then'),
        $serverIss.IndexOf('// Never assume a fix worked.', $serverIss.IndexOf('if WantsFix then')) -
        $serverIss.IndexOf('if WantsFix then'))) -CommentPrefix '//') `
    -Pattern 'mbCriticalError[\s\S]{0,200}Exit;'
Assert-TextMatches -Name 'the exact bundled runtime is extracted into the temporary payload root' `
    -Text $serverIss -Pattern "ExtractTemporaryFile\('\{#RuntimeFileName\}'\)"
Assert-TextMatches -Name 'runtime payload extraction is idempotent and only marked after success' `
    -Text $serverIss -Pattern '(?s)procedure EnsureRuntimePayload\(\);[\s\S]{0,200}if RuntimePayloadExtracted then Exit;[\s\S]{0,200}ExtractTemporaryFile\(''\{#RuntimeFileName\}''\);[\s\S]{0,100}RuntimePayloadExtracted := True;'
# The readiness row only exists on the setup path: the scripted installer has no payload to read a
# certificate from, and its operator was told to import it in step 1 of the deployment guide.
# Write-Host reaches the host - and so the transcript - whether or not the information stream is
# redirected. Writing the line out again put every single installer line into
# nodepilot-server-setup.log twice, which reads as though each step had been performed twice.
Assert-TextDoesNotMatch -Name 'installer output is not written to the log a second time' `
    -Text $setupAdapter -Pattern 'Write-NodePilotPhaseProgress -Line \$_; Write-Host \$_'
# Progress is delivered independently of console wording.
Assert-TextMatches -Name 'the installer receives the structured progress callback' `
    -Text $setupAdapter -Pattern 'ProgressCallback''\] = \$progressWriter'
Assert-TextMatches -Name 'the probe passes the publisher certificate to the pre-flight' `
    -Text $setupAdapter -Pattern "ArtifactSignerCertificatePath'\] = Get-NodePilotSignerCertificatePath"
Assert-TextMatches -Name 'the pre-flight emits the publisher row only when it is given one' `
    -Text $preflightScript -Pattern '(?s)if \(\$ArtifactSignerCertificatePath\) \{[\s\S]{0,200}Test-NodePilotArtifactSignerTrust'

# --- provisioning seed ---------------------------------------------------------------------------
# The seed unlocks a file holding every credential the reference machine had, so where its
# passphrase ends up matters more than anything else about this feature.
Assert-TextMatches -Name 'only the seed path is rendered into the configuration' `
    -Text $installerScript -Pattern "\{\{SEED_BACKUP_PATH\}\}"
Assert-TextDoesNotMatch -Name 'the seed passphrase is never rendered into appsettings' `
    -Text $appSettingsTemplate -Pattern 'SeedBackupPassphrase'
# Same treatment the database secret gets: the key is locked down BEFORE the value lands in it,
# not afterwards, so there is no window where the plaintext sits under a default ACL.
# Get-Acl/Set-Acl -LiteralPath resolve a registry path against the CURRENT provider rather than the
# drive qualifier in the string, so from a filesystem location 'HKLM:\SYSTEM\...' comes back as
# "Cannot find path" while Test-Path on the same string says True. That aborted an install on the
# lab host between registering the service and writing its Environment value.
# Checked against the comment-stripped source: the comment explaining this rule names the very
# switch it forbids, and this file has been caught by that four times before.
$installerCode = Remove-CommentLines -Text $installerScript
$registryAclStart = $installerCode.IndexOf('function Set-ServiceRegistryAclForSecrets')
$registryAclEnd = $installerCode.IndexOf('function Grant-CertPrivateKeyAccess', $registryAclStart)
if ($registryAclStart -lt 0 -or $registryAclEnd -le $registryAclStart) {
    throw 'Deployment template check failed: could not delimit Set-ServiceRegistryAclForSecrets.'
}
Assert-TextDoesNotMatch -Name 'the registry ACL is never addressed with -LiteralPath' `
    -Text $installerCode.Substring($registryAclStart, $registryAclEnd - $registryAclStart) `
    -Pattern '-LiteralPath'

# The service probes its own SCM recovery actions in that key; without read access a gMSA
# install cannot offer the restart from the UI.
Assert-TextMatches -Name 'the restricted service registry key stays readable by the service account' `
    -Text $installerCode.Substring($registryAclStart, $registryAclEnd - $registryAclStart) `
    -Pattern '(?s)if \(-not \$SkipServiceRule\) \{[\s\S]{0,200}RegistryAccessRule\(\s*\$ServiceAccount,\s*\[Security\.AccessControl\.RegistryRights\]::ReadKey'
foreach ($registryAclCall in @([regex]::Matches($installerCode, 'Set-ServiceRegistryAclForSecrets -Path [^\r\n]*'))) {
    if ($registryAclCall.Value -notmatch '-ServiceAccount \$\w+(\.\w+)? -SkipServiceRule:\$\w+') {
        throw "Deployment template check failed: '$($registryAclCall.Value.Trim())' must pass the service account and -SkipServiceRule."
    }
}

Assert-TextMatches -Name 'the service registry key is restricted before the passphrase is written' `
    -Text $installerScript `
    -Pattern '(?s)if \(\$SeedBackupPassphrase\) \{[\s\S]{0,400}Set-ServiceRegistryAclForSecrets[\s\S]{0,500}Provisioning__SeedBackupPassphrase'

# Every BSTR copy of a SecureString is zeroed and freed in a finally block after the assignment;
# PtrToStringBSTR straight over SecureStringToBSTR leaves the plaintext in unmanaged memory.
$bstrConversionCount = 0
foreach ($bstrScript in @(Get-ChildItem -LiteralPath $scriptDirectory -Filter '*.ps1' -File -Recurse |
        Where-Object { $_.FullName -notmatch '\\(out|stage)\\' })) {
    $bstrAst = [System.Management.Automation.Language.Parser]::ParseFile($bstrScript.FullName, [ref]$null, [ref]$null)
    $conversions = @($bstrAst.FindAll({ param($node)
        $node -is [System.Management.Automation.Language.InvokeMemberExpressionAst] -and
        [string]$node.Member.Value -eq 'SecureStringToBSTR'
    }, $true))
    foreach ($conversion in $conversions) {
        $bstrConversionCount++
        $assignment = $conversion.Parent.Parent
        $freed = $false
        if ($assignment -is [System.Management.Automation.Language.AssignmentStatementAst] -and
            $assignment.Left -is [System.Management.Automation.Language.VariableExpressionAst]) {
            $bstrVariable = [regex]::Escape($assignment.Left.VariablePath.UserPath)
            $freed = @($assignment.Parent.FindAll({ param($node)
                $node -is [System.Management.Automation.Language.TryStatementAst] -and
                $null -ne $node.Finally -and
                $node.Extent.StartOffset -gt $assignment.Extent.EndOffset -and
                $node.Finally.Extent.Text -match "ZeroFreeBSTR\(\s*\`$$bstrVariable\s*\)"
            }, $false)).Count -gt 0
        }
        if (-not $freed) {
            throw ("Deployment template check failed: $($bstrScript.Name) line $($conversion.Extent.StartLineNumber) " +
                   'converts a SecureString to a BSTR without assigning it and freeing it with ZeroFreeBSTR in a finally block.')
        }
    }
}
if ($bstrConversionCount -eq 0) {
    throw 'Deployment template check failed: found no SecureStringToBSTR call under deploy\; the BSTR check measures nothing.'
}
Write-Host "  OK  every SecureStringToBSTR under deploy\ is freed with ZeroFreeBSTR in a finally block ($bstrConversionCount calls)" -ForegroundColor DarkGray

# The setup transcript records everything the installer prints. Under the adapter the key and the
# setup token reach the operator through the result file only, so every print of either value has
# to sit outside the -SuppressSecretOutput branch of an if on that switch.
Assert-TextMatches -Name 'the setup adapter asks the installer not to print secrets' `
    -Text $setupAdapter -Pattern "\`$splat\['SuppressSecretOutput'\] = \`$true[\s\S]{0,1500}Install-NodePilot\.ps1'\) @splat"
& {
    $secretParseErrors = $null
    $secretAst = [System.Management.Automation.Language.Parser]::ParseInput(
        $installerScript, [ref]$null, [ref]$secretParseErrors)
    if ($secretParseErrors.Count) { throw 'Installer contains PowerShell syntax errors.' }
    $secretPrints = @($secretAst.FindAll({ param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and
        [string]$node.GetCommandName() -like 'Write-*' -and
        @($node.FindAll({ param($inner)
            $inner -is [System.Management.Automation.Language.VariableExpressionAst] -and
            $inner.VariablePath.UserPath -in @('ExternalTriggerApiKey', 'tokenContent')
        }, $true)).Count -gt 0
    }, $true))
    if ($secretPrints.Count -lt 2) {
        throw 'Deployment template check failed: could not locate the installer output of the trigger key and the setup token.'
    }
    foreach ($print in $secretPrints) {
        $guarded = $false
        for ($ancestor = $print.Parent; $null -ne $ancestor; $ancestor = $ancestor.Parent) {
            if ($ancestor -is [System.Management.Automation.Language.IfStatementAst] -and
                $ancestor.Clauses[0].Item1.Extent.Text -eq '$SuppressSecretOutput') {
                $suppressedBody = $ancestor.Clauses[0].Item2.Extent
                $guarded = $print.Extent.StartOffset -lt $suppressedBody.StartOffset -or
                           $print.Extent.StartOffset -gt $suppressedBody.EndOffset
                break
            }
        }
        if (-not $guarded) {
            throw ("Deployment template check failed: installer line $($print.Extent.StartLineNumber) prints a secret " +
                   'without being guarded by -SuppressSecretOutput.')
        }
    }
}
Write-Host '  OK  the installer prints the trigger key and setup token only without -SuppressSecretOutput, which the adapter passes' -ForegroundColor DarkGray

# Execute only the rollback helper with fake OS commands. In SQL Server deployments the
# seed passphrase still needs protection even though no Postgres connection string exists.
& {
    $rollbackTokens = $null
    $rollbackErrors = $null
    $installerAst = [System.Management.Automation.Language.Parser]::ParseInput(
        $installerScript, [ref]$rollbackTokens, [ref]$rollbackErrors)
    if ($rollbackErrors.Count) { throw 'Installer contains PowerShell syntax errors.' }
    $restoreFunction = $installerAst.Find({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Restore-ServiceRollbackSnapshot'
    }, $false)
    if (-not $restoreFunction) { throw 'Service rollback helper was not found.' }
    . ([scriptblock]::Create($restoreFunction.Extent.Text))
    $state = @{ Events = New-Object 'System.Collections.Generic.List[string]'; AclFails = $false; Written = @() }
    function Invoke-CimMethod {
        param($ClassName, $MethodName, $Arguments)
        $state.Events.Add('create')
        [pscustomobject]@{ ReturnValue = 0 }
    }
    function Set-ServiceRegistryAclForSecrets {
        param($Path, $ServiceAccount, [switch]$SkipServiceRule)
        $state.Events.Add('acl')
        if ($state.AclFails) { throw 'Fixture ACL failure' }
    }
    function New-ItemProperty {
        param($Path, $Name, $PropertyType, $Value, [switch]$Force)
        $state.Events.Add('write')
        $state.Written = @($Value)
    }
    function Start-Service { param($Name, $ErrorAction) $state.Events.Add('start') }
    function sc.exe { throw 'Unexpected native service-control call in rollback fixture.' }
    $snapshot = [pscustomobject]@{
        Name = 'NodePilotFixture'; DisplayName = 'NodePilot fixture'; PathName = 'fixture.exe'
        StartName = 'LocalSystem'; StartMode = 'Manual'; DelayedAutoStart = 0
        DependOnService = @(); WasRunning = $true
        Environment = @('Database__Provider=SqlServer', 'Provisioning__SeedBackupPassphrase=fixture-only')
    }
    Restore-ServiceRollbackSnapshot -Snapshot $snapshot
    if (($state.Events -join ',') -ne 'create,acl,write,start') {
        throw 'Service rollback must restrict the registry ACL before restoring a SQL Server seed passphrase and restarting.'
    }
    if (($state.Written -join "`n") -cne ($snapshot.Environment -join "`n")) {
        throw 'Service rollback must preserve the complete environment snapshot.'
    }
    $state.Events.Clear()
    $state.Written = @()
    $state.AclFails = $true
    $failure = $null
    try { Restore-ServiceRollbackSnapshot -Snapshot $snapshot } catch { $failure = $_ }
    if ($null -eq $failure -or ($state.Events -join ',') -ne 'create,acl' -or $state.Written.Count -ne 0) {
        throw 'A failed rollback ACL restriction must prevent both environment writes and service restart.'
    }
    Write-Host '  OK  service rollback protects SQL Server seed secrets before writes and fails closed on ACL errors' -ForegroundColor DarkGray
}

# --- binary backups ------------------------------------------------------------------------------
# Update and re-install copy the old binaries beside the install root and copy them back as service
# binaries on failure. Beside a custom root such as D:\NodePilot a plain directory inherits
# BUILTIN\Users write access, so a non-administrator could swap what the rollback restores.
Assert-TextMatches -Name 'the updater backs up through the protected backup helper' `
    -Text $updateCode -Pattern "New-NodePilotBinaryBackup -InstallPath \`$InstallPath -Kind 'backup'"
Assert-TextMatches -Name 'the update rollback restores through the verifying helper' `
    -Text $rollbackPath -Pattern 'Restore-NodePilotBinaryBackup -Backup \$backup -InstallPath \$InstallPath'
Assert-TextMatches -Name 'the installer backs up through the protected backup helper' `
    -Text $installerCodeOnly -Pattern "New-NodePilotBinaryBackup -InstallPath \`$InstallPath -Kind 'rollback'"
Assert-TextMatches -Name 'the install rollback restores through the verifying helper' `
    -Text $rollbackBlock -Pattern 'Restore-NodePilotBinaryBackup -Backup \$installRollback -InstallPath \$InstallPath'
foreach ($backupWriter in @(
        @{ Name = 'updater'; Text = $updateCode },
        @{ Name = 'installer'; Text = $installerCodeOnly })) {
    Assert-TextDoesNotMatch -Name "the $($backupWriter.Name) does not build a backup directory by hand" `
        -Text $backupWriter.Text -Pattern '\.(backup|rollback)\.\$\(Get-Date'
}
Assert-TextMatches -Name 'the uninstaller removes the binary backups' `
    -Text $uninstallScript -Pattern '(?s)Remove-NodePilotBinaryBackups -InstallPath \$InstallPath[\s\S]*\$backupsRemaining -or'

function Reset-FixtureDirectoryAcl {
    # A fixture backup grants only SYSTEM and Administrators. A non-elevated run owns it, so it may
    # rewrite the DACL, but it cannot list or delete the directory before it has.
    param([Parameter(Mandatory)][string]$Path)
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
        [System.Security.Principal.WindowsIdentity]::GetCurrent().User, 'FullControl',
        'ContainerInherit,ObjectInherit', 'None', 'Allow')))
    if ([IO.Directory].GetMethod('SetAccessControl')) {
        [IO.Directory]::SetAccessControl($Path, $acl)
    } else {
        [System.IO.FileSystemAclExtensions]::SetAccessControl([IO.DirectoryInfo]::new($Path), $acl)
    }
}

$backupFixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('nodepilot-backup-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $backupFixtureRoot | Out-Null
try {
    # The real helper with only the elevated or file-copying steps stubbed: the directory it creates
    # must already carry the protected DACL when the first file is copied in.
    & {
        . $ArtifactSecurityPath
        $installRoot = Join-Path $backupFixtureRoot 'NodePilotFixture'
        New-Item -ItemType Directory -Path (Join-Path $installRoot 'wwwroot') -Force | Out-Null
        foreach ($name in @('NodePilot.Api.exe', 'appsettings.Production.json', 'wwwroot\index.html')) {
            [IO.File]::WriteAllText((Join-Path $installRoot $name), $name)
        }
        $events = New-Object 'System.Collections.Generic.List[string]'
        $trustedSids = @('S-1-5-18', 'S-1-5-32-544')
        function Set-DirectoryAclForService {
            param($Path, $ServiceAccount, [switch]$ReadOnlyForService, [switch]$SkipServiceRule)
            $events.Add("owner:$SkipServiceRule")
        }
        function Assert-NodePilotInstallRootHardened {
            param($Path, [switch]$RequireProtectedRules)
            $events.Add("harden:$RequireProtectedRules")
        }
        function Copy-Item {
            param($LiteralPath, $Destination, [switch]$Recurse, [switch]$Force, $ErrorAction)
            $acl = Get-Acl -LiteralPath $Destination
            $untrusted = @($acl.Access | Where-Object {
                $trustedSids -notcontains $_.IdentityReference.Translate(
                    [System.Security.Principal.SecurityIdentifier]).Value
            })
            $events.Add("copy:$(Split-Path -Leaf $LiteralPath):$($acl.AreAccessRulesProtected -and $untrusted.Count -eq 0)")
        }
        function Get-NodePilotDirectoryFileHashes {
            param($RootPath)
            $events.Add('hash')
            return @{ 'NodePilot.Api.exe' = 'fixture' }
        }

        $backup = New-NodePilotBinaryBackup -InstallPath $installRoot -Kind 'backup'
        $copies = @($events | Where-Object { $_ -like 'copy:*' } | Sort-Object)
        if ($events.Count -lt 2 -or $events[0] -ne 'owner:True' -or $events[1] -ne 'harden:True') {
            throw "A backup must get a trusted owner and pass the protected-DACL check before anything is copied in (events: $($events -join ', '))."
        }
        if (($copies -join ',') -ne 'copy:NodePilot.Api.exe:True,copy:wwwroot:True') {
            throw "Every copy into a backup must land in a directory with a protected SYSTEM/Administrators DACL, and the production configuration stays out (copies: $($copies -join ', '))."
        }
        if ($events[$events.Count - 1] -ne 'hash' -or $backup.Files['NodePilot.Api.exe'] -ne 'fixture') {
            throw 'A backup must record the hashes of what it copied.'
        }
        if ((Split-Path -Parent $backup.Path) -ne $backupFixtureRoot -or
            (Split-Path -Leaf $backup.Path) -notmatch '^NodePilotFixture\.backup\.\d{8}-\d{9}-[0-9a-f]{32}$') {
            throw "A backup must sit beside the install root under the name the uninstaller removes, not '$($backup.Path)'."
        }

        # A directory the hardening check refuses gets no content and is removed again.
        $events.Clear()
        $removed = New-Object 'System.Collections.Generic.List[string]'
        function Assert-NodePilotInstallRootHardened {
            param($Path, [switch]$RequireProtectedRules)
            $events.Add('harden')
            throw "fixture: '$Path' is not hardened"
        }
        function Remove-Item {
            param($LiteralPath, [switch]$Recurse, [switch]$Force, $ErrorAction)
            $events.Add('remove')
            $removed.Add($LiteralPath)
        }
        $failure = $null
        try { [void](New-NodePilotBinaryBackup -InstallPath $installRoot -Kind 'rollback') } catch { $failure = $_ }
        if ($null -eq $failure -or ($events -join ',') -ne 'owner:True,harden,remove' -or
            $removed.Count -ne 1 -or (Split-Path -Parent $removed[0]) -ne $backupFixtureRoot -or
            (Split-Path -Leaf $removed[0]) -notmatch '^NodePilotFixture\.rollback\.') {
            throw "A backup directory that fails the hardening check must be removed without any content copied in (events: $($events -join ', '))."
        }
        Write-Host '  OK  a binary backup is locked down before content is copied in and dropped when the check fails' -ForegroundColor DarkGray
    }

    # The real restore helper against real directories; only the ACL verdict is stubbed, because a
    # non-elevated run cannot produce a protected directory it can still write to.
    & {
        . $ArtifactSecurityPath
        $installRoot = Join-Path $backupFixtureRoot 'restore-install'
        $backupRoot = Join-Path $backupFixtureRoot 'restore-backup'
        New-Item -ItemType Directory -Path $installRoot, (Join-Path $backupRoot 'wwwroot') -Force | Out-Null
        [IO.File]::WriteAllText((Join-Path $backupRoot 'NodePilot.Api.exe'), 'previous-binary')
        [IO.File]::WriteAllText((Join-Path $backupRoot 'wwwroot\index.html'), 'previous-spa')
        [IO.File]::WriteAllText((Join-Path $installRoot 'NodePilot.Api.exe'), 'new-binary')
        [IO.File]::WriteAllText((Join-Path $installRoot 'new-only.dll'), 'new-binary')
        $backup = [pscustomobject]@{ Path = $backupRoot; Files = (Get-NodePilotDirectoryFileHashes -RootPath $backupRoot) }
        $verdict = @{ Hardened = $false }
        function Assert-NodePilotInstallRootHardened {
            param($Path, [switch]$RequireProtectedRules)
            if (-not $RequireProtectedRules) { throw 'fixture: a restore must require a protected DACL' }
            if (-not $verdict.Hardened) { throw "fixture: '$Path' grants write access to BUILTIN\Users" }
        }
        function Assert-InstallUntouched {
            param([Parameter(Mandatory)][string]$Because)
            if ([IO.File]::ReadAllText((Join-Path $installRoot 'NodePilot.Api.exe')) -ne 'new-binary' -or
                -not (Test-Path -LiteralPath (Join-Path $installRoot 'new-only.dll'))) {
                throw "A refused restore must leave the install directory untouched: $Because"
            }
        }

        $failure = $null
        try { Restore-NodePilotBinaryBackup -Backup $backup -InstallPath $installRoot } catch { $failure = $_ }
        if ($null -eq $failure -or $failure.Exception.Message -notmatch 'BUILTIN\\Users') {
            throw 'A restore must refuse a backup that fails the hardening check.'
        }
        Assert-InstallUntouched -Because 'the backup failed the hardening check'

        $verdict.Hardened = $true
        [IO.File]::WriteAllText((Join-Path $backupRoot 'NodePilot.Api.exe'), 'planted-binary')
        $failure = $null
        try { Restore-NodePilotBinaryBackup -Backup $backup -InstallPath $installRoot } catch { $failure = $_ }
        if ($null -eq $failure) { throw 'A restore must refuse a backup whose files changed after it was made.' }
        Assert-InstallUntouched -Because 'a backed-up file was changed'
        [IO.File]::WriteAllText((Join-Path $backupRoot 'NodePilot.Api.exe'), 'previous-binary')

        [IO.File]::WriteAllText((Join-Path $backupRoot 'version.dll'), 'planted-library')
        $failure = $null
        try { Restore-NodePilotBinaryBackup -Backup $backup -InstallPath $installRoot } catch { $failure = $_ }
        if ($null -eq $failure) { throw 'A restore must refuse a backup that gained a file after it was made.' }
        Assert-InstallUntouched -Because 'a file was added to the backup'
        [IO.File]::Delete((Join-Path $backupRoot 'version.dll'))

        Restore-NodePilotBinaryBackup -Backup $backup -InstallPath $installRoot
        if ([IO.File]::ReadAllText((Join-Path $installRoot 'NodePilot.Api.exe')) -ne 'previous-binary' -or
            [IO.File]::ReadAllText((Join-Path $installRoot 'wwwroot\index.html')) -ne 'previous-spa' -or
            (Test-Path -LiteralPath (Join-Path $installRoot 'new-only.dll'))) {
            throw 'An intact backup must replace the install directory contents exactly.'
        }
        Write-Host '  OK  a rollback refuses a backup that fails the hardening or hash check and restores an intact one exactly' -ForegroundColor DarkGray
    }

    # A manual update replaces the install directory with the artifact. The GUI setup's
    # uninstaller and deploy\ come back from this run's backup, byte for byte, and nothing else does.
    & {
        . $ArtifactSecurityPath
        $installRoot = Join-Path $backupFixtureRoot 'setup-install'
        $backupRoot = Join-Path $backupFixtureRoot 'setup-backup'
        New-Item -ItemType Directory -Path $installRoot, (Join-Path $backupRoot 'deploy\templates') -Force | Out-Null
        [IO.File]::WriteAllText((Join-Path $backupRoot 'NodePilot.Api.exe'), 'previous-binary')
        [IO.File]::WriteAllText((Join-Path $backupRoot 'unins000.exe'), 'inno-uninstaller')
        [IO.File]::WriteAllText((Join-Path $backupRoot 'unins000.dat'), 'inno-log')
        [IO.File]::WriteAllText((Join-Path $backupRoot 'deploy\Uninstall-NodePilot.ps1'), 'uninstall-script')
        [IO.File]::WriteAllText((Join-Path $backupRoot 'deploy\templates\appsettings.Production.json.template'), '{}')
        [IO.File]::WriteAllText((Join-Path $installRoot 'NodePilot.Api.exe'), 'new-binary')
        $backup = [pscustomobject]@{ Path = $backupRoot; Files = (Get-NodePilotDirectoryFileHashes -RootPath $backupRoot) }

        $restored = @(Restore-NodePilotSetupFiles -Backup $backup -InstallPath $installRoot)
        if ((@($restored | Sort-Object) -join ',') -ne 'deploy,unins000.dat,unins000.exe') {
            throw "The update must restore exactly the setup uninstaller and deploy\ (restored: $($restored -join ', '))."
        }
        if ([IO.File]::ReadAllText((Join-Path $installRoot 'unins000.exe')) -ne 'inno-uninstaller' -or
            [IO.File]::ReadAllText((Join-Path $installRoot 'deploy\Uninstall-NodePilot.ps1')) -ne 'uninstall-script' -or
            -not (Test-Path -LiteralPath (Join-Path $installRoot 'deploy\templates\appsettings.Production.json.template'))) {
            throw 'The restored uninstaller or its deploy scripts differ from the backup.'
        }
        if ([IO.File]::ReadAllText((Join-Path $installRoot 'NodePilot.Api.exe')) -ne 'new-binary') {
            throw 'Restoring the setup files must not bring back an old binary.'
        }

        [IO.File]::WriteAllText((Join-Path $backupRoot 'deploy\Uninstall-NodePilot.ps1'), 'planted-script')
        $failure = $null
        try { [void](Restore-NodePilotSetupFiles -Backup $backup -InstallPath $installRoot) } catch { $failure = $_ }
        if ($null -eq $failure -or $failure.Exception.Message -notmatch 'does not match') {
            throw 'Restoring a setup script that changed after the backup was made must fail.'
        }
        [IO.File]::WriteAllText((Join-Path $backupRoot 'deploy\Uninstall-NodePilot.ps1'), 'uninstall-script')

        [IO.File]::WriteAllText((Join-Path $backupRoot 'deploy\planted.ps1'), 'planted-script')
        $failure = $null
        try { [void](Restore-NodePilotSetupFiles -Backup $backup -InstallPath $installRoot) } catch { $failure = $_ }
        if ($null -eq $failure) { throw 'Restoring a deploy\ directory that gained a file after the backup must fail.' }

        # A ZIP installation has neither, and gets nothing added.
        $zipInstall = Join-Path $backupFixtureRoot 'zip-install'
        $zipBackupRoot = Join-Path $backupFixtureRoot 'zip-backup'
        New-Item -ItemType Directory -Path $zipInstall, $zipBackupRoot -Force | Out-Null
        [IO.File]::WriteAllText((Join-Path $zipBackupRoot 'NodePilot.Api.exe'), 'previous-binary')
        $zipBackup = [pscustomobject]@{ Path = $zipBackupRoot; Files = (Get-NodePilotDirectoryFileHashes -RootPath $zipBackupRoot) }
        if (@(Restore-NodePilotSetupFiles -Backup $zipBackup -InstallPath $zipInstall).Count -ne 0 -or
            @(Get-ChildItem -LiteralPath $zipInstall -Force).Count -ne 0) {
            throw 'An installation without setup files must not gain any from an update.'
        }
        Write-Host '  OK  an update keeps the GUI setup uninstaller and deploy\ byte for byte and refuses a changed backup' -ForegroundColor DarkGray
    }

    # The uninstaller's helper against real directories: every backup named the way the scripts
    # name them goes, nothing else does, and a junction is never followed.
    & {
        $uninstallErrors = $null
        $uninstallAst = [System.Management.Automation.Language.Parser]::ParseFile(
            $UninstallScriptPath, [ref]$null, [ref]$uninstallErrors)
        if ($uninstallErrors.Count) { throw 'Uninstaller contains PowerShell syntax errors.' }
        $removeFunction = $uninstallAst.Find({ param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Remove-NodePilotBinaryBackups'
        }, $false)
        if (-not $removeFunction) { throw 'Uninstaller backup cleanup helper was not found.' }
        . ([scriptblock]::Create($removeFunction.Extent.Text))
        function Write-Info { param([string]$Text) }
        function Write-Warn { param([string]$Text) }

        $parent = Join-Path $backupFixtureRoot 'uninstall'
        $junctionTarget = Join-Path $parent 'junction-target'
        $junction = Join-Path $parent 'NodePilot.backup.20261016-101010128-0123abcd'
        $expectedGone = @(
            'NodePilot.backup.20261016-101010123-0123abcd',
            ('NodePilot.backup.20261016-101010124-' + ('a' * 32)),
            ('NodePilot.rollback.20261016-101010125-' + ('b' * 32)))
        $expectedKept = @(
            'NodePilot',
            'NodePilot.backup.keep',
            'NodePilotX.backup.20261016-101010126-0123abcd',
            'OtherApp.backup.20261016-101010127-0123abcd')
        foreach ($name in @($expectedGone + $expectedKept)) {
            New-Item -ItemType Directory -Path (Join-Path $parent "$name\bin") -Force | Out-Null
            [IO.File]::WriteAllText((Join-Path $parent "$name\bin\NodePilot.Api.exe"), $name)
        }
        New-Item -ItemType Directory -Path $junctionTarget -Force | Out-Null
        [IO.File]::WriteAllText((Join-Path $junctionTarget 'keep.txt'), 'outside the backups')
        New-Item -ItemType Junction -Path $junction -Target $junctionTarget | Out-Null

        $failed = @(Remove-NodePilotBinaryBackups -InstallPath "$(Join-Path $parent 'NodePilot')\")
        $gone = @($expectedGone | Where-Object { Test-Path -LiteralPath (Join-Path $parent $_) })
        $kept = @($expectedKept | Where-Object { -not (Test-Path -LiteralPath (Join-Path $parent $_)) })
        if ($failed.Count -ne 0 -or $gone.Count -ne 0) {
            throw "The uninstaller must remove every binary backup (left: $($gone -join ', '); failed: $($failed -join ', '))."
        }
        if ($kept.Count -ne 0) {
            throw "The uninstaller removed directories that are not its backups: $($kept -join ', ')."
        }
        if (-not (Test-Path -LiteralPath $junction) -or
            -not (Test-Path -LiteralPath (Join-Path $junctionTarget 'keep.txt'))) {
            throw 'The uninstaller must not touch a junction named like a backup, nor what it points at.'
        }
        Write-Host '  OK  uninstall removes the binary backups beside the install root and nothing else' -ForegroundColor DarkGray
    }
}
finally {
    foreach ($fixtureBackup in @(Get-ChildItem -LiteralPath $backupFixtureRoot -Directory -Filter 'NodePilotFixture.*' -Force)) {
        Reset-FixtureDirectoryAcl -Path $fixtureBackup.FullName
    }
    Remove-Item -LiteralPath $backupFixtureRoot -Recurse -Force -ErrorAction SilentlyContinue
}
# Copied in with the same restricted writer as the configuration; a plain Copy-Item would inherit
# from DataPath.
Assert-TextMatches -Name 'the staged seed file gets a restricted ACL' `
    -Text $installerScript `
    -Pattern '(?s)\$seedTargetPath = Join-Path \$DataPath[\s\S]{0,300}Write-NodePilotRestrictedFile'

# --- first-admin bootstrap ---------------------------------------------------------------------
# An unattended rollout has nobody to type the setup token, so the setup spends it and writes down
# what it created. Three properties have to hold, and none of them is visible from the outside.

# The installation is already healthy when the bootstrap runs - the installer has passed its own
# health probe. Reporting a failed login as a failed installation would tell SCCM to retry a
# deployment that succeeded, and retrying an install is far more destructive than a missing account.
Assert-TextDoesNotMatch -Name 'a failed first login must not fail the installation' `
    -Text $installBranch -Pattern '(?s)bootstrap[\s\S]{0,600}(return 4|throw)'
# The generated password only exists in memory until this call; without it a silent installation
# ends with an account nobody can use.
Assert-TextMatches -Name 'a created admin has its credentials written down' `
    -Text $installBranch -Pattern "(?s)Status -eq 'Created'[\s\S]{0,300}Write-NodePilotBootstrapCredentialFile"
# An absent token means the users already exist. Reading that as "unreadable" would make a correctly
# provisioned machine look broken.
Assert-TextMatches -Name 'an absent token is told apart from an unreadable one' `
    -Text $installBranch -Pattern "(?s)tokenExists[\s\S]{0,600}AlreadyProvisioned"

# Read through the parameter, not through $scriptDirectory. Hard-coding the location made this
# contract unmutatable: a sandboxed copy could be broken however you liked and the check still read
# the pristine original next to itself, so it passed and proved nothing.
$artifactSecurity = Remove-CommentLines -Text (Get-Content -LiteralPath $ArtifactSecurityPath -Raw)
# Sliced to the function, not searched from its header. An unbounded window finds the definition of
# New-NodePilotAclProtectedFileStream that follows it, so the contract passed with the call removed
# from the writer entirely - it was measuring the wrong text.
$writerStart = $artifactSecurity.IndexOf('function Write-NodePilotBootstrapCredentialFile')
$writerEnd = $artifactSecurity.IndexOf('function New-NodePilotAclProtectedFileStream', $writerStart)
if ($writerStart -lt 0 -or $writerEnd -le $writerStart) {
    throw 'Deployment template check failed: could not delimit the credential-file writer.'
}
$credentialWriter = $artifactSecurity.Substring($writerStart, $writerEnd - $writerStart)
# ACL before content, through the same primitive the signed-artifact staging uses. A plain
# Set-Content would inherit from DataPath and hand a live admin password to whoever that lets in.
Assert-TextMatches -Name 'the credential file is created with its ACL, not given one afterwards' `
    -Text $credentialWriter -Pattern 'New-NodePilotAclProtectedFileStream'
Assert-TextDoesNotMatch -Name 'the credential file is never written with a plain cmdlet' `
    -Text $credentialWriter -Pattern 'Set-Content|Out-File'

# One emitter serving both the probe and the standalone mode. Two copies would drift into different
# field orders behind a Pascal reader that splits on position and has no way to notice.
$inventoryReads = @([regex]::Matches($setupAdapter, 'Get-NodePilotCertificateInventory'))
if ($inventoryReads.Count -ne 1) {
    throw ("Deployment template check failed: the setup adapter reads the certificate store in " +
           "$($inventoryReads.Count) places; both callers must go through " +
           'Add-NodePilotCertificateInventory so the line format cannot fork.')
}

# --- runtime payload contracts --------------------------------------------------------------------
$runtimeScript = Remove-CommentLines -Text (Get-Content -LiteralPath $RuntimePayloadScriptPath -Raw)

# deploy/README.md tells operators to install the plain runtime and specifically NOT the Hosting
# Bundle, which rewires IIS and restarts W3SVC on shared hosts. Bundling the wrong one would make
# the installer contradict its own documentation.
Assert-TextMatches -Name 'the payload is the standalone ASP.NET Core runtime' `
    -Text $runtimeScript -Pattern 'aspnetcore-runtime-win-x64\.exe'
Assert-TextDoesNotMatch -Name 'the payload must not be the IIS Hosting Bundle' `
    -Text $runtimeScript -Pattern 'dotnet-hosting-'
# This is a supply-chain boundary, not a convenience download.
Assert-TextMatches -Name 'the download is verified against the published digest' `
    -Text $runtimeScript -Pattern 'Get-Sha512'
Assert-TextMatches -Name 'the download is verified against a committed pin' `
    -Text $runtimeScript -Pattern 'Runtime payload hash mismatch'
Assert-TextMatches -Name 'the download must be signed by Microsoft' `
    -Text $runtimeScript -Pattern "SignerCertificate\.Subject -notmatch 'Microsoft Corporation'"
Assert-TextDoesNotMatch -Name 'certificate validation is never relaxed for the download' `
    -Text $runtimeScript -Pattern 'SkipCertificateCheck|ServerCertificateValidationCallback|TrustAllCerts'
Assert-TextMatches -Name 'runtime payload selection enforces the patched 10.0.11 floor' `
    -Text $runtimeScript -Pattern "MinimumSupportedRuntime\s*=\s*\[version\]'10\.0\.11'"
Assert-TextMatches -Name 'explicit runtime versions below the floor are rejected' `
    -Text $runtimeScript -Pattern '\$selectedVersion\s+-lt\s+\$MinimumSupportedRuntime'

$runtimeLock = Get-Content -LiteralPath (Join-Path $scriptDirectory 'server\runtime-payload.lock.json') -Raw |
    ConvertFrom-Json
# Two packages, so two key shapes. dotnet-runtime-* is the host; without it the framework has
# nothing to load it. 'dotnet-hosting-' is still excluded by the alternation.
foreach ($property in $runtimeLock.PSObject.Properties) {
    if ($property.Name -notmatch '^(aspnetcore-runtime|dotnet-runtime)-(?<version>\d+\.\d+\.\d+)-win-x64\.exe$') {
        throw "Deployment template check failed: unrecognised runtime lock key '$($property.Name)'"
    }
    if ([version]$Matches.version -lt [version]'10.0.11') {
        throw "Deployment template check failed: runtime lock includes vulnerable payload $($Matches.version)"
    }
}
Assert-TextMatches -Name 'the payload fetches the .NET host as well as the framework' `
    -Text $runtimeScript -Pattern "FileName = 'dotnet-runtime-win-x64\.exe'"
# The pin check runs in the pre-flight, so a .NET release without a pin fails the run before the
# publish and the desktop installer have spent their time, and no unsigned installer is left behind.
Assert-TextMatches -Name 'the build fetches the runtime payload before it publishes anything' `
    -Text (Remove-CommentLines -Text $buildScript) `
    -Pattern "(?s)Get-DotnetRuntimePayload\.ps1'\) -OutputDirectory \`$RuntimePayloadPath[\s\S]*?\[build\] dotnet publish \(\`$Configuration"

# --- Operator clients are part of the shipped artifact ----------------------------------------
# Until 1.2.7 the server ZIP held exactly one executable and both clients were something the
# operator had to build from source, which the docs said out loud. `np` is the documented way to
# drive an installation from a script and nodepilot-mcp is the only way to point an AI agent at
# it, so "not shipped" meant "not really available".
Assert-TextMatches -Name 'server build publishes the CLI' `
    -Text $buildScript -Pattern 'NodePilot\.Cli\.csproj'
Assert-TextMatches -Name 'server build publishes the MCP server' `
    -Text $buildScript -Pattern 'NodePilot\.Mcp\.csproj'
Assert-TextMatches -Name 'server build stages the clients under tools\' `
    -Text $buildScript -Pattern 'Join-Path \$StageDir \("tools'
Assert-TextMatches -Name 'server build fails when a client executable is missing' `
    -Text $buildScript -Pattern 'but it is missing\. Check publish output'

Assert-TextMatches -Name 'desktop build publishes the CLI' `
    -Text $desktopBuildScript -Pattern 'NodePilot\.Cli\.csproj'
Assert-TextMatches -Name 'desktop build publishes the MCP server' `
    -Text $desktopBuildScript -Pattern 'NodePilot\.Mcp\.csproj'
# Desktop promises zero prerequisites: a framework-dependent client would need a shared runtime
# that the package deliberately does not install.
Assert-TextMatches -Name 'desktop clients are self-contained' `
    -Text $desktopBuildScript -Pattern '(?s)Publishing operator clients.*?--self-contained true'

$desktopIss = Get-Content -LiteralPath (Join-Path $scriptDirectory 'desktop\NodePilot.iss') -Raw
Assert-TextMatches -Name 'desktop installer ships the tools directory' `
    -Text $desktopIss -Pattern '(?m)^Source:\s*"\{#StageDir\}\\tools\\\*"'

# PATH registration: added on install AND on update (an installation predating the shipped
# clients has no entry to keep), removed on uninstall before the directory it points at is gone.
Assert-TextMatches -Name 'installer puts the CLI on the machine PATH' `
    -Text $installer -Pattern "Add-NodePilotPathEntry"
Assert-TextMatches -Name 'updater puts the CLI on the machine PATH' `
    -Text $updateScript -Pattern "Add-NodePilotPathEntry"
Assert-TextMatches -Name 'uninstaller removes the CLI from the machine PATH' `
    -Text $uninstallScript -Pattern "Remove-NodePilotPathEntry"
# All three share one implementation; three copies of the same string surgery is how one of
# them ends up subtly different.
foreach ($pathConsumer in @(
        @{ Name = 'installer';   Text = $installer },
        @{ Name = 'updater';     Text = $updateScript },
        @{ Name = 'uninstaller'; Text = $uninstallScript })) {
    Assert-TextMatches -Name "$($pathConsumer.Name) uses the shared PATH helper" `
        -Text $pathConsumer.Text -Pattern "MachinePath\.ps1"
    # The directory literal itself, on ONE line. Asserting only the helper name let a mangled
    # path through into 1.2.8 and 1.2.9: an editing slip turned 'tools\np' into a string
    # containing a literal newline, so Test-Path threw "Illegal characters in path", the catch
    # downgraded it to a warning, and `np` silently never reached the machine PATH. The install
    # itself succeeded every time, which is exactly why nobody noticed.
    Assert-TextMatches -Name "$($pathConsumer.Name) names the tools\np directory on one line" `
        -Text $pathConsumer.Text -Pattern "Join-Path \`$InstallPath 'tools\\np'"
}

# Every failure in those blocks is a warning, so a PATH entry that never lands leaves the operator
# reading "Installation complete" and finding no np. Install and update read the value back, and
# the installer's closing summary states the outcome either way.
foreach ($pathVerifier in @(
        @{ Name = 'installer'; Text = $installer },
        @{ Name = 'updater';   Text = $updateScript })) {
    Assert-TextMatches -Name "$($pathVerifier.Name) reads the machine PATH back after writing it" `
        -Text $pathVerifier.Text `
        -Pattern '(?s)SetEnvironmentVariable.*?Test-NodePilotPathContains[^\r\n]*`?\s*-PathValue \(\[Environment\]::GetEnvironmentVariable'
}
Assert-TextMatches -Name 'installer reports the CLI PATH outcome in its summary' `
    -Text $installer -Pattern '\$cliPathState'

# Both staging lists must carry every helper the entry points dot-source. Neither list is derived
# from the code, and the server installer's copy was missing MachinePath.ps1: the PATH block is
# wrapped in try/catch, so the failed dot-source became a warning and `np` silently never reached
# the machine PATH on any GUI installation, while script installs worked. Derive the requirement
# instead of maintaining a third hand-written list.
$entryPointHelpers = [System.Collections.Generic.SortedSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($entryPoint in 'Install-NodePilot.ps1', 'Update-NodePilot.ps1', 'Uninstall-NodePilot.ps1') {
    $text = Get-Content -LiteralPath (Join-Path $scriptDirectory $entryPoint) -Raw
    foreach ($match in [regex]::Matches($text, '\$PSScriptRoot[^\r\n)]*?''([A-Za-z0-9.\-]+\.ps1)''')) {
        [void]$entryPointHelpers.Add($match.Groups[1].Value)
    }
}
if ($entryPointHelpers.Count -eq 0) {
    throw 'No $PSScriptRoot helper references found in the entry points - the extraction pattern has gone stale.'
}
$serverBuildScript = Get-Content -LiteralPath $ServerBuildScriptPath -Raw
foreach ($helper in $entryPointHelpers) {
    Assert-TextMatches -Name "the deploy-scripts zip ships $helper" `
        -Text $buildScript -Pattern ([regex]::Escape("'$helper'"))
    Assert-TextMatches -Name "the server setup payload ships $helper" `
        -Text $serverBuildScript -Pattern ([regex]::Escape("'$helper'"))
}

# The Switcher drives NodePilot through np.exe. Without a server URL it falls back to the
# CLI's own configuration, which is per-user and DPAPI-protected - the setup account is not the
# account that later runs the switcher, so only the shipped configuration can carry it. Same
# one-line rule as the PATH directory above, for the same reason.
$switcherConfigHelper = Get-Content -LiteralPath (Join-Path $scriptDirectory 'SwitcherConfig.ps1') -Raw
foreach ($switcherConsumer in @(
        @{ Name = 'installer'; Text = $installer },
        @{ Name = 'updater';   Text = $updateScript })) {
    Assert-TextMatches -Name "$($switcherConsumer.Name) names the switcher configuration on one line" `
        -Text $switcherConsumer.Text `
        -Pattern "Join-Path \`$InstallPath 'tools\\switcher\\switcher\.json'"
    Assert-TextMatches -Name "$($switcherConsumer.Name) uses the shared switcher-config helper" `
        -Text $switcherConsumer.Text -Pattern 'SwitcherConfig\.ps1'
    Assert-TextMatches -Name "$($switcherConsumer.Name) writes the server URL through the helper" `
        -Text $switcherConsumer.Text -Pattern 'Set-NodePilotSwitcherServerUrl'
}
# The update wipes and repopulates the install directory, so it has to carry the previous value
# across - otherwise every upgrade silently reverts serverUrl to the shipped template. Anchored on
# the byte copy taken before the forward wipe and written back after it.
Assert-TextMatches -Name 'the updater reads the previous server URL before wiping the directory' `
    -Text $updateCode `
    -Pattern '(?s)\$previousSwitcherConfigBytes = \[IO\.File\]::ReadAllBytes\(\$switcherConfigPath\).*?Remove-Item -Recurse -Force.*?WriteAllBytes\(\$switcherConfigPath, \$previousSwitcherConfigBytes\)'
Assert-TextMatches -Name 'the switcher-config helper refuses to write a file that will not parse' `
    -Text $switcherConfigHelper -Pattern '(?s)\$updated \| ConvertFrom-Json.*?WriteAllText'
Assert-TextMatches -Name 'the switcher-config helper writes without a BOM' `
    -Text $switcherConfigHelper -Pattern 'New-Object System\.Text\.UTF8Encoding \$false'

# --- desktop installer contracts ----------------------------------------------------------------
# Two defects that both looked like a successful installation and were only visible to the user as
# "the app does not work". Neither had any automated coverage before.
$desktopIss = Get-Content -LiteralPath $DesktopIssPath -Raw
$desktopProvision = Get-Content -LiteralPath $DesktopProvisionScriptPath -Raw

# 1. Provisioning ran as a [Run] entry, which discards the exit code: a run that aborted (port pool
#    exhausted, API never healthy, cluster secrets gone) still produced "Setup completed
#    successfully" and a dead app. It must run from [Code], where ResultCode can be read.
Assert-TextDoesNotMatch -Name 'the desktop setup must not provision from a [Run] entry' `
    -Text $desktopIss -Pattern '(?mi)^\s*Filename:\s*"powershell\.exe".*Provision-LocalDb\.ps1'
Assert-TextMatches -Name 'the desktop setup provisions at ssPostInstall' `
    -Text $desktopIss -Pattern '(?s)CurStep\s*=\s*ssPostInstall\s*then\s*ProvisionRuntime\(\)'
Assert-TextMatches -Name 'the desktop provisioning exit code is inspected' `
    -Text $desktopIss -Pattern '(?s)procedure ProvisionRuntime\(\).*?ProvisionOk\s*:=\s*\(ResultCode\s*=\s*0\)'
Assert-TextMatches -Name 'a failed desktop provisioning names its log' `
    -Text $desktopIss -Pattern 'nodepilot-provision\.log'
# The launch step must be gated, otherwise a failed provisioning is followed by the shell throwing
# its own error dialog for a problem the user was already told about.
Assert-TextMatches -Name 'the desktop shell launch is gated on provisioning success' `
    -Text $desktopIss -Pattern '(?s)Filename:\s*"\{app\}\\desktop\\NodePilot\.exe".*?Check:\s*ProvisionSucceeded'

# 2. The first-run handoff was written to the ELEVATED process's profile while Inno launches the
#    shell as the interactive user (runasoriginaluser). Whenever a standard user elevated with a
#    different administrator's credentials those are two different profiles, the shell never found
#    the token, and the only remaining copy was SYSTEM-owned and unreadable. Pin that the profile is
#    resolved rather than assumed - asserting merely that the function is *called* would not catch a
#    regression that passes it the wrong value, which is how the 1.2.8 PATH defect slipped through.
#    The console user is no substitute either: under RDP or a switched user it is someone else.
#    Setup identifies the account that started it and passes its SID.
Assert-TextMatches -Name 'the handoff target comes from the resolved profile' `
    -Text $desktopProvision -Pattern '(?s)\$handoffBase\s*=\s*\$handoffTarget\.LocalAppData'
Assert-TextMatches -Name 'the handoff ACL is granted to the resolved user' `
    -Text $desktopProvision -Pattern '(?s)\$handoffOwnerSid\s*=\s*\$handoffTarget\.Sid'
Assert-TextMatches -Name 'the handoff directory is built from the resolved base' `
    -Text $desktopProvision -Pattern "\`$handoffDir = Join-Path \`$handoffBase 'NodePilot'"
Assert-TextDoesNotMatch -Name 'the handoff base never defaults to this process profile' `
    -Text $desktopProvision -Pattern '\$handoffBase\s*=\s*\$env:LOCALAPPDATA'
Assert-TextMatches -Name 'setup identifies the account that started it as that account' `
    -Text $desktopIss -Pattern '(?s)function OriginalUserSid\(\).*?ExecAsOriginalUser\(.*?WindowsIdentity\]::GetCurrent\(\)\.User\.Value'
Assert-TextMatches -Name 'setup passes that account to the provisioner' `
    -Text $desktopIss -Pattern "(?s)procedure ProvisionRuntime\(\).*?SetupUserSid := OriginalUserSid\(\);.*?-HandoffUserSid"
& {
    $tokens = $null; $parseErrors = $null
    $provisionAst = [Management.Automation.Language.Parser]::ParseInput($desktopProvision, [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count) { throw 'Desktop provisioner did not parse.' }
    $resolver = $provisionAst.Find({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Resolve-DesktopHandoffTarget'
    }, $false)
    if (-not $resolver) { throw 'Resolve-DesktopHandoffTarget was not found in the desktop provisioner.' }
    . ([scriptblock]::Create($resolver.Extent.Text))
    $fixtureProfile = Join-Path ([IO.Path]::GetTempPath()) ('nodepilot-handoff-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $fixtureProfile | Out-Null
    $setupUserSid = 'S-1-5-21-1111111111-2222222222-3333333333-1001'
    $consoleUserSid = 'S-1-5-21-1111111111-2222222222-3333333333-1003'
    $consoleProfile = Join-Path $fixtureProfile 'console'
    New-Item -ItemType Directory -Path $consoleProfile | Out-Null
    function Get-ItemProperty {
        param($Path, $Name, $ErrorAction)
        if ($Path -like "*\ProfileList\$setupUserSid") { return [pscustomobject]@{ ProfileImagePath = $fixtureProfile } }
        if ($Path -like "*\ProfileList\$consoleUserSid") { return [pscustomobject]@{ ProfileImagePath = $consoleProfile } }
        throw "fixture: no profile at $Path"
    }
    # A console user that differs from the setup user, as under RDP or a switched user.
    $script:consoleSid = $consoleUserSid
    $script:consoleQueries = 0
    function Get-DesktopConsoleUserSid { $script:consoleQueries++; $script:consoleSid }
    try {
        $target = Resolve-DesktopHandoffTarget -HandoffUserSid $setupUserSid
        if ($target.Sid.Value -ne $setupUserSid -or $target.LocalAppData -ne (Join-Path $fixtureProfile 'AppData\Local') -or
            $script:consoleQueries -ne 0) {
            throw 'Deployment template check failed: the handoff must go to the account that started setup.'
        }
        # Software distribution runs setup as SYSTEM, which never runs the shell.
        $target = Resolve-DesktopHandoffTarget -HandoffUserSid 'S-1-5-18'
        if ($target.Sid.Value -ne $consoleUserSid -or $target.LocalAppData -ne (Join-Path $consoleProfile 'AppData\Local')) {
            throw 'Deployment template check failed: setup run as SYSTEM must hand over to the console user.'
        }
        $script:consoleSid = $null
        $target = Resolve-DesktopHandoffTarget -HandoffUserSid 'S-1-5-18' 3>$null
        if ($target.LocalAppData -ne $env:LOCALAPPDATA -or
            $target.Sid.Value -ne ([System.Security.Principal.WindowsIdentity]::GetCurrent()).User.Value) {
            throw 'Deployment template check failed: setup run as SYSTEM with nobody signed in must keep the handoff with that account.'
        }
        foreach ($case in @(
                @{ Name = 'no setup account'; Sid = '' },
                @{ Name = 'an account without a profile'; Sid = 'S-1-5-21-1111111111-2222222222-3333333333-1002' },
                @{ Name = 'a value that is not a SID'; Sid = 'CONTOSO\someone' })) {
            $refused = $false
            try { [void](Resolve-DesktopHandoffTarget -HandoffUserSid $case.Sid) } catch { $refused = $true }
            if (-not $refused) {
                throw "Deployment template check failed: the handoff must fail explicitly for $($case.Name)."
            }
        }
    }
    finally { Remove-Item -LiteralPath $fixtureProfile -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Host '  OK  the first-run handoff goes to the setup account, to the console user when setup ran as a service account, and fails explicitly when it is unknown' -ForegroundColor DarkGray
}

# Same contract as the server uninstaller: a failed cleanup keeps the installation retryable.
$desktopUninstallStep = [regex]::Match($desktopIss,
    '(?s)procedure CurUninstallStepChanged\(CurUninstallStep: TUninstallStep\);.*?\r?\nend;').Value
Assert-TextMatches -Name 'a failed desktop cleanup aborts the uninstall' `
    -Text $desktopUninstallStep -Pattern '(?s)else if ResultCode <> 0 then\s*begin.*?Abort;\s*end;'
Assert-TextMatches -Name 'a desktop cleanup that cannot start aborts the uninstall' `
    -Text $desktopUninstallStep -Pattern "(?s)if not Exec\('powershell\.exe', Params.*?then\s*begin.*?Abort;\s*end"
Assert-TextMatches -Name 'a missing desktop cleanup script aborts while a service is registered' `
    -Text $desktopUninstallStep -Pattern '(?s)if not FileExists\(ScriptPath\) then.*?RegKeyExists\(HKLM64, ''SYSTEM\\CurrentControlSet\\Services\\NodePilot''\).*?Abort;'

# 2b. Install over an installation, uninstall, install again. Each defect below left a machine that
#     looked installed or uninstalled and was neither.
$desktopDirectory = Split-Path -Parent $DesktopIssPath
$desktopUninstall = Get-Content -LiteralPath (Join-Path $desktopDirectory 'Uninstall-Desktop.ps1') -Raw
$desktopPrepare   = Get-Content -LiteralPath (Join-Path $desktopDirectory 'Prepare-DesktopSetup.ps1') -Raw
$desktopRuntime   = Get-Content -LiteralPath (Join-Path $desktopDirectory 'DesktopRuntime.ps1') -Raw
$desktopUpdate    = Get-Content -LiteralPath (Join-Path $desktopDirectory 'Update-Desktop.ps1') -Raw
& {
    $tokens = $null; $parseErrors = $null
    $ast = [Management.Automation.Language.Parser]::ParseInput($desktopUpdate, [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count) { throw 'Desktop updater did not parse.' }
    $command = $ast.Find({ param($node)
        $node -is [Management.Automation.Language.CommandAst] -and
        $node.GetCommandName() -eq 'powershell.exe' -and $node.Extent.Text.Contains('Provision-LocalDb.ps1')
    }, $true)
    if (-not $command) { throw 'Desktop reprovisioning invocation missing.' }
    function powershell.exe {
        param([switch]$NoProfile, $ExecutionPolicy, $File, $InstallPath, $DataPath, $ApiServiceName, $DbServiceName, $HandoffUserSid)
        [pscustomobject]@{ Install = $InstallPath; Data = $DataPath; Api = $ApiServiceName; Db = $DbServiceName; Sid = $HandoffUserSid }
    }
    $InstallPath = Join-Path $env:TEMP 'custom app'
    $DataPath = Join-Path $env:TEMP 'custom data'
    $ApiServiceName = 'CustomApi'; $DbServiceName = 'CustomDb'
    $HandoffUserSid = 'S-1-5-21-1-2-3-1001'
    $actual = & ([scriptblock]::Create($command.Extent.Text))
    if ($actual.Install -ne $InstallPath -or $actual.Data -ne $DataPath -or
        $actual.Api -ne $ApiServiceName -or $actual.Db -ne $DbServiceName) {
        throw 'Desktop reprovisioning lost custom paths or service identities.'
    }
    if ($actual.Sid -ne $HandoffUserSid) {
        throw 'Desktop reprovisioning must name the account that receives the first-run handoff.'
    }
}

# A failed provisioning ended an unattended install with exit code 0, or - worse - left it waiting
# forever on a message box that /SUPPRESSMSGBOXES does not suppress.
Assert-TextMatches -Name 'a failed desktop provisioning makes setup exit non-zero' `
    -Text $desktopIss -Pattern '(?s)function GetCustomSetupExitCode\(\).*?if ProvisionOk then'
Assert-TextDoesNotMatch -Name 'the desktop setup shows no message box an unattended run cannot suppress' `
    -Text $desktopIss -Pattern '(?<![A-Za-z])MsgBox\('

# Setup copied files while the shell, the API service and PostgreSQL still held them open.
Assert-TextMatches -Name 'the desktop setup stops the existing installation before copying files' `
    -Text $desktopIss -Pattern '(?s)function PrepareToInstall\(.*?Prepare-DesktopSetup\.ps1.*?ResultCode\s*<>\s*0'
Assert-TextMatches -Name 'the desktop setup-time scripts ship as a dontcopy tree' `
    -Text $desktopIss -Pattern '(?m)^Source:\s*"\{#StageDir\}\\setup\\\*";\s*Flags:\s*dontcopy'
Assert-TextMatches -Name 'the desktop preparation stops the runtime' `
    -Text $desktopPrepare -Pattern 'Stop-DesktopRuntime'

# Services were deleted after a fixed sleep. A process still running left the service "marked for
# deletion", and registering it again failed.
foreach ($serviceConsumer in @(
        @{ Name = 'provisioner'; Text = $desktopProvision },
        @{ Name = 'uninstaller'; Text = $desktopUninstall },
        @{ Name = 'updater';     Text = $desktopUpdate })) {
    Assert-TextMatches -Name "the desktop $($serviceConsumer.Name) uses the shared runtime helpers" `
        -Text $serviceConsumer.Text -Pattern "Join-Path \`$PSScriptRoot 'DesktopRuntime\.ps1'"
    Assert-TextDoesNotMatch -Name "the desktop $($serviceConsumer.Name) does not delete services itself" `
        -Text $serviceConsumer.Text -Pattern 'sc\.exe\s+delete'
}
Assert-TextMatches -Name 'desktop service removal waits until the service is gone' `
    -Text $desktopRuntime -Pattern '(?s)function Remove-DesktopService.*?sc\.exe delete.*?while \(Test-DesktopServiceExists'

# A cold first start takes minutes on a slow machine, and Windows ends a service that has not
# connected to the service manager within 30 seconds.
Assert-TextMatches -Name 'the desktop provisioner waits for PostgreSQL before starting the API' `
    -Text $desktopProvision -Pattern '(?s)pg_isready\.exe.*?Waiting for readiness'
Assert-TextMatches -Name 'the desktop provisioner starts the API again after a failed start' `
    -Text $desktopRuntime -Pattern '(?s)function Test-DesktopServiceGaveUp.*?-ne ''Stopped''.*?sc\.exe start \$Name'
Assert-TextMatches -Name 'the desktop provisioner waits by time and asks whether the API gave up' `
    -Text $desktopProvision -Pattern '(?s)\$readyDeadline = \(Get-Date\)\.AddMinutes\(15\).*?Test-DesktopServiceGaveUp -Name \$ApiServiceName'

# The data question never reached the script: Inno freezes [UninstallRun] parameters at install time.
Assert-TextDoesNotMatch -Name 'the desktop uninstall does not run from [UninstallRun]' `
    -Text $desktopIss -Pattern '(?m)^\[UninstallRun\]'
Assert-TextMatches -Name 'the desktop uninstall asks whether to keep the data' `
    -Text $desktopIss -Pattern '(?s)function InitializeUninstall\(.*?SuppressibleTaskDialogMsgBox'
Assert-TextMatches -Name 'the desktop uninstall passes the purge decision to the script' `
    -Text $desktopIss -Pattern '(?s)procedure CurUninstallStepChanged\(.*?Uninstall-Desktop\.ps1.*?if UninstallPurgeData then\s*Params := Params \+ '' -PurgeData'''
Assert-TextMatches -Name 'the desktop uninstall exit code is inspected' `
    -Text $desktopIss -Pattern '(?s)procedure CurUninstallStepChanged\(.*?ResultCode\s*<>\s*0'
Assert-TextMatches -Name 'the desktop purge deletes the data directory' `
    -Text $desktopUninstall -Pattern '(?s)if \(\$PurgeData\).*?Remove-DesktopDirectory -Path \$DataPath'
Assert-TextMatches -Name 'the desktop uninstaller exits non-zero when something is left behind' `
    -Text $desktopUninstall -Pattern '(?s)\$problems\.Count -gt 0.*?exit 1'

# Every helper a desktop script dot-sources must be staged next to it: deploy\ for the installed
# scripts, setup\ for what runs before the files are copied.
$desktopBuild = Get-Content -LiteralPath $DesktopBuildScriptPath -Raw
foreach ($stageTree in @(
        @{ Stage = 'deployStage'; Scripts = @('Provision-LocalDb.ps1', 'Uninstall-Desktop.ps1', 'Update-Desktop.ps1') },
        @{ Stage = 'setupStage';  Scripts = @('Prepare-DesktopSetup.ps1') })) {
    $listMatch = [regex]::Match($desktopBuild,
        "foreach \(\`$f in @\(([^)]*)\)\) \{\s*Copy-Item -LiteralPath \(Join-Path \`$PSScriptRoot \`$f\) -Destination \`$$($stageTree.Stage)")
    if (-not $listMatch.Success) { throw "Deployment template check failed: the desktop build has no staging list for `$$($stageTree.Stage)." }
    $required = [System.Collections.Generic.SortedSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($script in $stageTree.Scripts) {
        [void]$required.Add($script)
        $scriptText = Get-Content -LiteralPath (Join-Path $desktopDirectory $script) -Raw
        foreach ($helper in [regex]::Matches($scriptText, "Join-Path \`$PSScriptRoot '([A-Za-z0-9.\-]+\.ps1)'")) {
            [void]$required.Add($helper.Groups[1].Value)
        }
    }
    foreach ($file in $required) {
        # Shared deployment helpers live one directory above desktop and are copied
        # explicitly; check that source and destination as well as the local list.
        $sharedCopyPattern = 'Copy-Item -LiteralPath \(Join-Path \(Split-Path -Parent \$PSScriptRoot\) ' +
            [regex]::Escape("'$file'") + '\) -Destination \$' + [regex]::Escape($stageTree.Stage) + '\b'
        if ([regex]::IsMatch($desktopBuild, $sharedCopyPattern)) { continue }
        Assert-TextMatches -Name "the desktop build stages $file into `$$($stageTree.Stage)" `
            -Text $listMatch.Groups[1].Value -Pattern ([regex]::Escape("'$file'"))
    }
}

# 3. The bundled PostgreSQL major. A cluster initialised by one major cannot be opened by another,
#    and this package upgrades in place over the pgdata a previous version created. Staging a
#    runtime from a different major compiles, signs and ships without a single warning, and then
#    fails against every installation it lands on - the operator's first symptom is a database
#    service that will not start. Minor versions may move freely; the major is a contract.
$desktopPayloadHelperPath = Join-Path $scriptDirectory 'desktop\Assert-DesktopRuntimePayload.ps1'
if (-not (Test-Path -LiteralPath $desktopPayloadHelperPath -PathType Leaf)) {
    throw "Deployment template check failed: missing file '$desktopPayloadHelperPath'."
}
$desktopPayloadHelper = Remove-CommentLines -Text (Get-Content -LiteralPath $desktopPayloadHelperPath -Raw)
$desktopBuildCode = Remove-CommentLines -Text $desktopBuildScript

Assert-TextMatches -Name 'the bundled PostgreSQL major is one named constant' `
    -Text $desktopBuildCode -Pattern '\$DesktopPostgresMajorVersion\s*=\s*16\b'
Assert-TextMatches -Name 'the desktop build asserts the bundled PostgreSQL major' `
    -Text $desktopBuildCode `
    -Pattern 'Assert-DesktopPostgresPayload\s+-PgRootPath\s+\$PgBinariesPath\s+-ExpectedMajorVersion\s+\$DesktopPostgresMajorVersion'

# Before the binaries are copied, so a wrong distribution costs seconds rather than a full
# publish + SPA + Electron build - and so it can never be staged in the first place.
$pgAssertIndex = $desktopBuildScript.IndexOf('Assert-DesktopPostgresPayload -PgRootPath $PgBinariesPath')
$pgStageIndex = $desktopBuildScript.IndexOf("Write-Step 'Staging PostgreSQL binaries")
if ($pgAssertIndex -lt 0 -or $pgStageIndex -lt 0 -or $pgAssertIndex -gt $pgStageIndex) {
    throw 'Deployment template check failed: the bundled PostgreSQL major must be asserted before those binaries are staged.'
}

# Read out of the binary, never out of the folder name: every EDB distribution unpacks to a
# directory called plain 'pgsql', so there is no version in the path to trust in the first place.
Assert-TextMatches -Name 'the PostgreSQL major is read from the payload binary' `
    -Text $desktopPayloadHelper -Pattern "Join-Path \`$PgRootPath 'bin\\postgres\.exe'"
Assert-TextMatches -Name 'the PostgreSQL major comes from that binary version resource' `
    -Text $desktopPayloadHelper -Pattern 'FileVersionInfo\]::GetVersionInfo\(\$postgresExe\)'
Assert-TextDoesNotMatch -Name 'the PostgreSQL major must not be parsed out of the path' `
    -Text $desktopPayloadHelper -Pattern '\$PgRootPath\s*-(match|like|split)\b'
# An operator staring at a failed build needs both numbers; "wrong version" only sends them
# guessing.
Assert-TextMatches -Name 'a PostgreSQL major mismatch names the found and the expected version' `
    -Text $desktopPayloadHelper -Pattern '(?s)major version \$actualMajor[\s\S]{0,200}\$ExpectedMajorVersion'

# 4. The desktop shortcut was unconditional. On a shared or managed machine that is somebody else's
#    decision, and Inno's [Tasks] idiom is exactly the place to hand it back - checked by default,
#    as is conventional for a desktop application.
Assert-TextMatches -Name 'the desktop setup declares an opt-out desktop-icon task' `
    -Text $desktopIss -Pattern '(?m)^Name:\s*"desktopicon";'
Assert-TextMatches -Name 'the desktop shortcut is bound to that task' `
    -Text $desktopIss -Pattern '(?m)^Name:\s*"\{commondesktop\}\\NodePilot";.*\bTasks:\s*desktopicon\b'
# Unticking a shortcut must not cost the user their only entry point.
Assert-TextDoesNotMatch -Name 'the Start-Menu entry stays unconditional' `
    -Text $desktopIss -Pattern '(?m)^Name:\s*"\{group\}\\NodePilot";.*\bTasks:'
# 'unchecked' on this task would quietly reverse the convention it exists to follow.
Assert-TextDoesNotMatch -Name 'the desktop-icon task is checked by default' `
    -Text $desktopIss -Pattern '(?m)^Name:\s*"desktopicon";[^\r\n]*\bFlags:[^\r\n]*\bunchecked\b'
# Inno concatenates a repeated section header instead of rejecting it, so a second, contradicting
# task list would be merged in silently.
$desktopTaskSections = @([regex]::Matches($desktopIss, '(?m)^\s*\[Tasks\]\s*$'))
if ($desktopTaskSections.Count -ne 1) {
    throw ("Deployment template check failed: the desktop setup declares " +
           "$($desktopTaskSections.Count) [Tasks] sections; expected exactly 1.")
}

$ssoDocumentation = Get-Content -LiteralPath $SsoDocumentationPath -Raw
Assert-TextMatches -Name 'SPN examples use duplicate-safe registration' `
    -Text $ssoDocumentation -Pattern '(?m)^\s*setspn\s+-S\s+HTTP/'
Assert-TextDoesNotMatch -Name 'SPN examples must not use duplicate-unsafe registration' `
    -Text $ssoDocumentation -Pattern '(?m)^\s*setspn\s+-A\s+HTTP/'

Write-Host ("Deployment template checks passed ({0} HAProxy contracts, appsettings JSON, installer, update, pre-flight, uninstall, server setup, desktop setup, adapter, runtime payload and SPN contracts)." -f `
    $requiredHaproxyContracts.Count) -ForegroundColor Green
