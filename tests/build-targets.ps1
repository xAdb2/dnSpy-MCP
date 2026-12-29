<#
.SYNOPSIS
    Builds the small .NET Framework programs the end-to-end tests analyse, patch and debug.
    Uses the C# compiler that ships with Windows; no SDK needed.
#>
[CmdletBinding()]
param([string]$OutDir)

Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'
# Not as the parameter's default value: Windows PowerShell does not know $PSScriptRoot there yet when run with -File.
if (-not $OutDir) { $OutDir = Join-Path $PSScriptRoot 'out' }

$csc = @("$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe", "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe") |
    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $csc) { throw 'csc.exe (.NET Framework) not found.' }

$src = Join-Path $PSScriptRoot 'targets'
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# Two resources: a plain text file and a .resources container (strings + bytes).
$text = Join-Path $OutDir 'notes.txt'
[IO.File]::WriteAllText($text, "line one`nthe flag is not here`nline three`n", (New-Object Text.UTF8Encoding $false))
$resources = Join-Path $OutDir 'CrackMe.Strings.resources'
$writer = New-Object System.Resources.ResourceWriter $resources
$writer.AddResource('Greeting', 'hello from resources')
$writer.AddResource('Answer', 42)
$writer.AddResource('Blob', [byte[]](0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00))
$writer.Close()

# Like the resource files of WPF programs, whose entries are named by paths; one of these leads out of the folder.
function New-WpfResource([string]$Assembly, [string[]]$Entries) {
    $file = Join-Path $OutDir "$Assembly.g.resources"
    $writer = New-Object System.Resources.ResourceWriter $file
    foreach ($entry in $Entries) { $writer.AddResource($entry, [Text.Encoding]::UTF8.GetBytes("content of $entry")) }
    $writer.Close()
    "/resource:$file,$Assembly.g.resources"
}

function Invoke-Csc([string[]]$Arguments) {
    $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { & $csc @Arguments 2>&1 | ForEach-Object { Write-Host "$_" } } finally { $ErrorActionPreference = $previous }
    if ($LASTEXITCODE -ne 0) { throw "csc failed ($LASTEXITCODE)" }
}

# The library is strong-name signed, with a key that is made up here (24 = RSA provider with SHA-2, 2 = a key for signatures).
$parameters = New-Object Security.Cryptography.CspParameters 24
$parameters.KeyNumber = 2
$parameters.Flags = 'CreateEphemeralKey'
$key = Join-Path $OutDir 'key.snk'
[IO.File]::WriteAllBytes($key, (New-Object Security.Cryptography.RSACryptoServiceProvider 1024, $parameters).ExportCspBlob($true))

$lib = Join-Path $OutDir 'CrackMe.Lib.dll'
$exe = Join-Path $OutDir 'CrackMe.exe'
Invoke-Csc @('/nologo', '/target:library', '/optimize+', '/debug-', "/keyfile:$key", "/out:$lib",
    (New-WpfResource 'CrackMe.Lib' @('images/logo.txt', '../../escaped.txt')), (Join-Path $src 'CrackMe.Lib.cs'))
Invoke-Csc @('/nologo', '/target:exe', '/platform:anycpu', '/optimize-', '/debug-', "/out:$exe", "/reference:$lib",
    "/resource:$text,CrackMe.notes.txt", "/resource:$resources,CrackMe.Strings.resources", (Join-Path $src 'CrackMe.cs'))

# One of each kind of member, for the tools that edit in C#.
Invoke-Csc @('/nologo', '/target:exe', '/platform:anycpu', '/optimize+', '/debug-', '/unsafe+', "/out:$(Join-Path $OutDir 'Gallery.exe')",
    (New-WpfResource 'Gallery' @('images/logo.txt')), (Join-Path $src 'Gallery.cs'))

# A program for the debugger tools, also as a 32-bit one (which a 64-bit dnSpy cannot debug as it is).
foreach ($target in @(@('Playground.exe', 'anycpu'), @('Playground32.exe', 'x86'))) {
    Invoke-Csc @('/nologo', '/target:exe', "/platform:$($target[1])", '/optimize-', '/debug-', '/define:TRACE', '/codepage:65001',
        "/out:$(Join-Path $OutDir $target[0])", (Join-Path $src 'Playground.cs'))
}

Write-Host "Built the test programs in $OutDir"
