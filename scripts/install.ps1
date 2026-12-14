# Installs the add-on and everything it needs:
#   1. Node.js LTS (through winget) when it is missing,
#   2. the WhatsApp service (service\server.js + npm packages + Chrome for it),
#      registered as the Windows service "TallyWhatsApp" with WinSW. It starts
#      at boot and is restarted automatically when it crashes,
#   3. removes files left behind by older (Selenium / Chrome based) versions,
#   4. copies TallyWhatsappSender.dll next to Tally.exe and registers it with
#      BOTH the 32-bit and 64-bit regasm,
#   5. copies the TDL and creates the PDF output folder,
#   6. opens the WhatsApp QR page and waits until the phone is linked.
#
# Run it from the release zip (or a repository with a built DLL) in any
# PowerShell window; it self-elevates (UAC prompt):
#   powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1
#
# Add -SkipLogin to leave the QR scan for later (open http://127.0.0.1:9340/).
#
# Steps that are already done are skipped, so running it again is quick. Add
# -Force to redo every step (reinstall packages, re-register the DLL).

param(
    [string]$TallyDir  = "C:\Program Files\TallyPrime",
    [string]$TdlDir    = "C:\Users\Admin\OneDrive\TDL",
    [string]$OutputDir = "C:\Users\Admin\OneDrive\Export",
    [switch]$SkipLogin,
    [switch]$Force
)

# --- self-elevate -----------------------------------------------------------
# Registering the COM DLL writes to HKLM, which needs Administrator. If we are
# not elevated, relaunch this script in an elevated PowerShell (UAC prompt),
# forwarding the arguments we were given. -NoExit keeps the window open so you
# can read the result.
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "Administrator rights are required - requesting elevation ..." -ForegroundColor Yellow
    $scriptPath = if ($PSCommandPath) { $PSCommandPath } else { $MyInvocation.MyCommand.Path }
    $argString  = "-NoProfile -NoExit -ExecutionPolicy Bypass -File `"$scriptPath`""
    foreach ($k in $PSBoundParameters.Keys) {
        $value = $PSBoundParameters[$k]
        if ($value -is [switch]) {
            if ($value.IsPresent) { $argString += " -$k" }
        } else {
            $argString += " -$k `"$value`""
        }
    }
    try {
        Start-Process powershell -Verb RunAs -ArgumentList $argString -ErrorAction Stop
    } catch {
        Write-Warning "Elevation was cancelled or failed: $($_.Exception.Message)"
        exit 1
    }
    exit
}

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot

# The release zip has the DLL at its root; a local build has it under bin.
$build = $null
foreach ($candidate in @($root, (Join-Path $root "src\TallyWhatsappSender\bin\Release"))) {
    if (Test-Path (Join-Path $candidate "TallyWhatsappSender.dll")) { $build = $candidate; break }
}
if (-not $build) {
    throw ("TallyWhatsappSender.dll not found. Download TallyWhatsAppSender.zip from the GitHub release " +
           "and run scripts\install.ps1 from inside it (or build with scripts\build.ps1).")
}
$dll = Join-Path $build "TallyWhatsappSender.dll"

if (-not (Test-Path $TallyDir)) { throw "Tally folder not found: '$TallyDir'. Pass the correct -TallyDir." }


function Invoke-Native {
    param([string]$Exe, [string[]]$Arguments, [switch]$Echo)

    # A native command writing to stderr becomes a terminating error while
    # $ErrorActionPreference is 'Stop', so relax it for the call and let the
    # exit code decide what happened.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $Exe @Arguments 2>&1
        $code   = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previous
    }
    $lines = @($output | ForEach-Object { "$_" })
    if ($Echo) { $lines | ForEach-Object { Write-Host "  $_" } }

    return [pscustomobject]@{ ExitCode = $code; Lines = $lines }
}

# === Node.js ================================================================
$serviceName = "TallyWhatsApp"
$dataDir     = Join-Path $env:ProgramData "TallyWhatsAppSender"
$appDir      = Join-Path $dataDir "app"
$serviceUrl  = "http://127.0.0.1:9340"

