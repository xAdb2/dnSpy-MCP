using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using DnSpyMcp.Core;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Tools {
	/// <summary>Cross references: who uses what, call lists, type hierarchies, virtual slots.</summary>
	[ToolOrder(50)]
	sealed class XrefTools : ToolSet {
		sealed class Site {
			public MethodDef Method;
			public LoadedModule Module;
			public readonly List<string> Where = new List<string>();
			public int Count;
		}

		/// <summary>Collects reference sites grouped by the method that contains them, in metadata order.</summary>
		sealed class SiteList {
			readonly Dictionary<MethodDef, Site> byMethod = new Dictionary<MethodDef, Site>();
			public readonly List<Site> Sites = new List<Site>();
			public int Total;

			public void Add(MethodDef method, LoadedModule module, string where) {
				if (!byMethod.TryGetValue(method, out var site)) {
					byMethod[method] = site = new Site { Method = method, Module = module };
					Sites.Add(site);
				}
				site.Count++;
				Total++;
				if (site.Where.Count < 6)
					site.Where.Add(where);
			}
		}

		string Row(Site site, bool multi) {
			var sb = new StringBuilder();
			sb.Append(Fmt.Token(site.Method)).Append("  ").Append(Fmt.FullSignature(S, site.Method)).Append("    ").Append(string.Join(", ", site.Where));
			if (site.Count > site.Where.Count)
				sb.Append(" (+").Append(site.Count - site.Where.Count).Append(" more)");
			if (multi)
				sb.Append("  [").Append(site.Module.FileName).Append(']');
			return sb.ToString();
		}

		/// <summary>
		/// Where to look for uses of <paramref name="target"/>: the application's modules that can reference it (always
		/// including its own module unless that is a framework library), plus framework libraries on request.
		/// </summary>
		List<LoadedModule> ReferenceScope(IMemberDef target, string inAssembly, bool includeReferences) {
			if (!string.IsNullOrWhiteSpace(inAssembly))
				return S.Workspace.Scope(inAssembly, true);
			var all = Analysis.ReferencingModules(S.Workspace, target.Module);
			if (includeReferences)
				return all;
			var app = all.Where(m => !m.IsFramework).ToList();
			return app.Count > 0 ? app : all;
		}

		static string ScopeText(List<LoadedModule> scope) =>
			scope.Count == 1 ? scope[0].FileName : scope.Count + " modules (" + string.Join(", ", scope.Take(6).Select(m => m.FileName)) + (scope.Count > 6 ? ", …" : "") + ")";

		static string FieldAccess(Code code) {
			switch (code) {
			case Code.Stfld: case Code.Stsfld: return "write";
			case Code.Ldflda: case Code.Ldsflda: return "address";
			case Code.Ldtoken: return "ldtoken";
			default: return "read";
			}
		}

		[McpTool("find_references", "Finds where a method, field, property, event or type is used across the loaded assemblies ('who calls this?', 'who writes this field?', 'who derives from this type?'). For a virtual method, calls made through the base or interface declaration of the same slot are included. One row per referencing method, with the IL offsets.",
			Title = "Find references", Kind = ToolKind.Read)]
		string FindReferences(
			[Desc("What to look for: 'Ns.Type::Member', 'Ns.Type' or a token.")] string target,
			[Desc("Assembly that contains the target. Optional when unambiguous.")] string assembly = null,
			[Desc("Only search inside this assembly. Default: every application assembly that can reference the target.")] string inAssembly = null,
			[Desc("Also search framework libraries (mscorlib, System.*, …). Default false.")] bool includeReferences = false,
			[Desc("For virtual methods, also match calls through other declarations of the same slot. Default true.")] bool includeVirtual = true,
			[Desc("0-based index of the first result.")] int offset = 0,
			[Desc("Maximum number of rows.")] int limit = 100,
			ToolContext context = null) {
			var member = S.Workspace.GetMember(assembly, target);
			var scope = ReferenceScope(member, inAssembly, includeReferences);
			bool multi = scope.Count > 1;
			var header = new StringBuilder();
			using (S.Documents.DisableAssemblyLoad()) {
				List<string> rows;
				switch (member) {
				case TypeDef type:
					rows = TypeReferences(type, scope, multi, context, header);
					break;
				case FieldDef field:
					rows = FieldReferences(field, scope, multi, context, header);
					break;
				case MethodDef method:
					rows = MethodReferences(new[] { Tuple.Create(method, string.Empty) }, scope, multi, includeVirtual, context, header, member);
					break;
				case PropertyDef property:
					rows = MethodReferences(new[] { Tuple.Create(property.GetMethod, "get"), Tuple.Create(property.SetMethod, "set") }.Concat(property.OtherMethods.Select(o => Tuple.Create(o, "other"))),
						scope, multi, includeVirtual, context, header, member);
					break;
				case EventDef ev:
					rows = MethodReferences(new[] { Tuple.Create(ev.AddMethod, "add"), Tuple.Create(ev.RemoveMethod, "remove"), Tuple.Create(ev.InvokeMethod, "raise") },
						scope, multi, includeVirtual, context, header, member);
					break;
				default:
					throw new ToolException("References to a " + Workspace.KindName(member) + " are not supported.");
				}
				header.Append("\nSearched ").Append(ScopeText(scope)).Append('.');
				return Pager.Items(rows, offset, limit, "rows", header.ToString());
			}
		}

		List<string> MethodReferences(IEnumerable<Tuple<MethodDef, string>> wanted, List<LoadedModule> scope, bool multi, bool includeVirtual, ToolContext context, StringBuilder header, IMemberDef shown) {
			var roles = new Dictionary<MethodDef, string>();
			var primary = new HashSet<MethodDef>();
			foreach (var w in wanted) {
				if (w.Item1 == null)
					continue;
				primary.Add(w.Item1);
				roles[w.Item1] = w.Item2;
			}
			if (primary.Count == 0)
				throw new ToolException(Fmt.FullSignature(S, shown) + " has no accessor methods.");

			// A callvirt names a declaration, not the body that runs: calls through what the target overrides or implements
			// can land in it, and calls bound to its overrides belong to the same slot.
			var declarations = new List<MethodDef>();
			var overriders = new List<MethodDef>();
			if (includeVirtual) {
				var modules = scope.Select(m => m.Module).Concat(primary.Select(p => p.Module)).Distinct().ToList();
				foreach (var p in primary.ToList()) {
					foreach (var up in Analysis.Overridden(p)) {
						if (!roles.ContainsKey(up)) {
							roles[up] = roles[p];
							declarations.Add(up);
						}
					}
					foreach (var down in Analysis.Overriders(p, modules)) {
						if (!roles.ContainsKey(down)) {
							roles[down] = roles[p];
							overriders.Add(down);
						}
					}
				}
			}
			var names = new HashSet<UTF8String>(roles.Keys.Select(m => m.Name));

			var sites = new SiteList();
			foreach (var lm in scope) {
				foreach (var type in lm.Module.GetTypes()) {
					context.Cancellation.ThrowIfCancellationRequested();
					foreach (var method in type.Methods) {
						foreach (var instr in Analysis.Instructions(method)) {
							if (!(instr.Operand is IMethod operand) || !names.Contains(operand.Name))
								continue;
							var resolved = Analysis.SafeResolve(operand);
							if (resolved == null || !roles.TryGetValue(resolved, out var role))
								continue;
							var where = Fmt.IL(instr.Offset) + " " + instr.OpCode.Name;
							if (role.Length > 0)
								where += " (" + role + ")";
							if (!primary.Contains(resolved))
								where += " → " + resolved.DeclaringType?.Name + "::" + resolved.Name;
							sites.Add(method, lm, where);
						}
					}
				}
			}

			header.Append(sites.Total).Append(" reference(s) in ").Append(sites.Sites.Count).Append(" method(s) to ").Append(Fmt.Describe(S, shown)).Append("  [").Append(Workspace.Label(shown.Module)).Append(']');
			string Names(List<MethodDef> list) => string.Join(", ", list.Take(8).Select(m => Workspace.TypeName(m.DeclaringType) + "::" + m.Name)) + (list.Count > 8 ? ", …" : "");
			if (declarations.Count > 0)
				header.Append("\nIncludes calls through the declarations it overrides/implements (they can dispatch here): ").Append(Names(declarations));
			if (overriders.Count > 0)
				header.Append("\nIncludes calls bound to its overrides: ").Append(Names(overriders));
			return sites.Sites.Select(s => Row(s, multi)).ToList();
		}

		List<string> FieldReferences(FieldDef field, List<LoadedModule> scope, bool multi, ToolContext context, StringBuilder header) {
			var sites = new SiteList();
			int reads = 0, writes = 0;
			foreach (var lm in scope) {
				foreach (var type in lm.Module.GetTypes()) {
					context.Cancellation.ThrowIfCancellationRequested();
					foreach (var method in type.Methods) {
						foreach (var instr in Analysis.Instructions(method)) {
							if (!(instr.Operand is IField operand) || !operand.IsField || operand.Name != field.Name)
								continue;
							if (Analysis.SafeResolve(operand) != field)
								continue;
							var access = FieldAccess(instr.OpCode.Code);
							if (access == "write")
								writes++;
							else
								reads++;
							sites.Add(method, lm, Fmt.IL(instr.Offset) + " " + access);
						}
					}
				}
			}
			header.Append(sites.Total).Append(" reference(s) (").Append(writes).Append(" write, ").Append(reads).Append(" read/address) in ").Append(sites.Sites.Count)
				.Append(" method(s) to ").Append(Fmt.Describe(S, field)).Append("  [").Append(Workspace.Label(field.Module)).Append(']');
			if (field.HasConstant)
				header.Append("\nNote: this is a compile-time constant; compilers inline its value, so uses usually leave no reference.");
			return sites.Sites.Select(s => Row(s, multi)).ToList();
		}

		List<string> TypeReferences(TypeDef type, List<LoadedModule> scope, bool multi, ToolContext context, StringBuilder header) {
			var derived = new List<string>();
			var signatures = new List<string>();
			var attributes = new List<string>();
			var sites = new SiteList();
			string Suffix(LoadedModule lm) => multi ? "  [" + lm.FileName + "]" : string.Empty;

			bool HasAttribute(IHasCustomAttribute provider) {
				if (!provider.HasCustomAttributes)
					return false;
				foreach (var ca in provider.CustomAttributes) {
					if (Analysis.Is(ca.AttributeType, type))
						return true;
				}
				return false;
			}

			foreach (var lm in scope) {
				foreach (var t in lm.Module.GetTypes()) {
					context.Cancellation.ThrowIfCancellationRequested();
					if (t == type)
						continue;
					if (Analysis.Is(t.BaseType, type))
						derived.Add(Fmt.Token(t) + "  " + Fmt.Modifiers(t) + " " + Workspace.TypeName(t) + "  (derives from it)" + Suffix(lm));
					else if (t.Interfaces.Any(i => Analysis.Is(i.Interface, type)))
						derived.Add(Fmt.Token(t) + "  " + Fmt.Modifiers(t) + " " + Workspace.TypeName(t) + "  (implements it)" + Suffix(lm));
					if (HasAttribute(t))
						attributes.Add(Fmt.Describe(S, t) + Suffix(lm));

					foreach (var f in t.Fields) {
						if (Analysis.Mentions(f.FieldSig?.Type, type))
							signatures.Add(Fmt.Describe(S, f) + Suffix(lm));
						if (HasAttribute(f))
							attributes.Add(Fmt.Describe(S, f) + Suffix(lm));
					}
					foreach (var m in t.Methods) {
						var sig = m.MethodSig;
						if (sig != null && (Analysis.Mentions(sig.RetType, type) || sig.Params.Any(p => Analysis.Mentions(p, type))))
							signatures.Add(Fmt.Describe(S, m) + Suffix(lm));
						if (HasAttribute(m))
							attributes.Add(Fmt.Describe(S, m) + Suffix(lm));
						if (m.DeclaringType == type)
							continue;
						CilBody body;
						try { body = m.Body; } catch (Exception) { body = null; }
						if (body == null)
							continue;
						foreach (var local in body.Variables) {
							if (Analysis.Mentions(local.Type, type)) {
								sites.Add(m, lm, "local V_" + local.Index);
								break;
							}
						}
						foreach (var instr in body.Instructions) {
							switch (instr.Operand) {
							case ITypeDefOrRef tdr:
								if (Analysis.Is(tdr, type))
									sites.Add(m, lm, Fmt.IL(instr.Offset) + " " + instr.OpCode.Name);
								break;
							case IMemberRef mr when mr.DeclaringType != null:
								if (Analysis.Is(mr.DeclaringType, type))
									sites.Add(m, lm, Fmt.IL(instr.Offset) + " " + instr.OpCode.Name + " " + mr.Name);
								break;
							}
						}
					}
				}
			}

			header.Append("Uses of ").Append(Fmt.Describe(S, type)).Append("  [").Append(Workspace.Label(type.Module)).Append("]: ").Append(derived.Count).Append(" derived/implementing, ")
				.Append(signatures.Count).Append(" in signatures, ").Append(sites.Sites.Count).Append(" methods use it in code, ").Append(attributes.Count).Append(" as attribute");
			var rows = new List<string>();
			void Section(string title, List<string> items) {
				if (items.Count == 0)
					return;
				rows.Add("-- " + title + " (" + items.Count + ")");
				rows.AddRange(items);
			}
			Section("derived types and implementers", derived);
			Section("fields and methods with it in their signature", signatures);
			Section("methods using it in code", sites.Sites.Select(s => Row(s, multi)).ToList());
			Section("applied as attribute to", attributes);
			return rows;
		}

		// ---- outgoing references ------------------------------------------------------------

		[McpTool("get_method_calls", "What one method uses, straight from its IL: the methods it calls, the fields it reads and writes, its string literals and the types it instantiates or casts to. A fast way to understand a method or walk a call graph without decompiling.",
			Title = "Get method calls", Kind = ToolKind.Read)]
		string GetMethodCalls(
			[Desc("Method: 'Ns.Type::Method' or a MethodDef token ('0x06000012').")] string method,
			[Desc("Assembly that contains it. Optional when unambiguous.")] string assembly = null) {
			var m = S.Workspace.GetMethod(assembly, method);
			var instrs = Analysis.Instructions(m);
			var sb = new StringBuilder();
			sb.Append(Fmt.Describe(S, m)).Append("  [").Append(Workspace.Label(m.Module)).AppendLine("]");
			if (instrs.Count == 0) {
				sb.Append("(no IL body)");
				return sb.ToString();
			}

			var calls = new List<KeyValuePair<string, List<string>>>();
			var callIndex = new Dictionary<string, List<string>>(StringComparer.Ordinal);
			var fields = new List<KeyValuePair<string, List<string>>>();
			var fieldIndex = new Dictionary<string, List<string>>(StringComparer.Ordinal);
			var strings = new List<string>();
			var types = new List<KeyValuePair<string, List<string>>>();
			var typeIndex = new Dictionary<string, List<string>>(StringComparer.Ordinal);

			void Note(List<KeyValuePair<string, List<string>>> list, Dictionary<string, List<string>> index, string key, string how) {
				if (!index.TryGetValue(key, out var uses)) {
					index[key] = uses = new List<string>();
					list.Add(new KeyValuePair<string, List<string>>(key, uses));
				}
				uses.Add(how);
			}

			string Origin(IMemberRef reference, IMemberDef resolved) {
				if (resolved != null)
					return resolved.Module == m.Module ? string.Empty : "  [" + Workspace.Label(resolved.Module) + "]";
				var scopeName = (reference.DeclaringType ?? reference as ITypeDefOrRef)?.DefinitionAssembly?.Name;
				return "  [" + (UTF8String.IsNullOrEmpty(scopeName) ? "?" : scopeName.String) + ", not loaded]";
			}

			using (S.Documents.DisableAssemblyLoad()) {
				foreach (var instr in instrs) {
					switch (instr.Operand) {
					case string str:
						strings.Add(Fmt.IL(instr.Offset) + "  " + Fmt.Literal(str, 300));
						break;
					case IMethod operand when operand.IsMethod || operand is MethodSpec: {
						var def = Analysis.SafeResolve(operand);
						// Show the instantiated reference (generic arguments) but the definition's token when it is loaded.
						var key = (def != null ? Fmt.Token(def) : Fmt.Token(operand) + "*") + "  " + Fmt.FullSignature(S, operand, def) + Origin(operand, def);
						Note(calls, callIndex, key, instr.OpCode.Name);
						break;
					}
					case IField operand when operand.IsField: {
						var def = Analysis.SafeResolve(operand);
						var key = (def != null ? Fmt.Token(def) : Fmt.Token(operand) + "*") + "  " + Fmt.FullSignature(S, operand) + Origin(operand, def);
						Note(fields, fieldIndex, key, FieldAccess(instr.OpCode.Code));
						break;
					}
					case ITypeDefOrRef operand: {
						var def = Analysis.SafeResolve(operand);
						var key = (def != null ? Fmt.Token(def) : Fmt.Token(operand) + "*") + "  " + Workspace.TypeName(operand) + Origin(operand, def);
						Note(types, typeIndex, key, instr.OpCode.Name);
						break;
					}
					}
				}
			}

			string Uses(List<string> uses) => string.Join(", ", uses.GroupBy(u => u).Select(g => g.Count() == 1 ? g.Key : g.Key + " ×" + g.Count()));
			void Section(string title, List<KeyValuePair<string, List<string>>> list) {
				if (list.Count == 0)
					return;
				sb.Append(title).Append(" (").Append(list.Count).AppendLine("):");
				foreach (var item in list)
					sb.Append("  ").Append(item.Key).Append("    ").AppendLine(Uses(item.Value));
			}
			Section("calls", calls);
			Section("fields", fields);
			if (strings.Count > 0) {
				sb.Append("strings (").Append(strings.Count).AppendLine("):");
				foreach (var str in strings)
					sb.Append("  ").AppendLine(str);
			}
			Section("types", types);
			if (calls.Count + fields.Count + strings.Count + types.Count == 0)
				sb.AppendLine("(the method references nothing: no calls, fields, strings or types)");
			else if (sb.ToString().Contains("*  "))
				sb.AppendLine("(* = token of a reference in this module; its defining assembly is not loaded, open it to follow the call)");
			return Pager.Truncate(sb.ToString().TrimEnd());
		}

		// ---- hierarchy ----------------------------------------------------------------------

		[McpTool("get_type_hierarchy", "Shows where a type sits: its base class chain, all interfaces it implements (including inherited ones) and the types that derive from or implement it in the loaded assemblies.",
			Title = "Get type hierarchy", Kind = ToolKind.Read)]
		string GetTypeHierarchy(
			[Desc("Type full name, unique simple name, or TypeDef token.")] string type,
			[Desc("Assembly that contains it. Optional when unambiguous.")] string assembly = null,
			[Desc("Also look for derived types in framework libraries (mscorlib, System.*, …). Default false.")] bool includeReferences = false,
			ToolContext context = null) {
			var t = S.Workspace.GetType(assembly, type);
			var sb = new StringBuilder();
			sb.Append(Fmt.Token(t)).Append("  ").Append(Fmt.Modifiers(t)).Append(' ').Append(Workspace.TypeName(t)).Append("  [").Append(Workspace.Label(t.Module)).AppendLine("]");
			using (S.Documents.DisableAssemblyLoad()) {
				sb.AppendLine("base types:");
				int depth = 1;
				var seen = new HashSet<TypeDef> { t };
				for (var current = t.BaseType; current != null && depth < 64; depth++) {
					var resolved = Analysis.SafeResolve(current);
					sb.Append(' ', depth * 2).Append(Workspace.TypeName(current));
					if (resolved != null)
						sb.Append("  ").Append(Fmt.Token(resolved)).Append("  [").Append(Workspace.Label(resolved.Module)).Append(']');
					else
						sb.Append("  [").Append(current.DefinitionAssembly?.Name).Append(", not loaded]");
					sb.AppendLine();
					if (resolved == null || !seen.Add(resolved))
						break;
					current = resolved.BaseType;
				}
				if (t.BaseType == null)
					sb.AppendLine(t.IsInterface ? "  (interface)" : "  (none)");

				var interfaces = new List<string>();
				var direct = new HashSet<string>(t.Interfaces.Where(i => i.Interface != null).Select(i => i.Interface.FullName), StringComparer.Ordinal);
				foreach (var i in t.Interfaces) {
					if (i.Interface != null)
						interfaces.Add(Workspace.TypeName(i.Interface));
				}
				foreach (var parent in Analysis.BaseTypesAndInterfaces(t)) {
					if (parent.IsInterface && !direct.Contains(parent.FullName))
						interfaces.Add(Workspace.TypeName(parent) + " (inherited)");
				}
				if (interfaces.Count > 0) {
					sb.Append("interfaces (").Append(interfaces.Count).AppendLine("):");
					foreach (var i in interfaces.Distinct())
						sb.Append("  ").AppendLine(i);
				}

				var scope = ReferenceScope(t, null, includeReferences);
				var children = new Dictionary<TypeDef, List<TypeDef>>();
				foreach (var lm in scope) {
					foreach (var candidate in lm.Module.GetTypes()) {
						context.Cancellation.ThrowIfCancellationRequested();
						if (candidate.BaseType == null && candidate.Interfaces.Count == 0)
							continue;
						var parents = new List<ITypeDefOrRef>();
						if (candidate.BaseType != null)
							parents.Add(candidate.BaseType);
						parents.AddRange(candidate.Interfaces.Where(i => i.Interface != null).Select(i => i.Interface));
						foreach (var p in parents) {
							// Only resolve what can lead to the type we are asked about: same name, or a type in scope.
							var resolved = p is TypeDef direct2 ? direct2 : (p.ScopeType != null ? Analysis.SafeResolve(p.ScopeType) : null);
							if (resolved == null)
								continue;
							if (!children.TryGetValue(resolved, out var list))
								children[resolved] = list = new List<TypeDef>();
							list.Add(candidate);
						}
					}
				}
				int printed = 0;
				var visited = new HashSet<TypeDef>();
				void Print(TypeDef parent, int level) {
					if (!children.TryGetValue(parent, out var list))
						return;
					foreach (var child in list.OrderBy(c => c.FullName, StringComparer.Ordinal)) {
						if (!visited.Add(child) || printed >= 400)
							continue;
						printed++;
						sb.Append(' ', level * 2).Append(Fmt.Token(child)).Append("  ").Append(Fmt.Modifiers(child)).Append(' ').Append(Workspace.TypeName(child))
							.Append("  [").Append(Workspace.Label(child.Module)).AppendLine("]");
						Print(child, level + 1);
					}
				}
				var before = sb.Length;
				sb.AppendLine(t.IsInterface ? "implemented by / extended by:" : "derived types:");
				Print(t, 1);
				if (printed == 0) {
					sb.Length = before;
					sb.AppendLine((t.IsInterface ? "implemented by: " : "derived types: ") + "none in " + scope.Count + " searched module(s)");
				}
				else if (printed >= 400)
					sb.AppendLine("  … (truncated at 400)");
			}
			return sb.ToString().TrimEnd();
		}

		[McpTool("find_implementations", "For a virtual, abstract or interface method: lists every method in the same virtual slot — the declaration(s) it overrides or implements and all overrides and implementations in the loaded assemblies, including explicit interface implementations. Use it to see what a callvirt can actually reach.",
			Title = "Find implementations and overrides", Kind = ToolKind.Read)]
		string FindImplementations(
			[Desc("Method: 'Ns.Type::Method' or a MethodDef token.")] string method,
			[Desc("Assembly that contains it. Optional when unambiguous.")] string assembly = null,
			[Desc("Also search framework libraries (mscorlib, System.*, …). Default false.")] bool includeReferences = false,
			ToolContext context = null) {
			var m = S.Workspace.GetMethod(assembly, method);
			var sb = new StringBuilder();
			sb.Append(Fmt.Describe(S, m)).Append("  [").Append(Workspace.Label(m.Module)).AppendLine("]");
			if (!m.IsVirtual) {
				sb.Append("This method is not virtual: calls to it always run this body. (").Append(Fmt.Modifiers(m)).Append(')');
				return sb.ToString();
			}
			using (S.Documents.DisableAssemblyLoad()) {
				// The slot can start in a base assembly: search everything that can see the root declarations.
				var roots = new List<MethodDef> { m };
				roots.AddRange(Analysis.Overridden(m));
				var scope = new List<LoadedModule>();
				foreach (var root in roots) {
					foreach (var lm in ReferenceScope(root, null, includeReferences)) {
						if (!scope.Any(x => x.Module == lm.Module))
							scope.Add(lm);
					}
				}
				var modules = scope.Select(a => a.Module).Concat(new[] { m.Module }).Distinct().ToList();
				var group = Analysis.VirtualGroup(m, modules);
				foreach (var root in roots)
					group.Add(root);

				// Explicit implementations (.override) have their own names, so they are found through MethodImpl records.
				var explicitImpls = new List<MethodDef>();
				foreach (var module in modules) {
					foreach (var type in module.GetTypes()) {
						context.Cancellation.ThrowIfCancellationRequested();
						foreach (var candidate in type.Methods) {
							if (!candidate.HasOverrides || group.Contains(candidate))
								continue;
							foreach (var o in candidate.Overrides) {
								var declaration = Analysis.SafeResolve(o.MethodDeclaration);
								if (declaration != null && group.Contains(declaration)) {
									explicitImpls.Add(candidate);
									break;
								}
							}
						}
					}
				}

				string Role(MethodDef g) {
					if (g.DeclaringType.IsInterface)
						return "interface declaration";
					if (g.IsAbstract)
						return "abstract";
					if (g.IsNewSlot)
						return g.IsFinal ? "implementation (sealed)" : "virtual (introduces or implements the slot)";
					return g.IsFinal ? "sealed override" : "override";
				}

				var ordered = group.OrderBy(g => g.DeclaringType.IsInterface ? 0 : g.IsNewSlot ? 1 : 2).ThenBy(g => g.DeclaringType.FullName, StringComparer.Ordinal).ToList();
				sb.Append("same virtual slot (").Append(ordered.Count + explicitImpls.Count).AppendLine("):");
				foreach (var g in ordered) {
					sb.Append("  ").Append(Fmt.Token(g)).Append("  ").Append(Fmt.FullSignature(S, g)).Append("    // ").Append(Role(g)).Append(g.HasBody ? ", IL " + MetadataTools.CodeSize(g) + " bytes" : ", no body")
						.Append(g == m ? "  ← this one" : string.Empty).Append("  [").Append(Workspace.Label(g.Module)).AppendLine("]");
				}
				foreach (var g in explicitImpls)
					sb.Append("  ").Append(Fmt.Token(g)).Append("  ").Append(Fmt.FullSignature(S, g)).Append("    // explicit interface implementation  [").Append(Workspace.Label(g.Module)).AppendLine("]");

				sb.Append("Searched ").Append(ScopeText(scope)).AppendLine(".");
			}
			return sb.ToString().TrimEnd();
		}
	}
}
