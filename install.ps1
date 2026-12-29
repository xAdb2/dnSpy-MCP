<#
.SYNOPSIS
    Installs dnSpy MCP into a dnSpy folder and connects Claude Code and Codex to it.

.DESCRIPTION
    Copies dist\dnSpy.MCP (the extension and the dnspy-mcp.exe bridge) into <DnSpyDir>\bin\Extensions\dnSpy.MCP.
    From then on dnSpy starts with the MCP server and has an "MCP" menu. MCP clients run the bridge, which starts
    dnSpy when a tool is used and none is running.

    Nothing else in the dnSpy folder is touched. Without -RegisterClaude and -RegisterCodex the script only shows how
    to connect the clients. -Uninstall takes everything back.

.PARAMETER DnSpyDir
    The folder that contains dnSpy.exe (dnSpy-net-win64 or -win32). Default: $env:DNSPY_DIR, then .\dnSpy-net-win64.

.PARAMETER RegisterClaude
    Register the server with Claude Code for the current user ('claude mcp add --scope user dnspy ...').

.PARAMETER RegisterCodex
    Register the server with Codex: adds [mcp_servers.dnspy] to config.toml in $env:CODEX_HOME or ~\.codex.
    The previous file is kept as config.toml.before-dnspy.

.PARAMETER Uninstall
    Remove the extension, and with -RegisterClaude / -RegisterCodex also those registrations.

.EXAMPLE
    .\install.ps1 -RegisterClaude -RegisterCodex
.EXAMPLE
    .\install.ps1 -DnSpyDir 'D:\tools\dnSpy-net-win64'
.EXAMPLE
    .\install.ps1 -Uninstall -RegisterClaude -RegisterCodex
#>
[CmdletBinding()]
param(
    [string]$DnSpyDir,
    [switch]$RegisterClaude,
    [switch]$RegisterCodex,
    [switch]$Uninstall
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$serverName = 'dnspy'
$utf8 = New-Object Text.UTF8Encoding $false

function Write-Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Cyan }

function Invoke-Native([string]$Exe, [string[]]$Arguments, [switch]$Quiet) {
    # Windows PowerShell turns redirected stderr lines into error records, which would end the script with 'Stop'.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $Exe @Arguments 2>&1 | ForEach-Object { if (-not $Quiet) { Write-Host "    $_" } } }
    finally { $ErrorActionPreference = $previous }
    return $LASTEXITCODE
}

# ---- locate dnSpy -----------------------------------------------------------------------------

