"""Builds the .NET 5 version of the Playground test program.

No .NET SDK or runtime has to be installed: the program gets a copy of the runtime that dnSpy ships, is compiled by the
compiler driver of build.ps1, and is started by a copy of dnSpy's own launcher.
"""
import json
import os
import shutil
import subprocess

NAME = "PlaygroundCore"
NATIVE = {"hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "clrjit.dll", "clrcompression.dll", "mscordbi.dll", "dbgshim.dll", "ucrtbase.dll"}
MANAGED = {"mscorlib.dll", "netstandard.dll"}
PACK = "runtimepack.Microsoft.NETCore.App.Runtime.win-x64"


def runtime_files(folder):
    """The base class library and the native runtime, without WPF, Windows Forms and dnSpy itself."""
    for name in os.listdir(folder):
        low = name.lower()
        if low in NATIVE or low.startswith("mscordaccore"):
            yield name, False
        elif low in MANAGED or low.startswith("system.") and low.endswith(".dll") and "windows" not in low and "design" not in low:
            yield name, True


def build(root, dnspy_exe, folder):
    """Creates the program in a new folder and returns its path without the extension; None if this dnSpy has no runtime of its own."""
    runtime = os.path.join(os.path.dirname(dnspy_exe), "bin")
    if not os.path.exists(os.path.join(runtime, "coreclr.dll")):
        return None
    source = os.path.join(folder, "source")
    os.makedirs(source)
    shutil.copy(os.path.join(root, "tests", "targets", "Playground.cs"), source)
    files = list(runtime_files(runtime))
    for name, _ in files:
        shutil.copyfile(os.path.join(runtime, name), os.path.join(folder, name))

    app = os.path.join(folder, NAME)
    arguments = os.path.join(source, "build.rsp")
    with open(arguments, "w", encoding="utf-8") as file:
        file.write("\n".join([f"-out:{app}.dll", "-target:exe", f"-rdir:{folder}", f"-src:{source}"]))
    tools = os.path.join(root, "obj", "tools")
    result = subprocess.run([os.path.join(tools, "mcpbuild.exe"), "@" + arguments], capture_output=True,
                            env=dict(os.environ, MCPBUILD="1", DOTNET_STARTUP_HOOKS=os.path.join(tools, "mcpbuild.dll")))
    if result.returncode != 0:
        raise RuntimeError("the .NET test program does not compile: " + (result.stdout + result.stderr).decode("utf-8", "replace"))

    with open(app + ".runtimeconfig.json", "w") as file:
        json.dump({"runtimeOptions": {"tfm": "net5.0", "includedFrameworks": [{"name": "Microsoft.NETCore.App", "version": "5.0.0"}]}}, file)
    with open(app + ".deps.json", "w") as file:
        json.dump({
            "runtimeTarget": {"name": ".NETCoreApp,Version=v5.0/win-x64", "signature": ""},
            "compilationOptions": {},
            "targets": {".NETCoreApp,Version=v5.0": {}, ".NETCoreApp,Version=v5.0/win-x64": {
                f"{NAME}/1.0.0": {"dependencies": {PACK: "5.0.0"}, "runtime": {f"{NAME}.dll": {}}},
                f"{PACK}/5.0.0": {"runtime": {name: {} for name, managed in files if managed}, "native": {name: {} for name, managed in files if not managed}}}},
            "libraries": {f"{NAME}/1.0.0": {"type": "project", "serviceable": False, "sha512": ""}, f"{PACK}/5.0.0": {"type": "runtimepack", "serviceable": False, "sha512": ""}},
        }, file)

    # A launcher holds the name of its dll in a field of 1024 bytes.
    with open(dnspy_exe, "rb") as file:
        launcher = bytearray(file.read())
    position = launcher.index(b"bin\\dnSpy.dll")
    launcher[position:position + 1024] = f"{NAME}.dll".encode().ljust(1024, b"\0")
    header = int.from_bytes(launcher[0x3C:0x40], "little")
    launcher[header + 0x5C:header + 0x5E] = b"\x03\x00"  # a console program
    with open(app + ".exe", "wb") as file:
        file.write(launcher)
    return app
