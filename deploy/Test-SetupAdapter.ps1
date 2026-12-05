#requires -Version 5.1
<#
.SYNOPSIS
    Behavioural self-test of the setup answer-file contract.
.DESCRIPTION
    Runs without admin rights, without a database, and without touching the machine, so CI can run
    it under both Windows PowerShell 5.1 and PowerShell 7.

    Static text checks cannot cover this surface: a key splatted into the wrong provider, a
    password that fails to round-trip, or an unknown key that is accepted look identical in the
    source and only show up during a real installation.
.PARAMETER SetupContractPath
    The contract under test. Defaults to deploy/SetupContract.ps1.
.PARAMETER PreflightPath
    Defaults to deploy/Preflight.ps1. Used for the report-do-not-throw case.
#>

[CmdletBinding()]
param(
    [string]$SetupContractPath,
    [string]$PreflightPath,
    [string]$ServiceControlPath,
    [string]$SetupAdapterPath,
    [string]$ArtifactSecurityPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0

$scriptDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrWhiteSpace($SetupContractPath)) {
    $SetupContractPath = Join-Path $scriptDirectory 'SetupContract.ps1'
}
if ([string]::IsNullOrWhiteSpace($PreflightPath)) {
    $PreflightPath = Join-Path $scriptDirectory 'Preflight.ps1'
}
if ([string]::IsNullOrWhiteSpace($ServiceControlPath)) {
    $ServiceControlPath = Join-Path $scriptDirectory 'ServiceControl.ps1'
}
# Run as a process rather than dot-sourced: it takes a mandatory -Mode and ends in `exit`.
if ([string]::IsNullOrWhiteSpace($SetupAdapterPath)) {
    $SetupAdapterPath = Join-Path $scriptDirectory 'Invoke-NodePilotSetup.ps1'
}
# Loaded because the adapter loads it: the CSPRNG behind the generated bootstrap password and the
# ACL-protected credential writer both live there.
if ([string]::IsNullOrWhiteSpace($ArtifactSecurityPath)) {
    $ArtifactSecurityPath = Join-Path $scriptDirectory 'ArtifactSecurity.ps1'
}
foreach ($path in @($SetupContractPath, $PreflightPath, $ServiceControlPath, $SetupAdapterPath, $ArtifactSecurityPath)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Setup adapter check failed: missing file '$path'."
    }
}

. $SetupContractPath
. $PreflightPath
. $ServiceControlPath
. $ArtifactSecurityPath

# ServiceControl.ps1 logs through the host script's writers. The harness has to define them or the
# -Force path throws on its first warning.
function Write-Info { param([string]$Text) Write-Verbose $Text }
function Write-Warn { param([string]$Text) Write-Verbose $Text }

$script:Passed = 0

function Assert-True {
    param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][bool]$Condition)
    if (-not $Condition) { throw "Setup adapter check failed: $Name" }
    $script:Passed++
}

function Assert-Throws {
    <#
      Asserts both that the action throws and that the message names the offending key, so an
      unattended answer file tells the operator which key is wrong.
    #>
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][scriptblock]$Action,
        [Parameter(Mandatory)][string]$MessagePattern
    )
    $message = $null
    try { & $Action }
    catch { $message = $_.Exception.Message }
    if ($null -eq $message) { throw "Setup adapter check failed: $Name (nothing was thrown)" }
    if ($message -notmatch $MessagePattern) {
        throw "Setup adapter check failed: $Name (message '$message' does not match '$MessagePattern')"
    }
    $script:Passed++
}

