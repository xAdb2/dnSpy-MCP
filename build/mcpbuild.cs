// mcpbuild - bootstrap compiler driver for dnSpy.MCP
//
// There is no .NET SDK requirement for this project. dnSpy already ships everything a build needs:
// a self-contained .NET runtime and Roslyn. This file is the only piece compiled by the ancient
// in-box .NET Framework compiler (C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe), so it
// MUST stay C# 5 compatible. It then runs inside dnSpy's bundled runtime as a startup hook
// (DOTNET_STARTUP_HOOKS) of a patched copy of the dnSpy.Console apphost and drives dnSpy's bundled
// Roslyn (C# 7.3) to compile the real sources.
//
// Usage (see build.ps1):   mcpbuild.exe @file.rsp   |   mcpbuild.exe -out:x.dll -r:a.dll src\*.cs ...
//
//   -out:FILE                 output assembly
//   -target:library|exe|winexe
//   -platform:anycpu|x64|x86
//   -r:FILE                   metadata reference
//   -rdir:DIR                 reference every managed assembly in DIR (non-recursive)
//   -rexclude:WILDCARD        file-name wildcard excluded from -rdir (repeatable)
//   -src:DIR                  compile every *.cs below DIR
//   -res:FILE,LOGICALNAME     embed a managed resource
//   -define:A;B               preprocessor symbols
//   -nowarn:CS1591;CS0618     suppressed diagnostics
//   -main:TYPE                entry point type
//   -manifest:FILE            win32 manifest (exe)
//   -debug:embedded|none      embedded portable PDB (default) or no symbols
//   -optimize+ | -optimize-   default: optimized
//   -internals:A;B            let the sources use the internals of these references; the runtime allows it when the
//                             output declares [assembly: IgnoresAccessChecksTo("A")]
//   -invoke:ASM;TYPE;METHOD   instead of compiling: load ASM and call  static int METHOD(string[] rest)
//   FILE.cs                   source file
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

internal class StartupHook {
	// Called by the runtime before the host application's Main().
	public static void Initialize() {
		// Only act when explicitly asked to, so a stray environment variable can never hijack dnSpy.
		if (Environment.GetEnvironmentVariable("MCPBUILD") != "1")
			return;
		int code;
		try {
			CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
			CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
			McpBuild.Resolver.Install();
			code = McpBuild.Entry.Run();
		}
		catch (Exception ex) {
			Console.Error.WriteLine("mcpbuild: fatal: " + ex);
			code = 99;
		}
		Console.Out.Flush();
		Console.Error.Flush();
		Environment.Exit(code);
	}
}

namespace McpBuild {
	// The host app (dnSpy.Console) does not list Roslyn in its deps.json, so resolve everything
	// that lives next to it (dnSpy's bin directory) ourselves.
	static class Resolver {
		static string binDir;
		static readonly List<string> extraDirs = new List<string>();

		public static void Install() {
			binDir = AppContext.BaseDirectory;
			AssemblyLoadContext.Default.Resolving += OnResolving;
		}

		public static void AddDirectory(string dir) {
			lock (extraDirs) {
				if (!extraDirs.Contains(dir))
					extraDirs.Add(dir);
			}
		}

		static Assembly OnResolving(AssemblyLoadContext context, AssemblyName name) {
			if (name.Name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
				return null;
			var dirs = new List<string>();
			dirs.Add(binDir);
			lock (extraDirs)
				dirs.AddRange(extraDirs);
			foreach (var dir in dirs) {
				var path = Path.Combine(dir, name.Name + ".dll");
				if (File.Exists(path))
					return context.LoadFromAssemblyPath(path);
			}
			return null;
		}
	}