function Find-Node {
    $env:Path = [Environment]::GetEnvironmentVariable("Path", "Machine") + ";" +
                [Environment]::GetEnvironmentVariable("Path", "User")
    $cmd = Get-Command node.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $default = Join-Path $env:ProgramFiles "nodejs\node.exe"
    if (Test-Path $default) { return $default }
    return $null
}

$node = Find-Node
if (-not $node) {
    Write-Host "Node.js not found - installing Node.js LTS with winget ..." -ForegroundColor Cyan
    if (-not (Get-Command winget.exe -ErrorAction SilentlyContinue)) {
        throw "winget is not available. Install Node.js LTS from https://nodejs.org and run the installer again."
    }
    $run = Invoke-Native "winget.exe" @("install", "-e", "--id", "OpenJS.NodeJS.LTS", "--scope", "machine",
                                        "--silent", "--accept-source-agreements", "--accept-package-agreements") -Echo
    $node = Find-Node
    if (-not $node) { throw "Node.js installation failed (winget exit $($run.ExitCode))." }
}
$nodeVersion = (Invoke-Native $node @("--version")).Lines -join ""
Write-Host "  Node.js           : $node ($nodeVersion)" -ForegroundColor Cyan
if ($nodeVersion -match '^v(\d+)\.' -and [int]$Matches[1] -lt 18) {
    throw "Node.js $nodeVersion is too old; 18 or newer is needed. Update Node.js and run the installer again."
}
$npm = Join-Path (Split-Path $node) "npm.cmd"

# === Google Chrome ==========================================================
# whatsapp-web.js runs on the installed Chrome; npm never downloads its own.
function Find-Chrome {
    $candidates = New-Object System.Collections.Generic.List[string]
    $registered = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe' `
                  -ErrorAction SilentlyContinue
    if ($registered) { $candidates.Add($registered.'(default)') }
    foreach ($variable in @("ProgramFiles", "ProgramFiles(x86)", "LocalAppData")) {
        $base = [Environment]::GetEnvironmentVariable($variable)
        if ($base) { $candidates.Add((Join-Path $base "Google\Chrome\Application\chrome.exe")) }
    }
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate)) { return (Resolve-Path $candidate).Path }
    }
    return $null
}

$chrome = Find-Chrome
if (-not $chrome) {
    Write-Host "Google Chrome not found - installing it with winget ..." -ForegroundColor Cyan
    if (-not (Get-Command winget.exe -ErrorAction SilentlyContinue)) {
        throw "winget is not available. Install Google Chrome and run the installer again."
    }
    $run = Invoke-Native "winget.exe" @("install", "-e", "--id", "Google.Chrome", "--scope", "machine",
                                        "--silent", "--accept-source-agreements", "--accept-package-agreements") -Echo
    $chrome = Find-Chrome
    if (-not $chrome) { throw "Google Chrome installation failed (winget exit $($run.ExitCode))." }
}
Write-Host "  Google Chrome     : $chrome" -ForegroundColor Cyan

# === WhatsApp service =======================================================
$esc = { param($v) [Security.SecurityElement]::Escape($v) }
$xml = @"
<service>
  <id>$serviceName</id>
  <name>Tally WhatsApp Sender</name>
  <description>Sends Tally invoice PDFs on WhatsApp (whatsapp-web.js on $serviceUrl).</description>
  <executable>$(& $esc $node)</executable>
  <arguments>server.js</arguments>
  <workingdirectory>$(& $esc $appDir)</workingdirectory>
  <startmode>Automatic</startmode>
  <env name="WA_DATA_DIR" value="$(& $esc $dataDir)"/>
  <env name="WA_CHROME_PATH" value="$(& $esc $chrome)"/>
  <stoptimeout>30 sec</stoptimeout>
  <onfailure action="restart" delay="10 sec"/>
  <resetfailure>1 hour</resetfailure>
  <logpath>$(& $esc (Join-Path $dataDir "logs"))</logpath>
  <log mode="roll-by-size">
    <sizeThreshold>10240</sizeThreshold>
    <keepFiles>5</keepFiles>
  </log>