$workingDirectory = Join-Path ([IO.Path]::GetTempPath()) ("nodepilot-setup-test-" + [Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $workingDirectory)

function New-AnswerFile {
    param([Parameter(Mandatory)][string]$Json, [string]$Name = 'answers.json')
    $path = Join-Path $workingDirectory $Name
    [IO.File]::WriteAllBytes($path, [Text.Encoding]::UTF8.GetBytes($Json))
    return $path
}

try {
    # --- torture round-trip -------------------------------------------------------------------
    # UNC paths, embedded quotes, umlauts, dollar signs and template braces all appear in real
    # answers and each one can break the Pascal-side JSON writer. The long password exercises the
    # SecureString path at length.
    $password = ('A1!"$%&' + ('x' * 190) + '{{end}}')
    $torture = @{
        schemaVersion = 1
        mode          = 'install'
        installPath   = 'C:\Program Files\NodePilot "Prod"'
        dataPath      = '\\fileserver\share$\NodePilot'
        serviceName   = 'NodePilot'
        identity      = @{ type = 'gmsa'; account = 'CONTOSO\svc-nodepilot$' }
        database      = @{
            provider                = 'postgres'
            postgresHost            = 'pg.contoso.local'
            postgresPort            = 5433
            postgresDatabase        = 'nodepilot'
            postgresUser            = 'np_user'
            postgresPassword        = $password
            postgresRootCertificate = 'C:\certs\root-ca.pem'
        }
        network       = @{
            publicHostname = 'nodepilot.contoso.local'
            httpsPort      = 8443
            httpPort       = 0
            allowedHosts   = 'nodepilot.contoso.local;localhost'
            knownProxyIps  = @('10.0.1.5', '2001:db8::5')
        }
        certificate   = @{ thumbprint = 'A1B2C3D4E5F600112233445566778899AABBCCDD'; source = 'existing' }
        includeSourceSnapshot = $false
    } | ConvertTo-Json -Depth 6

    $tortureFile = New-AnswerFile -Json $torture
    $answers = Read-NodePilotAnswerFile -Path $tortureFile
    Assert-True -Name 'quoted install path round-trips' `
        -Condition ($answers['installPath'] -eq 'C:\Program Files\NodePilot "Prod"')
    Assert-True -Name 'UNC data path round-trips' `
        -Condition ($answers['dataPath'] -eq '\\fileserver\share$\NodePilot')
    Assert-True -Name 'gMSA account with a trailing dollar round-trips' `
        -Condition ($answers['identity.account'] -eq 'CONTOSO\svc-nodepilot$')
    Assert-True -Name 'password with quotes, dollars and braces round-trips' `
        -Condition ([string]$answers['database.postgresPassword'] -eq $password)
    Assert-True -Name 'proxy list stays a list, not a nested object' `
        -Condition (@($answers['network.knownProxyIps']).Count -eq 2)
    Assert-True -Name 'a zero HTTP port survives as zero rather than being dropped' `
        -Condition ([int]$answers['network.httpPort'] -eq 0)
    # The key is optional, so a false has to survive as a false rather than being dropped like an
    # empty value - dropping it would silently reinstate the source snapshot.
    Assert-True -Name 'an explicit false for the source snapshot survives' `
        -Condition ($answers.Contains('includeSourceSnapshot') -and -not [bool]$answers['includeSourceSnapshot'])

    # --- schema enforcement -------------------------------------------------------------------
    Assert-Throws -Name 'an unknown key is rejected by name' -MessagePattern "unknown key 'network\.htpsPort'" -Action {
        Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'unknown.json' -Json (@{
            schemaVersion = 1; mode = 'install'; installPath = 'C:\np'; dataPath = 'C:\npdata'
            serviceName = 'NodePilot'; identity = @{ type = 'localSystem' }
            database = @{ provider = 'sqlserver'; sqlServer = 'db'; sqlDatabase = 'NodePilot' }
            network = @{ publicHostname = 'h'; httpsPort = 443; httpPort = 80; htpsPort = 443 }
            certificate = @{ thumbprint = 'A' * 40 }
        } | ConvertTo-Json -Depth 6))
    }

    Assert-Throws -Name 'a missing required key is named' -MessagePattern "missing required key 'certificate\.thumbprint'" -Action {
        Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'missing.json' -Json (@{
            schemaVersion = 1; mode = 'install'; installPath = 'C:\np'; dataPath = 'C:\npdata'
            serviceName = 'NodePilot'; identity = @{ type = 'localSystem' }
            database = @{ provider = 'sqlserver'; sqlServer = 'db'; sqlDatabase = 'NodePilot' }
            network = @{ publicHostname = 'h'; httpsPort = 443; httpPort = 80 }
            certificate = @{ source = 'existing' }
        } | ConvertTo-Json -Depth 6))
    }

    # The wizard writes whatever the TLS page holds, and an empty field is how an operator says
    # "I have no certificate yet". The key still has to be present; only its value may be blank.
    $blankCert = Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'blank-cert.json' -Json (@{
        schemaVersion = 1; mode = 'install'; installPath = 'C:\np'; dataPath = 'C:\npdata'
        serviceName = 'NodePilot'; identity = @{ type = 'localSystem' }
        database = @{ provider = 'sqlserver'; sqlServer = 'db'; sqlDatabase = 'NodePilot' }
        network = @{ publicHostname = 'h'; httpsPort = 443; httpPort = 80 }
        certificate = @{ thumbprint = '' }
    } | ConvertTo-Json -Depth 6))
    Assert-True -Name 'an empty certificate thumbprint is accepted' `
        -Condition ([string]$blankCert['certificate.thumbprint'] -eq '')

    # The blank exception is scoped to the thumbprint alone: an empty serviceName stays a rejection.
    Assert-Throws -Name 'another required key left blank is still rejected' `
        -MessagePattern "missing required key 'serviceName'" -Action {
        Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'blank-service.json' -Json (@{
            schemaVersion = 1; mode = 'install'; installPath = 'C:\np'; dataPath = 'C:\npdata'
            serviceName = ''; identity = @{ type = 'localSystem' }
            database = @{ provider = 'sqlserver'; sqlServer = 'db'; sqlDatabase = 'NodePilot' }
            network = @{ publicHostname = 'h'; httpsPort = 443; httpPort = 80 }
            certificate = @{ thumbprint = 'A' * 40 }
        } | ConvertTo-Json -Depth 6))
    }

    # An empty thumbprint is a deliberate answer, a truncated one is a typo. Unchecked it reaches
    # Kestrel's configuration and returns the same message as a certificate that is really missing.
    Assert-Throws -Name 'a thumbprint that is neither empty nor 40 characters is rejected' `
        -MessagePattern "40 hexadecimal characters, or empty" -Action {
        Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'short-cert.json' -Json (@{
            schemaVersion = 1; mode = 'install'; installPath = 'C:\np'; dataPath = 'C:\npdata'
            serviceName = 'NodePilot'; identity = @{ type = 'localSystem' }
            database = @{ provider = 'sqlserver'; sqlServer = 'db'; sqlDatabase = 'NodePilot' }
            network = @{ publicHostname = 'h'; httpsPort = 443; httpPort = 80 }
            certificate = @{ thumbprint = 'A1B2C3' }
        } | ConvertTo-Json -Depth 6))
    }

    Assert-Throws -Name 'an unsupported schemaVersion is rejected' -MessagePattern 'schemaVersion 2 is not supported' -Action {
        Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'version.json' -Json '{"schemaVersion":2,"mode":"install"}')
    }

    Assert-Throws -Name 'malformed JSON is reported as such' -MessagePattern 'not valid JSON' -Action {
        Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'broken.json' -Json '{"schemaVersion":1,')
    }

    # --- byte-order mark ----------------------------------------------------------------------
    # The wizard writes its answer file with Inno's SaveStringsToUTF8File, which emits a BOM, and a
    # hand-written file from Notepad has one too. UTF8.GetString turns those three bytes into
    # U+FEFF, which is neither whitespace nor a JSON token, so the reader has to strip it.
    $bomPath = Join-Path $workingDirectory 'bom.json'
    $bomJson = @{
        schemaVersion = 1; mode = 'install'; installPath = 'C:\np'; dataPath = 'C:\npdata'
        serviceName = 'NodePilot'; identity = @{ type = 'gmsa'; account = 'CORP\svc$' }
        database = @{ provider = 'sqlserver'; sqlServer = 'db'; sqlDatabase = 'NodePilot' }
        network = @{ publicHostname = 'h'; httpsPort = 8443; httpPort = 0 }
        certificate = @{ thumbprint = 'C' * 40 }
    } | ConvertTo-Json -Depth 6
    [IO.File]::WriteAllBytes($bomPath,
        ([byte[]](0xEF, 0xBB, 0xBF)) + [Text.Encoding]::UTF8.GetBytes($bomJson))
    $bomAnswers = Read-NodePilotAnswerFile -Path $bomPath
    Assert-True -Name 'an answer file with a UTF-8 BOM is accepted' `
        -Condition ($bomAnswers['serviceName'] -eq 'NodePilot')
    Assert-True -Name 'the BOM does not leak into the first value' `
        -Condition ([int][char]([string]$bomAnswers['mode'])[0] -eq [int][char]'i')

    # --- the document the WIZARD actually produces ---------------------------------------------
    # Verbatim capture from an interactive run, BOM and Pascal formatting included. The unattended
    # path copies an operator-supplied file, so nothing else exercises the wizard's JSON writer.
    $wizardJson = @'
{
  "schemaVersion": 1,
  "mode": "install",
  "installPath": "C:\\Program Files\\NodePilot",
  "dataPath": "C:\\ProgramData\\NodePilot",
  "serviceName": "NodePilot",
  "identity": {
    "type": "gmsa",
    "account": "corp\\q-sdvorch2$"
  },
  "database": {
    "provider": "sqlserver",
    "sqlServer": "cm1.corp.contoso.com",
    "sqlDatabase": "NodePilot",
    "sqlCertificateHostName": ""
  },
  "network": {
    "publicHostname": "cm1.corp.contoso.com",
    "httpsPort": 8443,
    "httpPort": 0,
    "allowedHosts": "cm1.corp.contoso.com;cm1;localhost",
    "knownProxyIps": []
  },
  "certificate": {
    "thumbprint": "9457A38A58F741F80236AA8941C4E803ABDD48D1",
    "source": "existing"
  }
}
'@
    $wizardPath = Join-Path $workingDirectory 'wizard.json'
    [IO.File]::WriteAllBytes($wizardPath,
        ([byte[]](0xEF, 0xBB, 0xBF)) + [Text.Encoding]::UTF8.GetBytes($wizardJson))
    $wizardAnswers = Read-NodePilotAnswerFile -Path $wizardPath
    Assert-True -Name 'the wizard-produced answer file parses' `
        -Condition ($wizardAnswers['network.publicHostname'] -eq 'cm1.corp.contoso.com')
    Assert-True -Name 'a gMSA name with a trailing dollar survives the wizard escaping' `
        -Condition ($wizardAnswers['identity.account'] -eq 'corp\q-sdvorch2$')
    Assert-True -Name 'a blank optional field stays blank rather than becoming a literal' `
        -Condition ([string]$wizardAnswers['database.sqlCertificateHostName'] -eq '')
    $wizardSplat = ConvertTo-NodePilotInstallParameters -Answers $wizardAnswers
    Assert-True -Name 'the wizard-produced answers splat into a usable install' `
        -Condition ($wizardSplat['SqlServer'] -eq 'cm1.corp.contoso.com' -and
                    $wizardSplat['HttpPort'] -eq 0 -and
                    -not $wizardSplat.Contains('SqlCertificateHostName'))

    Assert-Throws -Name 'a gMSA identity without an account is rejected' -MessagePattern "needs 'identity\.account'" -Action {
        Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'gmsa.json' -Json (@{
            schemaVersion = 1; mode = 'install'; installPath = 'C:\np'; dataPath = 'C:\npdata'
            serviceName = 'NodePilot'; identity = @{ type = 'gmsa' }
            database = @{ provider = 'sqlserver'; sqlServer = 'db'; sqlDatabase = 'NodePilot' }
            network = @{ publicHostname = 'h'; httpsPort = 443; httpPort = 80 }
            certificate = @{ thumbprint = 'A' * 40 }
        } | ConvertTo-Json -Depth 6))
    }

    Assert-Throws -Name 'an install-mode key in an update answer file is rejected' -MessagePattern "unknown key 'certificate\.thumbprint'" -Action {
        Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'update-extra.json' -Json (@{
            schemaVersion = 1; mode = 'update'; installPath = 'C:\np'; serviceName = 'NodePilot'
            certificate = @{ thumbprint = 'A' * 40 }
        } | ConvertTo-Json -Depth 6))
    }

    # --- splat mapping ------------------------------------------------------------------------
    # The single place where one provider's keys can bleed into the other. Passing -PostgresHost
    # alongside -DbProvider sqlserver binds without complaint and fails much later.
    $postgresSplat = ConvertTo-NodePilotInstallParameters -Answers $answers
    Assert-True -Name 'a Postgres install passes no SQL Server parameters' `
        -Condition (-not ($postgresSplat.Keys | Where-Object { $_ -like 'Sql*' }))
    Assert-True -Name 'a Postgres install passes the password as a SecureString' `
        -Condition ($postgresSplat['PostgresPassword'] -is [System.Security.SecureString])
    Assert-True -Name 'a gMSA install passes -ServiceAccount and not -UseLocalSystem' `
        -Condition ($postgresSplat.Contains('ServiceAccount') -and -not $postgresSplat.Contains('UseLocalSystem'))
    Assert-True -Name 'a non-default Postgres port is carried through' `
        -Condition ([int]$postgresSplat['PostgresPort'] -eq 5433)
    # Provisioning took [int]$null = 0 for an omitted port while the probe and install used 5432.
    $portlessAnswers = [ordered]@{ 'database.provider' = 'postgres' }
    Assert-True -Name 'an omitted Postgres port resolves to 5432, not 0' `
        -Condition ((Get-NodePilotPostgresPort -Answers $portlessAnswers) -eq 5432)
    Assert-True -Name 'a given Postgres port wins over the default' `
        -Condition ((Get-NodePilotPostgresPort -Answers $answers) -eq 5433)

    $sqlAnswers = Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'sql.json' -Json (@{
        schemaVersion = 1; mode = 'install'; installPath = 'C:\np'; dataPath = 'C:\npdata'
        serviceName = 'NodePilot'; identity = @{ type = 'localSystem' }
        database = @{ provider = 'sqlserver'; sqlServer = 'tcp:db.contoso.local'; sqlDatabase = 'NodePilot' }
        network = @{ publicHostname = 'h'; httpsPort = 443; httpPort = 80 }
        certificate = @{ thumbprint = 'B' * 40 }
    } | ConvertTo-Json -Depth 6))
    $sqlSplat = ConvertTo-NodePilotInstallParameters -Answers $sqlAnswers
    Assert-True -Name 'a SQL Server install passes no Postgres parameters' `
        -Condition (-not ($sqlSplat.Keys | Where-Object { $_ -like 'Postgres*' }))
    Assert-True -Name 'a LocalSystem install passes -UseLocalSystem and not -ServiceAccount' `
        -Condition ($sqlSplat['UseLocalSystem'] -eq $true -and -not $sqlSplat.Contains('ServiceAccount'))
    Assert-True -Name 'a blank certificate host name is omitted so the installer derives it' `
        -Condition (-not $sqlSplat.Contains('SqlCertificateHostName'))
    Assert-True -Name 'optional skips are absent unless asked for' `
        -Condition (-not $sqlSplat.Contains('SkipGmsaCheck') -and -not $sqlSplat.Contains('SkipSqlConnectivityCheck'))

    # --- SecureString handling ----------------------------------------------------------------
    $plain = 'correct horse battery staple'
    $secure = ConvertTo-NodePilotSecureString -PlainText $plain
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { $recovered = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
    Assert-True -Name 'the SecureString round-trips exactly' -Condition ($recovered -eq $plain)
    Assert-True -Name 'the SecureString is read-only' -Condition ($secure.IsReadOnly())

    # --- answer file destruction --------------------------------------------------------------
    $doomed = New-AnswerFile -Name 'doomed.json' -Json '{"schemaVersion":1,"mode":"update","installPath":"C:\\np","serviceName":"NodePilot"}'
    Remove-NodePilotAnswerFile -Path $doomed
    Assert-True -Name 'the answer file is gone after shredding' -Condition (-not (Test-Path -LiteralPath $doomed))
    Remove-NodePilotAnswerFile -Path $doomed  # must be idempotent: the finally block may run twice
    Assert-True -Name 'shredding a missing answer file is a no-op' -Condition ($true)

    # --- INI result buffer --------------------------------------------------------------------
    # Inno reads these with GetIniString, which cannot see a value containing a newline.
    $buffer = New-NodePilotResultBuffer
    Set-NodePilotResult -Buffer $buffer -Section 'check.database' -Name 'remediation' `
        -Value ("CREATE LOGIN [x];`r`nCREATE DATABASE [y];")
    $iniPath = Join-Path $workingDirectory 'result.ini'
    Write-NodePilotResultFile -Buffer $buffer -Path $iniPath
    $ini = Get-Content -LiteralPath $iniPath
    Assert-True -Name 'multi-line remediation is escaped onto a single INI line' `
        -Condition (($ini | Where-Object { $_ -like 'remediation=*' }) -eq 'remediation=CREATE LOGIN [x];\nCREATE DATABASE [y];')
    Assert-True -Name 'the INI carries its section header' `
        -Condition ($ini -contains '[check.database]')

    # --- certificate picker lines -------------------------------------------------------------
    # Four fields, thumbprint first. The wizard splits on '|' and cannot detect a shifted field, so
    # the cases below pin the format against odd distinguished names and locales.
    function New-FakeCertificate {
        param([string]$Subject = 'CN=np.contoso.local', [bool]$HasKey = $true, [string]$NotAfter = '2027-03-01')
        return [pscustomobject]@{
            Thumbprint = 'A' * 40
            Subject    = $Subject
            HasKey     = $HasKey
            NotAfter   = [datetime]::ParseExact($NotAfter, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
        }
    }

    Assert-True -Name 'a certificate line is thumbprint, subject, key flag and expiry' `
        -Condition ((Format-NodePilotCertificateLine -Certificate (New-FakeCertificate)) -eq
                    (('A' * 40) + '|CN=np.contoso.local|1|2027-03-01'))
    Assert-True -Name 'a certificate without a private key is flagged, not dropped' `
        -Condition ((Format-NodePilotCertificateLine -Certificate (New-FakeCertificate -HasKey $false)) -like '*|0|*')
    # A pipe is legal inside an X.500 attribute value and would shift every field behind it.
    Assert-True -Name 'a pipe inside the subject cannot shift the remaining fields' `
        -Condition ((Format-NodePilotCertificateLine -Certificate (New-FakeCertificate -Subject 'CN=a|b, O=c')).Split('|').Count -eq 4)
    Assert-True -Name 'a certificate with no subject still yields four fields' `
        -Condition ((Format-NodePilotCertificateLine -Certificate (New-FakeCertificate -Subject '')).Split('|').Count -eq 4)

    # 'yyyy' resolves against the culture's default calendar; under ar-SA that is Umm al-Qura and
    # the year comes out as 1448. The wizard runs on whatever locale the server was installed in.
    $originalCulture = [Threading.Thread]::CurrentThread.CurrentCulture
    try {
        [Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::GetCultureInfo('ar-SA')
        Assert-True -Name 'the expiry date is Gregorian regardless of the machine locale' `
            -Condition ((Format-NodePilotCertificateLine -Certificate (New-FakeCertificate)) -like '*|2027-03-01')
    }
    finally {
        [Threading.Thread]::CurrentThread.CurrentCulture = $originalCulture
    }

    # --- the Certificates mode, as a process --------------------------------------------------
    # Run as a process rather than dot-sourced: the adapter takes a mandatory -Mode and ends in
    # `exit`. It needs no answer file, no session directory and no elevation, because reading the
    # machine store's metadata is open to anyone.
    $certificateIni = Join-Path $workingDirectory 'certificates.ini'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $SetupAdapterPath `
        -Mode Certificates -OutFile $certificateIni `
        -LogPath (Join-Path $workingDirectory 'adapter.log') | Out-Null
    Assert-True -Name 'listing certificates succeeds without an answer file' -Condition ($LASTEXITCODE -eq 0)

    $certificateIniLines = @(Get-Content -LiteralPath $certificateIni)
    Assert-True -Name 'the certificate list has its own INI section' `
        -Condition ($certificateIniLines -contains '[certificates]')
    $countLine = @($certificateIniLines | Where-Object { $_ -like 'count=*' })
    Assert-True -Name 'the count is always written, including as zero' -Condition ($countLine.Count -eq 1)

    # The wizard reads count first and sizes its array from it, so a count that does not match the
    # entries makes it index past the end of the list.
    $certificateCount = [int]($countLine[0] -replace '^count=', '')
    $certificateLines = @($certificateIniLines |
        Where-Object { $_ -match '^\d+=' } |
        ForEach-Object { $_ -replace '^\d+=', '' })
    Assert-True -Name 'the count matches the number of entries' `
        -Condition ($certificateLines.Count -eq $certificateCount)

    # The machine store may legitimately be empty, so the shape assertions run only over the
    # entries that are actually present.
    $malformed = @($certificateLines | Where-Object {
        $fields = $_.Split('|')
        ($fields.Count -ne 4) -or
        ($fields[0] -notmatch '^[0-9A-Fa-f]{40}$') -or
        ($fields[2] -notmatch '^[01]$') -or
        ($fields[3] -notmatch '^\d{4}-\d{2}-\d{2}$')
    })
    Assert-True -Name 'every listed certificate parses into the four fields the wizard expects' `
        -Condition ($malformed.Count -eq 0)

    # Newest expiry first: a renewal sits in the store beside the certificate it replaces under the
    # same subject, and the expiry date is the only thing that tells them apart in the picker.
    $expiryDates = @($certificateLines | ForEach-Object { $_.Split('|')[3] })
    Assert-True -Name 'certificates are offered newest expiry first' `
        -Condition (($expiryDates -join ',') -eq ((@($expiryDates) | Sort-Object -Descending) -join ','))

    # --- first-admin bootstrap --------------------------------------------------------------
    # An unattended rollout has nobody to type a setup token, so the setup spends it itself and
    # records what it created. The password is random per machine so it cannot be guessed from
    # a known default.
    $bootstrapAnswers = Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'bootstrap.json' -Json (@{
        schemaVersion = 1; mode = 'install'; installPath = 'C:\np'; dataPath = 'C:\npdata'
        serviceName = 'NodePilot'; identity = @{ type = 'localSystem' }
        database = @{ provider = 'sqlserver'; sqlServer = 'db'; sqlDatabase = 'NodePilot' }
        network = @{ publicHostname = 'h'; httpsPort = 8443; httpPort = 0 }
        certificate = @{ thumbprint = 'D' * 40 }
        bootstrap = @{ adminUsername = 'npadmin' }
    } | ConvertTo-Json -Depth 6))
    Assert-True -Name 'the bootstrap group parses' `
        -Condition ($bootstrapAnswers['bootstrap.adminUsername'] -eq 'npadmin')
    # Pinning the name stops the setup token being spent on an account someone else chose.
    Assert-True -Name 'the bootstrap username is pinned in the installer configuration' `
        -Condition ((ConvertTo-NodePilotInstallParameters -Answers $bootstrapAnswers)['BootstrapAdminUsername'] -eq 'npadmin')
    Assert-True -Name 'no bootstrap group means no pinned username' `
        -Condition (-not (ConvertTo-NodePilotInstallParameters -Answers $sqlAnswers).Contains('BootstrapAdminUsername'))
    # Casing is not the test: the key table is compared case-insensitively, so 'adminUserName' is a
    # legitimate spelling. What must be caught and named is a key that does not exist at all.
    Assert-Throws -Name 'a mistyped bootstrap key is rejected by name' -MessagePattern "unknown key 'bootstrap\.adminUser'" -Action {
        Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'bootstrap-typo.json' -Json (@{
            schemaVersion = 1; mode = 'install'; installPath = 'C:\np'; dataPath = 'C:\npdata'
            serviceName = 'NodePilot'; identity = @{ type = 'localSystem' }
            database = @{ provider = 'sqlserver'; sqlServer = 'db'; sqlDatabase = 'NodePilot' }
            network = @{ publicHostname = 'h'; httpsPort = 443; httpPort = 80 }
            certificate = @{ thumbprint = 'A' * 40 }
            bootstrap = @{ adminUser = 'npadmin' }
        } | ConvertTo-Json -Depth 6))
    }

    # A silent installation needs a location the caller can predict without being told.
    Assert-True -Name 'the credential file defaults into the data directory' `
        -Condition ((Get-NodePilotBootstrapCredentialPath -Answers $bootstrapAnswers) -eq 'C:\npdata\bootstrap-admin.json')
    Assert-True -Name 'an explicit credential path wins' `
        -Condition ((Get-NodePilotBootstrapCredentialPath -Answers @{
            'dataPath' = 'C:\npdata'; 'bootstrap.credentialOutputPath' = 'D:\out\np.json' }) -eq 'D:\out\np.json')

    # Many draws rather than one sample: the server rejects anything outside 8..72 bytes, and a
    # generator that only occasionally strays would fail on single machines in a rollout.
    $weakDraws = 0
    for ($draw = 0; $draw -lt 200; $draw++) {
        $candidate = New-NodePilotBootstrapPassword
        $byteCount = [Text.Encoding]::UTF8.GetByteCount($candidate)
        if ($candidate.Length -lt 8 -or $byteCount -gt 72) { $weakDraws++ }
    }
    Assert-True -Name 'every generated password satisfies the server policy' -Condition ($weakDraws -eq 0)
    Assert-True -Name 'two generated passwords differ' `
        -Condition ((New-NodePilotBootstrapPassword) -ne (New-NodePilotBootstrapPassword))

    # --- provisioning seed ----------------------------------------------------------------------
    $seedAnswers = Read-NodePilotAnswerFile -Path (New-AnswerFile -Name 'seed.json' -Json (@{
        schemaVersion = 1; mode = 'install'; installPath = 'C:\np'; dataPath = 'C:\npdata'
        serviceName = 'NodePilot'; identity = @{ type = 'localSystem' }
        database = @{ provider = 'sqlserver'; sqlServer = 'db'; sqlDatabase = 'NodePilot' }
        network = @{ publicHostname = 'h'; httpsPort = 8443; httpPort = 0 }
        certificate = @{ thumbprint = 'E' * 40 }
        seed = @{ backupPath = '\\share\golden.npbackup'; passphrase = 'seed-pass-phrase' }
    } | ConvertTo-Json -Depth 6))
    $seedSplat = ConvertTo-NodePilotInstallParameters -Answers $seedAnswers
    Assert-True -Name 'the seed path reaches the installer' `
        -Condition ($seedSplat['SeedBackupPath'] -eq '\\share\golden.npbackup')
    # Same reason as -PostgresPassword: it unlocks every credential in the reference backup and
    # must not cross a powershell.exe -File boundary as plain text.
    Assert-True -Name 'the seed passphrase travels as a SecureString' `
        -Condition ($seedSplat['SeedBackupPassphrase'] -is [System.Security.SecureString])
    Assert-True -Name 'no seed group means neither seed parameter' `
        -Condition (-not $sqlSplat.Contains('SeedBackupPath') -and -not $sqlSplat.Contains('SeedBackupPassphrase'))

    # On the silent path nobody is watching, so the generated password is written where the
    # automation can collect it and nothing else can read it.
    $credentialFile = Join-Path $workingDirectory 'bootstrap-admin.json'
    Write-NodePilotBootstrapCredentialFile -Path $credentialFile `
        -Username 'npadmin' -Password 'a-generated-secret' -Url 'https://host:8443/'
    $credential = Get-Content -LiteralPath $credentialFile -Raw | ConvertFrom-Json
    Assert-True -Name 'the credential file carries username, password and address' `
        -Condition ($credential.username -eq 'npadmin' -and $credential.password -eq 'a-generated-secret' -and
                    $credential.url -eq 'https://host:8443/')
    Assert-True -Name 'the credential file says it must be collected and rotated' `
        -Condition ($credential.note -match 'rotate')

    # Not $IsWindows: that variable does not exist in Windows PowerShell 5.1, and Set-StrictMode
    # turns reading it into a terminating error instead of a false.
    if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
        $credentialAcl = Get-Acl -LiteralPath $credentialFile
        Assert-True -Name 'the credential file does not inherit' `
            -Condition ($credentialAcl.AreAccessRulesProtected)
        # Anything beyond SYSTEM and Administrators exposes a live admin password to a wider
        # audience than the machine's own operators.
        $untrusted = @($credentialAcl.Access | Where-Object {
            $sid = $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
            $sid -notin @('S-1-5-18', 'S-1-5-32-544')
        })
        Assert-True -Name 'only SYSTEM and Administrators can read the credential file' `
            -Condition ($untrusted.Count -eq 0)
    }

    # A second install onto the same machine must replace it, not fall over an existing file.
    Write-NodePilotBootstrapCredentialFile -Path $credentialFile `
        -Username 'npadmin2' -Password 'second-secret' -Url 'https://host:8443/'
    Assert-True -Name 'writing the credential file twice replaces it' `
        -Condition (((Get-Content -LiteralPath $credentialFile -Raw | ConvertFrom-Json).username) -eq 'npadmin2')

    # --- bootstrap token ------------------------------------------------------------------------
    # The finish page is the only place this token is shown. The service writes the file with a
    # single ACE for its own identity, so a plain read by the installing admin is denied even
    # though Test-Path succeeds, because Administrators own the directory.
    $tokenData = Join-Path $workingDirectory 'tokendata'
    $tokenStage = Join-Path $workingDirectory 'tokenstage'
    New-Item -ItemType Directory -Path $tokenData, $tokenStage -Force | Out-Null

    Assert-True -Name 'a missing token file yields an empty string, not an error' `
        -Condition ((Get-NodePilotBootstrapToken -DataPath $tokenData -StagingDirectory $tokenStage) -eq '')

    [IO.File]::WriteAllText((Join-Path $tokenData 'admin-setup.token'), "  a-token-value`r`n")
    Assert-True -Name 'a readable token is returned trimmed' `
        -Condition ((Get-NodePilotBootstrapToken -DataPath $tokenData -StagingDirectory $tokenStage) -eq 'a-token-value')
    # A readable file never reaches the robocopy fallback, so staging stays empty. That the
    # fallback shreds its copy is covered in Test-DeploymentTemplates.ps1.
    Assert-True -Name 'a readable token needs no staging copy at all' `
        -Condition (@(Get-ChildItem -LiteralPath $tokenStage -Recurse -Force -ErrorAction SilentlyContinue).Count -eq 0)

    & (Join-Path $scriptDirectory 'Test-SetupExperience.ps1')

    # --- the .NET runtime row -----------------------------------------------------------------
    # The row has to check which architecture answered, not only whether some dotnet reports
    # Microsoft.AspNetCore.App 10.x: NodePilot publishes --runtime win-x64 and installs an apphost
    # that a 32-bit runtime cannot host.
    #
    # Architecture is read from the PE header rather than parsed from 'dotnet --info', whose labels
    # are localised. Every 64-bit Windows carries a 64-bit cmd.exe in System32 and a 32-bit one in
    # SysWOW64, so these cases need no fixture.
    $system32Cmd = Join-Path $env:WINDIR 'System32\cmd.exe'
    if (Test-Path -LiteralPath $system32Cmd -PathType Leaf) {
        Assert-True -Name 'a 64-bit image is recognised as x64' `
            -Condition ((Get-NodePilotPeArchitecture -Path $system32Cmd) -eq 'x64')
    }
    $wow64Cmd = Join-Path $env:WINDIR 'SysWOW64\cmd.exe'
    if (Test-Path -LiteralPath $wow64Cmd -PathType Leaf) {
        Assert-True -Name 'a 32-bit image is recognised as x86' `
            -Condition ((Get-NodePilotPeArchitecture -Path $wow64Cmd) -eq 'x86')
    }
    # Anything that is not a PE image must return null rather than throw: the classifier runs over
    # whatever sits at a dotnet.exe path, and a throw would take the readiness page down. One
    # fixture per guard, so each guard is exercised instead of only the length check.
    $truncated = Join-Path $workingDirectory 'truncated-image.bin'
    [IO.File]::WriteAllBytes($truncated, [byte[]](1, 2, 3, 4, 5, 6, 7, 8))
    Assert-True -Name 'a file too short to hold a PE header classifies as unknown' `
        -Condition ($null -eq (Get-NodePilotPeArchitecture -Path $truncated))

    # 512 bytes of 0x41: the header offset at 0x3C reads as 0x41414141, far past the end of the
    # file.
    $outOfBounds = Join-Path $workingDirectory 'out-of-bounds-image.bin'
    [IO.File]::WriteAllBytes($outOfBounds, ([byte[]](, 0x41 * 512)))
    Assert-True -Name 'a PE header offset pointing past the file classifies as unknown' `
        -Condition ($null -eq (Get-NodePilotPeArchitecture -Path $outOfBounds))

    # A well-formed offset that leads to something which is not the PE signature.
    $bogusSignature = [byte[]]::new(512)
    $bogusSignature[0x3C] = 0x80
    [Array]::Copy([Text.Encoding]::ASCII.GetBytes('NOPE'), 0, $bogusSignature, 0x80, 4)
    $notAnImage = Join-Path $workingDirectory 'not-an-image.bin'
    [IO.File]::WriteAllBytes($notAnImage, $bogusSignature)
    Assert-True -Name 'a file without the PE signature classifies as unknown rather than guessing' `
        -Condition ($null -eq (Get-NodePilotPeArchitecture -Path $notAnImage))

    Assert-True -Name 'a path that does not exist classifies as unknown rather than throwing' `
        -Condition ($null -eq (Get-NodePilotPeArchitecture -Path (Join-Path $workingDirectory 'no-such-host.exe')))

    # The verdict is a pure function of the discovered state, so these four rows are assertable on
    # any machine regardless of what it has installed.
    $x64WithPatchedTen = [pscustomobject]@{
        X64Path           = 'C:\Program Files\dotnet\dotnet.exe'
        Runtimes          = @('Microsoft.NETCore.App 10.0.11 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]',
                              'Microsoft.AspNetCore.App 10.0.11 [C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App]')
        OtherPath         = $null
        OtherArchitecture = ''
    }
    $green = Test-NodePilotDotNetRuntime -State $x64WithPatchedTen
    Assert-True -Name 'a 64-bit host carrying patched ASP.NET Core 10.0.11 passes' -Condition ($green.Status -eq 'Pass')
    # Naming the host that answered makes a disputed row resolvable from a screenshot alone.
    Assert-True -Name 'the passing row names the host it asked' `
        -Condition ($green.Detail -match 'Program Files\\dotnet' -and $green.Detail -match 'x64')

    $x64WithVulnerableTen = [pscustomobject]@{
        X64Path           = 'C:\Program Files\dotnet\dotnet.exe'
        Runtimes          = @('Microsoft.AspNetCore.App 10.0.10 [C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App]')
        OtherPath         = $null
        OtherArchitecture = ''
    }
    $vulnerable = Test-NodePilotDotNetRuntime -State $x64WithVulnerableTen
    Assert-True -Name 'a vulnerable ASP.NET Core 10.0.10 runtime is a required failure' `
        -Condition ($vulnerable.Status -eq 'Fail' -and $vulnerable.Required)
    Assert-True -Name 'a vulnerable runtime is offered the bundled patched runtime' `
        -Condition ($vulnerable.CanAutoFix -and $vulnerable.Detail -match '10\.0\.11')

    $x64WithoutTen = [pscustomobject]@{
        X64Path           = 'C:\Program Files\dotnet\dotnet.exe'
        Runtimes          = @('Microsoft.AspNetCore.App 8.0.27 [C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App]')
        OtherPath         = $null
        OtherArchitecture = ''
    }
    $oldOnly = Test-NodePilotDotNetRuntime -State $x64WithoutTen
    Assert-True -Name 'a 64-bit host without the 10.x runtime is a required failure' `
        -Condition ($oldOnly.Status -eq 'Fail' -and $oldOnly.Required)
    Assert-True -Name 'a missing 10.x runtime is offered for installation' `
        -Condition ($oldOnly.CanAutoFix -and $oldOnly.AutoFixLabel -match 'bundled .*ASP\.NET Core 10 runtimes')

    # A 32-bit-only .NET installation: the runtime is present but cannot host the x64 apphost.
    $x86Only = [pscustomobject]@{
        X64Path           = $null
        Runtimes          = @()
        OtherPath         = 'C:\Program Files (x86)\dotnet\dotnet.exe'
        OtherArchitecture = 'x86'
    }
    $wrongBitness = Test-NodePilotDotNetRuntime -State $x86Only
    Assert-True -Name 'a 32-bit-only .NET installation is a required failure, not a pass' `
        -Condition ($wrongBitness.Status -eq 'Fail' -and $wrongBitness.Required)
    Assert-True -Name 'the bundled x64 runtime is offered as the fix for wrong bitness' `
        -Condition ($wrongBitness.CanAutoFix -and $wrongBitness.AutoFixLabel -match 'bundled .*ASP\.NET Core 10 runtimes')
    # The wording is part of the contract: saying "not found on PATH" to an operator who can see
    # dotnet on PATH points at the wrong problem.
    Assert-True -Name 'the wrong-bitness row says what was found and why it does not count' `
        -Condition ($wrongBitness.Detail -match '32-bit' -and
                    $wrongBitness.Detail -match '64-bit application' -and
                    $wrongBitness.Detail -match 'Program Files \(x86\)')
    Assert-True -Name 'the wrong-bitness row must not claim nothing was found' `
        -Condition ($wrongBitness.Detail -notmatch 'not found' -and $wrongBitness.AbortMessage -notmatch 'not found on PATH')
    # An unattended install renders no page, so the same distinction has to reach the abort message.
    Assert-True -Name 'an unattended install aborts on wrong bitness with the same reason' `
        -Condition ($wrongBitness.AbortMessage -match '32-bit' -and $wrongBitness.AbortMessage -match '64-bit ASP.NET Core 10')

    $nothing = [pscustomobject]@{ X64Path = $null; Runtimes = @(); OtherPath = $null; OtherArchitecture = '' }
    $absent = Test-NodePilotDotNetRuntime -State $nothing
    # The shape of a host where the wrong one of the three downloads was taken: the .NET Runtime
    # installs Microsoft.NETCore.App and no Microsoft.AspNetCore.App. It was missing from every
    # fixture, and it is the case that made the first testers conclude an SDK was required.
    $netCoreOnly = [pscustomobject]@{
        X64Path           = 'C:\Program Files\dotnet\dotnet.exe'
        Runtimes          = @('Microsoft.NETCore.App 10.0.12 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]')
        OtherPath         = $null
        OtherArchitecture = ''
    }
    $wrongPackage = Test-NodePilotDotNetRuntime -State $netCoreOnly
    Assert-True -Name 'the .NET Runtime without ASP.NET Core is a required failure' `
        -Condition ($wrongPackage.Status -eq 'Fail' -and $wrongPackage.Required)
    Assert-True -Name 'the row names what was found instead of only what is missing' `
        -Condition ($wrongPackage.Detail -match 'Microsoft\.NETCore\.App 10\.0\.12' -and
                    $wrongPackage.Detail -match 'Microsoft\.AspNetCore\.App is not')
    # The sentence that decides whether the operator downloads the right package next.
    Assert-True -Name 'the row says which of the two runtimes is installed' `
        -Condition ($wrongPackage.Detail -match 'rather than the ASP\.NET Core Runtime')
    # "the plain runtime" is what sent them to the .NET Runtime in the first place.
    Assert-True -Name 'the remediation never calls it the plain runtime' `
        -Condition ($wrongPackage.RemediationHint -notmatch 'plain runtime' -and
                    $wrongPackage.RemediationHint -match 'separate downloads')

    Assert-True -Name 'no .NET host at all is a required failure' `
        -Condition ($absent.Status -eq 'Fail' -and $absent.Required)

    # The setup carries both runtimes, so a machine missing one has nothing to decide: the box
    # arrives ticked and Next installs them. It was merely offered before, and an offer is a thing
    # people miss on a page of ten rows.
    foreach ($ticked in @($vulnerable, $oldOnly, $wrongBitness, $absent, $wrongPackage)) {
        Assert-True -Name "a missing runtime arrives ticked ($($ticked.Detail.Substring(0, [Math]::Min(28, $ticked.Detail.Length))))" `
            -Condition ($ticked.CanAutoFix -and $ticked.AutoFixDefault)
    }
    # And the row that needs nothing offers nothing - a pre-ticked green row would install a
    # runtime over a working one.
    Assert-True -Name 'a satisfied runtime row offers no fix and is not ticked' `
        -Condition (-not $green.CanAutoFix -and -not $green.AutoFixDefault)
    # Both packages named, because the label is what tells an operator what is about to happen.
    Assert-True -Name 'the fix label names both runtimes it installs' `
        -Condition ($absent.AutoFixLabel -match '\.NET 10 and ASP\.NET Core 10')
    # The hint is what a bare-machine operator follows when they install by hand. Naming only
    # ASP.NET Core sent them exactly where the bundled fix used to leave them.
    Assert-True -Name 'the manual remediation names both downloads and their order' `
        -Condition ($absent.RemediationHint -match 'BOTH' -and
                    $absent.RemediationHint -match '\.NET Runtime' -and
                    $absent.RemediationHint -match 'then the ASP\.NET Core Runtime')

    # --- the bundled runtime payload and its verdict ------------------------------------------
    # Zero-byte stand-ins: the plan must be decidable from the payload's shape alone, and nothing
    # here may ever execute an installer.
    $payloadDir = Join-Path $workingDirectory 'runtime-payload'
    [void](New-Item -ItemType Directory -Path $payloadDir -Force)
    function Set-FakePayload {
        param([string[]]$Names)
        Get-ChildItem -LiteralPath $payloadDir -File | Remove-Item -Force
        foreach ($name in $Names) { [IO.File]::WriteAllBytes((Join-Path $payloadDir $name), @()) }
    }

    Set-FakePayload @('dotnet-runtime-10.0.12-win-x64.exe', 'aspnetcore-runtime-10.0.12-win-x64.exe')
    $plan = Get-NodePilotRuntimeInstallerPlan -PayloadRoot $payloadDir
    Assert-True -Name 'a complete payload plans both installers' `
        -Condition (-not $plan.Error -and $plan.Steps.Count -eq 2)
    # The host first: the ASP.NET Core package does not depend on it and will happily install a
    # framework the machine cannot load, which is the state a bare server was left in.
    Assert-True -Name 'the host runtime is installed before the framework' `
        -Condition ($plan.Steps[0].Component -eq 'host' -and $plan.Steps[1].Component -eq 'aspnetcore')

    # The shape every build before this fix produced. It must be named, not quietly repeated.
    Set-FakePayload @('aspnetcore-runtime-10.0.12-win-x64.exe')
    $frameworkOnly = Get-NodePilotRuntimeInstallerPlan -PayloadRoot $payloadDir
    Assert-True -Name 'a payload without the .NET host is refused by name' `
        -Condition ($frameworkOnly.Error -match '\.NET runtime' -and $frameworkOnly.Steps.Count -eq 0)

    Set-FakePayload @('dotnet-runtime-10.0.12-win-x64.exe')
    Assert-True -Name 'a payload without the framework is refused too' `
        -Condition ((Get-NodePilotRuntimeInstallerPlan -PayloadRoot $payloadDir).Error -match 'ASP\.NET Core runtime')

    Set-FakePayload @('dotnet-runtime-10.0.12-win-x64.exe',
                      'aspnetcore-runtime-10.0.11-win-x64.exe', 'aspnetcore-runtime-10.0.12-win-x64.exe')
    Assert-True -Name 'an ambiguous payload is refused rather than resolved arbitrarily' `
        -Condition ((Get-NodePilotRuntimeInstallerPlan -PayloadRoot $payloadDir).Error -match 'found 2')

    Assert-True -Name 'a missing payload directory reports rather than throws' `
        -Condition ((Get-NodePilotRuntimeInstallerPlan -PayloadRoot (Join-Path $workingDirectory 'nope')).Error -match 'does not exist')

    # The verdict. This is the fix: an exit code says the installer ran, never that the machine can
    # host NodePilot afterwards.
    $ranClean = @(
        [pscustomobject]@{ Label = '.NET runtime'; ExitCode = 0 }
        [pscustomobject]@{ Label = 'ASP.NET Core runtime'; ExitCode = 0 }
    )
    Assert-True -Name 'a clean install with a usable runtime afterwards passes' `
        -Condition ((New-NodePilotRuntimeProvisionResult -Attempts $ranClean -Verification $green).Status -eq 'Pass')

    # Exactly what happened on the bare server: both installers exited 0, and there was still no
    # dotnet host. That used to be reported as success, which is why the row stayed red in silence.
    $lied = New-NodePilotRuntimeProvisionResult -Attempts $ranClean -Verification $absent
    Assert-True -Name 'installers that exit 0 without leaving a runtime behind do not pass' `
        -Condition ($lied.Status -eq 'Fail')
    Assert-True -Name 'the failure names both what the installers said and what the machine looks like' `
        -Condition ($lied.Detail -match 'exit codes' -and $lied.Detail -match 'no usable \.NET host')

    # A host bundle declines with 1638 when the machine already carries a newer .NET runtime. If
    # the framework half then installs, the machine is fine and must not be refused over it.
    $declined = @(
        [pscustomobject]@{ Label = '.NET runtime'; ExitCode = 1638 }
        [pscustomobject]@{ Label = 'ASP.NET Core runtime'; ExitCode = 0 }
    )
    Assert-True -Name 'a declined host bundle still passes when the machine ends up usable' `
        -Condition ((New-NodePilotRuntimeProvisionResult -Attempts $declined -Verification $green).Status -eq 'Pass')
    Assert-True -Name 'a genuinely failed installer is named by its exit code' `
        -Condition ((New-NodePilotRuntimeProvisionResult -Attempts @(
            [pscustomobject]@{ Label = '.NET runtime'; ExitCode = 1603 }) -Verification $absent).ExitCode -eq 1603)
    Assert-True -Name 'a pending reboot is reported without withholding the pass' `
        -Condition ((New-NodePilotRuntimeProvisionResult -Attempts @(
            [pscustomobject]@{ Label = '.NET runtime'; ExitCode = 3010 }
            [pscustomobject]@{ Label = 'ASP.NET Core runtime'; ExitCode = 0 }) -Verification $green).Detail -match 'reboot is pending')
    Assert-True -Name 'no .NET host at all still reads as nothing found' `
        -Condition ($absent.Detail -match 'not found' -and $absent.Detail -notmatch '32-bit')

    # --- listen ports -------------------------------------------------------------------------
    # Without this check a port Kestrel cannot bind, such as one reserved by HTTP.SYS, surfaces as
    # a service that crashes on startup and a health probe that times out, with nothing on screen
    # mentioning a port.
    $freeProbe = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $freeProbe.Start()
    $freePort = ([System.Net.IPEndPoint]$freeProbe.LocalEndpoint).Port
    $freeProbe.Stop()

    $freeResult = Test-NodePilotListenPorts -HttpsPort $freePort -HttpPort 0
    Assert-True -Name 'a bindable port passes' -Condition ($freeResult.Status -eq 'Pass')
    # 0 is how the wizard says "no HTTP redirect". Treating it as a port would fail every
    # installation that does not want one.
    Assert-True -Name 'a zero HTTP port reads as disabled, not as a failure' `
        -Condition ($freeResult.Detail -match 'HTTP disabled')

    $busyProbe = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $busyProbe.Start()
    $busyPort = ([System.Net.IPEndPoint]$busyProbe.LocalEndpoint).Port
    try {
        $busyResult = Test-NodePilotListenPorts -HttpsPort $busyPort -HttpPort 0
        Assert-True -Name 'an occupied port is reported as a required failure' `
            -Condition ($busyResult.Status -eq 'Fail' -and $busyResult.Required)
        # The check already knows the owning process, so it names it instead of sending the
        # operator to netstat.
        Assert-True -Name 'the process holding the port is named' `
            -Condition ($busyResult.Detail -match 'already in use by')
        Assert-True -Name 'a blocked port carries an abort message naming the socket error' `
            -Condition ($busyResult.AbortMessage -match '10013 or 10048')
        Assert-True -Name 'a blocked port explains where Windows reservations are listed' `
            -Condition ($busyResult.Remediation -match 'excludedportrange')
        # /ANSWERFILE skips every wizard page, so nothing calls the probe. A silent install is
        # stopped by this assert inside Install-NodePilot.ps1, because the port result is Required.
        Assert-Throws -Name 'a blocked port aborts an unattended install' -MessagePattern 'Kestrel cannot bind' -Action {
            Assert-NodePilotPreflight -Results @($busyResult) | Out-Null
        }
    }
    finally { $busyProbe.Stop() }

    # Probing must leave nothing bound: it runs again on every click of "Check again".
    $reprobe = Test-NodePilotListenPorts -HttpsPort $freePort -HttpPort 0
    Assert-True -Name 're-checking a free port does not leave it bound' `
        -Condition ($reprobe.Status -eq 'Pass')

    # --- the two-layer pre-flight split -------------------------------------------------------
    # Collecting must report, only asserting may abort. .invalid is reserved by RFC 2606, so DNS
    # fails immediately instead of burning the connect timeout. Ports are passed explicitly so the
    # result does not depend on whether this machine has 443 free.
    $checks = @(Invoke-NodePilotPreflight `
        -CertificateThumbprint ('0' * 40) `
        -DbProvider 'sqlserver' `
        -IsLocalSystem $true `
        -HttpsPort $freePort `
        -HttpPort 0 `
        -ComputerAccount 'CONTOSO\HOST$' `
        -SqlPrincipal 'CONTOSO\HOST$' `
        -SqlServer 'nodepilot-unreachable.invalid' `
        -SqlDatabase 'NodePilot' `
        -SqlCertificateHostName 'nodepilot-unreachable.invalid' `
        -ServiceName 'NodePilotDoesNotExist')
    Assert-True -Name 'collecting pre-flight results never throws' -Condition ($checks.Count -gt 0)
    Assert-True -Name 'an unreachable database is reported as a required failure' `
        -Condition (@($checks | Where-Object { $_.Id -eq 'database' -and $_.Status -eq 'Fail' -and $_.Required }).Count -eq 1)
    $unreachableDatabase = @($checks | Where-Object { $_.Id -eq 'database' })[0]
    Assert-True -Name 'an unreachable database offers connection guidance instead of database creation' `
        -Condition (-not $unreachableDatabase.CanAutoFix -and -not $unreachableDatabase.Remediation -and
                    $unreachableDatabase.RemediationHint -match 'reachable')
    Assert-Throws -Name 'asserting the same results does abort' -MessagePattern 'Aborted|not found|not present' -Action {
        Assert-NodePilotPreflight -Results $checks | Out-Null
    }

    # --- the SQL login a LocalSystem service presents -------------------------------------------
    # A SQL Server on this machine sees SYSTEM, not DOMAIN\HOST$. Granting the computer account
    # there left the service without a database login, and it never finished starting.
    $systemAccount = (New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18').Translate(
        [System.Security.Principal.NTAccount]).Value
    foreach ($localServer in @('localhost', '.', '(local)\SQLEXPRESS', "tcp:$env:COMPUTERNAME,1433", '127.0.0.1')) {
        Assert-True -Name "LocalSystem against a local SQL Server ('$localServer') uses SYSTEM" `
            -Condition ((Get-NodePilotLocalSystemSqlPrincipal -SqlServer $localServer) -eq $systemAccount)
    }
    Assert-True -Name 'LocalSystem against a remote SQL Server uses the computer account' `
        -Condition ((Get-NodePilotLocalSystemSqlPrincipal -SqlServer 'sql01.nodepilot.invalid') -eq "$env:USERDOMAIN\$env:COMPUTERNAME`$")
    Assert-True -Name 'LocalSystem without a SQL Server keeps the computer account' `
        -Condition ((Get-NodePilotLocalSystemSqlPrincipal -SqlServer '') -eq "$env:USERDOMAIN\$env:COMPUTERNAME`$")

    # --- certificate name matching ------------------------------------------------------------
    # The comparison is its own function because it needs no certificate store. Wildcards are the
    # part worth testing: a plain suffix match accepts a.b.corp.example for *.corp.example, which
    # RFC 6125 forbids.
    Assert-True -Name 'an exact SAN entry matches' `
        -Condition (Test-NodePilotCertificateNameMatch -Names @('np.corp.example') -PublicHostname 'np.corp.example')
    Assert-True -Name 'the comparison ignores case' `
        -Condition (Test-NodePilotCertificateNameMatch -Names @('NP.Corp.Example') -PublicHostname 'np.corp.example')
    Assert-True -Name 'a second SAN entry counts too' `
        -Condition (Test-NodePilotCertificateNameMatch -Names @('other.corp.example', 'np.corp.example') -PublicHostname 'np.corp.example')
    Assert-True -Name 'a wildcard covers one label' `
        -Condition (Test-NodePilotCertificateNameMatch -Names @('*.corp.example') -PublicHostname 'np.corp.example')
    Assert-True -Name 'a wildcard does not cover two labels' `
        -Condition (-not (Test-NodePilotCertificateNameMatch -Names @('*.corp.example') -PublicHostname 'a.np.corp.example'))
    Assert-True -Name 'a wildcard does not cover the bare domain' `
        -Condition (-not (Test-NodePilotCertificateNameMatch -Names @('*.corp.example') -PublicHostname 'corp.example'))
    Assert-True -Name 'an unrelated name is a mismatch' `
        -Condition (-not (Test-NodePilotCertificateNameMatch -Names @('np.corp.example') -PublicHostname 'np.other.example'))
    # No hostname to check against is not a finding - the console path can be called without one,
    # and a complaint invented there would train people to ignore the line.
    Assert-True -Name 'no public host name means nothing to complain about' `
        -Condition (Test-NodePilotCertificateNameMatch -Names @('np.corp.example') -PublicHostname '')
    Assert-True -Name 'a certificate claiming no names at all is a mismatch' `
        -Condition (-not (Test-NodePilotCertificateNameMatch -Names @() -PublicHostname 'np.corp.example'))

    # SAN first, CN only when there is no SAN. Certificates without a SAN still come out of
    # internal PKIs, and reporting a mismatch for one would be reporting the wrong problem.
    $sanCert = [pscustomobject]@{
        Subject     = 'CN=fallback.corp.example, O=Contoso'
        DnsNameList = @([pscustomobject]@{ Unicode = 'np.corp.example' })
    }
    Assert-True -Name 'the SAN wins over the common name' `
        -Condition ((Get-NodePilotCertificateNames -Certificate $sanCert) -contains 'np.corp.example')
    Assert-True -Name 'the common name is not consulted when a SAN exists' `
        -Condition ((Get-NodePilotCertificateNames -Certificate $sanCert) -notcontains 'fallback.corp.example')
    $cnOnlyCert = [pscustomobject]@{ Subject = 'CN=legacy.corp.example, OU=IT, O=Contoso' }
    Assert-True -Name 'a certificate without a SAN falls back to its common name' `
        -Condition ((Get-NodePilotCertificateNames -Certificate $cnOnlyCert) -eq 'legacy.corp.example')

    # --- certificate validity -----------------------------------------------------------------
    # -Now is injected so both ends of the validity window are reachable. The store lookup is not
    # exercised, because this suite installs nothing on the machine it runs on.
    function New-FakeStoreCertificate {
        param([string]$Name = 'np.corp.example', [int]$ValidFromDays = -30, [int]$ValidToDays = 365)
        $reference = [datetime]::new(2026, 8, 5, 12, 0, 0, [DateTimeKind]::Local)
        return [pscustomobject]@{
            Subject       = "CN=$Name, O=Contoso"
            HasPrivateKey = $true
            NotBefore     = $reference.AddDays($ValidFromDays)
            NotAfter      = $reference.AddDays($ValidToDays)
            DnsNameList   = @([pscustomobject]@{ Unicode = $Name })
        }
    }
    $referenceNow = [datetime]::new(2026, 8, 5, 12, 0, 0, [DateTimeKind]::Local)
    $verdict = {
        param($Cert, $HostName = 'np.corp.example')
        New-NodePilotCertificateVerdict -Certificate $Cert -Thumbprint ('A' * 40) `
            -PublicHostname $HostName -Now $referenceNow
    }

    $goodCert = & $verdict (New-FakeStoreCertificate)
    Assert-True -Name 'a valid, matching certificate passes' -Condition ($goodCert.Status -eq 'Pass')

    # An expired certificate is reported loudly and does not block. Kestrel binds by thumbprint and
    # never reads NotAfter, so the service starts regardless; replacing the certificate afterwards
    # is a store import and a restart, and refusing to install would stop a host whose certificate
    # is renewed the same afternoon.
    $expired = & $verdict (New-FakeStoreCertificate -ValidToDays -1)
    # Only Fail plus Required aborts, so Warn is what decides this - Required stays set on every
    # branch of the certificate check and says nothing on its own.
    Assert-True -Name 'an expired certificate does not stop the installation' `
        -Condition ($expired.Status -eq 'Warn')
    Assert-True -Name 'the expiry date is in the message, not just the fact' `
        -Condition ($expired.Detail -match '2026-08-04' -and $expired.Detail -match 'expired')
    # Says what it will cost, or an amber line reads as cosmetic. Not only the browser: every client
    # refuses it, which is how an install that "worked" ends in a support call about np.
    Assert-True -Name 'the warning says the install continues and what breaks meanwhile' `
        -Condition ($expired.RemediationHint -match 'not blocked' -and
                    $expired.RemediationHint -match 'clients normally refuse the connection until it is replaced')
    # Still no auto-fix even though the generator exists: replacing a PKI certificate with a
    # self-signed one behind a tick is a worse outcome than an amber row.
    Assert-True -Name 'an expired certificate is not silently replaced by a self-signed one' `
        -Condition (-not $expired.CanAutoFix)

    $notYet = & $verdict (New-FakeStoreCertificate -ValidFromDays 1 -ValidToDays 400)
    Assert-True -Name 'a certificate that is not valid yet does not stop the installation either' `
        -Condition ($notYet.Status -eq 'Warn')

    # Still valid but close to expiry: worth reporting, not worth stopping for.
    $soon = & $verdict (New-FakeStoreCertificate -ValidToDays 10)
    Assert-True -Name 'a certificate expiring soon still passes, with the date' `
        -Condition ($soon.Status -eq 'Pass' -and $soon.Detail -match 'Expires 2026-08-15')

    $mismatch = & $verdict (New-FakeStoreCertificate -Name 'other.corp.example')
    Assert-True -Name 'a name mismatch warns rather than blocking' -Condition ($mismatch.Status -eq 'Warn')
    Assert-True -Name 'the mismatch names both sides' `
        -Condition ($mismatch.Detail -match 'other\.corp\.example' -and $mismatch.Detail -match 'np\.corp\.example')
    # Reverse proxies and host aliases are legitimate, so a name mismatch never aborts an install.
    Assert-True -Name 'a name mismatch never carries an abort message' `
        -Condition ([string]::IsNullOrEmpty($mismatch.AbortMessage))
    Assert-True -Name 'a wildcard certificate passes for a host it covers' `
        -Condition ((& $verdict (New-FakeStoreCertificate -Name '*.corp.example')).Status -eq 'Pass')
    # Expiry is checked before the name, because expiry is the blocking finding and reporting the
    # name mismatch instead would hide it behind a warning.
    # Both are amber now, so the order is the only thing that decides which one the operator reads.
    # Expiry is the finding that has to be acted on; the name may well be deliberate behind a proxy.
    $expiredAndMismatched = & $verdict (New-FakeStoreCertificate -Name 'other.corp.example' -ValidToDays -1)
    Assert-True -Name 'an expired certificate reports expiry, not the name' `
        -Condition ($expiredAndMismatched.Status -eq 'Warn' -and
                    $expiredAndMismatched.Detail -match 'expired' -and
                    $expiredAndMismatched.Detail -notmatch 'issued for')

    # A fresh host has no thumbprint to give and the TLS page accepts an empty field for that case,
    # so this branch is what the operator sees next. It answers before the certificate store is
    # read, which is why it is assertable without a store.
    $noneGiven = Test-NodePilotTlsCertificate -Thumbprint '' -PublicHostname 'np.corp.example'
    Assert-True -Name 'no certificate at all is a blocking failure' `
        -Condition ($noneGiven.Status -eq 'Fail' -and $noneGiven.Required)
    Assert-True -Name 'the generator is offered when no certificate was named' `
        -Condition ($noneGiven.CanAutoFix -and $noneGiven.AutoFixLabel -match 'self-signed')
    # Offered, not pre-ticked: a rollout that means to use its PKI certificate must not end up with
    # a self-signed one by pressing Next.
    Assert-True -Name 'generating a lab certificate is never the default tick' `
        -Condition (-not $noneGiven.AutoFixDefault)
    # An empty thumbprint must not be rendered as if it were a real one in the message.
    Assert-True -Name 'the message says none was selected instead of naming an empty one' `
        -Condition ($noneGiven.Detail -match 'No certificate selected' -and $noneGiven.Detail -notmatch 'is not present')

    # --- the publisher of the artifact the setup carries --------------------------------------
    # The installation does not require the publisher to be trusted here: it verifies the CMS
    # signature and compares the signer against a pinned thumbprint, so "not trusted" is a note.
    #
    # What the installation still rejects - expired, not yet valid, not permitted to sign code -
    # must be reported as blocking, or the row would promise an installation that then fails. The
    # ordering below is what keeps those apart.
    #
    # Certificates are built in memory rather than with New-SelfSignedCertificate, so this suite
    # writes to no certificate store on the machine it runs on.
    function New-TestPublisherCertificateFile {
        param(
            [Parameter(Mandatory)][string]$FileName,
            [string]$Subject = 'CN=NodePilot Test Publisher',
            [int]$ValidFromDays = -1,
            [int]$ValidToDays = 365,
            [switch]$WithoutCodeSigningEku,
            [switch]$WithoutKeyUsage,
            [switch]$WithUnknownCriticalExtension,
            [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]$KeyUsage = 'DigitalSignature'
        )
        $rsa = [System.Security.Cryptography.RSA]::Create(2048)
        try {
            $request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new(
                $Subject, $rsa,
                [System.Security.Cryptography.HashAlgorithmName]::SHA256,
                [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
            if (-not $WithoutCodeSigningEku) {
                $oids = New-Object System.Security.Cryptography.OidCollection
                [void]$oids.Add((New-Object System.Security.Cryptography.Oid '1.3.6.1.5.5.7.3.3'))
                $request.CertificateExtensions.Add(
                    (New-Object System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension $oids, $true))
            }
            if (-not $WithoutKeyUsage) {
                $request.CertificateExtensions.Add(
                    (New-Object System.Security.Cryptography.X509Certificates.X509KeyUsageExtension $KeyUsage, $true))
            }
            if ($WithUnknownCriticalExtension) {
                # Gives X509Chain a defect that importing the certificate would not fix: it reports
                # HasNotSupportedCriticalExtension and InvalidExtension alongside UntrustedRoot,
                # which is what reaches the branch for failures beyond missing trust.
                $request.CertificateExtensions.Add(
                    (New-Object System.Security.Cryptography.X509Certificates.X509Extension `
                        '1.3.6.1.4.1.99999.1', ([byte[]](4, 2, 1, 2)), $true))
            }
            $certificate = $request.CreateSelfSigned(
                [DateTimeOffset]::UtcNow.AddDays($ValidFromDays), [DateTimeOffset]::UtcNow.AddDays($ValidToDays))
            $path = Join-Path $workingDirectory $FileName
            [IO.File]::WriteAllBytes($path, $certificate.Export('Cert'))
            return [pscustomobject]@{ Path = $path; Thumbprint = $certificate.Thumbprint }
        }
        finally { $rsa.Dispose() }
    }

    # Missing costs the convenience of the import offer and nothing else: the installation reads the
    # certificate out of the signature, not out of this file.
    $absent = Test-NodePilotArtifactSignerTrust `
        -CertificatePath (Join-Path $workingDirectory 'no-such-publisher.cer') -ExpectedThumbprint ('B' * 40)
    Assert-True -Name 'a publisher certificate missing from the payload does not block the install' `
        -Condition ($absent.Status -eq 'Warn' -and -not $absent.Required)
    Assert-True -Name 'a missing payload certificate carries no auto-fix' -Condition (-not $absent.CanAutoFix)

    $unreadable = Join-Path $workingDirectory 'unreadable-publisher.cer'
    [IO.File]::WriteAllBytes($unreadable, [byte[]](1, 2, 3, 4, 5))
    $garbled = Test-NodePilotArtifactSignerTrust -CertificatePath $unreadable -ExpectedThumbprint ('B' * 40)
    Assert-True -Name 'an unreadable payload certificate does not block the install either' `
        -Condition ($garbled.Status -eq 'Warn' -and -not $garbled.Required)
    Assert-True -Name 'an unreadable payload certificate carries no auto-fix' -Condition (-not $garbled.CanAutoFix)

    $untrusted = New-TestPublisherCertificateFile -FileName 'untrusted-publisher.cer'
    $verdict = Test-NodePilotArtifactSignerTrust `
        -CertificatePath $untrusted.Path -ExpectedThumbprint $untrusted.Thumbprint
    # An untrusted publisher is a note, not a gate: the signature is verified against the pinned
    # thumbprint either way.
    Assert-True -Name 'an untrusted publisher no longer blocks the install' `
        -Condition ($verdict.Status -eq 'Warn' -and -not $verdict.Required)
    Assert-True -Name 'an untrusted publisher is still offered for trusting' `
        -Condition ($verdict.CanAutoFix -and $verdict.AutoFixLabel -match 'Trust the publisher')
    # Offered, never pre-ticked: LocalMachine\Root is a machine-wide statement, and the deployment
    # guide asks for the thumbprint to be compared out of band first.
    Assert-True -Name 'trusting a publisher is never the default tick' -Condition (-not $verdict.AutoFixDefault)
    # Which is only possible if the thumbprint is in the text the operator reads before ticking.
    Assert-True -Name 'the message names the thumbprint that would become trusted' `
        -Condition ($verdict.Detail -match $untrusted.Thumbprint)
    # Nothing to abort on, because nothing aborts.
    Assert-True -Name 'an untrusted publisher carries no abort message' `
        -Condition ([string]::IsNullOrEmpty($verdict.AbortMessage))

    # A certificate that is not the publisher this setup was built against. The one case where the
    # offer must disappear: the box would make a foreign issuer trusted for the whole machine.
    $foreign = New-TestPublisherCertificateFile -FileName 'foreign-publisher.cer' -Subject 'CN=Somebody Else'
    $mismatch = Test-NodePilotArtifactSignerTrust `
        -CertificatePath $foreign.Path -ExpectedThumbprint ('A' * 40)
    Assert-True -Name 'a payload certificate that is not the expected publisher blocks the install' `
        -Condition ($mismatch.Status -eq 'Fail' -and $mismatch.Required)
    Assert-True -Name 'a foreign publisher is never offered for import' -Condition (-not $mismatch.CanAutoFix)
    Assert-True -Name 'the mismatch names both thumbprints' `
        -Condition ($mismatch.Detail -match $foreign.Thumbprint -and $mismatch.Detail -match ('A' * 40))

    # --- the three the installer rejects on: they have to stay red and offerless ---------------
    # Reported yellow-and-optional, they would send the operator into an installation that aborts
    # after the readiness page said it was fine.
    $expired = New-TestPublisherCertificateFile -FileName 'expired-publisher.cer' `
        -ValidFromDays -400 -ValidToDays -1
    $expiredVerdict = Test-NodePilotArtifactSignerTrust `
        -CertificatePath $expired.Path -ExpectedThumbprint $expired.Thumbprint
    Assert-True -Name 'an expired publisher certificate blocks the install' `
        -Condition ($expiredVerdict.Status -eq 'Fail' -and $expiredVerdict.Required)
    Assert-True -Name 'an expired publisher is not offered for import' -Condition (-not $expiredVerdict.CanAutoFix)
    # Not just "red for some reason": an expired certificate also fails the chain, so without an
    # explicit check the row would still go red - and say the wrong thing about why.
    Assert-True -Name 'an expired publisher is reported as expired, not as a chain problem' `
        -Condition ($expiredVerdict.Detail -match 'expired on')

    $notYet = New-TestPublisherCertificateFile -FileName 'future-publisher.cer' `
        -ValidFromDays 10 -ValidToDays 400
    $notYetVerdict = Test-NodePilotArtifactSignerTrust `
        -CertificatePath $notYet.Path -ExpectedThumbprint $notYet.Thumbprint
    Assert-True -Name 'a publisher certificate that is not valid yet blocks the install' `
        -Condition ($notYetVerdict.Status -eq 'Fail' -and $notYetVerdict.Required)
    Assert-True -Name 'a not-yet-valid publisher says so' `
        -Condition ($notYetVerdict.Detail -match 'not valid until')

    $noEku = New-TestPublisherCertificateFile -FileName 'no-eku-publisher.cer' -WithoutCodeSigningEku
    $noEkuVerdict = Test-NodePilotArtifactSignerTrust `
        -CertificatePath $noEku.Path -ExpectedThumbprint $noEku.Thumbprint
    Assert-True -Name 'a publisher certificate without the code-signing purpose blocks the install' `
        -Condition ($noEkuVerdict.Status -eq 'Fail' -and $noEkuVerdict.Required)

    # EKU states certificate purpose; KeyUsage must also permit signing.
    $wrongUsage = New-TestPublisherCertificateFile -FileName 'wrong-usage-publisher.cer' `
        -KeyUsage ([System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyEncipherment)
    $wrongUsageVerdict = Test-NodePilotArtifactSignerTrust `
        -CertificatePath $wrongUsage.Path -ExpectedThumbprint $wrongUsage.Thumbprint
    Assert-True -Name 'a publisher whose KeyUsage forbids signing blocks the install' `
        -Condition ($wrongUsageVerdict.Status -eq 'Fail' -and $wrongUsageVerdict.Required)
    Assert-True -Name 'a publisher that may not sign is not offered for import' `
        -Condition (-not $wrongUsageVerdict.CanAutoFix)

    # A chain that fails for something an import would not cure. The import offer has to disappear
    # and the row has to block: waving this through as "just missing trust" is exactly the mistake
    # that would put a broken certificate behind a yellow, skippable line.
    $criticalExt = New-TestPublisherCertificateFile -FileName 'critical-ext-publisher.cer' `
        -WithUnknownCriticalExtension
    $criticalVerdict = Test-NodePilotArtifactSignerTrust `
        -CertificatePath $criticalExt.Path -ExpectedThumbprint $criticalExt.Thumbprint
    Assert-True -Name 'a chain failure that is not about trust blocks the install' `
        -Condition ($criticalVerdict.Status -eq 'Fail' -and $criticalVerdict.Required)
    Assert-True -Name 'a certificate an import cannot fix is not offered for import' `
        -Condition (-not $criticalVerdict.CanAutoFix)

    # The Pass branch is deliberately not exercised here. It needs a code-signing certificate that
    # actually chains, which on PS 5.1 means putting one into a trust store: LocalMachine\Root needs
    # admin and is the very change this suite must not make, and CurrentUser\Root raises an
    # interactive confirmation that would hang an unattended run. The branch is two lines
    # (Build -> Pass) and its failure is loud - the row would never go green - and it is covered by
    # rows 41/42 of the smoke matrix in deploy/server/README.md.

    # --- the service identity's access to the database ----------------------------------------
    # Was a caveat printed on every host whether or not the grant existed. Now a verdict, and the
    # verdict is split from the connection precisely so these branches are reachable here: no test
    # host has a SQL Server, and the failure this predicts (service starts, /healthz/ready 503) is
    # otherwise only observable in a lab.
    $svcSysadmin = New-NodePilotSqlServiceLoginResult -Principal 'CONTOSO\HOST$' -Database 'NodePilot' `
        -LoginExists $true -UserName '' -IsDbOwner $false -IsSysadmin $true
    Assert-True -Name 'a sysadmin service identity needs no grant' `
        -Condition ($svcSysadmin.Status -eq 'Pass')
    Assert-True -Name 'a passing service login offers no fix' `
        -Condition (-not $svcSysadmin.CanAutoFix -and -not $svcSysadmin.AutoFixDefault)

    $svcGranted = New-NodePilotSqlServiceLoginResult -Principal 'CONTOSO\HOST$' -Database 'NodePilot' `
        -LoginExists $true -UserName 'CONTOSO\HOST$' -IsDbOwner $true -IsSysadmin $false
    Assert-True -Name 'a login that is already db_owner passes' -Condition ($svcGranted.Status -eq 'Pass')

    # A service identity that OWNS the database maps to dbo, not to its own name. Reading that as
    # "no user" would offer a CREATE USER that fails with 15063 on a database that was fine.
    $svcDbo = New-NodePilotSqlServiceLoginResult -Principal 'CONTOSO\HOST$' -Database 'NodePilot' `
        -LoginExists $true -UserName 'dbo' -IsDbOwner $true -IsSysadmin $false
    Assert-True -Name 'a service identity mapped to dbo passes' -Condition ($svcDbo.Status -eq 'Pass')

    $svcNoLogin = New-NodePilotSqlServiceLoginResult -Principal 'CONTOSO\HOST$' -Database 'NodePilot' `
        -LoginExists $false -UserName '' -IsDbOwner $false -IsSysadmin $false
    Assert-True -Name 'a missing login is a failure the wizard can fix' `
        -Condition ($svcNoLogin.Status -eq 'Fail' -and $svcNoLogin.CanAutoFix)
    # Pre-ticked: the operator presses Next and it happens. This is the whole point of the change -
    # copying DDL into SSMS was the step that had to go.
    Assert-True -Name 'the service-login fix arrives ticked' -Condition ($svcNoLogin.AutoFixDefault)
    # Never Required. The install itself succeeds without the grant; refusing to install would be a
    # harder stop than the problem deserves, and the console path has always continued here.
    Assert-True -Name 'a missing service login does not refuse the install' `
        -Condition (-not $svcNoLogin.Required)
    Assert-True -Name 'the failure says what a missing grant will cost' `
        -Condition ($svcNoLogin.Detail -match '503')
    # The database is proven to exist - this check only runs after reachability passed. A DBA handed
    # a CREATE DATABASE for a database they can see reads the rest of the script as equally wrong.
    Assert-True -Name 'the service-login remediation omits CREATE DATABASE' `
        -Condition ($svcNoLogin.Remediation -notmatch 'CREATE DATABASE')
    Assert-True -Name 'the service-login remediation still creates the login and the grant' `
        -Condition ($svcNoLogin.Remediation -match 'CREATE LOGIN' -and
                    $svcNoLogin.Remediation -match 'CREATE USER' -and
                    $svcNoLogin.Remediation -match 'ALTER ROLE db_owner')

    # Three distinct gaps, three distinct sentences: "create the login", "create the user" and
    # "add it to db_owner" are different work, and one generic line would send an operator looking
    # for the wrong thing.
    $svcNoUser = New-NodePilotSqlServiceLoginResult -Principal 'CONTOSO\HOST$' -Database 'NodePilot' `
        -LoginExists $true -UserName '' -IsDbOwner $false -IsSysadmin $false
    Assert-True -Name 'a login without a database user says so' `
        -Condition ($svcNoUser.Status -eq 'Fail' -and $svcNoUser.Detail -match 'no user in \[NodePilot\]')
    $svcNoRole = New-NodePilotSqlServiceLoginResult -Principal 'CONTOSO\HOST$' -Database 'NodePilot' `
        -LoginExists $true -UserName 'npsvc' -IsDbOwner $false -IsSysadmin $false
    Assert-True -Name 'a user outside db_owner is named by its mapped user' `
        -Condition ($svcNoRole.Status -eq 'Fail' -and $svcNoRole.Detail -match '\[npsvc\]')

    # The full script keeps CREATE DATABASE - that one runs when nothing exists yet.
    Assert-True -Name 'the unreachable-database remediation still creates the database' `
        -Condition ((Get-NodePilotSqlRemediationScript -Principal 'CONTOSO\HOST$' -Database 'NodePilot') -match 'CREATE DATABASE')

    # An instance that cannot be asked must not be reported as an instance that answered "no": the
    # wizard would offer to create a login that may well be there, against a server it cannot reach.
    $svcUnreachable = Test-NodePilotSqlServiceLogin -Principal 'CONTOSO\HOST$' `
        -Server 'nodepilot-unreachable.invalid' -Database 'NodePilot' `
        -CertificateHostName 'nodepilot-unreachable.invalid'
    Assert-True -Name 'an unverifiable service login warns rather than fails' `
        -Condition ($svcUnreachable.Status -eq 'Warn' -and -not $svcUnreachable.CanAutoFix)
    Assert-True -Name 'the unverifiable case still names the principal and the statements' `
        -Condition ($svcUnreachable.Detail -match 'CONTOSO\\HOST\$' -and $svcUnreachable.Remediation -match 'ALTER ROLE')

    # --- creating the database, the login and the grant ---------------------------------------
    # Provision-NodePilotDatabase.ps1 mutates a real SQL Server, so no test ever ran it and every
    # failure path was unreachable. -ConnectionFactory is the seam: the fake below answers the
    # lookups and can fail any single statement, which is what the readiness page's pre-ticked fix
    # meets on a first install.
    $provisionDbScript = Join-Path $scriptDirectory 'Provision-NodePilotDatabase.ps1'

    function New-FakeSqlConnection {
        param(
            # @{ Pattern = '<regex>'; Value = <scalar> }, first match wins, default 0.
            [object[]]$Answers = @(),
            # Statement patterns that raise, standing in for a SqlException.
            [string[]]$FailOn = @(),
            [switch]$FailOpen,
            [Parameter(Mandatory)]$Log
        )
        $state = [pscustomobject]@{
            Answers = $Answers; FailOn = $FailOn; FailOpen = [bool]$FailOpen; Log = $Log
        }
        $connection = [pscustomobject]@{ State = $state }
        $connection | Add-Member -MemberType ScriptMethod -Name Open -Value {
            if ($this.State.FailOpen) { throw 'fake: the connection did not come up' }
        }
        $connection | Add-Member -MemberType ScriptMethod -Name Dispose -Value { }
        $connection | Add-Member -MemberType ScriptMethod -Name CreateCommand -Value {
            $command = [pscustomobject]@{ CommandText = ''; CommandTimeout = 0; State = $this.State }
            $answer = {
                $this.State.Log.Add($this.CommandText)
                foreach ($pattern in $this.State.FailOn) {
                    if ($this.CommandText -match $pattern) { throw "fake: [$pattern] failed" }
                }
                foreach ($candidate in $this.State.Answers) {
                    if ($this.CommandText -match $candidate.Pattern) { return $candidate.Value }
                }
                return 0
            }
            $command | Add-Member -MemberType ScriptMethod -Name ExecuteScalar -Value $answer
            $command | Add-Member -MemberType ScriptMethod -Name ExecuteNonQuery -Value $answer
            return $command
        }
        return $connection
    }

    $mayCreate = @(@{ Pattern = 'IS_SRVROLEMEMBER'; Value = 1 })

    # Nothing exists yet - the case a first install lands in.
    $freshLog = New-Object System.Collections.Generic.List[string]
    $fresh = & $provisionDbScript -Server 'tcp:db.contoso.local' -Database 'NodePilot' `
        -Principal 'CONTOSO\HOST$' -CertificateHostName 'db.contoso.local' `
        -ConnectionFactory { param($cs) New-FakeSqlConnection -Answers $mayCreate -Log $freshLog }
    Assert-True -Name 'a first install creates the login, the database and the user' `
        -Condition ($fresh.Status -eq 'Pass' -and $fresh.Detail -match 'login, database, user')
    Assert-True -Name 'the created database gets the service principal as db_owner' `
        -Condition (($freshLog -join "`n") -match 'CREATE DATABASE \[NodePilot\]' -and
                    ($freshLog -join "`n") -match 'ALTER ROLE db_owner ADD MEMBER')

    # LocalSystem against a local SQL Server is granted as SYSTEM, whose authority name has a space
    # (and is localized). The DOMAIN\account allowlist must accept it.
    $systemLog = New-Object System.Collections.Generic.List[string]
    $systemGrant = & $provisionDbScript -Server 'localhost' -Database 'NodePilot' `
        -Principal 'NT AUTHORITY\SYSTEM' `
        -ConnectionFactory { param($cs) New-FakeSqlConnection -Answers $mayCreate -Log $systemLog }
    Assert-True -Name 'SYSTEM is accepted as the principal for a local SQL Server' `
        -Condition ($systemGrant.Status -eq 'Pass' -and ($systemLog -join "`n") -match '\[NT AUTHORITY\\SYSTEM\]')
    $quoteGrant = & $provisionDbScript -Server 'localhost' -Database 'NodePilot' `
        -Principal "CONTOSO\x'; DROP LOGIN sa;--" `
        -ConnectionFactory { param($cs) New-FakeSqlConnection -Answers $mayCreate -Log $systemLog }
    Assert-True -Name 'a principal carrying SQL punctuation is still refused' -Condition ($quoteGrant.Status -eq 'Fail')

    # The regression the first users hit: a statement that raises used to terminate the script, so
    # the adapter returned no outcome at all and the wizard could only say "could not be applied".
    $ddlLog = New-Object System.Collections.Generic.List[string]
    $ddlFailed = & $provisionDbScript -Server 'tcp:db.contoso.local' -Database 'NodePilot' `
        -Principal 'CONTOSO\HOST$' -CertificateHostName 'db.contoso.local' `
        -ConnectionFactory {
            param($cs) New-FakeSqlConnection -Answers $mayCreate -FailOn @('CREATE DATABASE') -Log $ddlLog
        }
    Assert-True -Name 'a failing CREATE DATABASE reports an outcome instead of terminating' `
        -Condition ($ddlFailed.Status -eq 'Fail')
    Assert-True -Name 'the failing statement is named, not just the fact' `
        -Condition ($ddlFailed.Detail -match 'CREATE DATABASE NodePilot failed')
    Assert-True -Name 'a failed provisioning still hands over the DDL for a DBA' `
        -Condition ($ddlFailed.Remediation -match 'CREATE DATABASE')

    # SQL answers NULL when it cannot resolve the login, and [bool][System.DBNull]::Value is $true
    # in PowerShell - so the gate read "no permission" as "go ahead" and ran DDL it was not allowed
    # to run.
    $gateLog = New-Object System.Collections.Generic.List[string]
    $gateNull = & $provisionDbScript -Server 'tcp:db.contoso.local' -Database 'NodePilot' `
        -Principal 'CONTOSO\HOST$' -CertificateHostName 'db.contoso.local' `
        -ConnectionFactory {
            param($cs)
            New-FakeSqlConnection -Log $gateLog -Answers @(
                @{ Pattern = 'IS_SRVROLEMEMBER'; Value = [System.DBNull]::Value },
                @{ Pattern = 'HAS_PERMS_BY_NAME'; Value = [System.DBNull]::Value })
        }
    Assert-True -Name 'a permission gate answering NULL declines instead of proceeding' `
        -Condition ($gateNull.Status -eq 'Skipped')
    # Matched narrowly: the gate's own probe asks for 'CREATE ANY DATABASE', so a bare 'CREATE'
    # would find the permission check and never notice real DDL.
    Assert-True -Name 'a declined permission gate mutates nothing at all' `
        -Condition (($gateLog -join "`n") -notmatch 'CREATE (LOGIN|DATABASE \[|USER)')

    # Opening the application database is its own step. Folded into the grant, as it used to be, a
    # connection that never came up was reported as a failed db_owner grant.
    $openLog = New-Object System.Collections.Generic.List[string]
    $openFailed = & $provisionDbScript -Server 'tcp:db.contoso.local' -Database 'NodePilot' `
        -Principal 'CONTOSO\HOST$' -CertificateHostName 'db.contoso.local' `
        -ConnectionFactory {
            param($cs)
            New-FakeSqlConnection -Answers $mayCreate -Log $openLog `
                -FailOpen:($cs -match 'Initial Catalog=NodePilot')
        }
    Assert-True -Name 'a database that cannot be opened is not reported as a failed grant' `
        -Condition ($openFailed.Status -eq 'Fail' -and
                    $openFailed.Detail -match 'could not be opened' -and
                    $openFailed.Detail -notmatch 'granting db_owner')
    Assert-True -Name 'the failure says what had already been created before it' `
        -Condition ($openFailed.Detail -match 'Created login, database')

    # Existence-guarded throughout, which is what both READMEs promise: a second run changes nothing
    # except reasserting the membership, and ALTER ROLE is idempotent for an existing member.
    $againLog = New-Object System.Collections.Generic.List[string]
    $again = & $provisionDbScript -Server 'tcp:db.contoso.local' -Database 'NodePilot' `
        -Principal 'CONTOSO\HOST$' -CertificateHostName 'db.contoso.local' `
        -ConnectionFactory {
            param($cs)
            New-FakeSqlConnection -Log $againLog -Answers @(
                @{ Pattern = 'IS_SRVROLEMEMBER'; Value = 1 },
                @{ Pattern = 'sys\.server_principals'; Value = 1 },
                @{ Pattern = 'DB_ID'; Value = 1 },
                @{ Pattern = 'sys\.database_principals'; Value = 1 })
        }
    Assert-True -Name 'a second run reports that everything was already in place' `
        -Condition ($again.Status -eq 'Pass' -and $again.Detail -match 'already existed')
    Assert-True -Name 'a second run creates nothing and only reasserts db_owner' `
        -Condition (($againLog -join "`n") -notmatch 'CREATE (LOGIN|DATABASE \[|USER)' -and
                    ($againLog -join "`n") -match 'ALTER ROLE db_owner')

    # Database preparation cannot repair an unreachable SQL Server.
    $missingDb = Test-NodePilotSqlReachable -Server 'nodepilot-unreachable.invalid' `
        -Database 'NodePilot' -CertificateHostName 'nodepilot-unreachable.invalid' `
        -Principal 'CONTOSO\HOST$'
    Assert-True -Name 'an unreachable SQL Server does not offer database preparation' `
        -Condition (-not $missingDb.CanAutoFix -and -not $missingDb.AutoFixDefault -and -not $missingDb.Remediation)
    # A connection that never came up is not a permission problem, and CREATE LOGIN as the only
    # advice sent the first users looking for one they did not have.
    Assert-True -Name 'a connection failure names TLS and reachability before the DDL' `
        -Condition ($missingDb.RemediationHint -match 'certificate' -and
                    $missingDb.RemediationHint -match 'reachable')

    # --- handing an identity-bound secret to a new service identity ---------------------------
    # RestrictedFileWriter creates jwt-secret.key owned by whoever the service was, protected,
    # with one ACE. Change the identity and the new one cannot open it while the old one is gone -
    # which is exactly how a fresh install with a gMSA over a LocalSystem installation died at
    # first start (lab 2026-08-05). The descriptor written here has to match what the service
    # itself would have written, or the service will refuse its own key file.
    $secretPath = Join-Path $workingDirectory 'jwt-secret.key'
    [IO.File]::WriteAllText($secretPath, 'not a real key')
    $me = ([Security.Principal.WindowsIdentity]::GetCurrent()).User
    Set-NodePilotServiceOwnedFileAcl -Path $secretPath -ServiceAccount $me.Value

    $handed = Get-Acl -LiteralPath $secretPath
    Assert-True -Name 'the handed-over secret is owned by the new service identity' `
        -Condition ("$($handed.GetOwner([Security.Principal.SecurityIdentifier]))" -eq $me.Value)
    # Inheritance would pull in ACEs from the data directory, and the validator rejects a secret
    # with any inherited rule at all.
    Assert-True -Name 'the handed-over secret does not inherit' `
        -Condition ($handed.AreAccessRulesProtected)
    $handedRules = @($handed.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
    Assert-True -Name 'exactly one principal can reach it' -Condition ($handedRules.Count -eq 1)
    # FullControl exactly, not "at least Read": the service DELETES admin-setup.token after first
    # login and replaces jwt-secret.key when rotating. A read-only handover produces a service that
    # starts and then cannot finish provisioning itself.
    Assert-True -Name 'and that principal is the new service identity, with full control' `
        -Condition ("$($handedRules[0].IdentityReference)" -eq $me.Value -and
                    $handedRules[0].FileSystemRights -eq [Security.AccessControl.FileSystemRights]::FullControl)

    # LocalSystem arrives as a name, and 'NT AUTHORITY\SYSTEM' does not resolve on a German
    # Windows - the same trap the rest of this file avoids with well-known SIDs.
    Set-NodePilotServiceOwnedFileAcl -Path $secretPath -ServiceAccount 'LocalSystem'
    $asSystem = Get-Acl -LiteralPath $secretPath
    Assert-True -Name 'LocalSystem resolves to the well-known SID, not a localised name' `
        -Condition ("$($asSystem.GetOwner([Security.Principal.SecurityIdentifier]))" -eq 'S-1-5-18')

    # A secret that is not there is not a failure: admin-setup.token is deleted after first login,
    # and an install over a provisioned instance must not trip over its absence.
    Set-NodePilotServiceOwnedFileAcl -Path (Join-Path $workingDirectory 'admin-setup.token') -ServiceAccount 'LocalSystem'
    Assert-True -Name 'a missing secret is a no-op, not an error' -Condition $true

    # --- the Postgres row ---------------------------------------------------------------------
    # The TCP probe could only ever say "the port answered". On SQL Server that gap is covered by
    # Windows auth - the pre-flight connects as somebody real; on Postgres there is no such
    # fallback, so a typo in the role password looked exactly like a healthy install until the
    # service started and the installer rolled it back 180 seconds later.
    $pgArgs = @{ HostName = 'pg1.corp.example'; Port = 5432; User = 'nodepilot'; Database = 'nodepilot' }

    $pgDown = New-NodePilotPostgresResult @pgArgs -TcpReachable $false -TcpError 'No route to host'
    Assert-True -Name 'an unreachable Postgres is still a required failure' `
        -Condition ($pgDown.Status -eq 'Fail' -and $pgDown.Required)
    Assert-True -Name 'TCP failure gives network guidance without database creation or authentication advice' `
        -Condition ($pgDown.RemediationHint -match 'host and port' -and
                    ($pgDown.Detail + $pgDown.RemediationHint + $pgDown.Remediation) -notmatch 'CREATE ROLE|CREATE DATABASE|pg_hba')

    # Built without -PgBinariesPath. Reporting Pass here would be repeating the old lie with extra
    # steps; the row says what it does and does not know.
    $pgNoClient = New-NodePilotPostgresResult @pgArgs -TcpReachable $true
    Assert-True -Name 'without a client the row warns instead of claiming success' `
        -Condition ($pgNoClient.Status -eq 'Warn')
    Assert-True -Name 'the clientless row says the login is untested' `
        -Condition ($pgNoClient.Detail -match 'untested')
    Assert-True -Name 'the clientless row offers no fix it cannot run' `
        -Condition (-not $pgNoClient.CanAutoFix)
    Assert-True -Name 'an untested login does not claim that objects or the bundled client are missing' `
        -Condition ($pgNoClient.Detail -notmatch 'carries no|does not exist' -and [string]::IsNullOrEmpty($pgNoClient.Remediation))

    $pgOk = New-NodePilotPostgresResult @pgArgs -TcpReachable $true `
        -PsqlOutcome ([pscustomobject]@{ Succeeded = $true; Error = '' })
    Assert-True -Name 'a role that can log in passes' -Condition ($pgOk.Status -eq 'Pass')

    # psql does not check revocation, the service does. A successful login must not hide a
    # certificate whose CRL cannot be reached.
    $pgRevocation = New-NodePilotPostgresResult @pgArgs -TcpReachable $true `
        -PsqlOutcome ([pscustomobject]@{ Succeeded = $true; Error = '' }) `
        -RevocationProblem "the revocation status of the server certificate 'CN=pg1' could not be checked"
    Assert-True -Name 'an unverifiable revocation status fails the row even when the login works' `
        -Condition ($pgRevocation.Status -eq 'Fail' -and $pgRevocation.Required -and $pgRevocation.Detail -match 'revocation')
    $pgRevoked = New-NodePilotPostgresResult @pgArgs -TcpReachable $true `
        -PsqlOutcome ([pscustomobject]@{ Succeeded = $true; Error = '' }) `
        -RevocationProblem "the server certificate 'CN=pg1' is revoked"
    Assert-True -Name 'a revoked certificate requires replacement rather than another CRL import' `
        -Condition ($pgRevoked.Status -eq 'Fail' -and $pgRevoked.RemediationHint -match 'Replace the revoked' -and
                    $pgRevoked.RemediationHint -notmatch 'addstore' -and $pgRevocation.RemediationHint -match 'current CRL')

    # The chain evaluation itself, on in-memory certificates: a server certificate without a CRL
    # distribution point cannot have its revocation checked.
    $rsaRoot = [System.Security.Cryptography.RSA]::Create(2048)
    $rootRequest = New-Object System.Security.Cryptography.X509Certificates.CertificateRequest(
        'CN=NodePilot Test Root', $rsaRoot, [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $rootRequest.CertificateExtensions.Add(
        (New-Object System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension($true, $false, 0, $true)))
    $testRoot = $rootRequest.CreateSelfSigned([DateTimeOffset]::UtcNow.AddDays(-1), [DateTimeOffset]::UtcNow.AddDays(30))
    $rsaLeaf = [System.Security.Cryptography.RSA]::Create(2048)
    $leafRequest = New-Object System.Security.Cryptography.X509Certificates.CertificateRequest(
        'CN=pg1.corp.example', $rsaLeaf, [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $testLeaf = $leafRequest.Create($testRoot, [DateTimeOffset]::UtcNow.AddHours(-1), [DateTimeOffset]::UtcNow.AddDays(10), [byte[]](1, 2, 3, 4))
    $rootPem = Join-Path $workingDirectory 'test-root.cer'
    [IO.File]::WriteAllBytes($rootPem, $testRoot.RawData)
    $problem = Get-NodePilotCertificateRevocationProblem -Certificate $testLeaf -RootCertificatePath $rootPem
    Assert-True -Name 'a certificate without a reachable CRL is reported' `
        -Condition ($problem -match 'could not be checked')
    Assert-True -Name 'the passing row says the login was actually tried' `
        -Condition ($pgOk.Detail -match 'can log in')

    # Determine missing roles and databases from the catalog because psql messages are localized.
    # These fixtures confirm that localized errors do not affect classification.
    $germanNoRole = 'psql: Fehler: FATAL: Rolle »nodepilot« existiert nicht'
    $germanBadPassword = 'psql: Fehler: FATAL: Passwort-Authentifizierung für Benutzer »nodepilot« fehlgeschlagen'

    $pgNoRole = New-NodePilotPostgresResult @pgArgs -TcpReachable $true -CanProvision $true `
        -PsqlOutcome ([pscustomobject]@{ Succeeded = $false; Error = $germanNoRole }) `
        -RoleExists $false -DatabaseExists $false
    Assert-True -Name 'a missing role is named and fixable' `
        -Condition ($pgNoRole.Status -eq 'Fail' -and $pgNoRole.CanAutoFix -and $pgNoRole.Detail -match "role 'nodepilot' does not exist")
    Assert-True -Name 'a missing database is named alongside it' `
        -Condition ($pgNoRole.Detail -match 'database \[nodepilot\] does not exist')
    Assert-True -Name 'both missing objects are offered and use a password prompt without a CLI placeholder' `
        -Condition ($pgNoRole.AutoFixLabel -match 'missing role and database' -and
                    $pgNoRole.Remediation -match 'CREATE ROLE "nodepilot"' -and
                    $pgNoRole.Remediation -match 'CREATE DATABASE "nodepilot"' -and
                    $pgNoRole.Remediation.Contains('\password "nodepilot"') -and
                    $pgNoRole.Remediation -notmatch 'PostgresPassword|PASSWORD ''')
    $pgOnlyRoleMissing = New-NodePilotPostgresResult @pgArgs -TcpReachable $true -CanProvision $true `
        -PsqlOutcome ([pscustomobject]@{ Succeeded = $false; Error = $germanNoRole }) `
        -RoleExists $false -DatabaseExists $true
    Assert-True -Name 'a missing role never instructs recreating an existing database' `
        -Condition ($pgOnlyRoleMissing.AutoFixLabel -match 'missing role on' -and
                    $pgOnlyRoleMissing.Remediation -match 'CREATE ROLE' -and
                    $pgOnlyRoleMissing.Remediation -notmatch 'CREATE DATABASE')

    # Role there, database not: half the work, and the fix does only the half that is missing.
    $pgNoDb = New-NodePilotPostgresResult @pgArgs -TcpReachable $true -CanProvision $true `
        -PsqlOutcome ([pscustomobject]@{ Succeeded = $false; Error = 'anything at all' }) `
        -RoleExists $true -DatabaseExists $false
    Assert-True -Name 'a missing database alone is named and fixable' `
        -Condition ($pgNoDb.Status -eq 'Fail' -and $pgNoDb.CanAutoFix -and $pgNoDb.Detail -match 'database \[nodepilot\] does not exist')
    Assert-True -Name 'an existing role is not reported as missing' `
        -Condition ($pgNoDb.Detail -notmatch "role 'nodepilot' does not exist")
    Assert-True -Name 'a missing database never instructs recreating or resetting an existing role' `
        -Condition ($pgNoDb.AutoFixLabel -match 'missing database on' -and
                    $pgNoDb.Remediation -match 'CREATE DATABASE' -and $pgNoDb.Remediation -notmatch 'CREATE ROLE|password')
    $pgQuotedInstructions = Get-NodePilotPostgresRemediationScript -User 'Mixed"Role' -Database 'Mixed"Database'
    Assert-True -Name 'manual PostgreSQL statements preserve case and escape identifier quotes' `
        -Condition ($pgQuotedInstructions.Contains('CREATE ROLE "Mixed""Role" WITH LOGIN;') -and
                    $pgQuotedInstructions.Contains('CREATE DATABASE "Mixed""Database" OWNER "Mixed""Role";'))

    # THE localisation regression: a German "password authentication failed" must not read as a
    # missing role just because the English words are absent.
    $pgBadPassword = New-NodePilotPostgresResult @pgArgs -TcpReachable $true -CanProvision $true `
        -PsqlOutcome ([pscustomobject]@{ Succeeded = $false; Error = $germanBadPassword }) `
        -RoleExists $true -DatabaseExists $true
    Assert-True -Name 'both present but refused is not called a missing role' `
        -Condition ($pgBadPassword.Status -eq 'Fail' -and $pgBadPassword.Detail -notmatch 'does not exist')
    # Creating them again would change nothing, and the fix never rewrites an existing role's
    # password, so a button here would be a button that reports failure.
    Assert-True -Name 'both present but refused offers no fix' -Condition (-not $pgBadPassword.CanAutoFix)
    # Says what it DOES know, so the operator looks at the password and pg_hba.conf rather than at
    # whether the role was ever created. "Could not tell" would send them the wrong way.
    Assert-True -Name 'both present but refused says both are present' `
        -Condition ($pgBadPassword.Detail -match "both the role 'nodepilot' and the database \[nodepilot\] exist")
    Assert-True -Name 'the refusal is quoted verbatim, in whatever language it arrived' `
        -Condition ($pgBadPassword.Detail -match 'Passwort-Authentifizierung')
    Assert-True -Name 'existing objects with a bad password lead to credentials and never to DDL' `
        -Condition ($pgBadPassword.RemediationHint -match 'PostgreSQL - credentials page' -and
                    $pgBadPassword.RemediationHint -notmatch 'answer file' -and [string]::IsNullOrEmpty($pgBadPassword.Remediation))

    # Could not ask: no superuser credentials. "I do not know" is a different answer from "they are
    # not there", and offering to create a role because nobody could look would be the worse guess.
    $pgUnknown = New-NodePilotPostgresResult @pgArgs -TcpReachable $true -CanProvision $false `
        -PsqlOutcome ([pscustomobject]@{ Succeeded = $false; Error = $germanNoRole })
    Assert-True -Name 'without a superuser the cause is not guessed at' `
        -Condition ($pgUnknown.Status -eq 'Fail' -and -not $pgUnknown.CanAutoFix -and $pgUnknown.Detail -notmatch 'does not exist')
    Assert-True -Name 'the unknown case still repeats what the server said' `
        -Condition ($pgUnknown.Detail -match 'existiert nicht')
    Assert-True -Name 'unknown catalogue state requests verification instead of creating unverified objects' `
        -Condition ($pgUnknown.RemediationHint -match 'valid administrator credentials' -and
                    [string]::IsNullOrEmpty($pgUnknown.Remediation))
    $pgUnknownAdmin = New-NodePilotPostgresResult @pgArgs -TcpReachable $true -CanProvision $true `
        -PsqlOutcome ([pscustomobject]@{ Succeeded = $false; Error = 'TLS host name mismatch' })
    Assert-True -Name 'a failed administrator lookup does not pretend that credentials were omitted' `
        -Condition (-not $pgUnknownAdmin.CanAutoFix -and $pgUnknownAdmin.RemediationHint -match 'host name and root certificate' -and
                    $pgUnknownAdmin.RemediationHint -notmatch 'Without a PostgreSQL superuser' -and
                    [string]::IsNullOrEmpty($pgUnknownAdmin.Remediation))

    # Windows PowerShell 5.1 has no ProcessStartInfo.ArgumentList, so the quoting is ours to get
    # right. A database name is validated before it reaches DDL, but a PASSWORD is not, and a
    # password with a quote or a trailing backslash in it would otherwise change where the argument
    # ends.
    Assert-True -Name 'a plain argument is passed through untouched' `
        -Condition ((ConvertTo-NodePilotCommandLineArgument -Value 'nodepilot') -eq 'nodepilot')
    Assert-True -Name 'an argument with a space is quoted' `
        -Condition ((ConvertTo-NodePilotCommandLineArgument -Value 'two words') -eq '"two words"')
    Assert-True -Name 'an embedded quote is escaped' `
        -Condition ((ConvertTo-NodePilotCommandLineArgument -Value 'a"b') -eq '"a\"b"')
    # A path with no space needs no quotes at all, and its trailing backslash is then harmless.
    Assert-True -Name 'a path without spaces is left alone, backslash and all' `
        -Condition ((ConvertTo-NodePilotCommandLineArgument -Value 'C:\dir\') -eq 'C:\dir\')
    # Once quoting IS needed, that same trailing backslash would escape the closing quote and
    # swallow the next argument, so it doubles.
    Assert-True -Name 'a trailing backslash cannot escape the closing quote' `
        -Condition ((ConvertTo-NodePilotCommandLineArgument -Value 'C:\program files\') -eq '"C:\program files\\"')
    Assert-True -Name 'backslashes before a quote double' `
        -Condition ((ConvertTo-NodePilotCommandLineArgument -Value 'a\"b') -eq '"a\\\"b"')
    Assert-True -Name 'an empty argument still occupies a slot' `
        -Condition ((ConvertTo-NodePilotCommandLineArgument -Value '') -eq '""')

    # --- ServiceControl.ps1 -------------------------------------------------------------------
    # Static checks can prove the wait is CALLED; only running it proves it works. The defect this
    # covers shipped: the update aborted on the process it had just stopped, because the SCM
    # reports SERVICE_STOPPED before the host has exited.
    $processRoot = Join-Path $workingDirectory 'procdir'
    New-Item -ItemType Directory -Path $processRoot -Force | Out-Null

    Assert-True -Name 'an empty directory reports no processes' `
        -Condition (@(Get-NodePilotProcessesUnderPath -Path $processRoot).Count -eq 0)
    Assert-True -Name 'waiting on an empty directory returns immediately' `
        -Condition (@(Wait-NodePilotProcessesUnderPath -Path $processRoot -TimeoutSeconds 1).Count -eq 0)

    # cmd.exe runs from anywhere and needs no arguments to sit idle on a paused pipe.
    $probeExe = Join-Path $processRoot 'nodepilot-probe.exe'
    Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\cmd.exe') -Destination $probeExe -Force
    $probe = Start-Process -FilePath $probeExe -ArgumentList '/c', 'pause' -PassThru -WindowStyle Hidden
    try {
        # Start-Process returns before the image is necessarily enumerable; a short settle avoids
        # asserting on a race rather than on the helper.
        $settle = (Get-Date).AddSeconds(10)
        while ((Get-Date) -lt $settle -and @(Get-NodePilotProcessesUnderPath -Path $processRoot).Count -eq 0) {
            Start-Sleep -Milliseconds 200
        }
        Assert-True -Name 'a process under the path is found' `
            -Condition (@(Get-NodePilotProcessesUnderPath -Path $processRoot).Count -ge 1)

        # Without -Force the helper only observes: it must report the straggler, never end it.
        Assert-True -Name 'waiting without -Force reports the straggler' `
            -Condition (@(Wait-NodePilotProcessesUnderPath -Path $processRoot -TimeoutSeconds 1).Count -ge 1)
        Assert-True -Name 'waiting without -Force leaves it running' `
            -Condition (-not (Get-Process -Id $probe.Id -ErrorAction SilentlyContinue).HasExited)

        # With -Force it is the caller's job to clear the directory, not the operator's.
        Assert-True -Name 'waiting with -Force ends the straggler' `
            -Condition (@(Wait-NodePilotProcessesUnderPath -Path $processRoot -TimeoutSeconds 1 -Force).Count -eq 0)
        Assert-True -Name 'the ended process is really gone' `
            -Condition ($null -eq (Get-Process -Id $probe.Id -ErrorAction SilentlyContinue))
    }
    finally {
        Stop-Process -Id $probe.Id -Force -ErrorAction SilentlyContinue
    }

    # The readiness wait asks this on every poll. The service state and sc.exe are replaced, so
    # the decision is tested without a registered service.
    & {
        $script:fakeService = $null
        $script:startCalls = 0
        $script:startExit = 0
        function Get-CimInstance { param($ClassName, $Filter, $ErrorAction) return $script:fakeService }
        function sc.exe { $script:startCalls++; $global:LASTEXITCODE = $script:startExit }

        $watch = @{ Restarts = 0; ExitCodeIsCurrent = $true }
        Assert-True -Name 'an unknown service does not end the wait' `
            -Condition (-not (Test-NodePilotServiceGaveUp -ServiceName 'NodePilot' -Watch $watch))

        $script:fakeService = [pscustomobject]@{ State = 'Running'; ExitCode = 0 }
        Assert-True -Name 'a running service does not end the wait' `
            -Condition (-not (Test-NodePilotServiceGaveUp -ServiceName 'NodePilot' -Watch $watch) -and
                        $script:startCalls -eq 0)

        $script:fakeService = [pscustomobject]@{ State = 'Stopped'; ExitCode = 1064 }
        Assert-True -Name 'a reported startup error ends the wait without another start' `
            -Condition ((Test-NodePilotServiceGaveUp -ServiceName 'NodePilot' -Watch $watch) -and
                        $script:startCalls -eq 0)

        # The service dies between two polls every time, so it is never seen running. The limit
        # must hold on the restarts issued here, not on what a poll happens to observe.
        $watch = @{ Restarts = 0; ExitCodeIsCurrent = $true }
        $script:fakeService = [pscustomobject]@{ State = 'Stopped'; ExitCode = 1067 }
        $gaveUpAt = 0
        for ($poll = 1; $poll -le 10 -and $gaveUpAt -eq 0; $poll++) {
            if (Test-NodePilotServiceGaveUp -ServiceName 'NodePilot' -Watch $watch) { $gaveUpAt = $poll }
        }
        Assert-True -Name 'a service that is only ever seen stopped is restarted three times, then given up' `
            -Condition ($gaveUpAt -eq 4 -and $script:startCalls -eq 3)

        # After a start Windows did not accept, the exit code is left over from an earlier run.
        $script:startCalls = 0
        $script:startExit = 1053
        $watch = @{ Restarts = 0; ExitCodeIsCurrent = $false }
        $script:fakeService = [pscustomobject]@{ State = 'Stopped'; ExitCode = 1064 }
        Assert-True -Name 'a stale startup error does not end the wait before a start was accepted' `
            -Condition (-not (Test-NodePilotServiceGaveUp -ServiceName 'NodePilot' -Watch $watch) -and
                        $script:startCalls -eq 1 -and -not $watch.ExitCodeIsCurrent)
        $script:startExit = 0
        [void](Test-NodePilotServiceGaveUp -ServiceName 'NodePilot' -Watch $watch)
        Assert-True -Name 'a startup error after an accepted start ends the wait' `
            -Condition ($watch.ExitCodeIsCurrent -and
                        (Test-NodePilotServiceGaveUp -ServiceName 'NodePilot' -Watch $watch))
    }

    # A path that never existed must be an empty answer, not an exception: callers use it to
    # decide whether to proceed, and a throw there would abort an otherwise fine installation.
    Assert-True -Name 'a non-existent path reports no processes' `
        -Condition (@(Get-NodePilotProcessesUnderPath -Path (Join-Path $workingDirectory 'nope')).Count -eq 0)

    # --- artifact runtime requirement ---------------------------------------------------------
    # Static text checks cannot cover this: a runtimeconfig shape that is read wrongly, or a
    # roll-forward rule applied in the wrong direction, looks perfectly fine in the source and
    # shows up as a service that will not start.
    function New-RuntimeConfigRoot {
        param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Json)
        $root = Join-Path $workingDirectory $Name
        [void](New-Item -ItemType Directory -Path $root -Force)
        [IO.File]::WriteAllBytes((Join-Path $root 'NodePilot.Api.runtimeconfig.json'),
            [Text.Encoding]::UTF8.GetBytes($Json))
        return $root
    }

    $singleFramework = New-RuntimeConfigRoot -Name 'rt-single' -Json @'
{ "runtimeOptions": { "tfm": "net10.0",
  "framework": { "name": "Microsoft.AspNetCore.App", "version": "10.0.12" } } }
'@
    $singleRequirement = @(Get-NodePilotArtifactRuntimeRequirement -RootPath $singleFramework)
    Assert-True -Name 'the requirement is read from a single framework entry' `
        -Condition ($singleRequirement.Count -eq 1 -and
                    $singleRequirement[0].Name -eq 'Microsoft.AspNetCore.App' -and
                    $singleRequirement[0].Version -eq [version]'10.0.12')

    # Both entries, not just the web framework: the apphost resolves every one of them.
    $multiFramework = New-RuntimeConfigRoot -Name 'rt-multi' -Json @'
{ "runtimeOptions": { "frameworks": [
  { "name": "Microsoft.NETCore.App", "version": "10.0.12" },
  { "name": "Microsoft.AspNetCore.App", "version": "10.0.12" } ] } }
'@
    $multiRequirement = @(Get-NodePilotArtifactRuntimeRequirement -RootPath $multiFramework)
    Assert-True -Name 'every framework in the array is a requirement' `
        -Condition ($multiRequirement.Count -eq 2 -and
                    (@($multiRequirement | ForEach-Object { $_.Name }) -contains 'Microsoft.NETCore.App'))

    # A self-contained artifact asks nothing of the machine. Reporting its bundled version as a
    # requirement would refuse an artifact that runs fine.
    $selfContained = New-RuntimeConfigRoot -Name 'rt-self' -Json @'
{ "runtimeOptions": { "includedFrameworks": [
  { "name": "Microsoft.AspNetCore.App", "version": "10.0.12" } ] } }
'@
    Assert-True -Name 'a self-contained artifact states no requirement' `
        -Condition (@(Get-NodePilotArtifactRuntimeRequirement -RootPath $selfContained).Count -eq 0)

    $malformed = New-RuntimeConfigRoot -Name 'rt-broken' -Json '{ "runtimeOptions": '
    Assert-True -Name 'an unreadable runtimeconfig degrades instead of throwing' `
        -Condition (@(Get-NodePilotArtifactRuntimeRequirement -RootPath $malformed).Count -eq 0)
    Assert-True -Name 'a missing runtimeconfig degrades instead of throwing' `
        -Condition (@(Get-NodePilotArtifactRuntimeRequirement -RootPath $workingDirectory).Count -eq 0)

    # --- runtime verdict ----------------------------------------------------------------------
    # The host from the field: the web framework was patched to 10.0.12, the base runtime stayed
    # at 10.0.11, and the apphost refused with "You must install or update .NET to run this
    # application" - while a check that looks only at Microsoft.AspNetCore.App reported green.
    $hostState = [pscustomobject]@{
        X64Path           = 'C:\Program Files\dotnet\dotnet.exe'
        Runtimes          = @(
            'Microsoft.NETCore.App 8.0.31 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]',
            'Microsoft.NETCore.App 10.0.11 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]',
            'Microsoft.AspNetCore.App 10.0.12 [C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App]'
        )
        OtherPath         = $null
        OtherArchitecture = ''
    }
    function New-Requirement {
        param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Version)
        [pscustomobject]@{ Name = $Name; Version = [version]$Version }
    }

    $fieldCase = Test-NodePilotArtifactRuntime -State $hostState -Requirement @(
        (New-Requirement -Name 'Microsoft.NETCore.App' -Version '10.0.12'),
        (New-Requirement -Name 'Microsoft.AspNetCore.App' -Version '10.0.12'))
    Assert-True -Name 'a lagging base runtime fails even when the web framework is current' `
        -Condition ($fieldCase.Status -eq 'Fail')
    Assert-True -Name 'and the abort message names the framework that is short' `
        -Condition ($fieldCase.AbortMessage -like '*Microsoft.NETCore.App 10.0.12*')
    Assert-True -Name 'and names what is installed instead' `
        -Condition ($fieldCase.AbortMessage -like '*10.0.11*')
    # Only the framework that is short is named; a served one in the same build is not noise.
    Assert-True -Name 'and does not report the framework that is served' `
        -Condition ($fieldCase.AbortMessage -notlike '*Microsoft.AspNetCore.App*')

    Assert-True -Name 'the exact version serves' `
        -Condition ((Test-NodePilotArtifactRuntime -State $hostState -Requirement @(
            (New-Requirement -Name 'Microsoft.NETCore.App' -Version '10.0.11'))).Status -eq 'Pass')
    # Roll-forward is minor-only and upward: a higher patch serves an older build.
    Assert-True -Name 'a higher installed patch serves an older build' `
        -Condition ((Test-NodePilotArtifactRuntime -State $hostState -Requirement @(
            (New-Requirement -Name 'Microsoft.NETCore.App' -Version '10.0.8'))).Status -eq 'Pass')
    # Major roll-forward is off by default, so 10.x never serves an 11.x build - and an 8.x
    # install does not serve a 10.x build either, which the version sort alone would allow.
    Assert-True -Name 'another major never serves' `
        -Condition ((Test-NodePilotArtifactRuntime -State $hostState -Requirement @(
            (New-Requirement -Name 'Microsoft.NETCore.App' -Version '11.0.0'))).Status -eq 'Fail')
    # A framework the host has never heard of must fail, not pass for lack of a comparison.
    Assert-True -Name 'an unknown framework never serves' `
        -Condition ((Test-NodePilotArtifactRuntime -State $hostState -Requirement @(
            (New-Requirement -Name 'Microsoft.WindowsDesktop.App' -Version '10.0.11'))).Status -eq 'Fail')
    # Nothing to match is not a failure: it would refuse every artifact whose config cannot be read.
    Assert-True -Name 'no stated requirement is skipped, not failed' `
        -Condition ((Test-NodePilotArtifactRuntime -State $hostState -Requirement @()).Status -eq 'Skipped')

    # --- why a service would not start ---------------------------------------------------------
    # The wizard shows one sentence, and that sentence used to end at a colon: event 7000 carries
    # its preamble on the first line and the reason on the second, and only the first was read.
    $event7000 = [pscustomobject]@{ Id = 7000; Message = @(
        'The NodePilot Orchestrator service failed to start due to the following error:'
        'The service did not start due to a logon failure.') -join "`r`n" }
    $reason7000 = Resolve-NodePilotScmFailureReason -Events @($event7000)
    Assert-True -Name 'the reason on the second line of an SCM event survives' `
        -Condition ($reason7000 -match 'did not start due to a logon failure')
    Assert-True -Name 'the flattened message stays on one line for the message box' `
        -Condition ($reason7000 -notmatch "`r|`n")

    # 7038 names the account and the underlying error, 7000 only says that a logon failed. When
    # both are present the specific one wins.
    $event7038 = [pscustomobject]@{ Id = 7038; Message =
        'The NodePilot service was unable to log on as corp\q-sdvorch2$ with the currently ' +
        'configured password due to the following error: Access is denied.' }
    $bothEvents = Resolve-NodePilotScmFailureReason -Events @($event7000, $event7038)
    Assert-True -Name 'the event naming the account is preferred over the generic one' `
        -Condition ($bothEvents -match 'SCM event 7038' -and $bothEvents -match 'q-sdvorch2')
    # The SCM cannot know why access was denied. For a gMSA it is nearly always the one thing.
    Assert-True -Name 'a logon failure names the usual gMSA cause and the reboot it needs' `
        -Condition ($bothEvents -match 'PrincipalsAllowedToRetrieveManagedPassword' -and
                    $bothEvents -match 'restart')
    Assert-True -Name 'no events at all yields no claim' `
        -Condition ((Resolve-NodePilotScmFailureReason -Events @()) -eq '')
    # An event that names the service beats a more specific id belonging to some other service.
    $foreign = [pscustomobject]@{ Id = 7038; Message = 'The Spooler service was unable to log on as X.' }
    $mine = [pscustomobject]@{ Id = 7000; Message = "The NodePilot Orchestrator service failed to start.`r`nReason here." }
    Assert-True -Name 'an event about another service does not become our reason' `
        -Condition ((Resolve-NodePilotScmFailureReason -Events @($foreign, $mine)) -match 'NodePilot')

    # --- may this host use the gMSA at all -----------------------------------------------------
    # Without RSAT the row used to say "could not check" and let the install run to a service that
    # cannot log on and a rollback. The LDAP answer is decidable, so the verdict is too.
    $gmsaTitle = 'Group managed service account'
    $denied = New-NodePilotGmsaRetrievalResult -Sam 'q-sdvorch2' -Title $gmsaTitle `
        -State ([pscustomobject]@{ Determined = $true; Allowed = $false; Detail = '' })
    Assert-True -Name 'a host that may not fetch the password stops the install' `
        -Condition ($denied.Status -eq 'Fail' -and $denied.Required)
    Assert-True -Name 'the failure predicts the logon failure instead of describing a permission' `
        -Condition ($denied.Detail -match 'refuse to start with a logon failure')
    # The membership is carried in the computer's Kerberos ticket, so granting it is only half.
    Assert-True -Name 'the remediation demands the restart that makes it take effect' `
        -Condition ($denied.RemediationHint -match 'RESTART' -and
                    $denied.Remediation -match 'PrincipalsAllowedToRetrieveManagedPassword')

    $permitted = New-NodePilotGmsaRetrievalResult -Sam 'q-sdvorch2' -Title $gmsaTitle `
        -State ([pscustomobject]@{ Determined = $true; Allowed = $true; Detail = '' })
    Assert-True -Name 'a host that may fetch the password passes' -Condition ($permitted.Status -eq 'Pass')

    & {
        # Execute the generated advice against in-memory AD boundaries only.
        function Get-ADServiceAccount {
            param($Identity, $Properties, $ErrorAction)
            if ($Properties -ne 'PrincipalsAllowedToRetrieveManagedPassword') { throw 'Existing grants were not requested.' }
            [pscustomobject]@{ PrincipalsAllowedToRetrieveManagedPassword = @(
                [pscustomobject]@{ DistinguishedName = 'CN=ExistingGroup,DC=test' }, 'CN=ExistingHost,DC=test') }
        }
        function Get-ADComputer {
            param($Identity, $ErrorAction)
            [pscustomobject]@{ DistinguishedName = 'CN=NewHost,DC=test' }
        }
        function Set-ADServiceAccount {
            param($Identity, $PrincipalsAllowedToRetrieveManagedPassword, $ErrorAction)
            Assert-True -Name 'gMSA advice preserves existing grants while adding the host' -Condition (
                @($PrincipalsAllowedToRetrieveManagedPassword).Count -eq 3 -and
                $PrincipalsAllowedToRetrieveManagedPassword -contains 'CN=ExistingGroup,DC=test' -and
                $PrincipalsAllowedToRetrieveManagedPassword -contains 'CN=ExistingHost,DC=test' -and
                $PrincipalsAllowedToRetrieveManagedPassword -contains 'CN=NewHost,DC=test')
        }
        & ([scriptblock]::Create($denied.Remediation))
    }

    # Not knowing is not evidence: an unreachable directory must not refuse an install.
    $unknown = New-NodePilotGmsaRetrievalResult -Sam 'q-sdvorch2' -Title $gmsaTitle `
        -State ([pscustomobject]@{ Determined = $false; Allowed = $false; Detail = 'no directory could be reached' })
    Assert-True -Name 'an unanswerable question stays a warning' `
        -Condition ($unknown.Status -eq 'Warn' -and -not $unknown.Required)
    Assert-True -Name 'the warning says it did not check and does not blame the account' `
        -Condition ($unknown.Detail -match 'not checked either way' -and
                    $unknown.Detail -match 'does not block')

    # --- start diagnostics --------------------------------------------------------------------
    # It runs on a path that has already failed, so a throw here would replace the real failure
    # with its own - and on the update path it runs just before a rollback.
    $diagnosticsThrew = $false
    try { Show-NodePilotServiceStartDiagnostics -DataPath (Join-Path $workingDirectory 'no-data') 6>$null }
    catch { $diagnosticsThrew = $true }
    Assert-True -Name 'the start diagnostics never throw on a missing data directory' `
        -Condition (-not $diagnosticsThrew)
}
finally {
    if (Test-Path -LiteralPath $workingDirectory) {
        Remove-Item -LiteralPath $workingDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "Setup adapter checks passed ($script:Passed assertions)." -ForegroundColor Green