	sealed class Options {
		public string Out;
		public string Target = "library";
		public string Platform = "anycpu";
		public string Main;
		public string Manifest;
		public string Debug = "embedded";
		public bool Optimize = true;
		public readonly HashSet<string> Internals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		public string Invoke;
		public readonly List<string> References = new List<string>();
		public readonly List<string> RefDirs = new List<string>();
		public readonly List<string> RefExcludes = new List<string>();
		public readonly List<string> Sources = new List<string>();
		public readonly List<string> Defines = new List<string>();
		public readonly List<string> NoWarn = new List<string>();
		public readonly List<KeyValuePair<string, string>> Resources = new List<KeyValuePair<string, string>>();
		public readonly List<string> Rest = new List<string>();
	}

	static class Entry {
		public static int Run() {
			var rawArgs = Environment.GetCommandLineArgs().Skip(1).ToList();
			var args = new List<string>();
			foreach (var a in rawArgs)
				Expand(a, args);
			var o = Parse(args);
			if (o.Invoke != null)
				return Invoker.Run(o);
			if (o.Out == null || o.Sources.Count == 0) {
				Console.Error.WriteLine("mcpbuild: error: need -out: and at least one source file");
				return 2;
			}
			return Compiler.Compile(o);
		}

		static void Expand(string arg, List<string> result) {
			if (arg.Length > 1 && arg[0] == '@') {
				foreach (var line in File.ReadAllLines(arg.Substring(1), Encoding.UTF8)) {
					var s = line.Trim();
					if (s.Length == 0 || s[0] == '#')
						continue;
					Expand(s, result);
				}
			}
			else
				result.Add(arg);
		}

		static string Value(string arg) {
			return arg.Substring(arg.IndexOf(':') + 1).Trim().Trim('"');
		}