</service>
"@

function Get-TextHash([string]$text) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text))) }
    finally { $sha.Dispose() }
}

function Get-FileHashOrNull([string]$path) {
    if (Test-Path $path) { return (Get-FileHash $path -Algorithm SHA256).Hash }
    return $null
}

# What this release wants installed. When the service already runs exactly
# this, the whole section is skipped.
$sourceDir = Join-Path $root "service"
$depsStamp = Get-TextHash ((Get-Content (Join-Path $sourceDir "package.json") -Raw) + $nodeVersion)
$xmlPath   = Join-Path $appDir "TallyWhatsAppService.xml"
$stampPath = Join-Path $appDir ".deps-installed"
$winsw     = Join-Path $appDir "TallyWhatsAppService.exe"
$winswUrl  = "https://github.com/winsw/winsw/releases/download/v2.12.0/WinSW.NET4.exe"
$winswHash = "923111C7142B3DC783A3C722B19B8A21BCB78222D7A136AC33F0CA8A29F4CB66"

$serverCurrent = (Get-FileHashOrNull (Join-Path $sourceDir "server.js")) -eq (Get-FileHashOrNull (Join-Path $appDir "server.js"))
$depsCurrent   = (Test-Path (Join-Path $appDir "node_modules")) -and
                 (Test-Path $stampPath) -and ((Get-Content $stampPath -Raw).Trim() -eq $depsStamp)
$xmlCurrent    = (Test-Path $xmlPath) -and ((Get-Content $xmlPath -Raw).Trim() -eq $xml.Trim())
$winswCurrent  = (Get-FileHashOrNull $winsw) -eq $winswHash
$existing      = Get-Service -Name $serviceName -ErrorAction SilentlyContinue

if (-not $Force -and $existing -and $serverCurrent -and $depsCurrent -and $xmlCurrent -and $winswCurrent) {
    Write-Host "  Service           : $serviceName already up to date" -ForegroundColor Cyan
} else {
    # Stop the running service first: node.exe holds the files it loaded.
    if ($existing -and $existing.Status -ne 'Stopped') {
        Write-Host "Stopping the $serviceName service ..." -ForegroundColor Cyan
        Stop-Service -Name $serviceName -Force
    }

    New-Item -ItemType Directory -Force -Path $appDir | Out-Null
    Copy-Item (Join-Path $sourceDir "server.js") $appDir -Force

    if ($depsCurrent -and -not $Force) {
        Write-Host "  npm packages      : already installed" -ForegroundColor Cyan
    } else {
        Copy-Item (Join-Path $sourceDir "package.json") $appDir -Force
        # package.json points fluent-ffmpeg at this local stand-in.
        Copy-Item (Join-Path $sourceDir "stubs") $appDir -Recurse -Force
        Write-Host "Installing the WhatsApp service packages ..." -ForegroundColor Cyan
        $env:PUPPETEER_SKIP_DOWNLOAD = "1"
        Push-Location $appDir
        try {
            $run = Invoke-Native $npm @("install", "--omit=dev", "--no-audit", "--no-fund") -Echo
        } finally {
            Pop-Location
        }
        if ($run.ExitCode -ne 0) { throw "npm install failed with exit code $($run.ExitCode)." }
        Set-Content -Path $stampPath -Value $depsStamp -Encoding ASCII
    }

    # WinSW turns node.exe into a real Windows service: start at boot, restart
    # on crash, rolling logs. The exact release file is pinned by its SHA-256.
    if (-not $winswCurrent) {
        Write-Host "Downloading WinSW ..." -ForegroundColor Cyan
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $winswUrl -OutFile $winsw -UseBasicParsing
        if ((Get-FileHashOrNull $winsw) -ne $winswHash) {
            Remove-Item $winsw -Force
            throw "The downloaded WinSW does not match the expected SHA-256. Not installing it."
        }
    }

    Set-Content -Path $xmlPath -Value $xml -Encoding UTF8

    if (-not $existing) {
        Write-Host "Registering the $serviceName Windows service ..." -ForegroundColor Cyan
        $run = Invoke-Native $winsw @("install") -Echo
        if ($run.ExitCode -ne 0) { throw "WinSW install failed with exit code $($run.ExitCode)." }
    }
}

