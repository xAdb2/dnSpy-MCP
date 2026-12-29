"""End-to-end tests for the dnSpy MCP server.

Every suite starts a dnSpy of its own, with the extension from dist\\dnSpy.MCP, its own settings file and its own
discovery folder. A dnSpy that is already open, and its settings, are not touched.

    python tests\\e2e.py                  all suites, two at a time
    python tests\\e2e.py static edit      only these

  static   opening, browsing, decompiling, searching, cross references         (HTTP)
  edit     renaming, patching, saving; runs the patched copies                 (HTTP)
  debug    the debugger; runs the test programs under it                       (stdio, through dnspy-mcp.exe)
  bridge   dnspy-mcp.exe: auto-start, minimal environment, cancelling, reconnecting; the HTTP server's access checks
  install  install.ps1, on a stand-in for the dnSpy folder and with separate client settings

The programs that are started are the ones in tests\\targets. Nothing outside a temporary folder is written, except the
test programs themselves (tests\\out), which are built on the first run.
"""
import argparse
import concurrent.futures
import glob
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import tomllib
import traceback

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
sys.path.insert(0, HERE)
import coretarget  # noqa: E402
from mcpclient import HttpClient, StdioClient, ToolError  # noqa: E402

OUT = os.path.join(HERE, "out")
DIST = os.path.join(ROOT, "dist", "dnSpy.MCP")
BRIDGE = os.path.join(DIST, "dnspy-mcp.exe")
MANIFEST = os.path.join(ROOT, "obj", "tools.json")
CRACKME, CRACKLIB = os.path.join(OUT, "CrackMe.exe"), os.path.join(OUT, "CrackMe.Lib.dll")
PLAYGROUND, PLAYGROUND32 = os.path.join(OUT, "Playground.exe"), os.path.join(OUT, "Playground32.exe")
GALLERY = os.path.join(OUT, "Gallery.exe")
CREATE_NO_WINDOW = 0x08000000

dnspy_exe = None  # set by main()


# ---- infrastructure ---------------------------------------------------------------------------------------------------

class Suite:
    """Collects the results of one suite; they are printed together because suites run at the same time."""

    def __init__(self, name):
        self.name, self.lines, self.passed, self.failed = name, [], 0, 0

    def check(self, name, condition, detail=""):
        if condition:
            self.passed += 1
            self.lines.append(f"  ok    {name}")
        else:
            self.failed += 1
            self.lines.append(f"  FAIL  {name}\n        " + str(detail)[:1500].replace("\n", "\n        "))

    def expect(self, name, text, *wanted, without=()):
        """Checks that a text contains everything wanted and nothing unwanted."""
        missing = [w for w in wanted if w not in text]
        unwanted = [w for w in without if w in text]
        self.check(name, not missing and not unwanted, f"missing: {missing}, unwanted: {unwanted}, in:\n{text}")

    def error(self, client, name, tool, wanted, **arguments):
        """Checks that a call fails with an explanation."""
        text, is_error = client.call_raw(tool, **arguments)
        self.check(name, is_error and wanted in text, f"error={is_error}, expected '{wanted}' in:\n{text}")

    def section(self, title):
        self.lines.append(f" {title}")


def wait_until(condition, seconds, interval=0.1):
    deadline = time.time() + seconds
    while time.time() < deadline:
        value = condition()
        if value:
            return value
        time.sleep(interval)
    return condition()


