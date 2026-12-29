# dnSpy MCP

Let **Claude Code** and **OpenAI Codex** drive [dnSpy](https://github.com/dnSpy/dnSpy): decompile, search, edit and debug .NET programs. 53 tools, no SDK needed.

[繁體中文完整說明](README.zh-TW.md)

## Install

Requires Windows x64 and Git. In PowerShell:

```powershell
git clone https://github.com/xAdb2/dnSpy-MCP.git
cd dnSpy-MCP

# Get dnSpy v6.1.8
curl.exe -LO https://github.com/dnSpy/dnSpy/releases/download/v6.1.8/dnSpy-net-win64.zip
Expand-Archive dnSpy-net-win64.zip dnSpy-net-win64

# Install and connect (keep only the clients you use)
powershell -ExecutionPolicy Bypass -File .\install.ps1 -RegisterClaude -RegisterCodex
```

Already have dnSpy? Skip the download and add `-DnSpyDir 'D:\path\to\dnSpy-net-win64'`.

## Use

Start a **new** Claude Code or Codex session and ask. dnSpy opens by itself.

- "Analyze C:\samples\App.exe. Where is the license check?"
- "Rename the obfuscated classes by purpose."
- "Make `Check` log why it fails, then save as App.patched.exe."
- "Run it and log every call to `Decrypt`."

Edits stay in memory until saved to a new file, and can be undone in dnSpy.

> **Warning:** debugging runs the target program. Use an isolated VM for untrusted files.

## Troubleshoot

```powershell
.\dnSpy-net-win64\bin\Extensions\dnSpy.MCP\dnspy-mcp.exe --status
```

## Build (optional)

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

## Uninstall

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1 -Uninstall -RegisterClaude -RegisterCodex
```
