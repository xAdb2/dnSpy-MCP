using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using dnlib.DotNet;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Documents;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Core {
	/// <summary>Why an assembly is loaded in dnSpy.</summary>
	enum AssemblyRole {
		/// <summary>Somebody wants to look at it.</summary>
		Opened,
		/// <summary>A library of the application.</summary>
		Dependency,
		/// <summary>A library of the runtime or a framework (mscorlib, System.*, WPF, Unity engine, …). Searches skip these by default.</summary>
		Framework,
	}

	/// <summary>A module together with the top-level dnSpy document (assembly or file) that owns it.</summary>
	sealed class LoadedModule {
		public IDsDocument Document;
		public ModuleDef Module;
		public AssemblyRole Role;
		public bool IsFramework => Role == AssemblyRole.Framework;
		public string FileName => Workspace.DisplayName(Document, Module);
	}

	/// <summary>Resolves the assembly / type / member strings that tools receive into dnlib objects.</summary>
	sealed class Workspace {
		readonly Services s;

		public Workspace(Services s) => this.s = s;

		// ---- documents ----------------------------------------------------------------------

		public IDsDocument[] TopDocuments => s.Documents.GetDocuments();

		public static string DisplayName(IDsDocument doc, ModuleDef module = null) {
			var file = doc.Filename;
			if (module != null && doc.ModuleDef != module && !string.IsNullOrEmpty(module.Location))
				file = module.Location;
			if (!string.IsNullOrEmpty(file)) {
				try {
					return Path.GetFileName(file);
				}
				catch (ArgumentException) {
					return file;
				}
			}
			return (module ?? doc.ModuleDef)?.Name ?? doc.AssemblyDef?.Name ?? "(unnamed)";
		}

		public static IEnumerable<ModuleDef> ModulesOf(IDsDocument doc) {
			var asm = doc.AssemblyDef;
			if (asm != null) {
				foreach (var m in asm.Modules)
					yield return m;
			}
			else if (doc.ModuleDef != null)
				yield return doc.ModuleDef;
		}

		static readonly string[] frameworkDirectories = {
			"\\Microsoft.NET\\assembly\\GAC", "\\Windows\\assembly\\GAC", "\\Microsoft.NET\\Framework", "\\dotnet\\shared\\", "\\dotnet\\packs\\",
			"\\Reference Assemblies\\Microsoft\\", "\\.nuget\\packages\\microsoft.netcore.app", "\\.nuget\\packages\\microsoft.windowsdesktop.app",
			"\\.nuget\\packages\\microsoft.aspnetcore.app", "\\mono\\gac\\", "\\lib\\mono\\",
		};

		static readonly string[] frameworkNames = {
			"mscorlib", "netstandard", "System", "WindowsBase", "PresentationCore", "PresentationFramework", "PresentationUI", "ReachFramework",
			"UIAutomationClient", "UIAutomationProvider", "UIAutomationTypes", "WindowsFormsIntegration", "Accessibility", "DirectWriteForwarder",
			"Microsoft.CSharp", "Microsoft.VisualBasic", "Microsoft.VisualC", "Microsoft.JScript", "WinRT.Runtime", "Microsoft.Windows.SDK.NET",
			"UnityEngine", "UnityEditor",
		};

		static readonly string[] frameworkNamePrefixes = {
			"System.", "Microsoft.Win32.", "Microsoft.Extensions.", "Microsoft.AspNetCore.", "Microsoft.NETCore.", "Microsoft.Bcl.", "Microsoft.VisualBasic.",
			"PresentationFramework.", "UnityEngine.", "UnityEditor.", "Mono.",
		};

		static readonly ConditionalWeakTable<IDsDocument, object> frameworkCache = new ConditionalWeakTable<IDsDocument, object>();
		/// <summary>The documents that a tool was asked to open.</summary>
		readonly ConditionalWeakTable<IDsDocument, object> requested = new ConditionalWeakTable<IDsDocument, object>();
		/// <summary>The documents that were libraries before. They stay that when the program that refers to them is closed.</summary>
		readonly ConditionalWeakTable<IDsDocument, object> libraries = new ConditionalWeakTable<IDsDocument, object>();

		/// <summary>
		/// The role of every top-level document. dnSpy's IsAutoLoaded alone does not tell what was opened on purpose: dnSpy clears it when a
		/// reference of a .NET (Core) program is resolved for the second time, and then saves the file in its list of opened ones. So an
		/// assembly that another loaded one refers to counts as a library, unless a tool was asked to open it.
		/// </summary>
		public Dictionary<IDsDocument, AssemblyRole> GetRoles() {
			var docs = TopDocuments;
			var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var doc in docs) {
				string own = doc.AssemblyDef?.Name;
				foreach (var reference in ModulesOf(doc).SelectMany(m => m.GetAssemblyRefs())) {
					if (!Eq(reference.Name, own))
						referenced.Add(reference.Name);
				}
			}
			var candidates = docs.Where(d => requested.TryGetValue(d, out _) || !d.IsAutoLoaded && !libraries.TryGetValue(d, out _)).ToList();
			var opened = new HashSet<IDsDocument>(candidates.Where(d => requested.TryGetValue(d, out _) || d.AssemblyDef == null || !referenced.Contains(d.AssemblyDef.Name)));
			if (opened.Count == 0) // they all refer to each other
				opened.UnionWith(candidates);
			var roles = new Dictionary<IDsDocument, AssemblyRole>();
			foreach (var doc in docs) {
				roles[doc] = opened.Contains(doc) ? AssemblyRole.Opened : IsFramework(doc) ? AssemblyRole.Framework : AssemblyRole.Dependency;
				if (!opened.Contains(doc))
					libraries.AddOrUpdate(doc, doc);
			}
			return roles;
		}

		/// <summary>To be called for an assembly that is needed for something new that no metadata mentions yet.</summary>
		public void AddLibrary(AssemblyDef assembly) {
			if (FindOwner(assembly.ManifestModule) is IDsDocument doc && !requested.TryGetValue(doc, out _))
				libraries.AddOrUpdate(doc, doc);
		}

		/// <summary>True if the path or name is that of a runtime or framework library.</summary>
		static bool IsFramework(IDsDocument doc) => (bool)frameworkCache.GetValue(doc, ComputeIsFramework);

		static object ComputeIsFramework(IDsDocument doc) {
			var path = (doc.Filename ?? string.Empty).Replace('/', '\\');
			foreach (var dir in frameworkDirectories) {
				if (path.IndexOf(dir, StringComparison.OrdinalIgnoreCase) >= 0)
					return true;
			}
			// dnSpy resolves some references from its own runtime folder
			try {
				var own = Path.GetDirectoryName(typeof(object).Assembly.Location);
				if (!string.IsNullOrEmpty(own) && path.StartsWith(own + "\\", StringComparison.OrdinalIgnoreCase))
					return true;
			}
			catch (Exception) {
			}
			string name = doc.AssemblyDef?.Name ?? doc.ModuleDef?.Assembly?.Name;
			return IsFrameworkName(name);
		}

		public static bool IsFrameworkName(string assemblyName) {
			if (string.IsNullOrEmpty(assemblyName))
				return false;
			foreach (var n in frameworkNames) {
				if (string.Equals(assemblyName, n, StringComparison.OrdinalIgnoreCase))
					return true;
			}
			foreach (var prefix in frameworkNamePrefixes) {
				if (assemblyName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
					return true;
			}
			return false;
		}

		static string SafeDirectory(string path) {
			if (string.IsNullOrEmpty(path))
				return null;
			try {
				return Path.GetDirectoryName(Path.GetFullPath(path));
			}
			catch (Exception) {
				return null;
			}
		}

		/// <summary>
		/// dnSpy loads referenced assemblies lazily, which would make searches depend on what happened to be decompiled
		/// earlier. This loads the references of <paramref name="root"/> that sit in its folder (the application's own
		/// libraries), transitively, the same way dnSpy would resolve them later. Returns the dependencies found.
		/// </summary>
		public List<IDsDocument> LoadLocalDependencies(IDsDocument root, int max = 200) {
			var result = new List<IDsDocument>();
			var dir = SafeDirectory(root.Filename);
			if (dir == null)
				return result;
			var visited = new HashSet<IDsDocument> { root };
			var queue = new Queue<IDsDocument>();
			queue.Enqueue(root);
			while (queue.Count > 0 && result.Count < max) {
				var doc = queue.Dequeue();
				foreach (var module in ModulesOf(doc).ToList()) {
					foreach (var asmRef in module.GetAssemblyRefs()) {
						string name = asmRef.Name;
						if (string.IsNullOrEmpty(name) || IsFrameworkName(name))
							continue;
						IDsDocument dependency;
						try {
							if (!File.Exists(Path.Combine(dir, name + ".dll")) && !File.Exists(Path.Combine(dir, name + ".exe")))
								continue;
							dependency = s.Documents.Resolve(asmRef, module);
						}
						catch (Exception) {
							continue;
						}
						if (dependency == null || !visited.Add(dependency))
							continue;
						// A copy in the GAC wins at run time; such a file is not the application's own.
						if (!Eq(SafeDirectory(dependency.Filename), dir))
							continue;
						result.Add(dependency);
						queue.Enqueue(dependency);
						if (result.Count >= max)
							break;
					}
				}
			}
			return result;
		}

		/// <summary>All loaded .NET modules: what the user opened first, then the application's dependencies, framework libraries last.</summary>
		public List<LoadedModule> AllModules() {
			var result = new List<LoadedModule>();
			var seen = new HashSet<ModuleDef>();
			foreach (var pair in GetRoles().OrderBy(p => p.Value)) {
				foreach (var m in ModulesOf(pair.Key)) {
					if (seen.Add(m))
						result.Add(new LoadedModule { Document = pair.Key, Module = m, Role = pair.Value });
				}
			}
			return result;
		}

		/// <summary>The file name of a module's assembly, for '[CrackMe.exe]' style labels (module names such as 'CommonLanguageRuntimeLibrary' confuse).</summary>
		public static string Label(ModuleDef module) {
			if (module == null)
				return "?";
			var location = module.Location;
			if (!string.IsNullOrEmpty(location)) {
				try {
					return Path.GetFileName(location);
				}
				catch (ArgumentException) {
				}
			}
			return module.Name;
		}

		public IDsDocument FindOwner(ModuleDef module) {
			foreach (var doc in TopDocuments) {
				foreach (var m in ModulesOf(doc)) {
					if (m == module)
						return doc;
				}
			}
			return null;
		}

		static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		/// <summary>Documents matching an assembly spec: full path, file name, assembly name, module name or MVID.</summary>
		public List<IDsDocument> FindDocuments(string spec) {
			spec = (spec ?? string.Empty).Trim().Trim('"');
			var docs = TopDocuments;
			var result = new List<IDsDocument>();
			if (spec.Length == 0)
				return result;

			string fullPath = null;
			if (spec.IndexOfAny(new[] { '\\', '/' }) >= 0) {
				try { fullPath = Path.GetFullPath(spec); } catch (Exception) { }
			}
			if (fullPath != null) {
				result.AddRange(docs.Where(d => Eq(d.Filename, fullPath)));
				if (result.Count > 0)
					return result;
			}
			result.AddRange(docs.Where(d => !string.IsNullOrEmpty(d.Filename) && Eq(SafeFileName(d.Filename), spec)));
			if (result.Count > 0)
				return result;
			result.AddRange(docs.Where(d => d.AssemblyDef != null && (Eq(d.AssemblyDef.Name, spec) || Eq(d.AssemblyDef.FullName, spec))));
			if (result.Count > 0)
				return result;
			result.AddRange(docs.Where(d => ModulesOf(d).Any(m => Eq(m.Name, spec) || (m.Mvid != null && Eq(m.Mvid.Value.ToString(), spec)))));
			if (result.Count > 0)
				return result;
			result.AddRange(docs.Where(d => !string.IsNullOrEmpty(d.Filename) && Eq(SafeFileNameWithoutExtension(d.Filename), spec)));
			return result;
		}

		static string SafeFileName(string path) {
			try { return Path.GetFileName(path); } catch (ArgumentException) { return path; }
		}

		static string SafeFileNameWithoutExtension(string path) {
			try { return Path.GetFileNameWithoutExtension(path); } catch (ArgumentException) { return path; }
		}

		string DescribeDocuments(IEnumerable<IDsDocument> docs, int max = 30) {
			var sb = new StringBuilder();
			int n = 0;
			foreach (var d in docs) {
				if (n++ == max) {
					sb.AppendLine("  …");
					break;
				}
				sb.Append("  ").Append(DisplayName(d));
				if (!string.IsNullOrEmpty(d.Filename))
					sb.Append("  (").Append(d.Filename).Append(')');
				sb.AppendLine();
			}
			return sb.ToString().TrimEnd();
		}

		/// <summary>Loads a file into dnSpy the way File > Open does, reusing it if it is loaded already. Null if dnSpy cannot read it.</summary>
		public IDsDocument Open(string fullPath) => s.UI(() => {
			var doc = s.Documents.TryGetOrCreate(DsDocumentInfo.CreateDocument(fullPath));
			if (doc != null) {
				// It may have been loaded as a reference before.
				doc.IsAutoLoaded = false;
				requested.AddOrUpdate(doc, doc);
			}
			return doc;
		});

		/// <summary>The full path if the text is the absolute path of an existing file, otherwise null.</summary>
		static string ExistingFile(string spec) {
			try {
				var path = Environment.ExpandEnvironmentVariables(spec.Trim().Trim('"'));
				return Path.IsPathRooted(path) && File.Exists(path) ? Path.GetFullPath(path) : null;
			}
			catch (Exception) {
				return null;
			}
		}

		/// <summary>
		/// An assembly that is not in dnSpy's list but known by name: the debugged program has loaded it, or something in the
		/// list references it. So 'System' or 'mscorlib' work without knowing where the file is. Null if there is none.
		/// </summary>
		IDsDocument FindByReference(string spec) {
			var name = spec.Trim();
			if (name.IndexOfAny(new[] { '\\', '/' }) >= 0)
				return null;
			int comma = name.IndexOf(',');
			if (comma >= 0)
				name = name.Substring(0, comma);
			foreach (var extension in new[] { ".dll", ".exe" }) {
				if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
					name = name.Substring(0, name.Length - extension.Length);
			}
			if (name.Length == 0)
				return null;

			var debugged = s.Debug?.FindModuleFile(name);
			if (debugged != null) {
				var doc = s.UI(() => s.Documents.TryGetOrCreate(DsDocumentInfo.CreateDocument(debugged), isAutoLoaded: true));
				if (doc != null)
					return doc;
			}
			foreach (var lm in AllModules()) {
				var reference = lm.Module.GetAssemblyRefs().FirstOrDefault(r => Eq(r.Name, name));
				if (reference == null)
					continue;
				try {
					var doc = s.Documents.Resolve(reference, lm.Module);
					if (doc != null)
						return doc;
				}
				catch (Exception) {
				}
			}
			return null;
		}

		/// <summary>
		/// The document an assembly spec refers to; with no spec, the only assembly the user has opened.
		/// The path of a file that is not loaded yet opens it, which saves the detour over open_assembly.
		/// </summary>
		public IDsDocument GetDocument(string spec) {
			if (!string.IsNullOrWhiteSpace(spec)) {
				var found = FindDocuments(spec);
				if (found.Count == 1)
					return found[0];
				if (found.Count == 0 && ExistingFile(spec) is string file) {
					var opened = Open(file) ?? throw new ToolException("dnSpy could not load " + file + ".");
					LoadLocalDependencies(opened);
					return opened;
				}
				if (found.Count == 0 && FindByReference(spec) is IDsDocument referenced)
					return referenced;
				if (found.Count == 0) {
					var all = TopDocuments;
					throw new ToolException("No loaded assembly matches '" + spec + "'. " + (all.Length == 0
						? "Nothing is loaded: call open_assembly first."
						: "Loaded assemblies (use open_assembly to add one):\n" + DescribeDocuments(GetRoles().OrderBy(p => p.Value).Select(p => p.Key))));
				}
				var roles = GetRoles();
				var user = found.Where(d => roles.TryGetValue(d, out var role) && role == AssemblyRole.Opened).ToList();
				if (user.Count == 1)
					return user[0];
				throw new ToolException("'" + spec + "' matches several loaded assemblies; pass the full path:\n" + DescribeDocuments(found));
			}

			var docs = TopDocuments.Where(d => d.ModuleDef != null).ToArray();
			var byUser = GetRoles().Where(p => p.Value == AssemblyRole.Opened && p.Key.ModuleDef != null).Select(p => p.Key).ToArray();
			if (byUser.Length == 1)
				return byUser[0];
			if (docs.Length == 1)
				return docs[0];
			if (docs.Length == 0)
				throw new ToolException("No .NET assembly is loaded in dnSpy. Call open_assembly first.");
			throw new ToolException(byUser.Length > 0
				? "Several assemblies are open; pass the 'assembly' argument. Open assemblies:\n" + DescribeDocuments(byUser)
				: "Only libraries are loaded. Open a file with open_assembly, or pass the 'assembly' argument:\n" + DescribeDocuments(GetRoles().OrderBy(p => p.Value).Select(p => p.Key), 10));
		}

		public ModuleDef GetModule(string spec) {
			var doc = GetDocument(spec);
			var module = doc.ModuleDef;
			if (module == null)
				throw new ToolException("'" + DisplayName(doc) + "' is not a .NET module.");
			// A spec that names a specific netmodule of a multi-module assembly selects that module.
			if (!string.IsNullOrWhiteSpace(spec)) {
				foreach (var m in ModulesOf(doc)) {
					if (Eq(m.Name, spec.Trim()))
						return m;
				}
			}
			return module;
		}

		/// <summary>
		/// The modules a search should cover: one assembly when given; otherwise what the user opened plus the application's
		/// own dependencies, and the framework libraries too when <paramref name="includeFramework"/> is set.
		/// </summary>
		public List<LoadedModule> Scope(string assemblySpec, bool includeFramework) {
			if (!string.IsNullOrWhiteSpace(assemblySpec)) {
				var doc = GetDocument(assemblySpec);
				var role = GetRoles().TryGetValue(doc, out var known) ? known : AssemblyRole.Opened;
				return ModulesOf(doc).Select(m => new LoadedModule { Document = doc, Module = m, Role = role }).ToList();
			}
			var all = AllModules();
			if (!includeFramework) {
				var app = all.Where(m => !m.IsFramework).ToList();
				if (app.Count > 0)
					return app;
			}
			if (all.Count == 0)
				throw new ToolException("No .NET assembly is loaded in dnSpy. Call open_assembly first.");
			return all;
		}

		// ---- tokens -------------------------------------------------------------------------

		public static bool TryParseToken(string text, out uint token) {
			token = 0;
			if (string.IsNullOrWhiteSpace(text))
				return false;
			var t = text.Trim();
			bool prefixed = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
			if (prefixed)
				t = t.Substring(2);
			else if (t.Length != 8)
				return false;
			if (t.Length == 0 || t.Length > 8)
				return false;
			if (!uint.TryParse(t, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out token) || (token & 0x00FFFFFF) == 0)
				return false;
			// Without the 0x prefix only accept things that really look like a token, so that an
			// eight-letter hex-looking type name ("DEADBEEF") is still treated as a name.
			switch (token >> 24) {
			case 0x01: case 0x02: case 0x04: case 0x06: case 0x0A: case 0x14: case 0x17: case 0x1B: case 0x2B:
				return true;
			default:
				return prefixed && (token >> 24) != 0;
			}
		}

		public static IMDTokenProvider ResolveToken(ModuleDef module, uint token) {
			if (module is ModuleDefMD md) {
				try {
					return md.ResolveToken(token);
				}
				catch (Exception) {
					return null;
				}
			}
			// Modules without backing metadata (created in memory): fall back to a scan.
			foreach (var type in module.GetTypes()) {
				if (type.MDToken.Raw == token)
					return type;
				foreach (var m in EnumerateMembers(type)) {
					if (m.MDToken.Raw == token)
						return m;
				}
			}
			return null;
		}

		IMDTokenProvider ResolveTokenInScope(string assemblySpec, uint token, out ModuleDef module) {
			module = null;
			if (!string.IsNullOrWhiteSpace(assemblySpec)) {
				module = GetModule(assemblySpec);
				return ResolveToken(module, token);
			}
			var opened = AllModules().Where(m => m.Role == AssemblyRole.Opened).ToList();
			if (opened.Count == 0)
				opened = AllModules();
			if (opened.Count == 1) {
				module = opened[0].Module;
				return ResolveToken(module, token);
			}
			if (opened.Count == 0)
				throw new ToolException("No .NET assembly is loaded in dnSpy. Call open_assembly first.");
			throw new ToolException("Token 0x" + token.ToString("X8") + " is ambiguous because several assemblies are loaded; pass the 'assembly' argument (" +
				string.Join(", ", opened.Take(12).Select(m => m.FileName)) + (opened.Count > 12 ? ", …" : "") + ").");
		}

		// ---- types --------------------------------------------------------------------------

		public static string TypeName(ITypeDefOrRef type) => type == null ? "?" : type.FullName.Replace('/', '+');

		static string NormalizeTypeSpec(string spec) {
			spec = spec.Trim();
			int space = spec.LastIndexOf(' ');
			if (space >= 0 && spec.IndexOf('<') < 0)
				spec = spec.Substring(space + 1);
			if (spec.StartsWith("global::", StringComparison.Ordinal))
				spec = spec.Substring(8);
			// [assembly]Ns.Type  (IL syntax)
			if (spec.StartsWith("[", StringComparison.Ordinal)) {
				int end = spec.IndexOf(']');
				if (end > 0)
					spec = spec.Substring(end + 1);
			}
			return spec.Replace('+', '/');
		}

		static string StripArity(string name) {
			int tick = name.IndexOf('`');
			if (tick < 0)
				return name;
			var sb = new StringBuilder(name.Length);
			for (int i = 0; i < name.Length; i++) {
				if (name[i] == '`') {
					while (i + 1 < name.Length && char.IsDigit(name[i + 1]))
						i++;
					continue;
				}
				sb.Append(name[i]);
			}
			return sb.ToString();
		}

		/// <summary>Removes a C#-style generic argument list: List&lt;int&gt; -> List.</summary>
		static string StripGenericArguments(string name) {
			int lt = name.IndexOf('<');
			return lt < 0 ? name : name.Substring(0, lt);
		}

		public List<TypeDef> FindTypes(string assemblySpec, string typeSpec) {
			if (string.IsNullOrWhiteSpace(typeSpec))
				throw new ToolException("A type name or TypeDef token is required.");

			if (TryParseToken(typeSpec, out uint token)) {
				var resolved = ResolveTokenInScope(assemblySpec, token, out var module);
				if (resolved is TypeDef td)
					return new List<TypeDef> { td };
				if (resolved is IMemberDef member && member.DeclaringType != null)
					throw new ToolException("Token 0x" + token.ToString("X8") + " in " + module.Name + " is a " + KindName(member) + " (" + member.FullName + "), not a type. Its declaring type is " + TypeName(member.DeclaringType) + " (" + Fmt.Token(member.DeclaringType) + ").");
				throw new ToolException("Token 0x" + token.ToString("X8") + " is not a TypeDef in " + module.Name + ".");
			}

			var wanted = NormalizeTypeSpec(typeSpec);
			var wantedDots = wanted.Replace('/', '.');
			var wantedNoArgs = StripGenericArguments(wantedDots);
			var scope = Scope(assemblySpec, includeFramework: true);

			// What the user opened wins over the application's dependencies, which win over framework libraries.
			foreach (var role in new[] { AssemblyRole.Opened, AssemblyRole.Dependency, AssemblyRole.Framework }) {
				var exact = new List<TypeDef>();
				var loose = new List<TypeDef>();
				var simple = new List<TypeDef>();
				var caseInsensitive = new List<TypeDef>();
				foreach (var lm in scope.Where(m => m.Role == role)) {
					foreach (var type in lm.Module.GetTypes()) {
						var full = type.FullName;
						if (full == wanted) {
							exact.Add(type);
							continue;
						}
						var fullDots = full.Replace('/', '.');
						if (fullDots == wantedDots || StripArity(fullDots) == wantedNoArgs)
							loose.Add(type);
						else if (type.Name == wantedDots || StripArity(type.Name) == wantedNoArgs)
							simple.Add(type);
						else if (Eq(fullDots, wantedDots) || Eq(StripArity(fullDots), wantedNoArgs) || Eq(type.Name, wantedDots))
							caseInsensitive.Add(type);
					}
				}
				foreach (var list in new[] { exact, loose, simple, caseInsensitive }) {
					if (list.Count > 0)
						return list;
				}
			}

			// Not loaded yet? dnSpy loads referenced assemblies on demand: follow a matching type reference of a loaded module.
			var byFullName = new List<TypeDef>();
			var bySimpleName = new List<TypeDef>();
			foreach (var lm in scope) {
				if (lm.IsFramework)
					continue;
				foreach (var tr in lm.Module.GetTypeRefs()) {
					var fullDots = tr.FullName.Replace('/', '.');
					bool full = fullDots == wantedDots || StripArity(fullDots) == wantedNoArgs;
					if (!full && tr.Name != wantedDots && StripArity(tr.Name) != wantedNoArgs)
						continue;
					TypeDef resolved = null;
					try { resolved = tr.Resolve(); } catch (Exception) { }
					if (resolved == null)
						continue;
					var list = full ? byFullName : bySimpleName;
					if (!list.Contains(resolved))
						list.Add(resolved);
				}
			}
			return byFullName.Count > 0 ? byFullName : bySimpleName;
		}

		// ---- did you mean … -----------------------------------------------------------------

		/// <summary>Number of single-character edits between two names, ignoring case; anything above the limit counts as limit + 1.</summary>
		static int EditDistance(string a, string b, int limit) {
			if (Math.Abs(a.Length - b.Length) > limit)
				return limit + 1;
			var previous = new int[b.Length + 1];
			var current = new int[b.Length + 1];
			for (int j = 0; j <= b.Length; j++)
				previous[j] = j;
			for (int i = 1; i <= a.Length; i++) {
				current[0] = i;
				int best = i;
				for (int j = 1; j <= b.Length; j++) {
					int cost = char.ToUpperInvariant(a[i - 1]) == char.ToUpperInvariant(b[j - 1]) ? 0 : 1;
					current[j] = Math.Min(Math.Min(current[j - 1], previous[j]) + 1, previous[j - 1] + cost);
					best = Math.Min(best, current[j]);
				}
				if (best > limit)
					return limit + 1;
				var swap = previous;
				previous = current;
				current = swap;
			}
			return previous[b.Length];
		}

		/// <summary>The candidates whose names are most like a name that was not found, so that a typo does not cost another round trip.</summary>
		static List<T> Similar<T>(IEnumerable<T> candidates, Func<T, string> nameOf, string wanted, int max) {
			int limit = wanted.Length <= 2 ? 0 : wanted.Length == 3 ? 1 : Math.Max(2, wanted.Length / 3);
			var ranked = new List<KeyValuePair<int, T>>();
			foreach (var candidate in candidates) {
				var name = nameOf(candidate);
				int distance = EditDistance(name, wanted, limit);
				if (distance > limit && wanted.Length >= 3 && name.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
					distance = limit;
				if (distance <= limit)
					ranked.Add(new KeyValuePair<int, T>(distance, candidate));
			}
			return ranked.OrderBy(r => r.Key).Take(max).Select(r => r.Value).ToList();
		}

		/// <summary>The end of a 'type not found' message: types with a similar name, or how to look for it.</summary>
		string TypeHint(string assemblySpec, string typeSpec) {
			var wanted = StripArity(StripGenericArguments(NormalizeTypeSpec(typeSpec).Replace('/', '.')));
			wanted = wanted.Substring(wanted.LastIndexOf('.') + 1);
			var similar = wanted.Length == 0 ? new List<TypeDef>() : Similar(Scope(assemblySpec, includeFramework: false).SelectMany(m => m.Module.GetTypes()), t => StripArity(t.Name), wanted, 8);
			return similar.Count == 0 ? " Use search_names (kind=type) or list_types to find it."
				: " Did you mean:\n" + string.Join("\n", similar.Select(t => "  " + Fmt.Token(t) + "  " + TypeName(t) + "  [" + Label(t.Module) + "]"));
		}

		public TypeDef GetType(string assemblySpec, string typeSpec) {
			var found = FindTypes(assemblySpec, typeSpec);
			if (found.Count == 1)
				return found[0];
			if (found.Count == 0)
				throw new ToolException("Type '" + typeSpec + "' was not found" + (string.IsNullOrWhiteSpace(assemblySpec) ? " in any loaded assembly" : " in " + assemblySpec) + "." + TypeHint(assemblySpec, typeSpec));
			throw new ToolException("'" + typeSpec + "' is ambiguous. Use the full name plus 'assembly', or a token:\n" + string.Join("\n", found.Take(25).Select(t =>
				"  " + Fmt.Token(t) + "  " + TypeName(t) + "  [" + Label(t.Module) + "]")) + (found.Count > 25 ? "\n  … " + (found.Count - 25) + " more" : ""));
		}

		// ---- members ------------------------------------------------------------------------

		public static IEnumerable<IMemberDef> EnumerateMembers(TypeDef type) {
			foreach (var m in type.Methods)
				yield return m;
			foreach (var f in type.Fields)
				yield return f;
			foreach (var p in type.Properties)
				yield return p;
			foreach (var e in type.Events)
				yield return e;
		}

		public static string KindName(object member) {
			switch (member) {
			case TypeDef _: return "type";
			case MethodDef _: return "method";
			case FieldDef _: return "field";
			case PropertyDef _: return "property";
			case EventDef _: return "event";
			default: return "member";
			}
		}

		sealed class MemberSpec {
			public string Type;
			public string Name;
			public string[] Parameters;
		}

		static MemberSpec ParseMemberSpec(string spec) {
			var result = new MemberSpec();
			spec = spec.Trim();
			if (spec.EndsWith(")", StringComparison.Ordinal)) {
				int open = spec.LastIndexOf('(');
				if (open > 0) {
					var inside = spec.Substring(open + 1, spec.Length - open - 2).Trim();
					result.Parameters = inside.Length == 0 ? Array.Empty<string>() : SplitTopLevel(inside).Select(SimplifyTypeName).ToArray();
					spec = spec.Substring(0, open).Trim();
				}
			}
			int sep = spec.LastIndexOf("::", StringComparison.Ordinal);
			if (sep >= 0) {
				result.Type = spec.Substring(0, sep);
				result.Name = spec.Substring(sep + 2);
			}
			else if (spec.EndsWith("..ctor", StringComparison.Ordinal)) {
				result.Type = spec.Substring(0, spec.Length - 6);
				result.Name = ".ctor";
			}
			else if (spec.EndsWith("..cctor", StringComparison.Ordinal)) {
				result.Type = spec.Substring(0, spec.Length - 7);
				result.Name = ".cctor";
			}
			else {
				int dot = spec.LastIndexOf('.');
				if (dot <= 0)
					return null;
				result.Type = spec.Substring(0, dot);
				result.Name = spec.Substring(dot + 1);
			}
			result.Type = result.Type.Trim();
			result.Name = result.Name.Trim();
			// "System.Void Ns.Type::M" (dnlib full name): drop the return type.
			int space = result.Type.LastIndexOf(' ');
			if (space >= 0 && result.Type.IndexOf('<') < 0)
				result.Type = result.Type.Substring(space + 1);
			return result.Type.Length == 0 || result.Name.Length == 0 ? null : result;
		}

		static List<string> SplitTopLevel(string list) {
			var result = new List<string>();
			int depth = 0, start = 0;
			for (int i = 0; i < list.Length; i++) {
				char c = list[i];
				if (c == '<' || c == '[' || c == '(')
					depth++;
				else if (c == '>' || c == ']' || c == ')')
					depth--;
				else if (c == ',' && depth == 0) {
					result.Add(list.Substring(start, i - start));
					start = i + 1;
				}
			}
			result.Add(list.Substring(start));
			return result;
		}

		static readonly Dictionary<string, string> aliases = new Dictionary<string, string>(StringComparer.Ordinal) {
			["int"] = "Int32", ["uint"] = "UInt32", ["long"] = "Int64", ["ulong"] = "UInt64", ["short"] = "Int16", ["ushort"] = "UInt16",
			["byte"] = "Byte", ["sbyte"] = "SByte", ["bool"] = "Boolean", ["char"] = "Char", ["string"] = "String", ["object"] = "Object",
			["float"] = "Single", ["double"] = "Double", ["decimal"] = "Decimal", ["void"] = "Void", ["nint"] = "IntPtr", ["nuint"] = "UIntPtr",
		};

		/// <summary>Reduces a type name in any notation (C#, reflection, dnlib) to a comparable short form.</summary>
		internal static string SimplifyTypeName(string name) {
			name = name.Trim();
			foreach (var prefix in new[] { "ref ", "out ", "in ", "params ", "this " }) {
				if (name.StartsWith(prefix, StringComparison.Ordinal))
					name = name.Substring(prefix.Length).Trim();
			}
			// "Type name" -> "Type" (a parameter name after the type)
			int lastSpace = name.LastIndexOf(' ');
			if (lastSpace > 0 && name.IndexOf('<', lastSpace) < 0 && name.IndexOf(',', lastSpace) < 0)
				name = name.Substring(0, lastSpace).Trim();

			var sb = new StringBuilder(name.Length);
			var ident = new StringBuilder();
			void FlushIdent() {
				if (ident.Length == 0)
					return;
				var id = ident.ToString();
				int cut = id.LastIndexOfAny(new[] { '.', '/', '+' });
				if (cut >= 0)
					id = id.Substring(cut + 1);
				if (aliases.TryGetValue(id, out var alias))
					id = alias;
				sb.Append(id);
				ident.Clear();
			}
			for (int i = 0; i < name.Length; i++) {
				char c = name[i];
				if (char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '/' || c == '+' || c == '$' || c > 0x7F)
					ident.Append(c);
				else if (c == '`') {
					while (i + 1 < name.Length && char.IsDigit(name[i + 1]))
						i++;
				}
				else if (c == ' ' || c == '&')
					continue;
				else {
					FlushIdent();
					sb.Append(c);
				}
			}
			FlushIdent();
			return sb.ToString();
		}

		static bool ParametersMatch(MethodDef method, string[] wanted) {
			var ps = method.MethodSig?.Params;
			if (ps == null || ps.Count != wanted.Length)
				return false;
			for (int i = 0; i < wanted.Length; i++) {
				if (!string.Equals(SimplifyTypeName(ps[i].FullName), wanted[i], StringComparison.OrdinalIgnoreCase))
					return false;
			}
			return true;
		}

		public List<IMemberDef> FindMembers(string assemblySpec, string memberSpec) {
			if (string.IsNullOrWhiteSpace(memberSpec))
				throw new ToolException("A member name ('Ns.Type::Member') or metadata token ('0x06000001') is required.");

			if (TryParseToken(memberSpec, out uint token)) {
				var resolved = ResolveTokenInScope(assemblySpec, token, out var module);
				if (resolved is IMemberDef def)
					return new List<IMemberDef> { def };
				if (resolved is IMemberRef mr) {
					IMemberDef target = null;
					try {
						if (mr is IMethod im && im.IsMethod)
							target = im.ResolveMethodDef();
						else if (mr is IField f && f.IsField)
							target = f.ResolveFieldDef();
						else if (mr is ITypeDefOrRef tdr)
							target = tdr.ResolveTypeDef();
					}
					catch (Exception) {
					}
					if (target != null)
						return new List<IMemberDef> { target };
					throw new ToolException("Token 0x" + token.ToString("X8") + " in " + module.Name + " is a reference to '" + mr.FullName + "', whose defining assembly is not loaded. Open that assembly first.");
				}
				throw new ToolException("Token 0x" + token.ToString("X8") + " does not exist in " + module.Name + ".");
			}

			var spec = ParseMemberSpec(memberSpec);
			if (spec == null) {
				// No type part: maybe it is just a type name.
				var asType = FindTypes(assemblySpec, memberSpec);
				return asType.Cast<IMemberDef>().ToList();
			}

			var types = FindTypes(assemblySpec, spec.Type);
			var result = new List<IMemberDef>();
			foreach (var type in types) {
				foreach (var m in EnumerateMembers(type)) {
					if (m.Name != spec.Name)
						continue;
					if (spec.Parameters != null && !(m is MethodDef md && ParametersMatch(md, spec.Parameters)))
						continue;
					result.Add(m);
				}
			}
			// A field-like event has a private backing field of the same name: the name means the event (the field has its token).
			if (result.Count > 1) {
				foreach (var ev in result.OfType<EventDef>().ToList())
					result.RemoveAll(m => m is FieldDef f && f.DeclaringType == ev.DeclaringType && f.Name == ev.Name);
			}
			if (result.Count == 0) {
				// 'Ns.Outer.Inner' looks like 'type Ns.Outer, member Inner' but may be a (nested) type.
				var asType = FindTypes(assemblySpec, memberSpec);
				if (asType.Count > 0)
					return asType.Cast<IMemberDef>().ToList();
				if (types.Count == 0)
					throw new ToolException(memberSpec.IndexOf("::", StringComparison.Ordinal) >= 0
						? "Type '" + spec.Type + "' (from '" + memberSpec + "') was not found." + TypeHint(assemblySpec, spec.Type)
						: "'" + memberSpec + "' was not found: no loaded type has that name, and there is no type '" + spec.Type + "' with a member '" + spec.Name + "'. Use search_names to locate it.");
				// Property/event accessors, typos and case differences are the usual reasons for a miss.
				var hints = Similar(types.SelectMany(EnumerateMembers), m => m.Name, spec.Name, 15);
				throw new ToolException("'" + spec.Name + "' was not found in " + string.Join(", ", types.Take(3).Select(TypeName)) +
					(spec.Parameters != null ? " with parameters (" + string.Join(", ", spec.Parameters) + ")" : "") + "." +
					(hints.Count > 0 ? " Similar members:\n" + string.Join("\n", hints.Select(h => "  " + Fmt.Describe(s, h))) : " Use get_type to list its members."));
			}
			return result;
		}

		public IMemberDef GetMember(string assemblySpec, string memberSpec) {
			var found = FindMembers(assemblySpec, memberSpec);
			if (found.Count == 1)
				return found[0];
			throw Ambiguous(memberSpec, found);
		}

		ToolException Ambiguous(string spec, List<IMemberDef> found) =>
			new ToolException("'" + spec + "' is ambiguous (" + found.Count + " matches). Use a token or add the parameter types, e.g. 'Type::Method(int,string)':\n" +
				string.Join("\n", found.Take(30).Select(m => "  " + Fmt.Describe(s, m) + (found.Select(a => a.Module).Distinct().Count() > 1 ? "  [" + Label(m.Module) + "]" : ""))) +
				(found.Count > 30 ? "\n  … " + (found.Count - 30) + " more" : ""));

		public MethodDef GetMethod(string assemblySpec, string memberSpec) {
			var found = FindMembers(assemblySpec, memberSpec);
			var methods = found.OfType<MethodDef>().ToList();
			if (methods.Count == 1)
				return methods[0];
			if (methods.Count > 1)
				throw Ambiguous(memberSpec, methods.Cast<IMemberDef>().ToList());
			if (found.Count == 1) {
				switch (found[0]) {
				case PropertyDef p:
					var accessors = new[] { p.GetMethod, p.SetMethod }.Where(a => a != null).ToList();
					if (accessors.Count == 1)
						return accessors[0];
					throw new ToolException("'" + memberSpec + "' is a property. Pick an accessor:\n" + string.Join("\n", accessors.Select(a => "  " + Fmt.Describe(s, a))));
				case EventDef e:
					var evMethods = new[] { e.AddMethod, e.RemoveMethod, e.InvokeMethod }.Where(a => a != null).ToList();
					throw new ToolException("'" + memberSpec + "' is an event. Pick an accessor:\n" + string.Join("\n", evMethods.Select(a => "  " + Fmt.Describe(s, a))));
				case TypeDef t:
					throw new ToolException("'" + memberSpec + "' is a type, not a method. Use get_type to list its methods.");
				case FieldDef _:
					throw new ToolException("'" + memberSpec + "' is a field, not a method.");
				}
			}
			throw Ambiguous(memberSpec, found);
		}

		// ---- decompilers --------------------------------------------------------------------

		public IDecompiler GetDecompiler(string language) {
			Guid guid;
			switch ((language ?? "csharp").Trim().ToLowerInvariant()) {
			case "": case "csharp": case "c#": case "cs":
				guid = DecompilerConstants.LANGUAGE_CSHARP;
				break;
			case "il": case "cil": case "msil":
				guid = DecompilerConstants.LANGUAGE_IL;
				break;
			case "vb": case "visualbasic": case "vb.net": case "visual basic":
				guid = DecompilerConstants.LANGUAGE_VISUALBASIC;
				break;
			default:
				throw new ToolException("Unknown language '" + language + "'. Use csharp, il or vb.");
			}
			var decompiler = s.Decompilers.Find(guid);
			if (decompiler == null)
				throw new ToolException("This dnSpy has no " + language + " decompiler installed.");
			return decompiler;
		}

		public IDecompiler CSharp => s.Decompilers.Find(DecompilerConstants.LANGUAGE_CSHARP) ?? s.Decompilers.AllDecompilers.First();
	}
}