		static Options Parse(List<string> args) {
			var o = new Options();
			for (int i = 0; i < args.Count; i++) {
				var a = args[i];
				if (o.Invoke != null) {
					o.Rest.Add(a);
					continue;
				}
				if (a.StartsWith("-out:")) o.Out = Path.GetFullPath(Value(a));
				else if (a.StartsWith("-target:")) o.Target = Value(a).ToLowerInvariant();
				else if (a.StartsWith("-platform:")) o.Platform = Value(a).ToLowerInvariant();
				else if (a.StartsWith("-rdir:")) o.RefDirs.Add(Path.GetFullPath(Value(a)));
				else if (a.StartsWith("-rexclude:")) o.RefExcludes.Add(Value(a));
				else if (a.StartsWith("-r:")) o.References.Add(Path.GetFullPath(Value(a)));
				else if (a.StartsWith("-src:")) {
					var dir = Path.GetFullPath(Value(a));
					var files = Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories);
					Array.Sort(files, StringComparer.OrdinalIgnoreCase);
					o.Sources.AddRange(files);
				}
				else if (a.StartsWith("-res:")) {
					var v = Value(a);
					int comma = v.LastIndexOf(',');
					if (comma < 0)
						throw new ArgumentException("-res: expects FILE,LOGICALNAME");
					o.Resources.Add(new KeyValuePair<string, string>(Path.GetFullPath(v.Substring(0, comma).Trim()), v.Substring(comma + 1).Trim()));
				}
				else if (a.StartsWith("-define:")) o.Defines.AddRange(Value(a).Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries));
				else if (a.StartsWith("-nowarn:")) o.NoWarn.AddRange(Value(a).Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries));
				else if (a.StartsWith("-main:")) o.Main = Value(a);
				else if (a.StartsWith("-manifest:")) o.Manifest = Path.GetFullPath(Value(a));
				else if (a.StartsWith("-debug:")) o.Debug = Value(a).ToLowerInvariant();
				else if (a == "-optimize" || a == "-optimize+") o.Optimize = true;
				else if (a == "-optimize-") o.Optimize = false;
				else if (a.StartsWith("-internals:")) o.Internals.UnionWith(Value(a).Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries));
				else if (a.StartsWith("-invoke:")) o.Invoke = Value(a);
				else if (a.StartsWith("-"))
					throw new ArgumentException("unknown option: " + a);
				else o.Sources.Add(Path.GetFullPath(a.Trim('"')));
			}
			return o;
		}
	}

	static class Invoker {
		public static int Run(Options o) {
			var parts = o.Invoke.Split(';');
			if (parts.Length != 3)
				throw new ArgumentException("-invoke: expects ASM;TYPE;METHOD");
			var asmPath = Path.GetFullPath(parts[0]);
			Resolver.AddDirectory(Path.GetDirectoryName(asmPath));
			var asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(asmPath);
			var type = asm.GetType(parts[1], true);
			var method = type.GetMethod(parts[2], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
			if (method == null)
				throw new MissingMethodException(parts[1], parts[2]);
			try {
				var result = method.Invoke(null, new object[] { o.Rest.ToArray() });
				return result is int ? (int)result : 0;
			}
			catch (TargetInvocationException ex) {
				Console.Error.WriteLine("mcpbuild: invoke failed: " + ex.InnerException);
				return 3;
			}
		}
	}

	static class Compiler {
		public static int Compile(Options o) {
			var parseOptions = new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.None, SourceCodeKind.Regular, o.Defines);

			var trees = new List<SyntaxTree>();
			foreach (var file in o.Sources) {
				using (var stream = File.OpenRead(file)) {
					var text = SourceText.From(stream, Encoding.UTF8);
					trees.Add(CSharpSyntaxTree.ParseText(text, parseOptions, file));
				}
			}

			var refPaths = new List<string>(o.References);
			foreach (var dir in o.RefDirs) {
				var files = Directory.GetFiles(dir, "*.dll", SearchOption.TopDirectoryOnly);
				Array.Sort(files, StringComparer.OrdinalIgnoreCase);
				foreach (var file in files) {
					if (IsExcluded(Path.GetFileName(file), o.RefExcludes))
						continue;
					if (IsManagedAssembly(file))
						refPaths.Add(file);
				}
			}
			var asmName = Path.GetFileNameWithoutExtension(o.Out);
			var refs = new List<MetadataReference>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var path in refPaths) {
				if (seen.Add(path))
					refs.Add(o.Internals.Contains(Path.GetFileNameWithoutExtension(path)) ? CreateFriendReference(path, asmName) : MetadataReference.CreateFromFile(path));
			}

			OutputKind kind;
			switch (o.Target) {
			case "exe": kind = OutputKind.ConsoleApplication; break;
			case "winexe": kind = OutputKind.WindowsApplication; break;
			case "library": kind = OutputKind.DynamicallyLinkedLibrary; break;
			default: throw new ArgumentException("unknown -target: " + o.Target);
			}
			Platform platform;
			switch (o.Platform) {
			case "x64": platform = Platform.X64; break;
			case "x86": platform = Platform.X86; break;
			case "anycpu": platform = Platform.AnyCpu; break;
			default: throw new ArgumentException("unknown -platform: " + o.Platform);
			}

			var diagOptions = new Dictionary<string, ReportDiagnostic>();
			// Assembly versions are unified, as every .NET SDK project does it, too.
			foreach (var id in o.NoWarn.Concat(new[] { "CS1701", "CS1702" }))
				diagOptions[id] = ReportDiagnostic.Suppress;

			var options = new CSharpCompilationOptions(kind)
				.WithOptimizationLevel(o.Optimize ? OptimizationLevel.Release : OptimizationLevel.Debug)
				.WithAllowUnsafe(true)
				.WithPlatform(platform)
				.WithDeterministic(true)
				.WithConcurrentBuild(true)
				.WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default)
				.WithSpecificDiagnosticOptions(diagOptions);
			if (o.Main != null)
				options = options.WithMainTypeName(o.Main);

			var compilation = CSharpCompilation.Create(asmName, trees, refs, options);

			var resources = new List<ResourceDescription>();
			foreach (var res in o.Resources) {
				var resPath = res.Key;
				resources.Add(new ResourceDescription(res.Value, () => File.OpenRead(resPath), true));
			}

			var emitOptions = new EmitOptions();
			if (o.Debug == "embedded")
				emitOptions = emitOptions.WithDebugInformationFormat(DebugInformationFormat.Embedded);

			EmitResult result;
			using (var pe = new MemoryStream()) {
				Stream manifest = o.Manifest != null ? File.OpenRead(o.Manifest) : null;
				try {
					using (var win32Res = compilation.CreateDefaultWin32Resources(true, false, manifest, null)) {
						result = compilation.Emit(peStream: pe, win32Resources: win32Res, manifestResources: resources, options: emitOptions);
					}
				}
				finally {
					if (manifest != null)
						manifest.Dispose();
				}

				int errors = 0, warnings = 0;
				foreach (var d in result.Diagnostics.OrderBy(a => a.Location.SourceTree == null ? "" : a.Location.SourceTree.FilePath, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Location.SourceSpan.Start)) {
					if (d.Severity == DiagnosticSeverity.Error) errors++;
					else if (d.Severity == DiagnosticSeverity.Warning) warnings++;
					else continue;
					Console.Error.WriteLine(d.ToString());
				}
				if (!result.Success) {
					Console.Error.WriteLine("mcpbuild: FAILED " + Path.GetFileName(o.Out) + ": " + errors + " error(s), " + warnings + " warning(s)");
					return 1;
				}
				Directory.CreateDirectory(Path.GetDirectoryName(o.Out));
				File.WriteAllBytes(o.Out, pe.ToArray());
				Console.Out.WriteLine("mcpbuild: " + Path.GetFileName(o.Out) + " (" + trees.Count + " files, " + pe.Length + " bytes, " + warnings + " warning(s))");
			}
			return 0;
		}

		// A reference to a copy (in memory only) of the assembly that says [assembly: InternalsVisibleTo("<friend>")].
		static MetadataReference CreateFriendReference(string path, string friend) {
			using (var module = dnlib.DotNet.ModuleDefMD.Load(path)) {
				var attribute = module.CorLibTypes.GetTypeRef("System.Runtime.CompilerServices", "InternalsVisibleToAttribute");
				var constructor = new dnlib.DotNet.MemberRefUser(module, ".ctor", dnlib.DotNet.MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String), attribute);
				module.Assembly.CustomAttributes.Add(new dnlib.DotNet.CustomAttribute(constructor, new[] { new dnlib.DotNet.CAArgument(module.CorLibTypes.String, new dnlib.DotNet.UTF8String(friend)) }));
				var image = new MemoryStream();
				module.Write(image);
				return MetadataReference.CreateFromImage(image.ToArray(), filePath: path);
			}
		}

		static bool IsExcluded(string fileName, List<string> wildcards) {
			foreach (var w in wildcards) {
				if (WildcardMatch(fileName, w))
					return true;
			}
			return false;
		}

		// '*' only, case-insensitive
		static bool WildcardMatch(string text, string pattern) {
			var parts = pattern.Split('*');
			if (parts.Length == 1)
				return string.Equals(text, pattern, StringComparison.OrdinalIgnoreCase);
			int pos = 0;
			for (int i = 0; i < parts.Length; i++) {
				var part = parts[i];
				if (part.Length == 0)
					continue;
				int idx = text.IndexOf(part, pos, StringComparison.OrdinalIgnoreCase);
				if (idx < 0)
					return false;
				if (i == 0 && idx != 0)
					return false;
				pos = idx + part.Length;
			}
			var last = parts[parts.Length - 1];
			if (last.Length != 0 && !text.EndsWith(last, StringComparison.OrdinalIgnoreCase))
				return false;
			return true;
		}

		static bool IsManagedAssembly(string path) {
			try {
				using (var stream = File.OpenRead(path))
				using (var pe = new PEReader(stream)) {
					if (!pe.HasMetadata)
						return false;
					var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
					return md.IsAssembly;
				}
			}
			catch (Exception) {
				return false;
			}
		}
	}
}
