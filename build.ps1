<#
.SYNOPSIS
    Builds dnSpy MCP (the dnSpy extension and the stdio bridge) without any SDK.

.DESCRIPTION
    No .NET SDK, Visual Studio or MSBuild is needed. The script bootstraps itself from what is
    already on the machine:

      1. The C# 5 compiler that ships with Windows (.NET Framework csc.exe) compiles a tiny
         compiler driver, build\mcpbuild.cs.
      2. That driver is run inside dnSpy's own bundled .NET runtime (through a patched copy of
         dnSpy's apphost plus a startup hook) where it drives the Roslyn compiler that dnSpy
         ships, giving us C# 7.3 and exact references to this dnSpy's assemblies.
      3. Roslyn compiles the extension (dnSpy.MCP.x.dll) and the bridge (dnspy-mcp.exe).

    Nothing inside the dnSpy folder is modified unless -Install is given.

.PARAMETER DnSpyDir
    Folder that contains dnSpy.exe (a .NET build of dnSpy, e.g. dnSpy-net-win64).
    Defaults to $env:DNSPY_DIR, then .\dnSpy-net-win64.

.PARAMETER Install
    After building, copy the output into <DnSpyDir>\bin\Extensions\dnSpy.MCP.

.PARAMETER Clean
    Delete obj\ and dist\ first.

.EXAMPLE
    .\build.ps1
    .\build.ps1 -DnSpyDir 'D:\tools\dnSpy-net-win64' -Install
#>
[CmdletBinding()]
param(
    [string]$DnSpyDir,
    [switch]$Install,
    [switch]$Clean
)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'

$root  = $PSScriptRoot
$obj   = Join-Path $root 'obj'
$tools = Join-Path $obj 'tools'
$dist  = Join-Path $root 'dist\dnSpy.MCP'

function Write-Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Cyan }

# ---- locate dnSpy -------------------------------------------------------------------------

if (-not $DnSpyDir) { $DnSpyDir = $env:DNSPY_DIR }
if (-not $DnSpyDir) { $DnSpyDir = Join-Path $root 'dnSpy-net-win64' }
if (-not (Test-Path -LiteralPath $DnSpyDir)) { throw "dnSpy folder not found: $DnSpyDir  (pass -DnSpyDir)" }
$DnSpyDir = (Resolve-Path -LiteralPath $DnSpyDir).Path.TrimEnd('\')
$bin = Join-Path $DnSpyDir 'bin'

foreach ($required in 'dnSpy.Contracts.DnSpy.dll', 'dnSpy.Contracts.Logic.dll', 'dnlib.dll', 'Microsoft.CodeAnalysis.CSharp.dll', 'System.Private.CoreLib.dll') {
    if (-not (Test-Path -LiteralPath (Join-Path $bin $required))) {
        throw "'$DnSpyDir' is not a supported dnSpy: bin\$required is missing. A self-contained .NET build (dnSpy-net-win64 / dnSpy-net-win32) is required; the .NET Framework build (dnSpy-netframework) is not supported."
    }
}

# The apphost we borrow to start dnSpy's runtime. Either works: the startup hook exits before Main runs.
$hostExe = $null; $hostRel = $null
foreach ($candidate in @(@('dnSpy.Console.exe', 'bin\dnSpy.Console.dll'), @('dnSpy.exe', 'bin\dnSpy.dll'))) {
    if ((Test-Path -LiteralPath (Join-Path $DnSpyDir $candidate[0])) -and (Test-Path -LiteralPath (Join-Path $DnSpyDir $candidate[1]))) {
        $hostExe = Join-Path $DnSpyDir $candidate[0]; $hostRel = $candidate[1]; break
    }
}
if (-not $hostExe) { throw "Neither dnSpy.Console.exe nor dnSpy.exe was found in $DnSpyDir" }

$csc = @("$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe", "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe") |
    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $csc) { throw 'The .NET Framework C# compiler (csc.exe) was not found under %WINDIR%\Microsoft.NET.' }
$fwDir = Split-Path $csc

