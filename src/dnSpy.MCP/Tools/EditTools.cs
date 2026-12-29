using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.MD;
using dnlib.DotNet.Writer;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.TreeView;
using DnSpyMcp.Core;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Tools {
	sealed class RenameEntry {
		[Desc("What to rename: a type or member (full name or token), or 'namespace:Old.Namespace'.", Required = true)]
		public string Target { get; set; }
		[Desc("The new simple name. For a namespace: the new full namespace.", Required = true)]
		public string NewName { get; set; }
		[Desc("Only for methods: rename this parameter (its current name, or its 0-based index not counting 'this') instead of the method.")]
		public string Parameter { get; set; }
	}

	/// <summary>Tools that change loaded modules in memory, and the one that writes them to disk.</summary>
	[ToolOrder(60)]
	sealed class EditTools : ToolSet {
		// ---- shared helpers -----------------------------------------------------------------

		/// <summary>Validates an output file path. Never allows overwriting a file that is loaded in dnSpy.</summary>
		internal static string PrepareOutputPath(Services s, string outputPath, bool overwrite) {
			if (string.IsNullOrWhiteSpace(outputPath))
				throw new ToolException("An output path is required.");
			string full;
			try {
				full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(outputPath.Trim().Trim('"')));
			}
			catch (Exception ex) {
				throw new ToolException("Invalid output path '" + outputPath + "': " + ex.Message);
			}
			if (Directory.Exists(full))
				throw new ToolException("'" + full + "' is a directory; give a file path.");
			foreach (var doc in s.Workspace.TopDocuments) {
				foreach (var file in new[] { doc.Filename }.Concat(Workspace.ModulesOf(doc).Select(m => m.Location))) {
					if (!string.IsNullOrEmpty(file) && string.Equals(file, full, StringComparison.OrdinalIgnoreCase))
						throw new ToolException("'" + full + "' is loaded in dnSpy. Originals are never overwritten: choose another file name (e.g. add '.patched' before the extension).");
				}
			}
			if (File.Exists(full) && !overwrite)
				throw new ToolException("'" + full + "' already exists. Choose another name or pass overwrite=true.");
			var dir = Path.GetDirectoryName(full);
			if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) {
				try {
					Directory.CreateDirectory(dir);
				}
				catch (Exception ex) {
					throw new ToolException("Cannot create directory '" + dir + "': " + ex.Message);
				}
			}
			return full;
		}

		/// <summary>Framework libraries that dnSpy loaded on its own are not edited by accident; everything else that is loaded can be.</summary>
		internal static void EnsureEditable(Services s, ModuleDef module) {
			var owner = s.Workspace.AllModules().FirstOrDefault(m => m.Module == module);
			if (owner != null && owner.IsFramework)
				throw new ToolException(Workspace.Label(module) + " is a framework library that dnSpy loaded as a reference. Open it with open_assembly first if you really want to edit it.");
			s.Exports.ThrowIfRunning(module);
		}

		static bool IsValidName(string name, out string problem) {
			problem = null;
			if (string.IsNullOrEmpty(name)) {
				problem = "the new name is empty";
				return false;
			}
			if (name.Length > 1000) {
				problem = "the new name is too long";
				return false;
			}
			foreach (char c in name) {
				if (c < 0x20 || c == 0x7F) {
					problem = "the new name contains control characters";
					return false;
				}
			}
			return true;
		}

		// ---- rename -------------------------------------------------------------------------

		sealed class RenamePlan {
			readonly List<Action> apply = new List<Action>(), revert = new List<Action>();

			public string Description;
			public readonly HashSet<ModuleDef> Modules = new HashSet<ModuleDef>();
			public readonly List<IMemberDef> Nodes = new List<IMemberDef>();
			public int References;
			public int Related;

			/// <summary>Plans to give something a new name.</summary>
			public void Set(Func<UTF8String> get, Action<UTF8String> set, UTF8String value) {
				UTF8String old = null;
				apply.Add(() => { old = get(); set(value); });
				revert.Add(() => set(old));
			}

			public void Apply() => apply.ForEach(a => a());

			public void Revert() {
				for (int i = revert.Count - 1; i >= 0; i--)
					revert[i]();
			}
		}

		/// <summary>Modules whose references to <paramref name="definingModule"/> must follow a rename.</summary>
		List<ModuleDef> ReferencingModules(ModuleDef definingModule) =>
			Analysis.ReferencingModules(S.Workspace, definingModule).Select(m => m.Module).ToList();

		void CollectMemberRefs(IMemberDef def, UTF8String oldName, RenamePlan plan, UTF8String newName) {
			bool isMethod = def is MethodDef;
			foreach (var module in ReferencingModules(def.Module)) {
				foreach (var mr in module.GetMemberRefs()) {
					if (mr.Name != oldName || mr.IsMethodRef != isMethod)
						continue;
					IMemberDef resolved = null;
					try {
						resolved = isMethod ? (IMemberDef)mr.ResolveMethod() : mr.ResolveField();
					}
					catch (Exception) {
					}
					if (resolved != def)
						continue;
					var captured = mr;
					plan.Set(() => captured.Name, v => captured.Name = v, newName);
					plan.Modules.Add(module);
					plan.References++;
				}
			}
		}

		/// <returns>The methods that were renamed together (the virtual slot).</returns>
		HashSet<MethodDef> PlanMethodRename(MethodDef method, string newName, RenamePlan plan, bool includeRelated) {
			if (method.IsConstructor || method.IsStaticConstructor)
				throw new ToolException("constructors cannot be renamed");
			var loaded = S.Workspace.AllModules();
			var group = new HashSet<MethodDef> { method };
			if (includeRelated) {
				// Overrides anywhere in the application must follow, so look beyond the opened files; framework code cannot override app code.
				var modules = loaded.Where(m => !m.IsFramework).Select(m => m.Module).ToList();
				if (!modules.Contains(method.Module))
					modules.Add(method.Module);
				group = Analysis.VirtualGroup(method, modules);
				foreach (var g in group) {
					if (g.Module == method.Module)
						continue;
					var owner = loaded.FirstOrDefault(m => m.Module == g.Module);
					if (owner != null && !owner.IsFramework)
						continue;
					throw new ToolException("it overrides or implements " + Workspace.TypeName(g.DeclaringType) + "::" + g.Name + " in " + Workspace.Label(g.Module) + ", whose name is fixed; renaming it would silently break the override");
				}
			}
			var name = new UTF8String(newName);
			foreach (var g in group) {
				var sig = g.MethodSig;
				if (g.DeclaringType.Methods.Any(o => o != g && !group.Contains(o) && o.Name == name && new SigComparer().Equals(o.MethodSig, sig)))
					throw new ToolException(Workspace.TypeName(g.DeclaringType) + " already has a method '" + newName + "' with the same signature");
				CollectMemberRefs(g, g.Name, plan, name);
				var captured = g;
				plan.Set(() => captured.Name, v => captured.Name = v, name);
				plan.Modules.Add(g.Module);
				plan.Nodes.Add(g);
			}
			plan.Related += group.Count - 1;
			return group;
		}

		void PlanFieldRename(FieldDef field, string newName, RenamePlan plan) {
			var name = new UTF8String(newName);
			if (field.DeclaringType.Fields.Any(o => o != field && o.Name == name))
				throw new ToolException(Workspace.TypeName(field.DeclaringType) + " already has a field '" + newName + "'");
			CollectMemberRefs(field, field.Name, plan, name);
			plan.Set(() => field.Name, v => field.Name = v, name);
			plan.Modules.Add(field.Module);
			plan.Nodes.Add(field);
		}

		void PlanTypeRename(TypeDef type, string newNamespace, string newName, RenamePlan plan) {
			var ns = newNamespace == null ? type.Namespace : new UTF8String(newNamespace);
			var name = new UTF8String(newName);
			var oldFullName = type.FullName;
			if (type.DeclaringType != null) {
				if (type.DeclaringType.NestedTypes.Any(o => o != type && o.Name == name))
					throw new ToolException(Workspace.TypeName(type.DeclaringType) + " already has a nested type '" + newName + "'");
			}
			else if (type.Module.Types.Any(o => o != type && o.Name == name && o.Namespace == ns))
				throw new ToolException("the module already has a type '" + (UTF8String.IsNullOrEmpty(ns) ? "" : ns + ".") + newName + "'");

			foreach (var module in ReferencingModules(type.Module)) {
				foreach (var tr in module.GetTypeRefs()) {
					if (tr.Name != type.Name)
						continue;
					TypeDef resolved = null;
					try { resolved = tr.Resolve(); } catch (Exception) { }
					if (resolved != type)
						continue;
					var captured = tr;
					plan.Set(() => captured.Name, v => captured.Name = v, name);
					if (type.DeclaringType == null)
						plan.Set(() => captured.Namespace, v => captured.Namespace = v, ns);
					plan.Modules.Add(module);
					plan.References++;
				}
				// Forwarders in other modules of the same assembly
				foreach (var et in module.ExportedTypes) {
					if (et.Name == type.Name && et.Namespace == type.Namespace && type.DeclaringType == null) {
						var captured = et;
						plan.Set(() => captured.TypeName, v => captured.TypeName = v, name);
						plan.Set(() => captured.TypeNamespace, v => captured.TypeNamespace = v, ns);
						plan.Modules.Add(module);
					}
				}
			}
			// WinForms / satellite lookups find "<Namespace>.<Type>.resources" by the type's full name.
			if (type.DeclaringType == null) {
				foreach (var resource in type.Module.Resources) {
					if (resource.Name == oldFullName + ".resources") {
						var captured = resource;
						plan.Set(() => captured.Name, v => captured.Name = v, (UTF8String.IsNullOrEmpty(ns) ? "" : ns + ".") + newName + ".resources");
						plan.Related++;
					}
				}
			}
			plan.Set(() => type.Name, v => type.Name = v, name);
			if (type.DeclaringType == null)
				plan.Set(() => type.Namespace, v => type.Namespace = v, ns);
			plan.Modules.Add(type.Module);
			plan.Nodes.Add(type);
		}

		static bool IsNamespaceTarget(string target) => target.TrimStart().StartsWith("namespace:", StringComparison.OrdinalIgnoreCase);

		/// <param name="member">What the entry's target meant before the first rename; null to look it up now.</param>
		RenamePlan Plan(RenameEntry entry, IMemberDef member, string assembly, bool includeRelated) {
			var plan = new RenamePlan();
			var target = (entry.Target ?? string.Empty).Trim();
			var newName = entry.NewName ?? string.Empty;
			if (!IsValidName(newName, out var problem))
				throw new ToolException(problem);

			if (IsNamespaceTarget(target)) {
				var oldNs = target.Substring(10).Trim();
				if (oldNs == "(global)" || oldNs == "(global namespace)")
					oldNs = string.Empty;
				// A namespace can span the application's assemblies: without 'assembly' it is renamed everywhere.
				var scope = S.Workspace.Scope(assembly, includeFramework: false);
				var types = scope.SelectMany(m => m.Module.Types).Where(t => t.Namespace == oldNs && !t.IsGlobalModuleType).ToList();
				if (types.Count == 0)
					throw new ToolException("no types are in namespace '" + oldNs + "' in " + (scope.Count == 1 ? scope[0].FileName : "the " + scope.Count + " application modules") + " (see list_namespaces)");
				foreach (var t in types) {
					EnsureEditable(S, t.Module);
					PlanTypeRename(t, newName, t.Name, plan);
				}
				plan.Description = "namespace " + (oldNs.Length == 0 ? "(global)" : oldNs) + " → " + newName + " (" + types.Count + " types)";
				return plan;
			}

			member = member ?? S.Workspace.GetMember(assembly, target);
			EnsureEditable(S, member.Module);
			var oldDescription = Fmt.Token(member) + " " + Workspace.KindName(member) + " " + Fmt.FullSignature(S, member);

			if (!string.IsNullOrWhiteSpace(entry.Parameter)) {
				var method = member as MethodDef ?? throw new ToolException("'parameter' only applies to methods");
				var ps = method.Parameters.Where(p => !p.IsHiddenThisParameter).ToList();
				Parameter parameter;
				if (int.TryParse(entry.Parameter.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int index)) {
					if (index < 0 || index >= ps.Count)
						throw new ToolException("parameter index " + index + " is out of range (the method has " + ps.Count + " parameters)");
					parameter = ps[index];
				}
				else
					parameter = ps.FirstOrDefault(p => p.Name == entry.Parameter.Trim()) ??
						throw new ToolException("no parameter named '" + entry.Parameter + "' (parameters: " + string.Join(", ", ps.Select(p => p.Name)) + ")");
				var oldParamName = parameter.Name;
				plan.Set(() => parameter.Name, v => {
					if (!parameter.HasParamDef)
						parameter.CreateParamDef();
					parameter.Name = v;
				}, newName);
				plan.Modules.Add(method.Module);
				plan.Description = "parameter '" + oldParamName + "' of " + oldDescription + " → " + newName;
				return plan;
			}

			switch (member) {
			case TypeDef type:
				string ns = null;
				var simple = newName;
				if (type.DeclaringType == null) {
					int dot = newName.LastIndexOf('.');
					if (dot > 0 && dot < newName.Length - 1) {
						ns = newName.Substring(0, dot);
						simple = newName.Substring(dot + 1);
					}
				}
				PlanTypeRename(type, ns, simple, plan);
				break;
			case MethodDef method:
				PlanMethodRename(method, newName, plan, includeRelated);
				break;
			case FieldDef field:
				PlanFieldRename(field, newName, plan);
				break;
			case PropertyDef property: {
				var oldName = property.Name.String;
				if (property.DeclaringType.Properties.Any(o => o != property && o.Name == newName && new SigComparer().Equals(o.PropertySig, property.PropertySig)))
					throw new ToolException(Workspace.TypeName(property.DeclaringType) + " already has a property '" + newName + "'");
				var related = new HashSet<PropertyDef>();
				foreach (var pair in new[] { Tuple.Create(property.GetMethod, "get_"), Tuple.Create(property.SetMethod, "set_") }) {
					// Accessors follow the property only when they use the conventional name.
					if (pair.Item1 == null || pair.Item1.Name != pair.Item2 + oldName || !includeRelated)
						continue;
					foreach (var g in PlanMethodRename(pair.Item1, pair.Item2 + newName, plan, true)) {
						// The same property as declared by base types, interfaces and overrides.
						var other = g.DeclaringType.Properties.FirstOrDefault(p => p != property && p.Name == oldName && (p.GetMethod == g || p.SetMethod == g));
						if (other != null && related.Add(other))
							plan.Related++;
					}
					plan.Related++;
				}
				foreach (var other in related) {
					var captured = other;
					plan.Set(() => captured.Name, v => captured.Name = v, newName);
					plan.Modules.Add(captured.Module);
					plan.Nodes.Add(captured);
				}
				// Keeps auto-properties recognisable to the decompiler.
				var autoField = property.DeclaringType.Fields.FirstOrDefault(f => f.Name == "<" + oldName + ">k__BackingField");
				if (autoField != null && includeRelated && !property.DeclaringType.Fields.Any(f => f.Name == "<" + newName + ">k__BackingField")) {
					PlanFieldRename(autoField, "<" + newName + ">k__BackingField", plan);
					plan.Related++;
				}
				plan.Set(() => property.Name, v => property.Name = v, newName);
				plan.Modules.Add(property.Module);
				plan.Nodes.Add(property);
				break;
			}
			case EventDef ev: {
				var oldName = ev.Name.String;
				if (ev.DeclaringType.Events.Any(o => o != ev && o.Name == newName))
					throw new ToolException(Workspace.TypeName(ev.DeclaringType) + " already has an event '" + newName + "'");
				var related = new HashSet<EventDef>();
				foreach (var pair in new[] { Tuple.Create(ev.AddMethod, "add_"), Tuple.Create(ev.RemoveMethod, "remove_"), Tuple.Create(ev.InvokeMethod, "raise_") }) {
					if (pair.Item1 == null || pair.Item1.Name != pair.Item2 + oldName || !includeRelated)
						continue;
					foreach (var g in PlanMethodRename(pair.Item1, pair.Item2 + newName, plan, true)) {
						var other = g.DeclaringType.Events.FirstOrDefault(e => e != ev && e.Name == oldName && (e.AddMethod == g || e.RemoveMethod == g || e.InvokeMethod == g));
						if (other != null && related.Add(other))
							plan.Related++;
					}
					plan.Related++;
				}
				foreach (var other in related) {
					var captured = other;
					plan.Set(() => captured.Name, v => captured.Name = v, newName);
					plan.Modules.Add(captured.Module);
					plan.Nodes.Add(captured);
				}
				// The compiler-generated backing field of a field-like event carries the event's name.
				var backing = ev.DeclaringType.Fields.FirstOrDefault(f => f.Name == oldName && f.IsPrivate && includeRelated);
				if (backing != null && !ev.DeclaringType.Fields.Any(f => f.Name == newName)) {
					PlanFieldRename(backing, newName, plan);
					plan.Related++;
				}
				plan.Set(() => ev.Name, v => ev.Name = v, newName);
				plan.Modules.Add(ev.Module);
				plan.Nodes.Add(ev);
				break;
			}
			default:
				throw new ToolException("cannot rename a " + Workspace.KindName(member));
			}
			plan.Description = oldDescription + " → " + newName;
			return plan;
		}

		[McpTool("rename_members", "Renames types, methods, fields, properties, events, parameters or namespaces in memory, the way you would clean up obfuscated code. References from every loaded assembly are updated, overrides and interface implementations in the same virtual slot are renamed together, property/event accessors follow. Later decompilations use the new names. Nothing is written to disk until save_assembly. Strings used for reflection, serialization or XAML are not updated.",
			Title = "Rename members", Kind = ToolKind.Edit)]
		string RenameMembers(
			[Desc("The renames to apply, in order. Use the names as they are before this call, also for members of a type that is renamed too. Each is independent: failures are reported per entry.")] RenameEntry[] renames,
			[Desc("Assembly that contains the targets. Optional when unambiguous.")] string assembly = null,
			[Desc("Also rename methods in the same virtual slot (overrides, interface implementations) and conventional accessors. Default true; turning it off can break overriding.")] bool includeRelated = true) {
			if (renames == null || renames.Length == 0)
				throw new ToolException("'renames' must contain at least one entry.");
			DebugTools.ThrowIfDebugging(S, "edit assemblies");

			var sb = new StringBuilder();
			var changes = new ChangeList();
			var done = new List<RenamePlan>();
			using (S.Documents.DisableAssemblyLoad()) {
				// The caller only knows the present names: look everything up before the first rename changes any of them.
				var members = renames.Select(entry => {
					try { return entry.Target == null || IsNamespaceTarget(entry.Target) ? null : S.Workspace.GetMember(assembly, entry.Target.Trim()); }
					catch (ToolException) { return null; }
				}).ToArray();
				for (int i = 0; i < renames.Length; i++) {
					var entry = renames[i];
					RenamePlan plan;
					try {
						plan = Plan(entry, members[i], assembly, includeRelated);
					}
					catch (ToolException ex) {
						sb.Append("✗ ").Append(entry.Target).Append(": ").AppendLine(ex.Message);
						continue;
					}
					// Entries are applied one by one so that name clashes with earlier renames are noticed.
					S.UI(() => {
						plan.Apply();
						ResortTreeNodes(plan.Nodes);
					});
					done.Add(plan);
					foreach (var m in plan.Modules)
						changes.Add(m, "rename " + plan.Description);
					sb.Append("✓ ").Append(plan.Description);
					var extras = new List<string>();
					if (plan.Related > 0)
						extras.Add(plan.Related + " related member(s) renamed too");
					if (plan.References > 0)
						extras.Add(plan.References + " reference(s) updated");
					if (extras.Count > 0)
						sb.Append("  (").Append(string.Join(", ", extras)).Append(')');
					sb.AppendLine();
				}
			}
			if (done.Count == 0)
				throw new ToolException(sb.Append("Nothing was renamed.").ToString());
			S.Edits.Commit(done.Count == 1 ? "rename " + done[0].Description : "rename " + done.Count + " members", changes,
				undo: () => {
					foreach (var plan in Enumerable.Reverse(done)) {
						plan.Revert();
						ResortTreeNodes(plan.Nodes);
					}
				},
				redo: () => {
					foreach (var plan in done) {
						plan.Apply();
						ResortTreeNodes(plan.Nodes);
					}
				});
			sb.Append(done.Count).Append(" of ").Append(renames.Length).Append(" renamed in memory. ");
			var files = changes.Keys.Select(m => Workspace.Label(m)).Distinct().ToList();
			if (files.Count == 1)
				sb.Append("Changed: ").Append(files[0]).Append(". Use save_assembly to write a new file.");
			else
				sb.Append(files.Count).Append(" files changed and each needs its own save_assembly: ").Append(string.Join(", ", files)).Append('.');
			return sb.ToString();
		}

		/// <summary>Tree nodes are sorted by name: re-insert the renamed ones so the tree stays ordered.</summary>
		void ResortTreeNodes(List<IMemberDef> members) {
			foreach (var member in members) {
				try {
					DocumentTreeNodeData node;
					switch (member) {
					case TypeDef t: node = S.TreeView.FindNode(t); break;
					case MethodDef m: node = S.TreeView.FindNode(m); break;
					case FieldDef f: node = S.TreeView.FindNode(f); break;
					case PropertyDef p: node = S.TreeView.FindNode(p); break;
					case EventDef e: node = S.TreeView.FindNode(e); break;
					default: node = null; break;
					}
					var treeNode = node?.TreeNode;
					var parent = treeNode?.Parent;
					if (parent == null)
						continue;
					// Namespace changes need the tree rebuilt by dnSpy; only reorder inside the same parent.
					if (member is TypeDef type && type.DeclaringType == null && parent.Data is NamespaceNode nsNode && nsNode.Name != type.Namespace)
						continue;
					if (parent.Children.Remove(treeNode))
						parent.AddChild(treeNode);
				}
				catch (Exception) {
					// purely cosmetic
				}
			}
		}

		// ---- IL patching --------------------------------------------------------------------

		sealed class BodySnapshot {
			readonly CilBody body;
			readonly List<Instruction> instructions;
			readonly List<ExceptionHandler> handlers;
			readonly List<Local> locals;
			readonly bool keepOldMaxStack;
			readonly ushort maxStack;
			readonly bool initLocals;
			// instructions are mutable (branches are retargeted, widened and shrunk), so keep the originals
			readonly OpCode[] opcodes;
			readonly object[] operands;
			readonly ExceptionHandler[] handlerCopies;

			public BodySnapshot(CilBody body) {
				this.body = body;
				instructions = body.Instructions.ToList();
				opcodes = instructions.Select(i => i.OpCode).ToArray();
				operands = instructions.Select(i => i.Operand is IList<Instruction> list ? list.ToArray() : i.Operand).ToArray();
				handlers = body.ExceptionHandlers.ToList();
				handlerCopies = handlers.Select(h => new ExceptionHandler(h.HandlerType) {
					TryStart = h.TryStart, TryEnd = h.TryEnd, FilterStart = h.FilterStart, HandlerStart = h.HandlerStart, HandlerEnd = h.HandlerEnd, CatchType = h.CatchType,
				}).ToArray();
				locals = body.Variables.ToList();
				keepOldMaxStack = body.KeepOldMaxStack;
				maxStack = body.MaxStack;
				initLocals = body.InitLocals;
			}

			public void Restore() {
				body.Instructions.Clear();
				for (int i = 0; i < instructions.Count; i++) {
					instructions[i].OpCode = opcodes[i];
					instructions[i].Operand = operands[i];
					body.Instructions.Add(instructions[i]);
				}
				body.ExceptionHandlers.Clear();
				for (int i = 0; i < handlers.Count; i++) {
					var h = handlers[i];
					var c = handlerCopies[i];
					h.TryStart = c.TryStart; h.TryEnd = c.TryEnd; h.FilterStart = c.FilterStart; h.HandlerStart = c.HandlerStart; h.HandlerEnd = c.HandlerEnd; h.CatchType = c.CatchType;
					body.ExceptionHandlers.Add(h);
				}
				body.Variables.Clear();
				foreach (var l in locals)
					body.Variables.Add(l);
				body.KeepOldMaxStack = keepOldMaxStack;
				body.MaxStack = maxStack;
				body.InitLocals = initLocals;
				body.UpdateInstructionOffsets();
			}
		}

		static bool EndsFlow(Instruction instr) {
			switch (instr.OpCode.FlowControl) {
			case FlowControl.Branch: case FlowControl.Return: case FlowControl.Throw:
				return true;
			default:
				return instr.OpCode.Code == Code.Jmp;
			}
		}

		/// <summary>Cheap sanity checks that catch the usual patching mistakes before they reach the runtime.</summary>
		static string Validate(MethodDef method, CilBody body) {
			if (body.Instructions.Count == 0)
				return "the body has no instructions";
			var last = body.Instructions[body.Instructions.Count - 1];
			if (!EndsFlow(last))
				return "execution falls off the end of the method (the last instruction is '" + last.OpCode.Name + "'; expected ret, br, throw, leave, …)";
			if (!MaxStackCalculator.GetMaxStack(body.Instructions, body.ExceptionHandlers, out _))
				return "the evaluation stack is inconsistent (an instruction pops more than is available, or branches meet with different stack depths)";

			// With straight-line code the depth at 'ret' can be checked exactly.
			bool hasBranches = body.Instructions.Any(i => i.Operand is Instruction || i.Operand is IList<Instruction>) || body.ExceptionHandlers.Count > 0;
			if (!hasBranches) {
				int stack = 0;
				bool returnsValue = method.HasReturnType;
				foreach (var instr in body.Instructions) {
					if (instr.OpCode.Code == Code.Ret) {
						int expected = returnsValue ? 1 : 0;
						if (stack != expected)
							return "at " + Fmt.IL(instr.Offset) + " 'ret' finds " + stack + " value(s) on the stack but the method returns " + (returnsValue ? "a value (1 expected)" : "void (0 expected)");
						stack = 0;
						continue;
					}
					instr.UpdateStack(ref stack, returnsValue);
					if (stack < 0)
						return "at " + Fmt.IL(instr.Offset) + " '" + instr.OpCode.Name + "' pops from an empty stack";
				}
			}
			return null;
		}

		string ListIL(MethodDef method, int firstIndex, int count) {
			var sb = new StringBuilder();
			var instrs = method.Body.Instructions;
			int from = Math.Max(0, firstIndex - 2);
			int to = Math.Min(instrs.Count, firstIndex + count + 2);
			if (from > 0)
				sb.AppendLine("  …");
			for (int i = from; i < to; i++)
				sb.Append(i >= firstIndex && i < firstIndex + count ? "> " : "  ").AppendLine(DecompileTools.FormatInstruction(S, method, instrs[i]));
			if (to < instrs.Count)
				sb.AppendLine("  …");
			return sb.ToString().TrimEnd();
		}

		void CommitBody(MethodDef method, BodySnapshot before, string description) {
			var body = method.Body;
			bool wasModified = S.Edits.IsBodyModified(method);
			S.UI(() => {
				body.KeepOldMaxStack = false;
				body.UpdateInstructionOffsets();
				S.Edits.SetBodyModified(method, true);
			});
			var after = new BodySnapshot(body);
			S.Edits.Commit(description, new ChangeList { { method.Module, description } },
				undo: () => {
					before.Restore();
					S.Edits.SetBodyModified(method, wasModified);
				},
				redo: () => {
					after.Restore();
					S.Edits.SetBodyModified(method, true);
				});
		}

		[McpTool("patch_il", "Replaces IL in a method, in memory. With no offsets the whole body is replaced; with start_offset/end_offset only the instructions in [start_offset, end_offset) are replaced (empty 'instructions' turns them into nops). The syntax is what get_method_il prints, one instruction per line; member operands are tokens of that module or names like 'System.Console::WriteLine(string)'; branch targets are labels you define ('skip:') or IL_XXXX of instructions that stay; a '.locals int, string' line declares locals (the complete list when replacing the whole body, extra ones in a range patch). The result is validated and the change is rolled back if the stack is inconsistent. Nothing is written to disk until save_assembly.",
			Title = "Patch method IL", Kind = ToolKind.Edit)]
		string PatchIL(
			[Desc("Method: 'Ns.Type::Method' or a MethodDef token ('0x06000012').")] string method,
			[Desc("New IL, one instruction per line. Example:\nldarg.1\nldstr \"admin\"\ncall System.String::op_Equality(string,string)\nret")] string instructions = null,
			[Desc("Assembly that contains it. Optional when unambiguous.")] string assembly = null,
			[Desc("IL offset of the first instruction to replace (e.g. 0x1C or 28). Omit both offsets to replace the whole body.")] string startOffset = null,
			[Desc("IL offset just past the last instruction to replace (exclusive). Defaults to the end of the instruction at start_offset.")] string endOffset = null,
			[Desc("Apply the patch even if validation finds a problem. Default false.")] bool force = false) {
			DebugTools.ThrowIfDebugging(S, "edit assemblies");
			var m = S.Workspace.GetMethod(assembly, method);
			EnsureEditable(S, m.Module);
			var body = m.Body;
			if (body == null)
				throw new ToolException(Fmt.FullSignature(S, m) + " has no IL body (abstract, P/Invoke or native), so there is nothing to patch.");
			body.UpdateInstructionOffsets();
			uint codeSize = MetadataTools.CodeSize(m);
			var instrs = body.Instructions;

			bool whole = string.IsNullOrWhiteSpace(startOffset) && string.IsNullOrWhiteSpace(endOffset);
			int first = 0, count = instrs.Count;
			if (!whole) {
				if (string.IsNullOrWhiteSpace(startOffset))
					throw new ToolException("end_offset needs start_offset.");
				uint start = ParseOffset(startOffset, "start_offset");
				first = IndexOfOffset(instrs, start);
				if (first < 0)
					throw new ToolException("start_offset " + Fmt.IL(start) + " is not the start of an instruction. See get_method_il.");
				if (string.IsNullOrWhiteSpace(endOffset))
					count = 1;
				else {
					uint end = ParseOffset(endOffset, "end_offset");
					int endIndex = end == codeSize ? instrs.Count : IndexOfOffset(instrs, end);
					if (endIndex < 0)
						throw new ToolException("end_offset " + Fmt.IL(end) + " is not the start of an instruction (the code ends at " + Fmt.IL(codeSize) + ").");
					if (endIndex < first)
						throw new ToolException("end_offset is before start_offset.");
					count = endIndex - first;
				}
			}
			else if (string.IsNullOrWhiteSpace(instructions))
				throw new ToolException("'instructions' is required when replacing the whole body.");

			var removed = new HashSet<Instruction>(instrs.Skip(first).Take(count));
			var byOffset = instrs.Where(i => !removed.Contains(i)).ToDictionary(i => i.Offset);
			// The instruction execution reaches by running off the end of the replaced range (null when the range ends the body).
			var fallThrough = first + count < instrs.Count ? instrs[first + count] : null;
			// A complete body that declares locals brings its own list; a partial patch can only add to the existing one.
			bool replaceLocals = whole && System.Text.RegularExpressions.Regex.IsMatch(instructions, @"^\s*\.locals\b",
				System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
			AssembledCode code;
			using (S.Documents.DisableAssemblyLoad()) {
				var assembler = new ILAssembler(S, m, replaceLocals ? (IList<Local>)new List<Local>() : body.Variables);
				code = assembler.Assemble(instructions ?? string.Empty, offset => byOffset.TryGetValue(offset, out var existing) ? existing : null, fallThrough);
			}
			if (code.Instructions.Count == 0) {
				if (whole)
					throw new ToolException("'instructions' contains no instructions.");
				// "delete": keep the layout simple and safe by leaving nops behind
				for (int i = 0; i < count; i++)
					code.Instructions.Add(new Instruction(OpCodes.Nop));
			}

			var snapshot = new BodySnapshot(body);
			string problem = null;
			S.UI(() => {
				if (replaceLocals)
					body.Variables.Clear();
				foreach (var local in code.NewLocals)
					body.Variables.Add(local);
				if (code.NewLocals.Count > 0)
					body.InitLocals = true;

				// Whatever pointed at a removed instruction now points at the code that took its place.
				var replacement = code.Instructions[0];
				for (int i = 0; i < count; i++)
					instrs.RemoveAt(first);
				for (int i = 0; i < code.Instructions.Count; i++)
					instrs.Insert(first + i, code.Instructions[i]);
				if (whole)
					body.ExceptionHandlers.Clear();
				foreach (var instr in instrs) {
					if (instr.Operand is Instruction target && removed.Contains(target))
						instr.Operand = replacement;
					else if (instr.Operand is IList<Instruction> targets) {
						for (int i = 0; i < targets.Count; i++) {
							if (targets[i] != null && removed.Contains(targets[i]))
								targets[i] = replacement;
						}
					}
				}
				foreach (var eh in body.ExceptionHandlers) {
					if (eh.TryStart != null && removed.Contains(eh.TryStart)) eh.TryStart = replacement;
					if (eh.TryEnd != null && removed.Contains(eh.TryEnd)) eh.TryEnd = replacement;
					if (eh.FilterStart != null && removed.Contains(eh.FilterStart)) eh.FilterStart = replacement;
					if (eh.HandlerStart != null && removed.Contains(eh.HandlerStart)) eh.HandlerStart = replacement;
					if (eh.HandlerEnd != null && removed.Contains(eh.HandlerEnd)) eh.HandlerEnd = replacement;
				}
				// Inserted code can push a short branch out of range: widen everything, then shrink what fits.
				body.SimplifyBranches();
				body.OptimizeBranches();
				body.UpdateInstructionOffsets();

				problem = Validate(m, body);
				if (problem != null && !force)
					snapshot.Restore();
			});

			if (problem != null && !force)
				throw new ToolException("Patch rejected and rolled back: " + problem + ". Fix the IL (get_method_il shows the current body) or pass force=true to apply it anyway.");

			var what = whole ? "replaced the body" : "replaced " + count + " instruction(s) at " + Fmt.IL(ParseOffset(startOffset, "start_offset")) + " with " + code.Instructions.Count;
			CommitBody(m, snapshot, "patch_il " + Fmt.Token(m) + " " + Fmt.FullSignature(S, m) + ": " + what);
			int shownFirst = whole ? 0 : first;
			var sb = new StringBuilder();
			sb.Append("Patched ").Append(Fmt.Token(m)).Append(' ').Append(Fmt.FullSignature(S, m)).Append(" in memory: ").Append(what).AppendLine(".");
			if (problem != null)
				sb.Append("WARNING (forced): ").AppendLine(problem);
			if (code.NewLocals.Count > 0)
				sb.Append("locals now: ").AppendLine(string.Join(", ", body.Variables.Select(v => "[" + v.Index + "] " + Fmt.TypeText(S, v.Type) + (string.IsNullOrEmpty(v.Name) ? "" : " " + v.Name))));
			sb.AppendLine(ListIL(m, shownFirst, Math.Min(code.Instructions.Count, 40)));
			sb.Append("Check the result with decompile_method; save_assembly writes a patched copy to disk.");
			return sb.ToString();
		}

		static uint ParseOffset(string text, string name) {
			var t = text.Trim();
			if (t.StartsWith("IL_", StringComparison.OrdinalIgnoreCase))
				t = "0x" + t.Substring(3);
			if (!ToolRegistry.TryParseInteger(t, out var value) || value < 0 || value > uint.MaxValue)
				throw new ToolException("'" + name + "' must be an IL offset such as 0x1C, IL_001C or 28.");
			return (uint)value;
		}

		static int IndexOfOffset(IList<Instruction> instrs, uint offset) {
			for (int i = 0; i < instrs.Count; i++) {
				if (instrs[i].Offset == offset)
					return i;
			}
			return -1;
		}

		[McpTool("set_method_return", "Replaces a method's body with code that immediately returns a constant, in memory: the quick way to neutralise a check ('always return true') or stub a method out. Nothing is written to disk until save_assembly.",
			Title = "Make method return a constant", Kind = ToolKind.Edit)]
		string SetMethodReturn(
			[Desc("Method: 'Ns.Type::Method' or a MethodDef token ('0x06000012').")] string method,
			[Desc("The value to return: true/false, a number, a quoted string (\"text\"), null, or default. Omit for void methods.")] string value = null,
			[Desc("Assembly that contains it. Optional when unambiguous.")] string assembly = null) {
			DebugTools.ThrowIfDebugging(S, "edit assemblies");
			var m = S.Workspace.GetMethod(assembly, method);
			EnsureEditable(S, m.Module);
			if (m.Body == null)
				throw new ToolException(Fmt.FullSignature(S, m) + " has no IL body (abstract, P/Invoke or native), so it cannot be stubbed this way.");

			var instructions = new List<Instruction>();
			Local extraLocal = null;
			var returnType = m.MethodSig.RetType.RemovePinnedAndModifiers();
			var text = value?.Trim();
			bool isDefault = text == null || text.Length == 0 || text == "default";
			bool isNull = text == "null";

			var element = returnType.ElementType;
			TypeDef enumType = null;
			if (element == ElementType.ValueType) {
				try { enumType = returnType.ToTypeDefOrRef().ResolveTypeDef(); } catch (Exception) { }
				if (enumType != null && enumType.IsEnum)
					element = enumType.GetEnumUnderlyingType()?.ElementType ?? ElementType.I4;
				else
					enumType = null;
			}

			long ParseNumber() {
				if (isDefault)
					return 0;
				if (text == "true")
					return 1;
				if (text == "false")
					return 0;
				if (enumType != null) {
					var field = enumType.Fields.FirstOrDefault(f => f.IsLiteral && f.Name == text);
					if (field?.Constant?.Value != null)
						return Convert.ToInt64(field.Constant.Value, CultureInfo.InvariantCulture);
				}
				if (!ToolRegistry.TryParseInteger(text, out var number))
					throw new ToolException("'" + value + "' is not a valid value for return type " + DecompileTools.SimpleType(returnType) + ".");
				return number > long.MaxValue ? unchecked((long)(ulong)number) : (long)number;
			}

			switch (element) {
			case ElementType.Void:
				if (!isDefault)
					throw new ToolException("The method returns void; omit 'value'.");
				break;
			case ElementType.Boolean: case ElementType.Char: case ElementType.I1: case ElementType.U1: case ElementType.I2: case ElementType.U2: case ElementType.I4: case ElementType.U4:
				instructions.Add(Instruction.CreateLdcI4(unchecked((int)ParseNumber())));
				break;
			case ElementType.I8: case ElementType.U8:
				instructions.Add(Instruction.Create(OpCodes.Ldc_I8, ParseNumber()));
				break;
			case ElementType.I: case ElementType.U:
				instructions.Add(Instruction.CreateLdcI4(unchecked((int)ParseNumber())));
				instructions.Add(Instruction.Create(OpCodes.Conv_I));
				break;
			case ElementType.R4: case ElementType.R8: {
				double d = 0;
				if (!isDefault && !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
					throw new ToolException("'" + value + "' is not a number.");
				instructions.Add(element == ElementType.R4 ? Instruction.Create(OpCodes.Ldc_R4, (float)d) : Instruction.Create(OpCodes.Ldc_R8, d));
				break;
			}
			case ElementType.String:
				if (isDefault || isNull)
					instructions.Add(Instruction.Create(OpCodes.Ldnull));
				else {
					var s = text;
					if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"')
						s = s.Substring(1, s.Length - 2).Replace("\\\"", "\"").Replace("\\n", "\n").Replace("\\t", "\t").Replace("\\\\", "\\");
					instructions.Add(Instruction.Create(OpCodes.Ldstr, s));
				}
				break;
			case ElementType.ValueType: case ElementType.GenericInst when returnType.IsValueType: case ElementType.Var: case ElementType.MVar: case ElementType.TypedByRef:
				if (!isDefault)
					throw new ToolException("The method returns the value type " + DecompileTools.SimpleType(returnType) + "; only 'default' is supported here. Use patch_il for anything else.");
				extraLocal = new Local(returnType);
				instructions.Add(Instruction.Create(OpCodes.Ldloca, extraLocal));
				instructions.Add(Instruction.Create(OpCodes.Initobj, returnType.ToTypeDefOrRef()));
				instructions.Add(Instruction.Create(OpCodes.Ldloc, extraLocal));
				break;
			case ElementType.ByRef:
				throw new ToolException("The method returns a reference (ref return); use patch_il.");
			default:
				if (!isDefault && !isNull)
					throw new ToolException("The method returns the reference type " + DecompileTools.SimpleType(returnType) + "; only null can be returned by this tool. Use patch_il to construct an object.");
				instructions.Add(Instruction.Create(OpCodes.Ldnull));
				break;
			}
			instructions.Add(Instruction.Create(OpCodes.Ret));

			var body = m.Body;
			var snapshot = new BodySnapshot(body);
			S.UI(() => {
				body.Instructions.Clear();
				body.ExceptionHandlers.Clear();
				body.Variables.Clear();
				if (extraLocal != null) {
					body.Variables.Add(extraLocal);
					body.InitLocals = true;
				}
				foreach (var instr in instructions)
					body.Instructions.Add(instr);
				body.OptimizeMacros();
				body.UpdateInstructionOffsets();
			});
			var shown = element == ElementType.Void ? "return immediately" : "return " + (isDefault && element != ElementType.Void ? "default" : text);
			CommitBody(m, snapshot, "set_method_return " + Fmt.Token(m) + " " + Fmt.FullSignature(S, m) + ": " + shown);
			var note = string.Empty;
			var retName = returnType.FullName;
			if (retName.StartsWith("System.Threading.Tasks.Task", StringComparison.Ordinal) || retName.StartsWith("System.Threading.Tasks.ValueTask", StringComparison.Ordinal))
				note = "\nNote: the method returns a Task; a null Task throws when awaited. Patch the state machine's MoveNext or return Task.FromResult via patch_il instead.";
			return "Patched " + Fmt.Token(m) + " " + Fmt.FullSignature(S, m) + " in memory: it now does '" + shown + "'.\n" + ListIL(m, 0, instructions.Count) +
				"\nsave_assembly writes a patched copy to disk." + note;
		}

		// ---- saving -------------------------------------------------------------------------

		sealed class CollectingLogger : ILogger {
			public readonly List<string> Errors = new List<string>();
			public int Warnings;

			public bool IgnoresEvent(LoggerEvent loggerEvent) => loggerEvent > LoggerEvent.Warning;

			public void Log(object sender, LoggerEvent loggerEvent, string format, params object[] args) {
				if (loggerEvent == LoggerEvent.Warning) {
					Warnings++;
					return;
				}
				if (loggerEvent != LoggerEvent.Error)
					return;
				string message;
				try { message = args == null || args.Length == 0 ? format : string.Format(CultureInfo.InvariantCulture, format, args); }
				catch (FormatException) { message = format; }
				lock (Errors) {
					if (Errors.Count < 200)
						Errors.Add(message);
				}
			}
		}

		[McpTool("undo_edit", "Takes back the last change made by an edit tool (one call of rename_members, patch_il, set_method_return, …), as if the user had pressed Ctrl+Z in dnSpy. Changes the user made in dnSpy's window are never undone.",
			Title = "Undo edit", Kind = ToolKind.Edit)]
		string UndoEdit(
			[Desc("How many changes to take back, the most recent one first. Default 1.")] int count = 1) {
			if (count < 1)
				throw new ToolException("'count' must be at least 1.");
			DebugTools.ThrowIfDebugging(S, "edit assemblies");
			S.Exports.ThrowIfRunning(null);
			var undone = S.Edits.Undo(count);
			return "Undone:\n" + string.Join("\n", undone.Select(d => "- " + d));
		}

		[McpTool("list_edits", "Lists the in-memory edits (renames, patches, new code) made through MCP that have not been saved with save_assembly yet.",
			Title = "List unsaved edits", Kind = ToolKind.Read)]
		string ListEdits(
			[Desc("Only this assembly. Default: all loaded assemblies.")] string assembly = null) {
			var sb = new StringBuilder();
			foreach (var lm in S.Workspace.Scope(assembly, includeFramework: true)) {
				var unsaved = S.Edits.GetUnsaved(lm.Module);
				var saved = S.Edits.LastSavedTo(lm.Module);
				bool byUser = unsaved.Count == 0 && S.Edits.IsUnsaved(lm.Module);
				if (unsaved.Count == 0 && saved == null && !byUser)
					continue;
				sb.Append(lm.FileName).Append(": ").Append(byUser ? "unsaved changes made in dnSpy's window" : unsaved.Count + " unsaved edit(s)");
				if (saved != null)
					sb.Append("; last saved to ").Append(saved);
				sb.AppendLine();
				foreach (var e in unsaved.Take(200))
					sb.Append("  - ").AppendLine(e);
				if (unsaved.Count > 200)
					sb.Append("  … ").Append(unsaved.Count - 200).AppendLine(" more");
			}
			return sb.Length == 0 ? "No unsaved edits." : sb.ToString().TrimEnd();
		}

		[McpTool("save_assembly", "Writes a module, including all in-memory edits, to a NEW file. The file that is loaded in dnSpy is never overwritten. Metadata tokens are preserved by default so that tokens seen earlier (and token-based reflection in obfuscated code) stay valid.",
			Title = "Save assembly to a new file", Kind = ToolKind.Edit)]
		string SaveAssembly(
			[Desc("Absolute path of the file to create, e.g. C:\\work\\App.patched.exe")] string outputPath,
			[Desc("Assembly to save. Optional when only one assembly is open.")] string assembly = null,
			[Desc("Overwrite the output file if it exists (never the loaded original). Default false.")] bool overwrite = false,
			[Desc("Keep metadata tokens and heap offsets unchanged. Default true.")] bool preserveTokens = true,
			[Desc("Clear the '32-bit required/preferred' flags so that the copy runs as a 64-bit process on 64-bit Windows (needed to debug it with a 64-bit dnSpy). Only for IL-only assemblies. Default false.")] bool anyCpu = false) {
			var module = S.Workspace.GetModule(assembly);
			if (anyCpu && (!module.IsILOnly || module.Machine != dnlib.PE.Machine.I386))
				throw new ToolException(Workspace.Label(module) + (module.IsILOnly ? " is not a 32-bit image (" + module.Machine + ")" : " contains native code") + ", so any_cpu does not apply to it.");
			var path = PrepareOutputPath(S, outputPath, overwrite);
			var logger = new CollectingLogger();
			var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8);
			try {
				if (module is ModuleDefMD md && !module.IsILOnly) {
					// Mixed-mode image: keep the native parts and only rewrite the metadata.
					var options = new NativeModuleWriterOptions(md, false) { Logger = logger, MetadataLogger = logger };
					Configure(options, preserveTokens);
					md.NativeWrite(tmp, options);
				}
				else {
					var options = new ModuleWriterOptions(module) { Logger = logger, MetadataLogger = logger };
					Configure(options, preserveTokens);
					if (anyCpu)
						options.Cor20HeaderOptions.Flags &= ~(ComImageFlags.Bit32Required | ComImageFlags.Bit32Preferred);
					module.Write(tmp, options);
				}
				if (File.Exists(path))
					File.Delete(path);
				File.Move(tmp, path);
			}
			catch (Exception ex) when (!(ex is ToolException)) {
				try { File.Delete(tmp); } catch (Exception) { }
				var detail = logger.Errors.Count > 0 ? "\nWriter errors:\n  " + string.Join("\n  ", logger.Errors.Take(10)) : string.Empty;
				throw new ToolException("Writing the module failed: " + ex.Message + detail);
			}

			int edits = S.Edits.UnsavedCount(module);
			S.Edits.MarkSaved(module, path);
			var sb = new StringBuilder();
			sb.Append("Saved ").Append(Workspace.Label(module)).Append(" to ").Append(path).Append(" (").Append(Fmt.Size(new FileInfo(path).Length)).Append(", ").Append(edits).AppendLine(" MCP edit(s) included).");
			if (logger.Errors.Count > 0) {
				sb.Append("The writer reported ").Append(logger.Errors.Count).AppendLine(" error(s); the file may be invalid:");
				foreach (var e in logger.Errors.Take(10))
					sb.Append("  - ").AppendLine(e);
			}
			// The flag that says so stays: .NET Framework only skips the check of the signature for assemblies that claim to have one.
			if (module.IsStrongNameSigned)
				sb.AppendLine("The assembly is strong-name signed and the signature does not match the changed content. .NET Core ignores that, .NET Framework normally, too (not for files in the GAC and for programs that enforce the check).");
			sb.Append("dnSpy still shows the original file with the edits in memory. Use open_assembly on the new file to verify it.");
			return sb.ToString();
		}

		static void Configure(ModuleWriterOptionsBase options, bool preserveTokens) {
			if (preserveTokens)
				options.MetadataOptions.Flags |= MetadataFlags.PreserveAll;
			options.WritePdb = false;
		}
	}
}