# Start two minutes after boot, when the network is up, and restart on any
# failure (not only crashes). Applied on every run; it changes nothing if set.
Invoke-Native "sc.exe" @("config", $serviceName, "start=", "delayed-auto") | Out-Null
Invoke-Native "sc.exe" @("failureflag", $serviceName, "1") | Out-Null
Invoke-Native "sc.exe" @("failure", $serviceName, "reset=", "3600",
                         "actions=", "restart/10000/restart/10000/restart/60000") | Out-Null

if ((Get-Service -Name $serviceName).Status -ne 'Running') { Start-Service -Name $serviceName }
Write-Host "  Service           : $serviceName running (starts after boot, restarts on failure)" -ForegroundColor Cyan

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
New-Item -ItemType Directory -Force -Path $TdlDir    | Out-Null

# === remove what older versions installed ===================================
# Up to 1.0.13 the add-on used Selenium and copied a driver plus a pile of
# System.*.dll files next to Tally.exe. 1.2.0 needs none of them, and Tally
# can end up loading a stale copy of System.Text.Json instead of its own.
$legacyFiles = @(
    "Selenium.WebDriver.dll",
    "WebDriver.dll",
    "chromedriver.exe",
    "System.Text.Json.dll",
    "System.Text.Encodings.Web.dll",
    "System.Threading.Tasks.Extensions.dll",
    "System.ValueTuple.dll",
    "System.Runtime.CompilerServices.Unsafe.dll",
    "System.Buffers.dll",
    "System.Memory.dll",
    "System.Numerics.Vectors.dll"
)

$removed = @()
foreach ($name in $legacyFiles) {
    $path = Join-Path $TallyDir $name
    if (Test-Path $path) {
        Remove-Item $path -Force -ErrorAction SilentlyContinue
        $removed += $name
    }
}

$driverCache = Join-Path $TallyDir "selenium-manager"
if (Test-Path $driverCache) {
    Remove-Item $driverCache -Recurse -Force -ErrorAction SilentlyContinue
    $removed += "selenium-manager\"
}

if ($removed.Count -gt 0) {
    Write-Host ("Removed old Selenium files: " + ($removed -join ", ")) -ForegroundColor Yellow
}

# === copy the add-on ========================================================
$installedDll = Join-Path $TallyDir "TallyWhatsappSender.dll"
$dllCurrent   = -not $Force -and ((Get-FileHashOrNull $dll) -eq (Get-FileHashOrNull $installedDll))

if ($dllCurrent) {
    Write-Host "  COM DLL           : already installed and registered (use -Force to redo)" -ForegroundColor Cyan
} else {
    # Copying over a running Tally fails (loaded DLLs are locked) and can leave
    # a half-updated installation. Ask for a restart instead.
    if (Get-Process -Name "Tally" -ErrorAction SilentlyContinue) {
        throw "TallyPrime is running. Close it, then run the installer again so the DLL next to Tally.exe can be replaced."
    }
    Write-Host "Copying the add-on to $TallyDir ..." -ForegroundColor Cyan
    Copy-Item $dll $TallyDir -Force

    # The .pdb is optional; it only makes an exception's line numbers readable.
    $pdb = Join-Path $build "TallyWhatsappSender.pdb"
    if (Test-Path $pdb) { Copy-Item $pdb $TallyDir -Force }
}

# Copy the TDL into the TDL folder; this is the file you load in Tally.
Write-Host "Copying TDL to $TdlDir ..." -ForegroundColor Cyan
Copy-Item (Join-Path $root "TDL\WhatsAppSender.tdl") $TdlDir -Force