def kill(pid):
    subprocess.run(["taskkill", "/F", "/PID", str(pid)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, creationflags=CREATE_NO_WINDOW)


def sha256(path):
    with open(path, "rb") as file:
        return hashlib.sha256(file.read()).hexdigest()


def run_program(path, *arguments):
    result = subprocess.run([path, *arguments], capture_output=True, timeout=30, creationflags=CREATE_NO_WINDOW)
    return result.returncode, result.stdout.decode("utf-8", "replace")


class Sandbox:
    """A folder with its own discovery directory and dnSpy settings, and the dnSpy processes that belong to it."""

    def __init__(self, folder):
        self.folder = folder
        self.home = os.path.join(folder, "home")
        self.settings = os.path.join(folder, "dnSpy.xml")
        self.environment = dict(os.environ, DNSPY_MCP_HOME=self.home)
        self.environment.pop("DNSPY_EXE", None)

    def instances(self):
        result = []
        for file in glob.glob(os.path.join(self.home, "instances", "*.json")):
            try:
                with open(file, encoding="utf-8") as stream:
                    result.append(json.load(stream))
            except (OSError, ValueError):
                pass  # being written or removed
        return result

    def start_dnspy(self):
        """Starts dnSpy directly and connects over HTTP."""
        startup = subprocess.STARTUPINFO()
        startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        startup.wShowWindow = 7  # minimized, without taking the focus
        process = subprocess.Popen([dnspy_exe, "--extension-directory", DIST, "--settings-file", self.settings, "--multiple", "--dont-load-files"],
                                   env=self.environment, startupinfo=startup)
        if not wait_until(self.instances, 90, 0.25):
            kill(process.pid)
            raise RuntimeError("dnSpy did not start its MCP server within 90 s")
        return self.http_client()

    def http_client(self):
        instance = self.instances()[0]
        return HttpClient(instance["url"], instance["token"])

    def bridge_command(self, *arguments):
        return [BRIDGE, "--dnspy", dnspy_exe, "--dnspy-args", f'--settings-file "{self.settings}" --dont-load-files', *arguments]

    def stdio_client(self, *arguments, env=None):
        """Starts the bridge, which starts dnSpy when the first tool is called."""
        self.working_directory = os.path.join(self.folder, "cwd")
        os.makedirs(self.working_directory, exist_ok=True)
        return StdioClient(self.bridge_command(*arguments), self.environment if env is None else env, self.working_directory)

    def stop(self):
        for instance in self.instances():
            kill(instance["pid"])


# ---- static analysis --------------------------------------------------------------------------------------------------

def static_suite(t, box):
    c = box.start_dnspy()

    t.section("protocol")
    info = c.initialize()
    t.check("initialize", info["serverInfo"]["name"] == "dnspy-mcp" and info["protocolVersion"] == "2025-06-18", info)
    t.check("instructions fit into 2 KB", 500 < len(info["instructions"].encode()) <= 2048, len(info["instructions"].encode()))
    tools = c.list_tools()
    t.check("tools have names that every client accepts", all(re.fullmatch(r"[a-z_]{3,40}", x["name"]) for x in tools), [x["name"] for x in tools])
    t.check("tools and parameters are described", all(
        40 < len(x["description"].encode()) <= 2048 and x["inputSchema"]["type"] == "object" and
        all(p.get("description") for p in x["inputSchema"].get("properties", {}).values()) for x in tools))
    t.check("read-only tools are marked", {x["name"] for x in tools if x["annotations"].get("readOnlyHint")} >= {"get_status", "decompile_method", "debug_locals"}
            and not next(x for x in tools if x["name"] == "save_assembly")["annotations"].get("readOnlyHint"))
    t.expect("instructions only name tools that exist", "", without=[
        w for w in re.findall(r"\b[a-z]+_[a-z_]+\b", info["instructions"]) if w not in {x["name"] for x in tools} | {"include_references", "start_line"}])
    try:
        c.request("tools/call", {"name": "no_such_tool", "arguments": {}})
        t.check("unknown tool is an error", False, "no error")
    except RuntimeError as error:
        t.check("unknown tool is an error", "no_such_tool" in str(error), error)
    t.error(c, "unknown argument names the valid ones", "decompile_method", "Valid arguments: method (required)", methd="x")
    t.error(c, "missing argument", "decompile_method", "method")

    t.section("opening")
    t.expect("nothing is open at first", c.call("get_status"), "use open_assembly", "not debugging")
    t.error(c, "no assembly open", "list_types", "open_assembly")
    t.expect("a full path opens the file", c.call("decompile_method", method="CrackMe.LicenseChecker::Check", assembly=CRACKME), "public override bool Check(string key)", "this.attempts++;")
    t.expect("... and its own libraries", c.call("list_assemblies"), "CrackMe.exe  CrackMe 1.0.0.0", "CrackMe.Lib.dll  CrackMe.Lib 1.2.3.4", "[dependency]", without=["mscorlib.dll"])
    t.expect("open_assembly", c.call("open_assembly", paths=[CRACKME, r"C:\does\not\exist.dll"]), "✓ CrackMe.exe", "entry point: 0x06000012", "CrackMe.Lib.dll", "exist.dll: file not found")
    t.expect("list_assemblies include_references", c.call("list_assemblies", include_references=True), "mscorlib.dll")
    t.expect("get_status", c.call("get_status"), "CrackMe.exe", "edit tools: on")

    t.section("metadata")
    t.expect("get_assembly_info", c.call("get_assembly_info", assembly="CrackMe"), "CrackMe.Program::Main(string[] args) : int", "CrackMe.Lib 1.2.3.4", "user32.dll (1)", '[AssemblyTitle("CrackMe")]')
    t.expect("list_namespaces", c.call("list_namespaces"), "CrackMe  (4 types)")
    t.expect("list_types", c.call("list_types", assembly="CrackMe", include_nested=True), "0x02000002  public sealed class CrackMe.LicenseChecker : CrackMe.Lib.CheckerBase", "CrackMe.a+g")
    t.expect("list_types filter and paging", c.call("list_types", assembly="CrackMe.Lib", limit=2), "offset=2")
    t.expect("get_type", c.call("get_type", type="LicenseChecker"), "private readonly secret : string", "0x06000004  public override Check(string key) : bool", "public Attempts : int")
    t.expect("get_type filter", c.call("get_type", type="CrackMe.LicenseChecker", filter="info"), "GetInfo", without=["Check(string"])
    t.expect("get_type generic", c.call("get_type", type="CrackMe.Lib.Registry"), "Registry", "Find(string name) : T")
    t.expect("list_resources", c.call("list_resources", assembly="CrackMe"), "CrackMe.notes.txt", ".resources container with 3 entries")
    t.expect("get_resource text", c.call("get_resource", name="CrackMe.notes.txt"), "the flag is not here")
    t.expect("get_resource entries", c.call("get_resource", name="CrackMe.Strings.resources"), 'Greeting  →  String = "hello from resources"', "Answer  →  Int32 = 42")
    t.expect("get_resource entry bytes", c.call("get_resource", name="CrackMe.Strings.resources", entry="Blob"), "4D 5A 90 00")

    t.section("decompiling")
    code = c.call("decompile_method", method="0x06000004", assembly="CrackMe", il_offsets=True)
    t.expect("by token, with IL offsets", code, "this.attempts++;", "line 5: IL_0000-IL_000F")
    t.expect("Visual Basic", c.call("decompile_method", method="CrackMe.LicenseChecker::Check", language="vb"), "Public Overrides Function Check(key As String) As Boolean")
    t.expect("IL", c.call("decompile_method", method="CrackMe.LicenseChecker::Check", language="il"), "IL_0000:", "ldfld")
    t.expect("get_method_il", c.call("get_method_il", method="CrackMe.a::d"), "// locals: [0] int", "IL_0010: brfalse.s  IL_0021")
    t.expect("decompile_type", c.call("decompile_type", type="CrackMe.Lib.LicenseInfo"), "public struct LicenseInfo", "public string Owner;")
    page = c.call("decompile_type", type="CrackMe.Program", max_lines=10)
    t.expect("decompile_type pages", page, "start_line=11")
    t.expect("... next page", c.call("decompile_type", type="CrackMe.Program", start_line=11, max_lines=10), "start_line=21")
    t.expect("lambdas and async are readable", c.call("decompile_type", type="CrackMe.Program"), "await Task.Delay(1);", 'Program.Log("granted")')
    t.expect("framework by assembly name", c.call("decompile_method", method="System.String::IsNullOrEmpty", assembly="mscorlib"), "value == null || value.Length == 0")
    t.expect("overloads are listed", c.call_raw("decompile_method", method="System.String::Join", assembly="mscorlib")[0], "is ambiguous", "0x06")
    t.expect("overload by parameters", c.call("decompile_method", method="System.String::Join(string,string[])", assembly="mscorlib"), "Join(string separator, params string[] value)")

    t.section("searching")
    t.expect("search_names wildcard", c.call("search_names", query="check*"), "CrackMe.LicenseChecker::Check", "CrackMe.Lib.Crypto::Checksum", "event")
    t.expect("search_names kind", c.call("search_names", query="check", kind="type"), "CrackMe.LicenseChecker", without=["::Check("])
    t.expect("search_names regex", c.call("search_names", query="^get_.*s$", regex=True), "get_Attempts", without=["get_Name"])
    t.expect("search_strings", c.call("search_strings", query="access"), '"ACCESS GRANTED"', "CrackMe.Program::Main IL_0171")
    t.expect("search_strings case-sensitive", c.call("search_strings", query="access", case_sensitive=True), "0 distinct")
    t.expect("search_code", c.call("search_code", query="OnChecked"), "2 matching line(s)", "base.OnChecked();", "CrackMe.Lib.CheckerBase  [CrackMe.Lib.dll]")
    first = c.call("search_code", query="return", max_results=3)
    t.expect("search_code can be continued", first, "Continue with skip_types=1")
    t.expect("... from there", c.call("search_code", query="return", max_results=3, skip_types=1), "types 2-", without=["CrackMe.LicenseChecker  "])

    t.section("relations")
    t.expect("find_references method", c.call("find_references", target="CrackMe.Lib.Crypto::Xor"), "1 reference(s)", "CrackMe.LicenseChecker::.ctor()    IL_0010 call")
    t.expect("find_references field", c.call("find_references", target="CrackMe.LicenseChecker::attempts"), "1 write", "IL_000A write")
    t.expect("find_references type", c.call("find_references", target="CrackMe.Lib.LicenseInfo"), "GetInfo")
    t.expect("get_method_calls", c.call("get_method_calls", method="CrackMe.LicenseChecker::Check"), "CrackMe.Program::Log(string message)", "secret : string    read", '"check #"')
    t.expect("get_type_hierarchy", c.call("get_type_hierarchy", type="CrackMe.Lib.CheckerBase"), "CrackMe.Lib.IChecker", "CrackMe.LicenseChecker  [CrackMe.exe]", "CrackMe.a")
    t.expect("find_implementations", c.call("find_implementations", method="CrackMe.Lib.IChecker::Check"), "abstract, no body", "CrackMe.a::Check(string key) : bool    // override")

    t.section("window")
    t.expect("navigate_to", c.call("navigate_to", target="CrackMe.LicenseChecker::Check"), "dnSpy now shows 0x06000004")
    t.expect("get_selection", c.call("get_selection"), "Under caret: 0x06000004", "public override bool Check(string key)")

    t.section("exporting")
    folder = os.path.join(box.folder, "source", "code")
    exported = lambda *path: open(os.path.join(folder, *path), encoding="utf-8-sig").read()
    text = c.call("export_project", assembly="CrackMe", output_directory=folder)
    t.expect("export_project", text, "Exported CrackMe.exe", "5 .cs files", "CrackMe.csproj", without=["problem"])
    t.expect("a source file per type", exported("CrackMe", "LicenseChecker.cs"), "public override bool Check(string key)", "// Token: 0x06000004")
    t.expect("the project lists the files", exported("CrackMe", "CrackMe.csproj"), '<Compile Include="LicenseChecker.cs" />', "<StartupObject>CrackMe.Program</StartupObject>")
    t.expect("string tables as text", exported("CrackMe", "Strings.resources.txt"), 'Greeting: String = "hello from resources"', "Answer: Int32 = 42", "Blob: ByteArray, 8 B")
    t.check("asking again returns the same result", c.call("export_project", assembly="CrackMe", output_directory=folder) == text)
    t.error(c, "files that exist are not replaced", "export_project", "exists already", assembly="CrackMe", output_directory=folder, language="vb")
    t.expect("Visual Basic", c.call("export_project", assembly="CrackMe", output_directory=folder + "-vb", language="vb"), "5 .vb files", "CrackMe.vbproj")
    t.error(c, "other languages", "export_project", "csharp or vb", assembly="CrackMe", output_directory=folder, language="il")
    c.call("open_assembly", paths=[GALLERY])
    t.expect("files of WPF programs", c.call("export_project", assembly="Gallery", output_directory=folder), "Exported Gallery.exe", without=["problem"])
    t.check("... with their paths", exported("Gallery", "images", "logo.txt") == "content of images/logo.txt")
    t.expect("a resource name that leads out of the folder", c.call("export_project", assembly="CrackMe.Lib", output_directory=folder), "Exported CrackMe.Lib.dll", "1 problem", "../../escaped.txt")
    t.check("... writes nothing there", not glob.glob(os.path.join(box.folder, "**", "escaped*"), recursive=True) and os.path.exists(os.path.join(folder, "CrackMe.Lib", "Crypto.cs")))

    t.section("mistakes")
    t.error(c, "misspelled member", "decompile_method", "0x06000004  method    CrackMe.LicenseChecker::Check", method="CrackMe.LicenseChecker::Chek")
    t.error(c, "misspelled type", "get_type", "0x02000002  CrackMe.LicenseChecker", type="CrackMe.LicenceChecker")
    t.error(c, "wrong namespace", "find_references", "CrackMe.Lib.Crypto", target="CrackMe.Crypt::Xor")
    t.error(c, "unknown assembly", "list_types", "CrackMe.Lib.dll", assembly="Nope")
    t.error(c, "bad token", "decompile_method", "0x06009999", method="0x06009999", assembly="CrackMe")
    t.error(c, "bad regex", "search_names", "regular expression", query="(", regex=True)
    t.expect("close_assembly", c.call("close_assembly", assembly="CrackMe.exe"), "Closed CrackMe.exe")


# ---- editing ----------------------------------------------------------------------------------------------------------

def edit_suite(t, box):
    work = os.path.join(box.folder, "files")
    os.makedirs(work)
    exe, lib = shutil.copy(CRACKME, work), shutil.copy(CRACKLIB, work)
    before = sha256(exe), sha256(lib)
    c = box.start_dnspy()
    c.call("open_assembly", paths=[exe])
    t.expect("nothing edited yet", c.call("list_edits"), "No ")
    t.error(c, "nothing to undo yet", "undo_edit", "nothing to undo")
    original = {name: c.call("get_method_il", method=name) for name in ("CrackMe.LicenseChecker::Check", "CrackMe.LicenseChecker::GetInfo", "CrackMe.a::d")}
    original_type = c.call("decompile_type", type="CrackMe.a")

    t.section("renaming")
    text = c.call("rename_members", assembly="CrackMe", renames=[
        {"target": "CrackMe.a", "new_name": "JunkChecker"},
        {"target": "CrackMe.a::d", "new_name": "Measure"},
        {"target": "CrackMe.a::b", "new_name": "total"},
        {"target": "CrackMe.LicenseChecker::Tries", "new_name": "x"},
    ])
    t.expect("rename_members reports each one", text, "JunkChecker", "Measure", "total", "Tries")
    t.expect("references follow", c.call("decompile_type", type="CrackMe.JunkChecker"), "this.total += f;", "return this.Measure(key, 3) > 0;")
    t.error(c, "invalid name", "rename_members", "", renames=[{"target": "CrackMe.LicenseChecker", "new_name": ""}])
    c.call("export_project", assembly="CrackMe", output_directory=box.folder)
    with open(os.path.join(box.folder, "CrackMe", "JunkChecker.cs"), encoding="utf-8-sig") as file:
        t.expect("exported source has the new names", file.read(), "internal class JunkChecker", "this.total += f;")

    t.section("patching")
    t.expect("set_method_return", c.call("set_method_return", method="CrackMe.LicenseChecker::Check", value="true"), "Check")
    t.expect("... decompiles", c.call("decompile_method", method="CrackMe.LicenseChecker::Check"), "return true;", "patched in memory")
    il = c.call("get_method_il", method="CrackMe.JunkChecker::Measure")
    t.expect("original IL", il, "IL_0021: ldc.i4.m1")
    t.expect("patch_il one instruction", c.call("patch_il", method="CrackMe.JunkChecker::Measure", start_offset="IL_0021", end_offset="IL_0022", instructions="ldc.i4 1234"), "Measure")
    t.expect("... decompiles", c.call("decompile_method", method="CrackMe.JunkChecker::Measure"), "1234")
    t.expect("patch_il whole body with labels", c.call("patch_il", method="CrackMe.LicenseChecker::GetInfo", instructions="""
        .locals init ([0] CrackMe.Lib.LicenseInfo info)
        ldloca.s info
        ldstr "patched"
        stfld CrackMe.Lib.LicenseInfo::Owner
        ldarg.1
        brfalse.s done
        ldloca.s info
        ldc.i4.2
        stfld CrackMe.Lib.LicenseInfo::Kind
        done: ldloc.0
        ret
        """), "GetInfo")
    t.expect("... decompiles", c.call("decompile_method", method="CrackMe.LicenseChecker::GetInfo"), '"patched"', "LicenseKind.Full")
    t.error(c, "unknown instruction", "patch_il", "ldfoo", method="CrackMe.LicenseChecker::get_Name", instructions="ldfoo\nret")
    t.error(c, "unknown member", "patch_il", "Nope", method="CrackMe.LicenseChecker::get_Name", instructions="call CrackMe.Program::Nope\nret")
    t.error(c, "unbalanced stack", "patch_il", "", method="CrackMe.LicenseChecker::get_Name", instructions="pop\nret")
    t.expect("rejected patches change nothing", c.call("decompile_method", method="CrackMe.LicenseChecker::get_Name"), 'return "license";', without=["patched in memory"])
    t.expect("list_edits", c.call("list_edits"), "JunkChecker", "LicenseChecker::Check", "GetInfo")

    t.section("saving")
    t.error(c, "the loaded file is not overwritten", "save_assembly", "", output_path=exe, assembly="CrackMe", overwrite=True)
    patched = os.path.join(work, "CrackMe.patched.exe")
    t.expect("save_assembly", c.call("save_assembly", output_path=patched, assembly="CrackMe"), "CrackMe.patched.exe")
    t.error(c, "an existing file needs overwrite", "save_assembly", "overwrite", output_path=patched, assembly="CrackMe")
    t.check("the original files are unchanged", (sha256(exe), sha256(lib)) == before)
    code, output = run_program(exe, "WRONG")
    t.check("the original refuses a wrong key", code == 1 and "ACCESS DENIED" in output, (code, output))
    code, output = run_program(patched, "WRONG")
    t.check("the patched copy accepts it", code == 0 and "ACCESS GRANTED" in output and "kind=Full" in output, (code, output))
    t.expect("the saved file contains the names", c.call("get_type", type="CrackMe.JunkChecker", assembly=patched), "Measure(string e, int f) : int")
    t.expect("nothing left to save", c.call("list_edits", assembly=exe), "saved")

    t.section("undoing")
    t.expect("undo_edit takes back the patches", c.call("undo_edit", count=3), "GetInfo", "Measure", "Check")
    for name in ("CrackMe.LicenseChecker::Check", "CrackMe.LicenseChecker::GetInfo"):
        t.check("... completely: " + name, c.call("get_method_il", method=name, assembly=exe) == original[name])
    t.expect("the saved file is out of date now", c.call("list_edits", assembly=exe), "undone: set_method_return")
    t.expect("... and the renames", c.call("undo_edit"), "rename")
    t.check("... completely", c.call("decompile_type", type="CrackMe.a", assembly=exe) == original_type)
    t.check("... with the first patch", c.call("get_method_il", method="CrackMe.a::d", assembly=exe) == original["CrackMe.a::d"])
    t.error(c, "nothing is left to undo", "undo_edit", "nothing to undo")
    c.call("set_method_return", method="CrackMe.LicenseChecker::Check", value="false", assembly=exe)
    c.call("close_assembly", assembly=exe)
    t.error(c, "closed files are not in the history", "undo_edit", "nothing to undo")

    t.section("C#")
    gallery = shutil.copy(GALLERY, work)
    original_output = run_program(gallery)[1].splitlines()
    c.call("open_assembly", paths=[gallery])
    names = c.call("get_type", type="Gallery.Box")
    a = {"assembly": gallery}
    text = c.call("edit_method", method="Gallery.Box::Area", **a, code="""public override double Area()
{
    return Helper(width) * height;
}
static double Helper(double x) { return x + 1; }""")
    t.expect("edit_method takes a declaration and a helper", text, "~ Gallery.Box::Area() : double", "no longer uses: ", "Gallery.Shape::scale", "+ method Gallery.Box::Helper", without=["Visit"])
    t.expect("... or statements", c.call("edit_method", method="Gallery.Program::Classify", **a, code='return "<" + value + ">";'), "~ Gallery.Program::Classify")
    t.expect("... an accessor the way decompile_method shows it", c.call("edit_method", method="Gallery.Shape::get_Disposed", **a, code="public int get_Disposed()\n{\n    return 100 + disposed;\n}"), "~ Gallery.Shape::get_Disposed")
    t.expect("... one of an automatic property", c.call("edit_method", method="Gallery.Shape::get_Name", **a, code='=> "auto";'), "~ Gallery.Shape::get_Name")
    c.call("edit_method", method="Gallery.Shape::.ctor", **a, code='protected Shape(string name)\n{\n    created.Add("new " + name);\n}')
    t.expect("... a constructor, without losing field initializers", c.call("decompile_method", method="Gallery.Shape::.ctor", **a), "scale = 1.5;", '"new "')
    c.call("edit_method", method="Gallery.Box::Resize", **a, code="public void Resize(int by = 3, string why = null) { OnResized(); }")
    t.expect("... without losing attributes", c.call("decompile_method", method="Gallery.Box::Resize", **a), '[Note("resize")]')
    t.error(c, "errors refer to the lines of the caller", "edit_method", "line 4: CS0103: The name 'oops' does not exist", method="Gallery.Program::Classify", **a, code="using System.Text;\n\nvar sb = new StringBuilder();\nsb.Append(oops);\nreturn sb.ToString();")
    t.error(c, "other signatures are refused", "edit_method", "signature", method="Gallery.Program::Classify", **a, code="static string Classify(object value, int more) { return null; }")
    t.error(c, "initializers that would never run are refused", "edit_method", "static constructor", method="Gallery.Box::Area", **a, code="public override double Area() { return factor; }\nstatic double factor = 5;")
    t.expect("add_code adds members", c.call("add_code", type="Gallery.Box", **a, code="static double factor = 5;\ninternal static double Factor { get { return factor; } }"), "+ property Gallery.Box::Factor", "+ method Gallery.Box::.cctor")
    t.error(c, "... but nothing that exists", "add_code", "exists already", type="Gallery.Box", **a, code="public override double Area() { return 1; }")
    c.call("rename_members", renames=[{"target": "Gallery.Extensions::Repeat", "new_name": "Times"}], **a)
    t.expect("add_code adds types, which can use renamed members", c.call("add_code", **a, references=["System.Windows.Forms"], code="""using System.Windows.Forms;
namespace Gallery.Extra {
    static class Banner {
        internal static string Text(string s) { return Keys.Enter + s.Times(2) + Box.Factor; }
    }
}"""), "+ type Gallery.Extra.Banner")
    t.expect("... and are found by the code of later edits", c.call("edit_method", method="Gallery.Program::UseDynamicData", **a, code='return Extra.Banner.Text("ab");'), "Gallery.Extra.Banner::Text")
    edited = os.path.join(work, "Gallery.edited.exe")
    c.call("save_assembly", output_path=edited, **a)
    code, output = run_program(edited)
    lines = dict(line.split(" ", 1) for line in output.splitlines())
    t.check("the program runs with all changes", code == 0 and lines["shape"] == "auto 9 101 1 static+new box" and lines["square"] == "20 100"
            and lines["classify"] == "<five> <255> <nothing> <9223372036854775807> 0" and lines["query"] == "Returnabab5" and lines["text"] == "ababab True", (code, output))
    c.call("undo_edit", count=10)
    t.check("undo_edit removes all of it", c.call("get_type", type="Gallery.Box", **a) == names, c.call("get_type", type="Gallery.Box", **a))
    restored = os.path.join(work, "Gallery.restored.exe")
    c.call("save_assembly", output_path=restored, **a)
    t.check("... and the program is the original again", run_program(restored)[1].splitlines() == original_output, run_program(restored))

    t.section("signed assemblies")
    c.call("edit_method", method="CrackMe.Lib.Crypto::Checksum", assembly=lib, code="return table.Length + (text == null ? 0 : 1);")
    signed = os.path.join(work, "signed")
    os.makedirs(signed)
    t.expect("saving one mentions the signature", c.call("save_assembly", assembly=lib, output_path=os.path.join(signed, "CrackMe.Lib.dll")), "signature")
    code, output = run_program(shutil.copy(CRACKME, signed), "")
    t.check("a program accepts the changed copy", code == 1 and "kind=Trial" in output, (code, output))

    t.section("resources and bitness")
    notes = os.path.join(work, "notes.txt")
    c.call("extract_resource", name="CrackMe.notes.txt", assembly=exe, output_path=notes)
    with open(notes, encoding="utf-8") as file:
        t.check("extract_resource", file.read() == "line one\nthe flag is not here\nline three\n")
    playground64 = os.path.join(work, "Playground64.exe")
    c.call("save_assembly", assembly=PLAYGROUND32, output_path=playground64, any_cpu=True)
    t.expect("any_cpu makes an AnyCPU copy", c.call("get_assembly_info", assembly=playground64), "AnyCPU", without=["x86"])
    code, output = run_program(playground64, "sum")
    t.check("... that runs", code == 55, (code, output))

    t.section("a long export")
    code = "Microsoft.CodeAnalysis.CSharp"
    folder, waiting = os.path.join(box.folder, "large"), []
    c.call("open_assembly", paths=[os.path.join(os.path.dirname(dnspy_exe), "bin", code + ".dll")])
    client = box.http_client()
    worker = threading.Thread(target=lambda: waiting.append(client.call_raw("export_project", assembly=code, output_directory=folder)))
    worker.start()
    t.check("writes files in the background", wait_until(lambda: glob.glob(os.path.join(folder, "**", "*.cs"), recursive=True), 40))
    t.error(c, "no edits meanwhile", "set_method_return", "is still being exported", assembly=code, method=code + ".SyntaxFacts::IsHexDigit", value="true")
    t.expect("other work goes on", c.call("get_status"), "not debugging")
    t.expect("cancel", c.call("export_project", assembly=code, output_directory=folder, cancel=True), "Stopped after")
    worker.join(30)
    t.check("... ends the waiting call", waiting and "was stopped" in waiting[0][0], waiting)
    t.expect("edits are possible again", c.call("set_method_return", assembly=code, method=code + ".SyntaxFacts::IsHexDigit", value="true"), "IsHexDigit")


# ---- debugging --------------------------------------------------------------------------------------------------------

def debug_suite(t, box):
    work = os.path.join(box.folder, "files")
    os.makedirs(work)
    c = box.stdio_client()
    c.initialize()
    add = "Playground.Program::Add"

    t.section("running and stepping")
    text = c.call("debug_start", assembly=PLAYGROUND, arguments="sum")
    t.expect("debug_start stops at the entry point", text, "Paused: stopped at the entry point", "Playground.Program::Main(string[] args)", "[Playground.exe]")
    t.expect("breakpoint_set", c.call("breakpoint_set", method=add, condition="value == 4"), "Breakpoint", "condition: value == 4")
    t.expect("conditional breakpoint", c.call("debug_continue"), "Paused: hit breakpoint", add)
    t.expect("debug_locals", c.call("debug_locals"), "total = 6", "value = 4")
    t.expect("debug_stack", c.call("debug_stack"), add, "Playground.Program::Sum", "Playground.Program::Main")
    t.expect("caller's locals", c.call("debug_locals", frame=1), "i = 4")
    t.expect("debug_evaluate", c.call("debug_evaluate", expression="total * value + 1"), "= 25")
    t.expect("assignment", c.call("debug_evaluate", expression="total = 1000"), "1000")
    t.expect("debug_step out", c.call("debug_step", kind="out"), "Paused: step complete", "Playground.Program::Sum")
    t.expect("debug_step over, three times", c.call("debug_step", count=3), "Step 1:", "Step 3:")
    t.expect("debug_status", c.call("debug_status"), "State: paused", "Playground.exe")
    t.expect("breakpoint_list", c.call("breakpoint_list"), "hits: 1")
    t.expect("breakpoint_toggle", c.call("breakpoint_toggle", id="*", enabled=False), "DISABLED", without=["not loaded"])
    t.expect("the changed value reaches the exit code", c.call("debug_continue"), "exit code 1049", "total 1049")
    t.expect("breakpoint_remove", c.call("breakpoint_remove", id="*"), "Removed 1")

    t.section("log points and next statement")
    c.call("breakpoint_set", method=add, log="adding {value} to {total}")
    text = c.call("debug_start", assembly=PLAYGROUND, arguments="sum", break_at_entry=False)
    t.expect("log point records every call", text, "adding 1 to 0", "adding 10 to 45", "exit code 55")
    c.call("breakpoint_remove", id="*")
    c.call("breakpoint_set", method=add, hit_count=10)
    t.expect("hit count", c.call("debug_start", assembly=PLAYGROUND, arguments="sum", break_at_entry=False), "hit breakpoint")
    t.expect("... is the tenth call", c.call("debug_locals"), "value = 10")
    offsets = re.findall(r"line \d+: (IL_[0-9A-F]{4})", c.call("decompile_method", method=add, il_offsets=True))
    text = c.call("debug_set_next", il_offset=offsets[-1])
    t.expect("debug_set_next", text, "Moved the execution point", offsets[-1])
    c.call("breakpoint_remove", id="*")
    c.call("debug_stop")
    c.call("breakpoint_set", method=add, condition="nonsense > 1")
    t.expect("a condition that does not compile is reported", c.call("debug_start", assembly=PLAYGROUND, arguments="sum", break_at_entry=False), "nonsense")
    c.call("breakpoint_remove", id="*")
    t.expect("debug_stop terminates", c.call("debug_stop"), "terminated")

    t.section("values")
    c.call("breakpoint_set", method="Playground.Program::Inspect")
    c.call("debug_start", assembly=PLAYGROUND, arguments="data", break_at_entry=False)
    t.expect("locals of many types", c.call("debug_locals"), "numbers = {Int32[100]}", "names = Count = 3", 'text = "tab\\there', "中文", "point = {(3, 4)}")
    t.expect("object members", c.call("debug_evaluate", expression="list"), "Name = \"alpha\"", "Next = ")
    t.expect("array page", c.call("debug_evaluate", expression="numbers", offset=10, limit=2), "[10] = 100", "[11] = 121", without=["[12]"])
    t.expect("bytes as a hex dump", c.call("debug_evaluate", expression="bytes"), "00 01 02 03 04 05 06 07")
    t.expect("dictionary", c.call("debug_evaluate", expression="ages"), "ann", "42")
    t.expect("method call", c.call("debug_evaluate", expression='string.Join("+", names)'), '"one+two+three"')
    t.error(c, "expression that does not compile", "debug_evaluate", "CS", expression="nothing.here")
    t.expect("debug_threads", c.call("debug_threads"), "Playground.Program::Inspect", ">")
    module = c.call("debug_modules")
    address = re.search(r"Playground\.exe  (0x[0-9A-F]+)", module)
    t.check("debug_modules", address and "framework modules not listed" in module, module)
    t.expect("debug_read_memory", c.call("debug_read_memory", address=address.group(1), size=64), "4D 5A 90 00", "MZ")
    t.error(c, "unreadable memory", "debug_read_memory", "no readable memory", address="0x10")
    dump = os.path.join(work, "dump.exe")
    t.expect("debug_dump_module", c.call("debug_dump_module", module="Playground.exe", output_path=dump), "Saved Playground.exe", "open in dnSpy")
    t.check("the dump is identical to the original file", sha256(dump) == sha256(PLAYGROUND))
    t.expect("end", c.call("breakpoint_remove", id="*") + c.call("debug_continue"), "exit code 0")

    t.section("exceptions and console")
    t.expect("debug_exceptions", c.call("debug_exceptions", type="Playground.PlaygroundException"), "Playground.PlaygroundException")
    text = c.call("debug_start", assembly=PLAYGROUND, arguments="throw", break_at_entry=False)
    t.expect("stops when it is thrown", text, "exception thrown: Playground.PlaygroundException: handled", "System.FormatException", "(×2)")
    t.expect("$exception", c.call("debug_evaluate", expression="$exception.Message"), '"handled"')
    c.call("debug_exceptions", type="*", pause=False)
    t.expect("unhandled exception", c.call("debug_continue"), "unhandled exception System.InvalidOperationException: boom", "Throw")
    t.expect("... ends the program", c.call("debug_continue"), "has ended", "boom")
    c.call("breakpoint_set", method="System.Diagnostics.DefaultTraceListener::internalWrite", assembly="System", log="{message,nq}")
    t.expect("trace output through a log point", c.call("debug_start", assembly=PLAYGROUND, arguments="throw", break_at_entry=False), "not a number: one", "caught handled")
    c.call("debug_stop")
    c.call("breakpoint_remove", id="*")
    t.expect("program waits for input", c.call("debug_start", assembly=PLAYGROUND, arguments="ask", break_at_entry=False, timeout_seconds=2), "running", "name?")
    t.expect("debug_console types", c.call("debug_console", input="王小明"), "number?")
    t.expect("... until the end", c.call("debug_console", input="21"), "hello 王小明, 42", "exit code 21")

    t.section("resuming while an expression is evaluated")
    c.call("breakpoint_set", method=add, assembly=PLAYGROUND)
    c.call("debug_start", assembly=PLAYGROUND, arguments="sum", break_at_entry=False)
    lost = []
    for milliseconds, delay in ((200, 0.1), (100, 0.0), (100, 0.05), (10, 0.0)):
        evaluation = threading.Thread(target=lambda: c.call_raw("debug_evaluate", expression=f"System.Threading.Thread.Sleep({milliseconds})"))
        evaluation.start()
        time.sleep(delay)
        text = c.call("debug_continue", timeout_seconds=5)
        evaluation.join()
        if "hit breakpoint" not in text:
            lost.append(text)
    t.check("no command gets lost", not lost, lost)
    c.call("debug_stop")
    c.call("breakpoint_remove", id="*")

    t.section("attaching")
    program = subprocess.Popen([PLAYGROUND, "loop"], stdout=subprocess.DEVNULL, creationflags=CREATE_NO_WINDOW)
    try:
        t.check("listed as attachable", wait_until(lambda: str(program.pid) in c.call("debug_attach", filter="Playground"), 10, 0.5))
        t.expect("debug_attach", c.call("debug_attach", pid=program.pid), f"Attached to process {program.pid}")
        c.call("breakpoint_set", method="Playground.Program::Work", assembly=PLAYGROUND)
        t.expect("breakpoint in the attached process", c.call("debug_continue"), "hit breakpoint", "Playground.Program::Work")
        c.call("breakpoint_remove", id="*")
        c.call("debug_continue", timeout_seconds=0.5)
        t.expect("debug_break", c.call("debug_break"), "Paused")
        t.expect("debug_stop detaches", c.call("debug_stop"), "Detached; the program keeps running")
        time.sleep(0.5)
        t.check("the process is still alive", program.poll() is None, program.poll())
        c.call("debug_attach", pid=program.pid)
        t.expect("debug_stop terminate=true", c.call("debug_stop", terminate=True), "terminated")
        t.check("the process is gone", wait_until(lambda: program.poll() is not None, 5))
    finally:
        program.kill()

    t.section("32-bit programs")
    t.error(c, "explains the way out", "debug_start", "any_cpu=true", assembly=PLAYGROUND32)
    copy = os.path.join(work, "Playground64.exe")
    c.call("save_assembly", assembly=PLAYGROUND32, output_path=copy, any_cpu=True)
    t.expect("the AnyCPU copy can be debugged", c.call("debug_start", assembly=copy, arguments="sum"), "stopped at the entry point", "Playground64.exe")
    c.call("debug_stop")
    t.expect("no session left", c.call("debug_status"), "Not debugging")
    t.check("the bridge ends with its client", c.close() == 0)


# ---- .NET (Core) ------------------------------------------------------------------------------------------------------

def core_suite(t, box):
    app = coretarget.build(ROOT, dnspy_exe, os.path.join(box.folder, "app"))
    if app is None:
        t.section("skipped: this dnSpy has no .NET runtime of its own to build the test program with")
        return
    dll, add = app + ".dll", "Playground.Program::Add"
    t.check("the test program runs", run_program(app + ".exe", "sum")[0] == 55)
    c = box.start_dnspy()

    t.section("libraries")
    c.call("open_assembly", paths=[dll])
    c.call("decompile_type", type="Playground.Program")
    t.expect("the runtime next to the program is not taken for a part of it", c.call("list_assemblies"), "PlaygroundCore.dll", "framework libraries not listed", without=["CoreLib.dll", "System.Console.dll"])
    t.expect("... so the assembly need not be named", c.call("list_types"), "Playground.Program", without=["System.Object"])
    t.expect("... and is what gets searched", c.call("search_names", query="Console"), "PlaygroundCore.dll", without=["System.ConsoleKey"])

    t.section("C#")
    json_code = 'Console.WriteLine("seen " + System.Text.Json.JsonSerializer.Serialize(Seen));'
    t.error(c, "an assembly the program does not use yet", "edit_method", "'references'", method=add, code=json_code + "\nreturn total + value;")
    c.call("add_code", type="Playground.Program", references=["System.Text.Json"],
           code="using System.Collections.Generic;\nstatic readonly List<int> Seen = new List<int>();\nstatic void Log(int v) { Seen.Add(v); if (v == 3) " + json_code + " }")
    t.expect("complete types", c.call("add_code", code="""
        using System.Threading.Tasks;
        namespace Extra { static class Helper { internal static async Task<string> GetAsync() { await Task.Delay(1); return "async " + System.Environment.Version.Major; } } }"""), "+ type Extra.Helper")
    t.expect("using directives before statements", c.call("edit_method", method=add, code="""using System.Linq;
        if (value == 1) Console.WriteLine(Extra.Helper.GetAsync().Result);
        Log(value);
        Span<int> two = stackalloc int[] { total, value };
        return two[0] + two[1] * 2 + Enumerable.Empty<int>().Count();"""), "now also uses", "System.Linq.Enumerable::Empty")
    saved = os.path.join(box.folder, "saved.dll")
    c.call("save_assembly", output_path=saved)
    original = shutil.copy(dll, os.path.join(box.folder, "original.dll"))
    shutil.copy(saved, dll)
    code, text = run_program(app + ".exe", "sum")
    t.check("the changed program runs", code == 110 and "async 5" in text and "seen [1,2,3]" in text, f"exit code {code}: {text}")
    shutil.copy(original, dll)
    c.call("undo_edit", count=3)

    t.section("debugger")
    c.call("breakpoint_set", method=add, condition="value == 4")
    t.expect("breakpoint", c.call("debug_start", assembly=dll, arguments="sum", break_at_entry=False), "hit breakpoint", add)
    t.expect("locals", c.call("debug_locals"), "total = 6", "value = 4")
    t.expect("debug_evaluate", c.call("debug_evaluate", expression="System.Environment.Version.ToString()"), '"5.0.')
    c.call("breakpoint_remove", id="*")
    t.expect("end", c.call("debug_continue"), "exit code 55")
    t.expect("console", c.call("debug_start", assembly=dll, arguments="ask", break_at_entry=False, timeout_seconds=2), "running")
    c.call("debug_console", input="\u738b\u5c0f\u660e")
    t.expect("... with input", c.call("debug_console", input="7"), "\u738b\u5c0f\u660e")
    c.call("debug_stop")
    os.remove(app + ".deps.json")
    t.error(c, "a program that cannot start", "debug_start", "PlaygroundCore.deps.json does not exist", assembly=dll, arguments="sum")


# ---- bridge and HTTP server -------------------------------------------------------------------------------------------

def bridge_suite(t, box):
    t.section("starting dnSpy on demand")
    # What an MCP client that does not pass its environment on (Codex) leaves over.
    minimal = {k: v for k, v in os.environ.items() if k.upper() in ("PATH", "SYSTEMROOT", "TEMP", "TMP", "USERNAME", "USERPROFILE")}
    minimal["DNSPY_MCP_HOME"] = box.home
    c = box.stdio_client(env=minimal)
    c.write_line("\ufeff{not json")
    started = time.time()
    info = c.initialize()
    tools = c.list_tools()
    t.check("handshake and tool list without dnSpy", time.time() - started < 5 and info["serverInfo"]["name"] == "dnspy-mcp" and not box.instances(), time.time() - started)
    with open(MANIFEST, encoding="utf-8") as file:
        t.check("the built-in tool list is current", tools == json.load(file))
    t.check("a broken line is answered with a parse error", c.unmatched and c.unmatched[0]["error"]["code"] == -32700, c.unmatched)
    t.check("empty lists for the other primitives", c.request("resources/list") == {"resources": []} and c.request("prompts/list") == {"prompts": []})
    t.expect("the first call starts dnSpy", c.call("get_status"), "dnSpy v", "(pid ")
    pid = box.instances()[0]["pid"]
    t.check("the live tool list is the same", c.list_tools() == tools)
    t.expect("tools work", c.call("open_assembly", paths=[PLAYGROUND]), "✓ Playground.exe")

    t.section("two clients")
    other = box.stdio_client()
    other.initialize()
    t.expect("the second client uses the same dnSpy", other.call("get_status"), f"(pid {pid})")
    # Both clients have a call with the same id under way; cancelling one must not disturb the other.
    c.call("debug_start", assembly=PLAYGROUND, arguments="loop")
    answers = {}

    def wait_for_stop(name, client, seconds):
        begin = time.time()
        try:
            answers[name] = (client.send({"jsonrpc": "2.0", "id": 5000, "method": "tools/call", "params": {
                "name": "debug_continue", "arguments": {"timeout_seconds": seconds}}}, timeout=20), time.time() - begin)
        except Exception as error:  # a cancelled request gets no answer
            answers[name] = (repr(error), time.time() - begin)

    waiting = threading.Thread(target=wait_for_stop, args=("kept", other, 4))
    cancelled = threading.Thread(target=wait_for_stop, args=("cancelled", c, 60), daemon=True)
    waiting.start()
    cancelled.start()
    time.sleep(1.5)
    c.notify("notifications/cancelled", {"requestId": 5000, "reason": "test"})
    waiting.join()
    kept = json.dumps(answers.get("kept"))
    t.check("cancelling does not hit the other client's call", "is running" in kept and answers["kept"][1] > 3, kept)
    t.check("a cancelled call ends at once", wait_until(lambda: "cancelled" in answers and answers["cancelled"][1] < 10, 5), answers.get("cancelled"))
    t.expect("the client goes on", c.call("debug_stop"), "terminated")
    t.check("nothing is left in the client's working directory", os.listdir(box.working_directory) == [], os.listdir(box.working_directory))

    t.section("dnSpy is closed meanwhile")
    kill(pid)
    text, is_error = c.call_raw("get_status")
    if is_error:  # the connection broke during the call
        text, is_error = c.call_raw("get_status")
    fresh = [i["pid"] for i in box.instances() if i["pid"] != pid]
    t.check("it is started again", not is_error and fresh and f"(pid {fresh[0]})" in text, text)
    t.check("the clients' ends are clean", other.close() == 0 and c.close() == 0)
    time.sleep(0.5)
    http = HttpClient(*[(i["url"], i["token"]) for i in box.instances() if i["pid"] == fresh[0]][0])
    t.check("dnSpy stays open", http.call("get_status").startswith("dnSpy v"))

    t.section("access to the HTTP server")
    message = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "ping"})
    port = re.search(r":(\d+)/", http.url).group(1)
    for name, headers, method, expected in (
            ("with the token", {}, "POST", 200),
            ("without a token", {"Authorization": None}, "POST", 401),
            ("with a wrong token", {"Authorization": "Bearer wrong"}, "POST", 401),
            ("from a web page", {"Origin": "https://example.com"}, "POST", 403),
            ("from a local page", {"Origin": "http://localhost:3000"}, "POST", 200),
            ("under a foreign host name", {"Host": f"evil.example:{port}"}, "POST", 403),
            ("GET", {}, "GET", 405),
            ("wrong content type", {"Content-Type": "text/plain"}, "POST", 415),
            ("unknown protocol version", {"MCP-Protocol-Version": "1999-01-01"}, "POST", 400)):
        status, _, body = http.post(message if method == "POST" else None, headers, method)
        t.check(f"{name}: {expected}", status == expected, (status, body))
    status, _, body = http.post(b"{broken")
    t.check("broken JSON", status in (200, 400) and b"-32700" in body, (status, body))
    status, _, body = http.post(json.dumps([{"jsonrpc": "2.0", "id": 1, "method": "ping"}, {"jsonrpc": "2.0", "id": 2, "method": "nope"}]))
    t.check("batch", status == 200 and len(json.loads(body)) == 2, body)

    t.section("command line")
    result = subprocess.run([BRIDGE, "--status"], capture_output=True, env=box.environment, timeout=30, creationflags=CREATE_NO_WINDOW)
    t.expect("--status", result.stdout.decode("utf-8", "replace"), f"pid {fresh[0]}", "OK")
    result = subprocess.run([BRIDGE, "--nonsense"], capture_output=True, timeout=30, creationflags=CREATE_NO_WINDOW)
    t.check("unknown option", result.returncode == 2 and b"--nonsense" in result.stderr, result)
    box.stop()
    wait_until(lambda: subprocess.run([BRIDGE, "--status"], capture_output=True, env=box.environment, creationflags=CREATE_NO_WINDOW).returncode == 1, 5)
    offline = box.stdio_client("--no-autostart")
    offline.initialize()
    t.error(offline, "--no-autostart", "get_status", "dnSpy is not running")
    offline.close()