if ($Clean) {
    Write-Step 'Cleaning'
    foreach ($d in $obj, (Join-Path $root 'dist')) { if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force } }
}
New-Item -ItemType Directory -Force -Path $tools, $dist | Out-Null

# ---- helpers ------------------------------------------------------------------------------

function New-PatchedAppHost([string]$Source, [string]$Dest, [string]$OldRel, [string]$NewRel, [int]$Subsystem) {
    # A .NET apphost stores the relative path of the managed dll it starts in a 1024 byte,
    # zero padded UTF-8 field. Re-pointing a copy at dnSpy's dll gives us an executable that
    # lives outside the dnSpy folder but boots dnSpy's private runtime.
    $bytes = [IO.File]::ReadAllBytes($Source)
    $idx = [Text.Encoding]::GetEncoding(28591).GetString($bytes).IndexOf($OldRel)
    if ($idx -lt 0) { throw "Embedded path '$OldRel' not found in $Source" }
    $new = [Text.Encoding]::UTF8.GetBytes($NewRel)
    if ($new.Length -gt 1000) { throw "Path too long for an apphost: $NewRel" }
    for ($i = 0; $i -lt 1024; $i++) { $bytes[$idx + $i] = 0 }
    [Array]::Copy($new, 0, $bytes, $idx, $new.Length)
    # PE optional header 'Subsystem': 3 = console, so output is visible to the build.
    $pe = [BitConverter]::ToInt32($bytes, 0x3C)
    $bytes[$pe + 0x5C] = [byte]$Subsystem
    $bytes[$pe + 0x5D] = 0
    [IO.File]::WriteAllBytes($Dest, $bytes)
}