# === register COM ===========================================================
# Register the copy that now lives in the Tally folder (NOT the build output),
# so the /codebase path points next to TallyPrime.exe and survives the build
# folder being moved or deleted. Skipped when the same DLL is already there.

# Register with BOTH regasm flavours. The DLL is built as AnyCPU, so it works
# from either process type: the 32-bit regasm (Framework) writes the 32-bit
# registry view, the 64-bit one (Framework64) writes the 64-bit view. Doing both
# means you never have to know whether TallyPrime is 32- or 64-bit.
$regasms = @(
    (Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\RegAsm.exe"),
    (Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe")
)

foreach ($regasm in $(if ($dllCurrent) { @() } else { $regasms })) {
    if (-not (Test-Path $regasm)) {
        Write-Warning "regasm not found, skipping: $regasm"
        continue
    }
    Write-Host "Registering COM DLL with $regasm ..." -ForegroundColor Cyan
    Write-Host "  $installedDll"

    # The DLL is intentionally unsigned (see the .csproj), so regasm prints the
    # advisory warning RA0000. Under $ErrorActionPreference='Stop' any stderr
    # output becomes a terminating error, so relax it for this call and judge by
    # the exit code instead.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $regasm $installedDll /codebase 2>&1 | ForEach-Object { Write-Host "  $_" }
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previous
    }
    if ($code -ne 0) { throw "regasm failed with exit code $code ($regasm)." }
}


# === verify the install ======================================================
# Registry keys turned out to be a poor check here: HKLM\SOFTWARE\Classes is a
# shared key, so what a probe sees depends on the host process, and earlier
# versions reported false "MISSING" results for keys regasm had just written.
# What actually matters is what Tally does when it calls the add-on: create the
# COM object. So do exactly that - once from a 64-bit PowerShell and once from a
# 32-bit one - and report the exception if it fails.

# --- which architecture is the Tally executable? -----------------------------
$tallyBits = $null
$tallyExe  = Get-ChildItem $TallyDir -Filter "Tally*.exe" -ErrorAction SilentlyContinue |
             Select-Object -First 1

if ($tallyExe) {
    try {
        $fs = [IO.File]::OpenRead($tallyExe.FullName)
        $br = New-Object IO.BinaryReader($fs)
        $fs.Seek(0x3C, 'Begin') | Out-Null
        $peOffset = $br.ReadInt32()
        $fs.Seek($peOffset + 4, 'Begin') | Out-Null
        $machine = $br.ReadUInt16()
        $br.Dispose(); $fs.Dispose()
        switch ($machine) {
            0x14c  { $tallyBits = "32"; $arch = "32-bit (x86)" }
            0x8664 { $tallyBits = "64"; $arch = "64-bit (x64)" }
            default { $arch = ("unknown (0x{0:x4})" -f $machine) }
        }
        Write-Host "  Tally executable  : $($tallyExe.FullName) -> $arch" -ForegroundColor Cyan
    } catch {
        Write-Host "  Tally executable  : $($tallyExe.FullName) -> architecture not readable" -ForegroundColor Yellow
    }
} else {
    Write-Host "  Tally executable  : no Tally*.exe in $TallyDir" -ForegroundColor Yellow
}

# --- COM activation test, once per architecture ------------------------------
$progId = "TallyWhatsappSender.WhatsAppSender"
$probe  = "try { New-Object -ComObject '$progId' | Out-Null; 'OK' } catch { 'FAILED: ' + `$_.Exception.Message }"

$ps32 = Join-Path $env:WINDIR "SysWOW64\WindowsPowerShell\v1.0\powershell.exe"
$ps64 = if ([Environment]::Is64BitProcess) {
    Join-Path $env:WINDIR "System32\WindowsPowerShell\v1.0\powershell.exe"
} else {
    # From a 32-bit host, System32 is redirected to SysWOW64; Sysnative is the
    # alias that reaches the real System32.
    Join-Path $env:WINDIR "Sysnative\WindowsPowerShell\v1.0\powershell.exe"
}

$activation = [ordered]@{}
foreach ($entry in @(@("64", $ps64), @("32", $ps32))) {
    $bits  = $entry[0]
    $psExe = $entry[1]

    if (-not (Test-Path $psExe)) {
        $activation[$bits] = "host not available"
        continue
    }

    $run  = Invoke-Native $psExe @("-NoProfile", "-NonInteractive", "-Command", $probe)
    $text = (($run.Lines -join " ") -replace '\s+', ' ').Trim()

    if     ($text -match '^OK')                { $activation[$bits] = "OK" }
    elseif ($text -match 'FAILED:\s*(.*)')     { $activation[$bits] = "FAILED - " + $Matches[1].Trim() }
    else                                       { $activation[$bits] = "FAILED (no output, exit $($run.ExitCode))" }
}

foreach ($bits in $activation.Keys) {
    $isOk  = ($activation[$bits] -eq "OK")
    $color = if ($isOk) { "Green" } else { "Yellow" }
    Write-Host ("  COM activation ({0}-bit) : {1}" -f $bits, $activation[$bits]) -ForegroundColor $color
}

# Success is judged on the architecture Tally actually runs as - the other view
# is only a safety net.
$status = if ($tallyBits) { $activation[$tallyBits] } else { $null }
if ($status -eq "OK") {
    Write-Host "COM registration OK for the architecture Tally uses ($tallyBits-bit)." -ForegroundColor Green
} elseif (-not $tallyBits -and (($activation.Values) -contains "OK")) {
    Write-Host "COM registration OK (Tally's architecture could not be determined)." -ForegroundColor Green
} else {
    Write-Warning "COM activation failed for the architecture Tally uses - Tally will not be able to call the add-on."
}

# === WhatsApp login =========================================================
# The service shows the QR code at $serviceUrl. Open it in the logged-on
# user's browser (through explorer.exe, so not elevated) and wait for the scan.
function Get-ServiceState {
    try { return (Invoke-RestMethod -Uri "$serviceUrl/health" -TimeoutSec 5).state } catch { return $null }
}

Write-Host ""
$state = $null
$deadline = (Get-Date).AddSeconds(90)
while ((Get-Date) -lt $deadline) {
    $state = Get-ServiceState
    if ($state -and $state -ne "starting") { break }
    Start-Sleep -Seconds 3
}

if (-not $state) {
    Write-Warning ("The WhatsApp service did not answer on $serviceUrl. Check the logs in " +
                   (Join-Path $dataDir "logs") + ".")
} elseif ($state -eq "ready") {
    Write-Host "WhatsApp is already linked." -ForegroundColor Green
} elseif ($SkipLogin) {
    Write-Host "Skipping the WhatsApp login (-SkipLogin). Open $serviceUrl/ and scan the QR code when ready."
} else {
    Write-Host "Opening $serviceUrl/ - scan the QR code with your phone:" -ForegroundColor Cyan
    Write-Host "  WhatsApp > Settings > Linked devices > Link a device"
    Start-Process -FilePath "explorer.exe" -ArgumentList "$serviceUrl/"

    $deadline = (Get-Date).AddMinutes(5)
    while ((Get-Date) -lt $deadline -and $state -ne "ready") {
        Start-Sleep -Seconds 3
        $state = Get-ServiceState
    }
    if ($state -eq "ready") {
        Write-Host "WhatsApp is linked." -ForegroundColor Green
    } else {
        Write-Warning "Not linked yet. Open $serviceUrl/ and scan the QR code; the service keeps waiting."
    }
}

# === next steps =============================================================
Write-Host ""
Write-Host "Next steps:" -ForegroundColor White
Write-Host "  1. Load the TDL in Tally: F1 > TDLs & Add-Ons > F4 (Manage Local TDLs),"
Write-Host "     enable 'Load selected TDL files on startup' and add"
Write-Host "     $TdlDir\WhatsAppSender.tdl"
Write-Host "  2. Restart TallyPrime so it picks up the COM registration."
Write-Host "  3. Save a Sales or POS voucher for a party with a mobile number."