# ---- installer --------------------------------------------------------------------------------------------------------

def install_suite(t, box):
    # The installer looks at the folder only, so a stand-in for dnSpy will do. The clients' settings are isolated too.
    dnspy = os.path.join(box.folder, "dnSpy (copy)")
    os.makedirs(os.path.join(dnspy, "bin", "Extensions"))
    shutil.copy(os.path.join(os.path.dirname(dnspy_exe), "bin", "dnSpy.Contracts.DnSpy.dll"), os.path.join(dnspy, "bin"))
    installed = os.path.join(dnspy, "bin", "Extensions", "dnSpy.MCP")
    bridge = os.path.join(installed, "dnspy-mcp.exe")
    codex, claude = os.path.join(box.folder, "codex"), os.path.join(box.folder, "claude")
    config = os.path.join(codex, "config.toml")
    environment = dict(box.environment, CODEX_HOME=codex, CLAUDE_CONFIG_DIR=claude)

    def install(*arguments):
        result = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", os.path.join(ROOT, "install.ps1"), "-DnSpyDir", dnspy, *arguments],
                                capture_output=True, env=environment, cwd=box.folder, timeout=120, creationflags=CREATE_NO_WINDOW)
        return result.returncode, (result.stdout + result.stderr).decode("utf-8", "replace")

    def read_config():
        with open(config, encoding="utf-8") as file:
            return file.read()

    t.section("extension")
    code, text = install()
    t.check("install", code == 0 and sorted(os.listdir(installed)) == ["dnSpy.MCP.x.dll", "dnspy-mcp.exe"], text)
    t.expect("shows how to undo it", text.replace("\r\n", ""), "-Uninstall -DnSpyDir ")
    t.expect("shows how to connect both clients", text.replace("\r\n", ""), "claude mcp add --scope user dnspy -- ", "[mcp_servers.dnspy]")
    t.check("changes no client settings by itself", not os.path.exists(codex) and not os.path.exists(claude))

    t.section("Codex")
    expected = {"command": bridge, "startup_timeout_sec": 30, "tool_timeout_sec": 180}
    code, text = install("-RegisterCodex")
    t.check("creates config.toml", code == 0 and tomllib.loads(read_config()) == {"mcp_servers": {"dnspy": expected}}, text)
    before = ('# my settings \u4e2d\u6587\nmodel = "gpt-5"\nlist = [\n  "a",\n  "b",\n]\n\n[mcp_servers.dnspy]\ncommand = "old.exe"\n\n[mcp_servers.dnspy.env]\nX = "1"\n\n'
              '# another server\n[mcp_servers.dnspy2]\ncommand = "other.exe"\n\n[tui]\ntheme = "dark"\n')
    with open(config, "w", encoding="utf-8", newline="") as file:
        file.write(before)
    code, text = install("-RegisterCodex")
    settings, old = tomllib.loads(read_config()), tomllib.loads(before)
    t.check("replaces an old entry", code == 0 and settings["mcp_servers"]["dnspy"] == expected, text + read_config())
    old["mcp_servers"].pop("dnspy")
    rest = json.loads(json.dumps(settings))
    rest["mcp_servers"].pop("dnspy")
    t.check("keeps everything else", rest == old and "# my settings \u4e2d\u6587" in read_config() and "\n# another server\n[mcp_servers.dnspy2]" in read_config(), read_config())
    with open(config + ".before-dnspy", encoding="utf-8") as file:
        t.check("keeps a copy of the previous file", file.read() == before)
    now = read_config()
    code, text = install("-RegisterCodex")
    t.check("a second time changes nothing", code == 0 and read_config() == now, text)

    if shutil.which("claude"):
        t.section("Claude Code")
        servers = lambda: json.load(open(os.path.join(claude, ".claude.json"), encoding="utf-8")).get("mcpServers", {})
        code, text = install("-RegisterClaude")
        t.check("registers", code == 0 and servers().get("dnspy", {}).get("command") == bridge, text)
        code, text = install("-RegisterClaude")
        t.check("a second time works too", code == 0 and servers().get("dnspy", {}).get("command") == bridge, text)
        code, text = install("-Uninstall", "-RegisterClaude", "-RegisterCodex")
        t.check("unregisters", code == 0 and "dnspy" not in servers(), text)
    else:
        code, text = install("-Uninstall", "-RegisterCodex")
    t.section("removing")
    t.check("the extension is gone", code == 0 and not os.path.exists(installed) and os.path.exists(os.path.join(dnspy, "bin", "Extensions")), text)
    t.check("the Codex entry is gone, the rest is not", tomllib.loads(read_config()) == old, read_config())
    code, text = install("-Uninstall", "-RegisterCodex")
    t.check("a second time is harmless", code == 0, text)