function Get-RelativePath([string]$FromDir, [string]$To) {
    $from = New-Object Uri (($FromDir.TrimEnd('\')) + '\')
    $rel = $from.MakeRelativeUri((New-Object Uri $To))
    return [Uri]::UnescapeDataString($rel.ToString()).Replace('/', '\')
}

function Invoke-Native([string]$Exe, [string[]]$Arguments) {
    # Compiler diagnostics arrive on stderr. Windows PowerShell turns redirected stderr lines into error
    # records, which would abort the script at the first warning, so run with 'Continue' and print them as text.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $Exe @Arguments 2>&1 | ForEach-Object { Write-Host "$_" }
    }
    finally {
        $ErrorActionPreference = $previous
    }
    return $LASTEXITCODE
}

function Invoke-McpBuild([string[]]$Arguments) {
    $rsp = Join-Path $tools ('args-' + [Guid]::NewGuid().ToString('N') + '.rsp')
    [IO.File]::WriteAllLines($rsp, $Arguments, (New-Object Text.UTF8Encoding $false))
    $oldHook = $env:DOTNET_STARTUP_HOOKS; $oldFlag = $env:MCPBUILD
    try {
        $env:MCPBUILD = '1'
        $env:DOTNET_STARTUP_HOOKS = Join-Path $tools 'mcpbuild.dll'
        $code = Invoke-Native (Join-Path $tools 'mcpbuild.exe') @("@$rsp")
        if ($code -ne 0) { throw "Compilation failed (mcpbuild exit code $code)." }
    }
    finally {
        $env:DOTNET_STARTUP_HOOKS = $oldHook; $env:MCPBUILD = $oldFlag
        Remove-Item -LiteralPath $rsp -ErrorAction SilentlyContinue
    }
}

# ---- 1. bootstrap the compiler driver -----------------------------------------------------

$driverSrc = Join-Path $root 'build\mcpbuild.cs'
$driverDll = Join-Path $tools 'mcpbuild.dll'
$driverExe = Join-Path $tools 'mcpbuild.exe'
$stamp     = Join-Path $tools 'dnspy.txt'
$sameDnSpy = (Test-Path -LiteralPath $stamp) -and ((Get-Content -LiteralPath $stamp -Raw).Trim() -eq $DnSpyDir)

if (-not $sameDnSpy -or -not (Test-Path -LiteralPath $driverDll) -or -not (Test-Path -LiteralPath $driverExe) -or
    (Get-Item -LiteralPath $driverSrc).LastWriteTimeUtc -gt (Get-Item -LiteralPath $driverDll).LastWriteTimeUtc) {
    Write-Step 'Bootstrapping the compiler driver (Windows csc.exe -> dnSpy runtime + Roslyn)'
    $refs = @(Get-ChildItem -LiteralPath $bin -Filter 'System.*.dll' | ForEach-Object { $_.FullName })
    $refs += 'mscorlib.dll', 'netstandard.dll', 'Microsoft.CodeAnalysis.dll', 'Microsoft.CodeAnalysis.CSharp.dll', 'dnlib.dll' | ForEach-Object { Join-Path $bin $_ }
    $rsp = Join-Path $tools 'mcpbuild.csc.rsp'
    $lines = @('/nologo', '/nostdlib+', '/target:library', '/optimize+', '/warn:4', '/nowarn:1701,1702', "/out:`"$driverDll`"")
    $lines += $refs | ForEach-Object { "/r:`"$_`"" }
    $lines += "`"$driverSrc`""
    [IO.File]::WriteAllLines($rsp, $lines, (New-Object Text.UTF8Encoding $false))
    # /noconfig is ignored inside a response file, so it has to be on the command line.
    $code = Invoke-Native $csc @('/noconfig', '/nowarn:1685', "@$rsp")
    if ($code -ne 0) { throw "csc.exe failed with exit code $code" }

    $target = Join-Path $DnSpyDir $hostRel
    New-PatchedAppHost -Source $hostExe -Dest $driverExe -OldRel $hostRel -NewRel (Get-RelativePath $tools $target) -Subsystem 3
    [IO.File]::WriteAllText($stamp, $DnSpyDir)
}

# ---- 2. the dnSpy extension ---------------------------------------------------------------

Write-Step 'Compiling dnSpy.MCP.x.dll'
$extension = Join-Path $dist 'dnSpy.MCP.x.dll'
Invoke-McpBuild @(
    "-out:$extension",
    '-target:library',
    "-rdir:$bin",
    '-rexclude:*.x.dll',
    # dnSpy's assembly editor and project exporter have no public interface (see DnSpyInternals.cs).
    "-r:$(Join-Path $bin 'dnSpy.AsmEditor.x.dll')",
    '-internals:dnSpy.AsmEditor.x;dnSpy.Contracts.DnSpy;dnSpy.Decompiler',
    "-src:$(Join-Path $root 'src\Shared')",
    "-src:$(Join-Path $root 'src\dnSpy.MCP')"
)

# ---- 3. the tool manifest embedded in the bridge ------------------------------------------

Write-Step 'Exporting the tool manifest'
$manifest = Join-Path $obj 'tools.json'
Invoke-McpBuild @("-invoke:$extension;DnSpyMcp.BuildSupport;ExportManifest", $manifest)

# ---- 4. the stdio bridge (.NET Framework 4.x, present on every supported Windows) ----------

Write-Step 'Compiling dnspy-mcp.exe'
$bridge = Join-Path $dist 'dnspy-mcp.exe'
Invoke-McpBuild @(
    "-out:$bridge",
    '-target:exe',
    '-platform:anycpu',
    "-r:$(Join-Path $fwDir 'mscorlib.dll')",
    "-r:$(Join-Path $fwDir 'System.dll')",
    "-r:$(Join-Path $fwDir 'System.Core.dll')",
    "-src:$(Join-Path $root 'src\Shared')",
    "-src:$(Join-Path $root 'src\dnSpy.MCP.Bridge')",
    "-res:$manifest,tools.json"
)

Write-Host ''
Write-Host "Build succeeded: $dist" -ForegroundColor Green
Get-ChildItem -LiteralPath $dist | ForEach-Object { Write-Host ('    {0,-22} {1,9:N0} bytes' -f $_.Name, $_.Length) }

if ($Install) {
    & (Join-Path $root 'install.ps1') -DnSpyDir $DnSpyDir
}
else {
    Write-Host ''
    Write-Host 'Next:  .\install.ps1            (copies it into dnSpy and shows how to connect Claude Code / Codex)'
}