$customDir = [bool]$DnSpyDir
if (-not $DnSpyDir) { $DnSpyDir = $env:DNSPY_DIR }
if (-not $DnSpyDir) { $DnSpyDir = Join-Path $root 'dnSpy-net-win64' }
if (-not (Test-Path -LiteralPath $DnSpyDir)) { throw "dnSpy folder not found: $DnSpyDir  (pass -DnSpyDir)" }
$DnSpyDir = (Resolve-Path -LiteralPath $DnSpyDir).ProviderPath.TrimEnd('\')
if (-not (Test-Path -LiteralPath (Join-Path $DnSpyDir 'bin\dnSpy.Contracts.DnSpy.dll'))) {
    throw "'$DnSpyDir' is not a supported dnSpy: bin\dnSpy.Contracts.DnSpy.dll is missing. Pass the folder that contains dnSpy.exe of a .NET build (dnSpy-net-win64 or dnSpy-net-win32)."
}
$target = Join-Path $DnSpyDir 'bin\Extensions\dnSpy.MCP'
$bridge = Join-Path $target 'dnspy-mcp.exe'

# Files of running programs cannot be replaced or deleted.
$running = @(Get-Process -Name 'dnSpy', 'dnspy-mcp' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith("$DnSpyDir\", [StringComparison]::OrdinalIgnoreCase) })
if ($running.Count -gt 0 -and (Test-Path -LiteralPath $target)) {
    $list = ($running | ForEach-Object { "$($_.ProcessName) (pid $($_.Id))" }) -join ', '
    throw "In use: $list. Close dnSpy, and the Claude Code or Codex sessions that use it, then run this again."
}

# ---- client registrations -----------------------------------------------------------------------

function Find-Claude {
    # The real program rather than the .ps1 shim of an npm installation.
    $command = Get-Command claude -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $command) { $command = Get-Command claude -ErrorAction SilentlyContinue | Select-Object -First 1 }
    if ($command) { $command.Source }
}

$codexHome = if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE '.codex' }
$codexConfig = Join-Path $codexHome 'config.toml'

function Get-CodexTable {
    # A TOML literal string needs no escaping, unless the path contains a single quote.
    $command = if ($bridge.Contains("'")) { '"' + $bridge.Replace('\', '\\') + '"' } else { "'$bridge'" }
    @(
        "[mcp_servers.$serverName]"
        "command = $command"
        '# dnSpy has to start first, and a debugged program may take a while until it reaches a breakpoint'
        'startup_timeout_sec = 30'
        'tool_timeout_sec = 180'
    )
}

function Remove-CodexTable([string[]]$Lines) {
    # Drops [mcp_servers.dnspy] and its sub-tables, up to the next table of something else.
    $header = '^\s*\[{1,2}[^\[\]]+\]{1,2}\s*(#.*)?$'
    $own = '^\s*\[+\s*mcp_servers\s*\.\s*("|'')?' + [regex]::Escape($serverName) + '("|'')?\s*[\].]'
    $inside = $false
    $result = New-Object System.Collections.Generic.List[string]
    $pending = New-Object System.Collections.Generic.List[string]
    foreach ($line in $Lines) {
        if ($line -match $header) {
            $inside = $line -match $own
            if (-not $inside) { $result.AddRange($pending) }  # comments right above the next table belong to that one
            $pending.Clear()
        }
        if (-not $inside) { $result.Add($line) }
        elseif ($line -match '^\s*(#|$)') { $pending.Add($line) }
        else { $pending.Clear() }
    }
    while ($result.Count -gt 0 -and $result[$result.Count - 1].Trim().Length -eq 0) { $result.RemoveAt($result.Count - 1) }
    return $result.ToArray()
}

function Update-CodexConfig([bool]$Add) {
    $old = if (Test-Path -LiteralPath $codexConfig) { [IO.File]::ReadAllLines($codexConfig) } else { $null }
    if ($null -eq $old -and -not $Add) { return $false }
    [string[]]$new = @(if ($old) { Remove-CodexTable $old })
    if ($Add) {
        if ($new.Count -gt 0) { $new += '' }
        $new += Get-CodexTable
    }
    if ($old -and (($old -join "`n").TrimEnd() -eq ($new -join "`n").TrimEnd())) { return $false }
    if ($old) { Copy-Item -LiteralPath $codexConfig -Destination "$codexConfig.before-dnspy" -Force }
    New-Item -ItemType Directory -Force -Path $codexHome | Out-Null
    [IO.File]::WriteAllText($codexConfig, ((($new -join "`n").TrimEnd() + "`n").TrimStart("`n")), $utf8)
    return $true
}

# ---- uninstall --------------------------------------------------------------------------------

if ($Uninstall) {
    Write-Step "Removing $target"
    if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force; Write-Host '    Removed.' }
    else { Write-Host '    It is not installed there.' }
    if ($RegisterClaude) {
        Write-Step 'Removing the registration from Claude Code'
        $claude = Find-Claude
        if ($claude) { [void](Invoke-Native $claude @('mcp', 'remove', '--scope', 'user', $serverName)) }
        else { Write-Host "    'claude' was not found." }
    }
    if ($RegisterCodex) {
        Write-Step "Removing the registration from $codexConfig"
        if (Update-CodexConfig $false) { Write-Host '    Removed.' } else { Write-Host '    There is none.' }
    }
    Write-Host ''
    Write-Host 'Uninstalled. (The settings of dnSpy MCP are in %LOCALAPPDATA%\dnSpy.MCP; delete that folder too if you do not need them.)' -ForegroundColor Green
    return
}

# ---- install ----------------------------------------------------------------------------------

$dist = Join-Path $root 'dist\dnSpy.MCP'
$parts = 'dnSpy.MCP.x.dll', 'dnspy-mcp.exe'
if (@($parts | Where-Object { -not (Test-Path -LiteralPath (Join-Path $dist $_)) }).Count -gt 0) {
    & (Join-Path $root 'build.ps1') -DnSpyDir $DnSpyDir
}
Write-Step "Installing into $target"
New-Item -ItemType Directory -Force -Path $target | Out-Null
foreach ($part in $parts) { Copy-Item -LiteralPath (Join-Path $dist $part) -Destination $target -Force }
Write-Host "    $($parts -join ', ')"

if ($RegisterClaude) {
    Write-Step 'Registering with Claude Code'
    $claude = Find-Claude
    if ($claude) {
        # An older registration of the same name would be in the way.
        [void](Invoke-Native $claude @('mcp', 'remove', '--scope', 'user', $serverName) -Quiet)
        $code = Invoke-Native $claude @('mcp', 'add', '--scope', 'user', $serverName, '--', $bridge)
        if ($code -ne 0) { Write-Host "    That failed (exit code $code). The command is shown below." -ForegroundColor Yellow; $RegisterClaude = $false }
    }
    else { Write-Host "    'claude' was not found. The command is shown below." -ForegroundColor Yellow; $RegisterClaude = $false }
}
if ($RegisterCodex) {
    Write-Step "Registering with Codex in $codexConfig"
    if (Update-CodexConfig $true) { Write-Host '    Done.' } else { Write-Host '    It is registered already.' }
}

Write-Host ''
Write-Host 'Installed. Start a new Claude Code or Codex session and ask it to analyse a .NET file; dnSpy opens by itself.' -ForegroundColor Green
if (-not $RegisterClaude) {
    Write-Host ''
    Write-Host 'Connect Claude Code (or run this script with -RegisterClaude):' -ForegroundColor Cyan
    Write-Host "    claude mcp add --scope user $serverName -- `"$bridge`""
}
if (-not $RegisterCodex) {
    Write-Host ''
    Write-Host "Connect Codex (or run this script with -RegisterCodex): add this to $codexConfig" -ForegroundColor Cyan
    Get-CodexTable | ForEach-Object { Write-Host "    $_" }
}
Write-Host ''
$undo = "powershell -ExecutionPolicy Bypass -File `"$PSCommandPath`" -Uninstall"
if ($customDir) { $undo += " -DnSpyDir `"$DnSpyDir`"" }
if ($RegisterClaude) { $undo += ' -RegisterClaude' }
if ($RegisterCodex) { $undo += ' -RegisterCodex' }
Write-Host "To undo: $undo"