# ---- main -------------------------------------------------------------------------------------------------------------

SUITES = {"debug": debug_suite, "static": static_suite, "edit": edit_suite, "core": core_suite, "bridge": bridge_suite, "install": install_suite}


def run_suite(name, folder):
    suite = Suite(name)
    box = Sandbox(os.path.join(folder, name))
    os.makedirs(box.folder)
    started = time.time()
    try:
        SUITES[name](suite, box)
    except Exception:
        suite.check("the suite ran to its end", False, traceback.format_exc())
    finally:
        box.stop()
    suite.seconds = time.time() - started
    return suite


def main():
    global dnspy_exe
    parser = argparse.ArgumentParser(description="End-to-end tests for the dnSpy MCP server", epilog="Suites: " + ", ".join(SUITES))
    parser.add_argument("suites", nargs="*", choices=[*SUITES, []], help="suites to run (default: all)")
    parser.add_argument("--dnspy", default=os.path.join(ROOT, "dnSpy-net-win64", "dnSpy.exe"), help="the dnSpy.exe to test with")
    parser.add_argument("--jobs", type=int, default=2, help="suites to run at the same time (each needs its own dnSpy, about 400 MB)")
    parser.add_argument("-v", "--verbose", action="store_true", help="also list the checks that passed")
    parser.add_argument("--keep", action="store_true", help="keep the temporary folder")
    options = parser.parse_args()
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    dnspy_exe = os.path.abspath(options.dnspy)
    for file in (dnspy_exe, BRIDGE, os.path.join(DIST, "dnSpy.MCP.x.dll"), MANIFEST):
        if not os.path.exists(file):
            raise SystemExit(f"{file} not found" + ("" if file == dnspy_exe else ": run build.ps1 first"))
    if not all(os.path.exists(file) for file in (CRACKME, CRACKLIB, GALLERY, PLAYGROUND, PLAYGROUND32)):
        subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", os.path.join(HERE, "build-targets.ps1")], check=True)

    folder = tempfile.mkdtemp(prefix="dnspy-mcp-tests-")
    names = [name for name in SUITES if not options.suites or name in options.suites]
    started = time.time()
    passed = failed = 0
    with concurrent.futures.ThreadPoolExecutor(max(1, options.jobs)) as pool:
        for future in concurrent.futures.as_completed([pool.submit(run_suite, name, folder) for name in names]):
            suite = future.result()
            passed += suite.passed
            failed += suite.failed
            print(f"== {suite.name}: {suite.passed} passed, {suite.failed} failed ({suite.seconds:.0f} s)")
            for line in suite.lines:
                if options.verbose or line.startswith("  FAIL"):
                    print(line)
            sys.stdout.flush()
    print(f"{passed} passed, {failed} failed in {time.time() - started:.0f} s")
    if options.keep:
        print("kept " + folder)
    else:
        for _ in range(10):  # a dnSpy that was just ended may still hold a file for a moment
            shutil.rmtree(folder, ignore_errors=True)
            if not os.path.exists(folder):
                break
            time.sleep(0.3)
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
