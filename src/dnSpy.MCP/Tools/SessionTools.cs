using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using dnlib.DotNet;
using dnlib.PE;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.Tabs;
using dnSpy.Contracts.Documents.Tabs.DocViewer;
using dnSpy.Contracts.Documents.TreeView;
using DnSpyMcp.Core;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Tools {
	/// <summary>The dnSpy session itself: what is loaded, what the user is looking at.</summary>
	[ToolOrder(10)]
	sealed class SessionTools : ToolSet {
		[McpTool("get_status", "Overview of the dnSpy session: version, loaded assemblies, active tab, debugger state and which tool groups are enabled. Call this first.",
			Title = "Get dnSpy status", Kind = ToolKind.Read)]
		string GetStatus() {
			var sb = new StringBuilder();
			var title = S.UI(() => S.AppWindow.MainWindow?.Title) ?? "dnSpy";
			sb.Append(title).Append("  (pid ").Append(Process.GetCurrentProcess().Id).AppendLine(")");
			sb.Append("MCP: ").Append(ProductInfo.ServerName).Append(' ').Append(ProductInfo.Version).Append(" at ").Append(S.ServerUrl ?? "(stopped)")
				.Append("  edit tools: ").Append(S.Config.AllowEdit ? "on" : "OFF").Append(", debug tools: ").Append(S.Config.AllowDebug ? "on" : "OFF").AppendLine();
			sb.Append("Decompilers: ").AppendLine(string.Join(", ", S.Decompilers.AllDecompilers.Select(d => d.UniqueNameUI)));

			var roles = S.Workspace.GetRoles().ToLookup(p => p.Value, p => p.Key);
			var opened = roles[AssemblyRole.Opened].ToList();
			var dependencies = roles[AssemblyRole.Dependency].ToList();
			int framework = roles[AssemblyRole.Framework].Count();
			sb.Append("Assemblies: ").Append(opened.Count).Append(" opened, ").Append(dependencies.Count).Append(" dependencies, ").Append(framework).AppendLine(" framework libraries");
			foreach (var d in opened.Take(40))
				sb.Append("  ").AppendLine(DescribeDocument(d, AssemblyRole.Opened, brief: true));
			if (opened.Count > 40)
				sb.Append("  … ").Append(opened.Count - 40).AppendLine(" more (list_assemblies)");
			if (opened.Count == 0)
				sb.AppendLine("  (none — use open_assembly)");
			foreach (var d in dependencies.Take(15))
				sb.Append("  ").AppendLine(DescribeDocument(d, AssemblyRole.Dependency, brief: true));
			if (dependencies.Count > 15)
				sb.Append("  … ").Append(dependencies.Count - 15).AppendLine(" more dependencies (list_assemblies)");
			int unsaved = S.Workspace.AllModules().Sum(m => S.Edits.UnsavedCount(m.Module));
			if (unsaved > 0)
				sb.Append("Unsaved MCP edits: ").Append(unsaved).AppendLine(" (list_edits, save_assembly)");

			var debug = DebugTools.DescribeState(S);
			sb.Append("Debugger: ").AppendLine(debug);

			var tab = DescribeActiveTab(brief: true);
			if (tab != null)
				sb.Append("Active tab: ").AppendLine(tab);
			return sb.ToString().TrimEnd();
		}

		[McpTool("list_assemblies", "Lists the assemblies loaded in dnSpy with version, kind, architecture, target framework, type count and path: the files that were opened and the libraries they use. Framework libraries (mscorlib, System.*, …) are counted but only listed on request.",
			Title = "List loaded assemblies", Kind = ToolKind.Read)]
		string ListAssemblies(
			[Desc("Also list the framework libraries (mscorlib, System.*, …). Default false.")] bool includeReferences = false,
			[Desc("Only assemblies whose name or path contains this text (case-insensitive).")] string filter = null,
			[Desc("0-based index of the first entry to return.")] int offset = 0,
			[Desc("Maximum number of entries.")] int limit = 200) {
			var rows = new List<string>();
			int hidden = 0;
			foreach (var pair in S.Workspace.GetRoles().OrderBy(p => p.Value)) {
				if (pair.Value == AssemblyRole.Framework && !includeReferences) {
					hidden++;
					continue;
				}
				var line = DescribeDocument(pair.Key, pair.Value, brief: false);
				if (!string.IsNullOrEmpty(filter) && line.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
					continue;
				rows.Add(line);
			}
			var text = Pager.Items(rows, offset, limit, "assemblies");
			if (hidden > 0)
				text += "\n(" + hidden + " framework libraries not listed; include_references=true shows them)";
			return text;
		}

		internal static string Architecture(ModuleDef module) {
			switch (module.Machine) {
			case Machine.I386:
				if (module.Is32BitRequired)
					return "x86";
				return module.Is32BitPreferred ? "AnyCPU (32-bit preferred)" : "AnyCPU";
			case Machine.AMD64: return "x64";
			case Machine.IA64: return "IA64";
			case Machine.ARM64: return "ARM64";
			case Machine.ARMNT: case Machine.ARM: return "ARM";
			default: return module.Machine.ToString();
			}
		}

		internal static string TargetFramework(ModuleDef module) {
			var asm = module.Assembly;
			if (asm != null) {
				var ca = asm.CustomAttributes.Find("System.Runtime.Versioning.TargetFrameworkAttribute");
				if (ca != null && ca.ConstructorArguments.Count > 0) {
					var value = ca.ConstructorArguments[0].Value?.ToString();
					if (!string.IsNullOrEmpty(value))
						return value;
				}
			}
			// No TargetFrameworkAttribute: infer the family from the core library the module was compiled against.
			var corlib = module.CorLibTypes?.AssemblyRef;
			if (corlib != null) {
				string family;
				switch (corlib.Name.String) {
				case "mscorlib":
					family = corlib.Version.Major >= 4 ? ".NET Framework 4.x" : ".NET Framework " + corlib.Version.Major + ".x";
					break;
				case "System.Runtime": case "System.Private.CoreLib":
					family = ".NET Core / .NET";
					break;
				case "netstandard":
					family = ".NET Standard";
					break;
				default:
					family = "unknown";
					break;
				}
				return family + " (" + corlib.Name + " " + corlib.Version + ")";
			}
			return module.RuntimeVersion ?? "?";
		}

		internal static string ModuleKindName(ModuleDef module) {
			switch (module.Kind) {
			case ModuleKind.Console: return "exe (console)";
			case ModuleKind.Windows: return "exe (GUI)";
			case ModuleKind.Dll: return "dll";
			case ModuleKind.NetModule: return "netmodule";
			default: return module.Kind.ToString();
			}
		}

		internal static int TypeCount(ModuleDef module) {
			if (module is ModuleDefMD md)
				return (int)md.TablesStream.TypeDefTable.Rows;
			return module.GetTypes().Count();
		}

		static string DescribeDocument(IDsDocument doc, AssemblyRole role, bool brief) {
			var sb = new StringBuilder();
			sb.Append(Workspace.DisplayName(doc));
			var module = doc.ModuleDef;
			if (module == null) {
				sb.Append("  [not a .NET module").Append(doc.PEImage != null ? ", native PE" : "").Append(']');
			}
			else {
				var asm = doc.AssemblyDef;
				if (asm != null)
					sb.Append("  ").Append(asm.Name).Append(' ').Append(asm.Version);
				sb.Append("  ").Append(ModuleKindName(module)).Append(", ").Append(Architecture(module)).Append(", ").Append(TargetFramework(module));
				if (!brief)
					sb.Append(", ").Append(TypeCount(module)).Append(" types");
				int modules = Workspace.ModulesOf(doc).Count();
				if (modules > 1)
					sb.Append(", ").Append(modules).Append(" modules");
			}
			if (role != AssemblyRole.Opened)
				sb.Append(role == AssemblyRole.Framework ? "  [framework]" : "  [dependency]");
			if (!string.IsNullOrEmpty(doc.Filename))
				sb.Append("  ").Append(doc.Filename);
			else
				sb.Append("  (in memory)");
			return sb.ToString();
		}

		[McpTool("open_assembly", "Opens .NET assemblies (exe/dll/netmodule/winmd) in dnSpy so they can be analysed. Already loaded files are reused. The application's own libraries that the file references and that sit in the same folder are loaded too, so searches and cross references cover the whole application. Returns a summary of each.",
			Title = "Open assembly", Kind = ToolKind.Session, Idempotent = true)]
		string OpenAssembly(
			[Desc("Absolute path(s) of the files to open.")] string[] paths,
			[Desc("Show the first opened assembly in dnSpy's tree view. Default true.")] bool select = true,
			[Desc("Also load referenced assemblies found in the same folder (not framework libraries). Default true.")] bool loadDependencies = true) {
			if (paths == null || paths.Length == 0)
				throw new ToolException("'paths' must contain at least one file path.");
			var sb = new StringBuilder();
			IDsDocument first = null;
			foreach (var raw in paths) {
				var path = (raw ?? string.Empty).Trim().Trim('"');
				if (path.Length == 0)
					continue;
				string full;
				try {
					full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
				}
				catch (Exception ex) {
					sb.Append("✗ ").Append(path).Append(": invalid path (").Append(ex.Message).AppendLine(")");
					continue;
				}
				if (Directory.Exists(full)) {
					sb.Append("✗ ").Append(full).AppendLine(": is a directory; pass the files to open.");
					continue;
				}
				if (!File.Exists(full)) {
					sb.Append("✗ ").Append(full).AppendLine(": file not found.");
					continue;
				}
				IDsDocument doc;
				try {
					doc = S.Workspace.Open(full);
				}
				catch (Exception ex) {
					sb.Append("✗ ").Append(full).Append(": ").AppendLine(ex.Message);
					continue;
				}
				if (doc == null) {
					sb.Append("✗ ").Append(full).AppendLine(": dnSpy could not load this file.");
					continue;
				}
				if (first == null)
					first = doc;
				sb.Append("✓ ").AppendLine(DescribeDocument(doc, AssemblyRole.Opened, brief: false));
				var module = doc.ModuleDef;
				if (module != null) {
					var ep = module.EntryPoint;
					if (ep != null)
						sb.Append("    entry point: ").Append(Fmt.Token(ep)).Append("  ").AppendLine(Fmt.FullSignature(S, ep));
					if (loadDependencies) {
						var dependencies = S.Workspace.LoadLocalDependencies(doc);
						if (dependencies.Count > 0)
							sb.Append("    dependencies in the same folder (").Append(dependencies.Count).Append(", searched by default): ")
								.Append(string.Join(", ", dependencies.Take(12).Select(d => Workspace.DisplayName(d)))).AppendLine(dependencies.Count > 12 ? ", …" : string.Empty);
					}
				}
				else
					sb.AppendLine("    This file has no .NET metadata, so the decompiler tools do not apply to it.");
			}
			if (first != null && select) {
				try {
					S.UI(() => {
						var node = S.TreeView.FindNode(first);
						if (node != null)
							S.TreeView.TreeView.SelectItems(new[] { node });
					});
				}
				catch (Exception) {
				}
			}
			if (first != null)
				sb.Append("Next: get_assembly_info for an overview, list_types / search_names to explore.");
			return sb.ToString().TrimEnd();
		}

		[McpTool("close_assembly", "Removes assemblies from dnSpy's list. Unsaved in-memory edits to them are lost. Does not touch files on disk.",
			Title = "Close assembly", Kind = ToolKind.Session, Destructive = true, Exclusive = true)]
		string CloseAssembly(
			[Desc("Assembly to close (name, file name or path), or '*' to close everything.")] string assembly) {
			if (string.IsNullOrWhiteSpace(assembly))
				throw new ToolException("'assembly' is required ('*' closes everything).");
			DebugTools.ThrowIfDebugging(S, "close assemblies");
			S.Exports.ThrowIfRunning(null);
			if (assembly.Trim() == "*") {
				var all = S.Workspace.TopDocuments;
				S.UI(() => S.Documents.Clear());
				S.Edits.OnClosed(all);
				return "Closed all " + all.Length + " documents.";
			}
			var docs = S.Workspace.FindDocuments(assembly);
			if (docs.Count == 0)
				throw new ToolException("No loaded assembly matches '" + assembly + "'.");
			var names = docs.Select(d => Workspace.DisplayName(d)).ToList();
			S.UI(() => S.Documents.Remove(docs));
			S.Edits.OnClosed(docs);
			return "Closed " + string.Join(", ", names) + ".";
		}

		// ---- GUI ----------------------------------------------------------------------------

		static string DescribeNode(Services s, DocumentTreeNodeData node) {
			switch (node) {
			case TypeNode n: return Fmt.Describe(s, n.TypeDef) + "  [" + Workspace.Label(n.TypeDef.Module) + "]";
			case MethodNode n: return Fmt.Describe(s, n.MethodDef) + "  [" + Workspace.Label(n.MethodDef.Module) + "]";
			case FieldNode n: return Fmt.Describe(s, n.FieldDef) + "  [" + Workspace.Label(n.FieldDef.Module) + "]";
			case PropertyNode n: return Fmt.Describe(s, n.PropertyDef) + "  [" + Workspace.Label(n.PropertyDef.Module) + "]";
			case EventNode n: return Fmt.Describe(s, n.EventDef) + "  [" + Workspace.Label(n.EventDef.Module) + "]";
			case NamespaceNode n: return "namespace " + (n.Name.Length == 0 ? "(global)" : n.Name);
			case DsDocumentNode n: return "assembly " + Workspace.DisplayName(n.Document) + (string.IsNullOrEmpty(n.Document.Filename) ? "" : "  " + n.Document.Filename);
			default:
				string text;
				try { text = node.ToString(); } catch (Exception) { text = node.GetType().Name; }
				return node.GetType().Name + " " + text;
			}
		}

		string DescribeActiveTab(bool brief) {
			return S.UI(() => {
				var tab = S.Tabs.ActiveTab;
				if (tab?.Content == null)
					return null;
				var sb = new StringBuilder();
				sb.Append(tab.Content.Title);
				var nodes = tab.Content.Nodes?.ToList() ?? new List<DocumentTreeNodeData>();
				if (nodes.Count == 1)
					sb.Append("  →  ").Append(DescribeNode(S, nodes[0]));
				else if (nodes.Count > 1) {
					foreach (var n in nodes.Take(10))
						sb.Append("\n  ").Append(DescribeNode(S, n));
				}
				if (brief)
					return sb.ToString();

				var viewer = tab.TryGetDocumentViewer();
				if (viewer != null) {
					try {
						var point = viewer.Caret.Position.BufferPosition;
						var line = point.GetContainingLine();
						sb.Append("\nCaret: line ").Append(line.LineNumber + 1).Append(", column ").Append(point.Position - line.Start.Position + 1);
						var lineText = line.GetText();
						if (lineText.Length > 300)
							lineText = lineText.Substring(0, 300) + "…";
						sb.Append("\nCaret line: ").Append(lineText.Trim());
						var selected = viewer.SelectedReference;
						if (selected != null) {
							var reference = selected.Value.Data.Reference;
							sb.Append("\nUnder caret: ").Append(DescribeReference(reference));
						}
						if (!viewer.Selection.IsEmpty) {
							var text = string.Join("\n", viewer.Selection.SelectedSpans.Select(a => a.GetText()));
							if (text.Length > 4000)
								text = text.Substring(0, 4000) + "\n…(selection truncated)";
							sb.Append("\nSelected text:\n").Append(text);
						}
					}
					catch (Exception ex) {
						sb.Append("\n(caret information unavailable: ").Append(ex.Message).Append(')');
					}
				}
				return sb.ToString();
			});
		}

		string DescribeReference(object reference) {
			switch (reference) {
			case null:
				return "(nothing)";
			case IMemberDef def:
				return Fmt.Describe(S, def) + "  [" + Workspace.Label(def.Module) + "]";
			case IMemberRef mr:
				IMemberDef resolved = null;
				try {
					using (S.Documents.DisableAssemblyLoad()) {
						if (mr is ITypeDefOrRef t)
							resolved = t.ResolveTypeDef();
						else if (mr is IMethod m && m.IsMethod)
							resolved = m.ResolveMethodDef();
						else if (mr is IField f && f.IsField)
							resolved = f.ResolveFieldDef();
					}
				}
				catch (Exception) {
				}
				if (resolved != null)
					return Fmt.Describe(S, resolved) + "  [" + Workspace.Label(resolved.Module) + "]";
				return "reference to " + mr.FullName + " (defining assembly not loaded)";
			default:
				return reference.GetType().Name + " " + reference;
			}
		}

		[McpTool("get_selection", "What the user is looking at in dnSpy right now: the active tab, the member it shows, the caret line, the symbol under the caret, any selected text and the tree view selection. Use it to resolve 'this method', 'the selected code' and similar.",
			Title = "Get current selection", Kind = ToolKind.Read)]
		string GetSelection() {
			var sb = new StringBuilder();
			var tab = DescribeActiveTab(brief: false);
			sb.Append("Active tab: ").AppendLine(tab ?? "(none)");
			var tree = S.UI(() => {
				var selected = S.TreeView.TreeView.TopLevelSelection;
				return selected.OfType<DocumentTreeNodeData>().Take(25).Select(n => DescribeNode(S, n)).ToList();
			});
			sb.AppendLine("Tree view selection:");
			if (tree.Count == 0)
				sb.AppendLine("  (none)");
			foreach (var t in tree)
				sb.Append("  ").AppendLine(t);
			return sb.ToString().TrimEnd();
		}

		[McpTool("navigate_to", "Shows a type or member in dnSpy's window (decompiles it in a tab and selects it in the tree) so the user can see what you are referring to.",
			Title = "Navigate dnSpy to a member", Kind = ToolKind.Session, Idempotent = true)]
		string NavigateTo(
			[Desc("Type or member: full name ('Ns.Type', 'Ns.Type::Method') or token ('0x06000012').")] string target,
			[Desc("Assembly that contains it. Optional when unambiguous.")] string assembly = null,
			[Desc("Open in a new tab instead of reusing the active one.")] bool newTab = false) {
			var member = S.Workspace.GetMember(assembly, target);
			// dnSpy decompiles in the background and then moves the caret: wait for that, so a following get_selection is accurate.
			var shown = new System.Threading.ManualResetEventSlim(false);
			bool success = false;
			S.UI(() => S.Tabs.FollowReference(member, newTab, true, e => {
				success = e.Success;
				shown.Set();
			}));
			bool completed = shown.Wait(TimeSpan.FromSeconds(20));
			var what = Fmt.Describe(S, member) + "  [" + Workspace.Label(member.Module) + "]";
			if (!completed)
				return "dnSpy is still decompiling " + what + "; the tab will show it when it is done.";
			if (!success)
				return "dnSpy could not show " + what + " (the navigation was cancelled).";
			var line = S.UI(() => {
				try {
					var viewer = S.Tabs.ActiveTab?.TryGetDocumentViewer();
					return viewer == null ? 0 : viewer.Caret.Position.BufferPosition.GetContainingLine().LineNumber + 1;
				}
				catch (Exception) {
					return 0;
				}
			});
			return "dnSpy now shows " + what + (line > 0 ? " (caret at line " + line + " of the tab)" : string.Empty);
		}
	}
}
