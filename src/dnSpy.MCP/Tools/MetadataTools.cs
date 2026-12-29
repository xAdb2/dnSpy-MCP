using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Resources;
using dnlib.IO;
using dnSpy.Contracts.Decompiler;
using DnSpyMcp.Core;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Tools {
	/// <summary>Structure of an assembly: summary, namespaces, types, members, resources.</summary>
	[ToolOrder(20)]
	sealed class MetadataTools : ToolSet {
		// ---- assembly -----------------------------------------------------------------------

		static readonly string[] obfuscatorMarkers = {
			"ConfusedByAttribute", "ConfuserVersion", "DotfuscatorAttribute", "ObfuscatedByGoliath", "PoweredByAttribute", "SmartAssembly",
			"YanoAttribute", "ZYXDNGuarder", "NineRays.Obfuscator", "BabelAttribute", "BabelObfuscatorAttribute", "EMyPID_8234_", "SecureTeam.Attributes",
			"CryptoObfuscator", "ObfuscationAttribute", "DotNetPatcherObfuscatorAttribute", "Xenocode.Client.Attributes", "NETGuard", "AgileDotNetRT",
			"ProtectedByAttribute", "VMProtect", "KoiVM", "Eziriz", "ILProtector", "Macrobject.Obfuscator", "CodeWallTrialVersion", "Sixxpack",
			"MaxtoCodeAttribute", "dotNetProtector", "DeepSea", "Spices.Net",
		};

		static bool LooksObfuscated(string name) {
			if (string.IsNullOrEmpty(name))
				return true;
			if (name.Length <= 2 && !char.IsUpper(name[0]))
				return true;
			foreach (char c in name) {
				if (c < 0x20 || c == 0x7F)
					return true;
				// private use, specials, unassigned-looking ranges, RTL/zero-width tricks
				if ((c >= 0xE000 && c <= 0xF8FF) || (c >= 0x200B && c <= 0x200F) || (c >= 0x202A && c <= 0x202E) || c >= 0xFFF0)
					return true;
				var cat = char.GetUnicodeCategory(c);
				if (cat == UnicodeCategory.OtherNotAssigned || cat == UnicodeCategory.Control || cat == UnicodeCategory.Format || cat == UnicodeCategory.Surrogate)
					return true;
			}
			return false;
		}

		[McpTool("get_assembly_info", "Summary of one assembly: identity, target framework, architecture, entry point, module initializer, references, P/Invoke modules, resources, assembly attributes and obfuscation hints. Start here after open_assembly.",
			Title = "Get assembly info", Kind = ToolKind.Read)]
		string GetAssemblyInfo(
			[Desc("Assembly name, file name or path. Optional when only one assembly is open.")] string assembly = null) {
			var doc = S.Workspace.GetDocument(assembly);
			var module = doc.ModuleDef;
			var sb = new StringBuilder();
			if (module == null) {
				sb.Append(Workspace.DisplayName(doc)).AppendLine(" is not a .NET module (native PE or unknown file). The decompiler tools do not apply.");
				if (!string.IsNullOrEmpty(doc.Filename))
					sb.Append("Path: ").AppendLine(doc.Filename);
				return sb.ToString().TrimEnd();
			}

			var asm = doc.AssemblyDef;
			sb.Append(Workspace.DisplayName(doc)).Append(" — ").AppendLine(asm != null ? asm.FullName : "(netmodule, no assembly manifest)");
			sb.Append("Path: ").AppendLine(string.IsNullOrEmpty(doc.Filename) ? "(in memory)" : doc.Filename);
			foreach (var m in Workspace.ModulesOf(doc)) {
				sb.Append("Module: ").Append(m.Name).Append("  MVID ").Append(m.Mvid?.ToString() ?? "?").Append("  ").Append(SessionTools.ModuleKindName(m))
					.Append(", ").Append(SessionTools.Architecture(m)).Append(", runtime ").Append(m.RuntimeVersion).AppendLine();
			}
			sb.Append("Target framework: ").AppendLine(SessionTools.TargetFramework(module));

			var flags = new List<string>();
			flags.Add(module.IsILOnly ? "IL only" : "mixed mode (contains native code)");
			if (module.IsStrongNameSigned)
				flags.Add("strong-name signed");
			if (asm != null && !asm.PublicKey.IsNullOrEmpty)
				flags.Add("public key token " + asm.PublicKeyToken);
			if (module is ModuleDefMD md) {
				try {
					var pe = md.Metadata.PEImage;
					var stamp = pe.ImageNTHeaders.FileHeader.TimeDateStamp;
					flags.Add("PE timestamp 0x" + stamp.ToString("X8") + " (" + new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(stamp).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC if not deterministic)");
					flags.Add(pe.ImageSectionHeaders.Count + " sections: " + string.Join(" ", pe.ImageSectionHeaders.Select(s => s.DisplayName)));
				}
				catch (Exception) {
				}
			}
			if (!string.IsNullOrEmpty(doc.Filename)) {
				try { flags.Add(Fmt.Size(new FileInfo(doc.Filename).Length)); } catch (Exception) { }
			}
			sb.Append("PE: ").AppendLine(string.Join("; ", flags));

			var ep = module.EntryPoint;
			if (ep != null)
				sb.Append("Entry point: ").Append(Fmt.Token(ep)).Append("  ").AppendLine(Fmt.FullSignature(S, ep));
			else if (module.NativeEntryPoint != 0)
				sb.Append("Entry point: native, RVA 0x").AppendLine(((uint)module.NativeEntryPoint).ToString("X8"));
			var cctor = module.GlobalType?.FindStaticConstructor();
			if (cctor != null)
				sb.Append("Module initializer: ").Append(Fmt.Token(cctor)).AppendLine("  <Module>::.cctor  (runs before everything else; packers and obfuscators hook here)");

			int types = 0, methods = 0, fields = 0, weird = 0, named = 0;
			var namespaces = new HashSet<string>(StringComparer.Ordinal);
			var markers = new SortedSet<string>(StringComparer.Ordinal);
			foreach (var m in Workspace.ModulesOf(doc)) {
				foreach (var type in m.GetTypes()) {
					types++;
					methods += type.Methods.Count;
					fields += type.Fields.Count;
					if (!type.IsNested)
						namespaces.Add(type.Namespace);
					if (!type.IsGlobalModuleType && !type.Name.StartsWith("<")) {
						named++;
						if (LooksObfuscated(type.Name))
							weird++;
					}
					var full = type.FullName;
					foreach (var marker in obfuscatorMarkers) {
						if (full.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
							markers.Add(full);
					}
				}
			}
			sb.Append("Contents: ").Append(types).Append(" types in ").Append(namespaces.Count).Append(" namespaces, ").Append(methods).Append(" methods, ")
				.Append(fields).Append(" fields, ").Append(module.Resources.Count).AppendLine(" resources");

			var refs = module.GetAssemblyRefs().OrderBy(r => r.Name.String, StringComparer.OrdinalIgnoreCase).ToList();
			sb.Append("Assembly references (").Append(refs.Count).Append("): ").AppendLine(refs.Count == 0 ? "none" : string.Join(", ", refs.Select(r => r.Name + " " + r.Version)));

			var pinvoke = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (var type in module.GetTypes()) {
				foreach (var method in type.Methods) {
					var map = method.ImplMap;
					if (map?.Module != null) {
						pinvoke.TryGetValue(map.Module.Name, out int n);
						pinvoke[map.Module.Name] = n + 1;
					}
				}
			}
			if (pinvoke.Count > 0)
				sb.Append("P/Invoke modules: ").AppendLine(string.Join(", ", pinvoke.Select(p => p.Key + " (" + p.Value + ")")));

			if (asm != null && asm.CustomAttributes.Count > 0) {
				sb.AppendLine("Assembly attributes:");
				foreach (var ca in asm.CustomAttributes.Take(40))
					sb.Append("  ").AppendLine(FormatAttribute(ca));
				if (asm.CustomAttributes.Count > 40)
					sb.Append("  … ").Append(asm.CustomAttributes.Count - 40).AppendLine(" more");
			}

			var hints = new List<string>();
			if (markers.Count > 0)
				hints.Add("obfuscator marker types: " + string.Join(", ", markers.Take(6)));
			if (named >= 10 && weird * 100 / named >= 30)
				hints.Add(weird * 100 / named + "% of type names look machine-generated (renamed symbols)");
			if (!module.IsILOnly)
				hints.Add("mixed-mode image (native stub or packer)");
			if (cctor != null && cctor.HasBody && cctor.Body.Instructions.Count > 0)
				hints.Add("<Module>::.cctor has code (" + cctor.Body.Instructions.Count + " instructions)");
			if (hints.Count > 0) {
				sb.AppendLine("Obfuscation hints:");
				foreach (var h in hints)
					sb.Append("  - ").AppendLine(h);
			}
			return sb.ToString().TrimEnd();
		}

		internal static string FormatAttribute(CustomAttribute ca) {
			var sb = new StringBuilder("[");
			var name = ca.AttributeType?.Name?.String ?? "?";
			if (name.EndsWith("Attribute", StringComparison.Ordinal) && name.Length > 9)
				name = name.Substring(0, name.Length - 9);
			sb.Append(name);
			var args = new List<string>();
			try {
				foreach (var a in ca.ConstructorArguments)
					args.Add(FormatCAValue(a.Value));
				foreach (var n in ca.NamedArguments)
					args.Add(n.Name + " = " + FormatCAValue(n.Argument.Value));
			}
			catch (Exception) {
				args.Add("?");
			}
			if (args.Count > 0)
				sb.Append('(').Append(string.Join(", ", args)).Append(')');
			sb.Append(']');
			return sb.ToString();
		}

		static string FormatCAValue(object value) {
			switch (value) {
			case null: return "null";
			case UTF8String u: return Fmt.Literal(u.String, 120);
			case string s: return Fmt.Literal(s, 120);
			case TypeSig t: return "typeof(" + t.FullName + ")";
			case CAArgument inner: return FormatCAValue(inner.Value);
			case IList<CAArgument> list: return "{" + string.Join(", ", list.Take(16).Select(a => FormatCAValue(a.Value))) + (list.Count > 16 ? ", …" : "") + "}";
			default: return Fmt.Constant(value);
			}
		}

		// ---- namespaces & types -------------------------------------------------------------

		[McpTool("list_namespaces", "Lists the namespaces of an assembly with the number of types in each.",
			Title = "List namespaces", Kind = ToolKind.Read)]
		string ListNamespaces(
			[Desc("Assembly name, file name or path. Optional when only one assembly is open.")] string assembly = null) {
			var doc = S.Workspace.GetDocument(assembly);
			var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
			foreach (var module in Workspace.ModulesOf(doc)) {
				foreach (var type in module.Types) {
					counts.TryGetValue(type.Namespace, out int n);
					counts[type.Namespace] = n + 1;
				}
			}
			var rows = counts.Select(c => (c.Key.Length == 0 ? "(global namespace)" : c.Key) + "  (" + c.Value + " types)").ToList();
			return Pager.Items(rows, 0, 2000, "namespaces", Workspace.DisplayName(doc) + ": " + rows.Count + " namespaces (top-level types only; nested types are listed by get_type)");
		}

		static string BaseList(TypeDef type) {
			var parts = new List<string>();
			var baseType = type.BaseType;
			if (baseType != null) {
				var full = baseType.FullName;
				if (full != "System.Object" && full != "System.ValueType" && full != "System.Enum" && full != "System.MulticastDelegate")
					parts.Add(Workspace.TypeName(baseType));
			}
			foreach (var i in type.Interfaces) {
				if (i.Interface != null)
					parts.Add(Workspace.TypeName(i.Interface));
			}
			return parts.Count == 0 ? string.Empty : " : " + string.Join(", ", parts);
		}

		[McpTool("list_types", "Lists the types of an assembly (token, kind, full name, base types, member counts), optionally restricted to a namespace or a name filter.",
			Title = "List types", Kind = ToolKind.Read)]
		string ListTypes(
			[Desc("Assembly name, file name or path. Optional when only one assembly is open.")] string assembly = null,
			[Desc("Only this namespace ('' = global namespace). End with '.*' to include sub-namespaces, e.g. 'App.Net.*'.")] string @namespace = null,
			[Desc("Only types whose full name contains this text (case-insensitive).")] string filter = null,
			[Desc("Include nested types (compiler-generated closures, enumerators etc.). Default false.")] bool includeNested = false,
			[Desc("0-based index of the first entry to return.")] int offset = 0,
			[Desc("Maximum number of entries.")] int limit = 200) {
			var doc = S.Workspace.GetDocument(assembly);
			string nsExact = null, nsPrefix = null;
			if (@namespace != null) {
				var ns = @namespace.Trim();
				if (ns == "(global namespace)" || ns == "(global)")
					ns = string.Empty;
				if (ns.EndsWith(".*", StringComparison.Ordinal)) {
					nsExact = ns.Substring(0, ns.Length - 2);
					nsPrefix = nsExact + ".";
				}
				else
					nsExact = ns;
			}

			var rows = new List<string>();
			foreach (var module in Workspace.ModulesOf(doc)) {
				IEnumerable<TypeDef> types = includeNested ? module.GetTypes() : module.Types;
				foreach (var type in types.OrderBy(t => t.FullName, StringComparer.Ordinal)) {
					if (nsExact != null) {
						var ns = TopLevel(type).Namespace.String;
						if (ns != nsExact && (nsPrefix == null || !ns.StartsWith(nsPrefix, StringComparison.Ordinal)))
							continue;
					}
					var name = Workspace.TypeName(type);
					if (!string.IsNullOrEmpty(filter) && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
						continue;
					rows.Add(Fmt.Token(type) + "  " + Fmt.Modifiers(type) + " " + name + BaseList(type) +
						"  (" + type.Methods.Count + " methods, " + type.Fields.Count + " fields" + (type.NestedTypes.Count > 0 ? ", " + type.NestedTypes.Count + " nested" : "") + ")");
				}
			}
			return Pager.Items(rows, offset, limit, "types", Workspace.DisplayName(doc) + ":");
		}

		static TypeDef TopLevel(TypeDef type) {
			while (type.DeclaringType != null)
				type = type.DeclaringType;
			return type;
		}

		internal static uint CodeSize(MethodDef method) {
			var body = method.Body;
			if (body == null || body.Instructions.Count == 0)
				return 0;
			var last = body.Instructions[body.Instructions.Count - 1];
			return last.Offset + (uint)last.GetSize();
		}

		static string MethodNote(MethodDef m) {
			try {
				if (m.ImplMap != null)
					return "pinvoke " + (m.ImplMap.Module?.Name ?? "?") + (m.ImplMap.Name != m.Name ? "!" + m.ImplMap.Name : "");
				if (m.IsAbstract)
					return "abstract";
				if (m.IsInternalCall)
					return "internalcall";
				if (m.IsRuntime)
					return "runtime-provided";
				if (m.IsNative || m.IsUnmanaged)
					return "native code, RVA 0x" + ((uint)m.RVA).ToString("X8");
				if (!m.HasBody)
					return "no body";
				return "IL " + CodeSize(m) + " bytes";
			}
			catch (Exception ex) {
				return "unreadable body: " + ex.Message;
			}
		}

		[McpTool("get_type", "Outline of one type without decompiling bodies: declaration, base type, interfaces, attributes and every field, property, event, method and nested type with tokens, modifiers, signatures and IL sizes. Use it to pick what to decompile.",
			Title = "Get type outline", Kind = ToolKind.Read)]
		string GetTypeOutline(
			[Desc("Type full name ('Ns.Outer+Inner'), unique simple name, or TypeDef token ('0x02000005').")] string type,
			[Desc("Assembly that contains it. Optional when unambiguous.")] string assembly = null,
			[Desc("Only members whose name contains this text (case-insensitive).")] string filter = null,
			[Desc("First line to return (1-based), for long outlines.")] int startLine = 1,
			[Desc("Maximum number of lines.")] int maxLines = 400) {
			var t = S.Workspace.GetType(assembly, type);
			var sb = new StringBuilder();
			sb.Append(Fmt.Modifiers(t)).Append(' ').Append(Workspace.TypeName(t));
			if (t.HasGenericParameters)
				sb.Append('<').Append(string.Join(", ", t.GenericParameters.Select(g => g.Name.String))).Append('>');
			sb.Append(BaseList(t)).Append("    ").Append(Fmt.Token(t)).Append("  [").Append(Workspace.Label(t.Module)).AppendLine("]");
			if (t.DeclaringType != null)
				sb.Append("nested in: ").Append(Workspace.TypeName(t.DeclaringType)).Append("  ").AppendLine(Fmt.Token(t.DeclaringType));
			if (t.HasCustomAttributes)
				sb.Append("attributes: ").AppendLine(string.Join(" ", t.CustomAttributes.Take(12).Select(FormatAttribute)));
			if (t.IsEnum) {
				var underlying = t.GetEnumUnderlyingType();
				sb.Append("underlying type: ").AppendLine(underlying?.TypeName ?? "?");
			}
			if (t.HasClassLayout && t.ClassLayout != null)
				sb.Append("layout: size ").Append(t.ClassLayout.ClassSize).Append(", pack ").Append(t.ClassLayout.PackingSize).AppendLine();

			bool Match(IMemberDef m) => string.IsNullOrEmpty(filter) || m.Name.String.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;

			var fields = t.Fields.Where(Match).ToList();
			if (fields.Count > 0) {
				sb.Append("\nfields (").Append(fields.Count).AppendLine("):");
				foreach (var f in fields) {
					sb.Append("  ").Append(Fmt.Token(f)).Append("  ").Append(Fmt.Modifiers(f)).Append(' ').Append(Fmt.Signature(S, f));
					if (f.HasConstant)
						sb.Append(" = ").Append(Fmt.Constant(f.Constant.Value));
					if (f.HasFieldRVA) {
						var data = f.InitialValue;
						sb.Append("    // RVA data, ").Append(data?.Length ?? 0).Append(" bytes");
					}
					sb.AppendLine();
				}
			}

			var properties = t.Properties.Where(Match).ToList();
			if (properties.Count > 0) {
				sb.Append("\nproperties (").Append(properties.Count).AppendLine("):");
				foreach (var p in properties) {
					sb.Append("  ").Append(Fmt.Token(p)).Append("  ").Append(Fmt.Modifiers(p)).Append(' ').Append(Fmt.Signature(S, p)).Append("    //");
					if (p.GetMethod != null)
						sb.Append(" get ").Append(Fmt.Token(p.GetMethod));
					if (p.SetMethod != null)
						sb.Append(" set ").Append(Fmt.Token(p.SetMethod));
					sb.AppendLine();
				}
			}

			var events = t.Events.Where(Match).ToList();
			if (events.Count > 0) {
				sb.Append("\nevents (").Append(events.Count).AppendLine("):");
				foreach (var e in events) {
					sb.Append("  ").Append(Fmt.Token(e)).Append("  ").Append(Fmt.Modifiers(e)).Append(" event ").Append(Fmt.Signature(S, e)).Append("    //");
					if (e.AddMethod != null)
						sb.Append(" add ").Append(Fmt.Token(e.AddMethod));
					if (e.RemoveMethod != null)
						sb.Append(" remove ").Append(Fmt.Token(e.RemoveMethod));
					sb.AppendLine();
				}
			}

			var methods = t.Methods.Where(Match).ToList();
			if (methods.Count > 0) {
				sb.Append("\nmethods (").Append(methods.Count).AppendLine("):");
				foreach (var m in methods.OrderBy(m => m.IsConstructor ? 0 : 1)) {
					sb.Append("  ").Append(Fmt.Token(m)).Append("  ").Append(Fmt.Modifiers(m)).Append(' ').Append(Fmt.Signature(S, m))
						.Append("    // ").AppendLine(MethodNote(m));
				}
			}

			var nested = t.NestedTypes.Where(Match).ToList();
			if (nested.Count > 0) {
				sb.Append("\nnested types (").Append(nested.Count).AppendLine("):");
				foreach (var n in nested)
					sb.Append("  ").Append(Fmt.Token(n)).Append("  ").Append(Fmt.Modifiers(n)).Append(' ').Append(n.Name).Append(BaseList(n))
						.Append("  (").Append(n.Methods.Count).Append(" methods, ").Append(n.Fields.Count).AppendLine(" fields)");
			}

			if (!string.IsNullOrEmpty(filter) && fields.Count + properties.Count + events.Count + methods.Count + nested.Count == 0)
				sb.Append("\n(no member name contains '").Append(filter).AppendLine("')");
			return Pager.Lines(sb.ToString(), startLine, maxLines, false, "the outline of " + Workspace.TypeName(t));
		}

		// ---- resources ----------------------------------------------------------------------

		static string DetectFormat(byte[] head) {
			bool Starts(params byte[] magic) {
				if (head.Length < magic.Length)
					return false;
				for (int i = 0; i < magic.Length; i++) {
					if (head[i] != magic[i])
						return false;
				}
				return true;
			}
			if (Starts(0x4D, 0x5A)) return "PE file (MZ) — possibly an embedded assembly: extract_resource, then open_assembly";
			if (Starts(0x50, 0x4B, 0x03, 0x04)) return "ZIP archive";
			if (Starts(0x1F, 0x8B)) return "gzip stream";
			if (Starts(0x89, 0x50, 0x4E, 0x47)) return "PNG image";
			if (Starts(0xFF, 0xD8, 0xFF)) return "JPEG image";
			if (Starts(0x47, 0x49, 0x46, 0x38)) return "GIF image";
			if (Starts(0x42, 0x4D)) return "BMP image";
			if (Starts(0x00, 0x00, 0x01, 0x00)) return "icon";
			if (Starts(0xCE, 0xCA, 0xEF, 0xBE)) return ".NET .resources file";
			if (Starts(0x25, 0x50, 0x44, 0x46)) return "PDF";
			if (Starts(0x78, 0x9C) || Starts(0x78, 0xDA) || Starts(0x78, 0x01)) return "zlib stream";
			if (Starts(0x7B) || Starts(0x5B)) return "maybe JSON";
			if (Starts(0x3C)) return "maybe XML/HTML";
			return null;
		}

		static ResourceElementSet TryReadResourceSet(ModuleDef module, EmbeddedResource resource) => TryReadResourceSet(module, resource.CreateReader());

		/// <summary>null if the data is no .resources container. Serialized objects in it stay bytes, they are never created.</summary>
		internal static ResourceElementSet TryReadResourceSet(ModuleDef module, DataReader reader) {
			try {
				if (!ResourceReader.CouldBeResourcesFile(reader))
					return null;
				reader.Position = 0;
				return ResourceReader.Read(module, reader);
			}
			catch (Exception) {
				return null;
			}
		}

		[McpTool("list_resources", "Lists the manifest resources of an assembly (name, kind, size, visibility). Entries of .resources containers (strings, images, BAML) are listed by get_resource.",
			Title = "List resources", Kind = ToolKind.Read)]
		string ListResources(
			[Desc("Assembly name, file name or path. Optional when only one assembly is open.")] string assembly = null) {
			var doc = S.Workspace.GetDocument(assembly);
			var rows = new List<string>();
			foreach (var module in Workspace.ModulesOf(doc)) {
				foreach (var r in module.Resources) {
					var sb = new StringBuilder();
					sb.Append(r.Name).Append("  ").Append(r.IsPublic ? "public" : "private").Append("  ");
					switch (r) {
					case EmbeddedResource e:
						sb.Append("embedded, ").Append(Fmt.Size(e.Length));
						var set = TryReadResourceSet(module, e);
						if (set != null)
							sb.Append(", .resources container with ").Append(set.Count).Append(" entries");
						else {
							var head = e.CreateReader().ReadBytes((int)Math.Min(16, e.Length));
							var format = DetectFormat(head);
							if (format != null)
								sb.Append(", ").Append(format);
						}
						break;
					case LinkedResource l:
						sb.Append("linked file ").Append(l.FileName);
						break;
					case AssemblyLinkedResource a:
						sb.Append("in assembly ").Append(a.Assembly?.FullName);
						break;
					}
					rows.Add(sb.ToString());
				}
			}
			return Pager.Items(rows, 0, 1000, "resources", Workspace.DisplayName(doc) + ":");
		}

		static EmbeddedResource FindResource(IEnumerable<ModuleDef> modules, string name, out ModuleDef owner) {
			owner = null;
			var all = new List<KeyValuePair<ModuleDef, Resource>>();
			foreach (var m in modules) {
				foreach (var r in m.Resources)
					all.Add(new KeyValuePair<ModuleDef, Resource>(m, r));
			}
			var match = all.Where(a => a.Value.Name == name).ToList();
			if (match.Count == 0)
				match = all.Where(a => string.Equals(a.Value.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
			if (match.Count == 0)
				match = all.Where(a => a.Value.Name.String.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
			if (match.Count == 0)
				throw new ToolException("Resource '" + name + "' was not found. Use list_resources.");
			if (match.Count > 1)
				throw new ToolException("'" + name + "' matches several resources: " + string.Join(", ", match.Take(15).Select(a => a.Value.Name.String)));
			owner = match[0].Key;
			var embedded = match[0].Value as EmbeddedResource;
			if (embedded == null)
				throw new ToolException("Resource '" + match[0].Value.Name + "' is not embedded in this module (it is linked), so it has no data here.");
			return embedded;
		}

		byte[] GetResourceBytes(string assembly, string name, string entry, out string description, out ModuleDef module, out ResourceElementSet set) {
			var doc = S.Workspace.GetDocument(assembly);
			var resource = FindResource(Workspace.ModulesOf(doc), name, out module);
			set = TryReadResourceSet(module, resource);
			if (string.IsNullOrEmpty(entry)) {
				description = "resource " + resource.Name + " (" + Fmt.Size(resource.Length) + ")";
				return resource.CreateReader().ToArray();
			}
			if (set == null)
				throw new ToolException("Resource '" + resource.Name + "' is not a .resources container, so it has no entries. Omit 'entry'.");
			var element = set.ResourceElements.FirstOrDefault(e => e.Name == entry) ??
				set.ResourceElements.FirstOrDefault(e => string.Equals(e.Name, entry, StringComparison.OrdinalIgnoreCase));
			if (element == null)
				throw new ToolException("Entry '" + entry + "' was not found in " + resource.Name + ". Call get_resource without 'entry' to list the entries.");
			description = "entry " + element.Name + " of " + resource.Name;
			switch (element.ResourceData) {
			case BuiltInResourceData b when b.Data is byte[] bytes:
				return bytes;
			case BuiltInResourceData b:
				return Encoding.UTF8.GetBytes(Convert.ToString(b.Data, CultureInfo.InvariantCulture) ?? string.Empty);
			case BinaryResourceData bin:
				description += " (serialized " + bin.TypeName + ")";
				return bin.Data;
			default:
				throw new ToolException("Entry '" + entry + "' has an unsupported data type: " + element.ResourceData);
			}
		}

		static bool TryDecodeText(byte[] data, out string text) {
			text = null;
			if (data.Length == 0) {
				text = string.Empty;
				return true;
			}
			Encoding encoding = null;
			int skip = 0;
			if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) { encoding = new UTF8Encoding(false, true); skip = 3; }
			else if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE) { encoding = new UnicodeEncoding(false, false, true); skip = 2; }
			else if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF) { encoding = new UnicodeEncoding(true, false, true); skip = 2; }
			else encoding = new UTF8Encoding(false, true);
			try {
				var s = encoding.GetString(data, skip, data.Length - skip);
				int control = 0;
				foreach (char c in s) {
					if (c < 0x20 && c != '\r' && c != '\n' && c != '\t')
						control++;
				}
				if (control * 50 > s.Length)
					return false;
				text = s;
				return true;
			}
			catch (ArgumentException) {
				return false;
			}
		}

		internal static string HexDump(byte[] data, long baseOffset, int offset, int count) {
			var sb = new StringBuilder();
			int end = Math.Min(data.Length, offset + count);
			for (int i = offset; i < end; i += 16) {
				sb.Append((baseOffset + i).ToString("X8")).Append("  ");
				for (int j = 0; j < 16; j++) {
					if (i + j < end)
						sb.Append(data[i + j].ToString("X2")).Append(' ');
					else
						sb.Append("   ");
					if (j == 7)
						sb.Append(' ');
				}
				sb.Append(' ');
				for (int j = 0; j < 16 && i + j < end; j++) {
					byte b = data[i + j];
					sb.Append(b >= 0x20 && b < 0x7F ? (char)b : '.');
				}
				sb.Append('\n');
			}
			return sb.ToString();
		}

		internal static string DescribeEntry(ResourceElement entry, int maxLength) {
			switch (entry.ResourceData) {
			case BuiltInResourceData b when b.Data is byte[] bytes:
				return b.Code + ", " + Fmt.Size(bytes.Length) + (DetectFormat(bytes.Take(16).ToArray()) is string f ? ", " + f : "");
			case BuiltInResourceData b when b.Data is string str:
				return "String = " + Fmt.Literal(str, maxLength);
			case BuiltInResourceData b:
				return b.Code + " = " + Fmt.Constant(b.Data);
			case BinaryResourceData bin:
				return "serialized " + bin.TypeName + ", " + Fmt.Size(bin.Data.Length);
			default:
				return entry.ResourceData?.ToString() ?? "?";
			}
		}

		[McpTool("get_resource", "Reads an embedded resource. For a .resources container it lists the entries (or returns one with 'entry'); BAML entries are decompiled to XAML; text is returned as text; binary data as a hex dump (or base64) of the requested range.",
			Title = "Read resource", Kind = ToolKind.Read)]
		string GetResource(
			[Desc("Resource name as shown by list_resources (a unique part of the name is enough).")] string name,
			[Desc("Assembly name, file name or path. Optional when only one assembly is open.")] string assembly = null,
			[Desc("Entry inside a .resources container.")] string entry = null,
			[Desc("auto = XAML for BAML, text when it decodes as text, otherwise hex.", OneOf = new[] { "auto", "text", "hex", "base64" })] string format = "auto",
			[Desc("First byte (hex/base64) or first line minus one (text) to return.")] int offset = 0,
			[Desc("Maximum bytes for hex/base64 (default 1024), or lines for text (default 400).")] int limit = 0,
			ToolContext context = null) {
			var data = GetResourceBytes(assembly, name, entry, out var description, out var module, out var set);

			if (string.IsNullOrEmpty(entry) && set != null && format == "auto") {
				var rows = set.ResourceElements.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Select(e => e.Name + "  →  " + DescribeEntry(e, 160)).ToList();
				return Pager.Items(rows, offset, limit <= 0 ? 300 : limit, "entries", description + " is a .resources container. Pass entry=<name> to read one:");
			}

			if (format == "auto" && !string.IsNullOrEmpty(entry) && entry.EndsWith(".baml", StringComparison.OrdinalIgnoreCase)) {
				var baml = S.TryGetService<IBamlDecompiler>();
				if (baml != null) {
					try {
						using (var output = new MemoryStream()) {
							baml.Decompile(module, data, context?.Cancellation ?? default, BamlDecompilerOptions.Create(S.Workspace.CSharp), output, new XamlOutputOptions { IndentChars = "  ", NewLineChars = "\n" });
							var xaml = new StreamReader(new MemoryStream(output.ToArray()), Encoding.UTF8, true).ReadToEnd();
							return "// " + description + ", decompiled BAML → XAML\n" + Pager.Lines(xaml, offset + 1, limit <= 0 ? Pager.DefaultLines : limit, false, "the XAML");
						}
					}
					catch (OperationCanceledException) {
						throw;
					}
					catch (Exception ex) {
						return "// " + description + ": BAML decompilation failed (" + ex.Message + "); raw bytes follow\n" + HexDump(data, 0, 0, Math.Min(data.Length, 512));
					}
				}
			}

			if (format == "text" || format == "auto") {
				if (TryDecodeText(data, out var text))
					return "// " + description + ", text\n" + Pager.Lines(text, offset + 1, limit <= 0 ? Pager.DefaultLines : limit, false, "the text");
				if (format == "text")
					throw new ToolException(description + " does not decode as text. Use format=hex.");
			}

			if (offset < 0 || offset > data.Length)
				throw new ToolException("offset " + offset + " is outside the data (" + data.Length + " bytes).");
			int count = Math.Min(limit <= 0 ? 1024 : Math.Min(limit, 16384), data.Length - offset);
			var header = new StringBuilder("// ").Append(description).Append(", ").Append(data.Length).Append(" bytes");
			var detected = DetectFormat(data.Take(16).ToArray());
			if (detected != null)
				header.Append(", looks like: ").Append(detected);
			header.Append("\n// bytes ").Append(offset).Append('-').Append(offset + count).Append(offset + count < data.Length ? " (continue with offset=" + (offset + count) + "; extract_resource saves the whole thing)" : "").Append('\n');
			if (format == "base64")
				return header + Convert.ToBase64String(data, offset, count);
			return header + HexDump(data, 0, offset, count).TrimEnd('\n');
		}

		[McpTool("extract_resource", "Saves an embedded resource (or one entry of a .resources container) to a file on disk, e.g. to open an embedded assembly with open_assembly.",
			Title = "Extract resource to file", Kind = ToolKind.Edit)]
		string ExtractResource(
			[Desc("Resource name as shown by list_resources.")] string name,
			[Desc("Absolute path of the file to write.")] string outputPath,
			[Desc("Assembly name, file name or path. Optional when only one assembly is open.")] string assembly = null,
			[Desc("Entry inside a .resources container.")] string entry = null,
			[Desc("Overwrite the file if it exists. Default false.")] bool overwrite = false) {
			var data = GetResourceBytes(assembly, name, entry, out var description, out _, out _);
			var path = EditTools.PrepareOutputPath(S, outputPath, overwrite);
			File.WriteAllBytes(path, data);
			var detected = DetectFormat(data.Take(16).ToArray());
			return "Wrote " + description + " to " + path + " (" + data.Length + " bytes" + (detected != null ? ", " + detected : "") + ").";
		}
	}
}
