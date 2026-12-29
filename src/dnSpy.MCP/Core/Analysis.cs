using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace DnSpyMcp.Core {
	/// <summary>Metadata relationships shared by the search, cross-reference and rename tools.</summary>
	static class Analysis {
		/// <summary>Instructions of a method, tolerating bodies that cannot be read (obfuscators love those).</summary>
		public static IList<Instruction> Instructions(MethodDef method) {
			try {
				var body = method.Body;
				return body == null ? (IList<Instruction>)Array.Empty<Instruction>() : body.Instructions;
			}
			catch (Exception) {
				return Array.Empty<Instruction>();
			}
		}

		public static TypeDef SafeResolve(ITypeDefOrRef type) {
			if (type == null)
				return null;
			try {
				return type.ResolveTypeDef();
			}
			catch (Exception) {
				return null;
			}
		}

		public static MethodDef SafeResolve(IMethod method) {
			if (method == null)
				return null;
			if (method is MethodDef def)
				return def;
			try {
				return method.ResolveMethodDef();
			}
			catch (Exception) {
				return null;
			}
		}

		public static FieldDef SafeResolve(IField field) {
			if (field == null)
				return null;
			if (field is FieldDef def)
				return def;
			try {
				return field.ResolveFieldDef();
			}
			catch (Exception) {
				return null;
			}
		}

		/// <summary>Every base class and interface of <paramref name="type"/>, transitively, that can be resolved.</summary>
		public static IEnumerable<TypeDef> BaseTypesAndInterfaces(TypeDef type) {
			var seen = new HashSet<TypeDef>();
			var queue = new Queue<TypeDef>();
			queue.Enqueue(type);
			while (queue.Count > 0) {
				var t = queue.Dequeue();
				var parents = new List<ITypeDefOrRef>();
				if (t.BaseType != null)
					parents.Add(t.BaseType);
				foreach (var i in t.Interfaces) {
					if (i.Interface != null)
						parents.Add(i.Interface);
				}
				foreach (var p in parents) {
					var resolved = SafeResolve(p);
					if (resolved != null && seen.Add(resolved)) {
						yield return resolved;
						queue.Enqueue(resolved);
					}
				}
			}
		}

		/// <summary>True when two virtual methods have the name and signature shape that lets one override or implement the other.</summary>
		public static bool SameSlot(MethodDef a, MethodDef b) {
			if (a.Name != b.Name)
				return false;
			return SameShape(a, b);
		}

		static bool SameShape(MethodDef a, MethodDef b) {
			var sa = a.MethodSig;
			var sb = b.MethodSig;
			if (sa == null || sb == null || sa.Params.Count != sb.Params.Count || sa.GenParamCount != sb.GenParamCount)
				return false;
			// Exact signature when possible; generic base types substitute type arguments, so fall back to arity there.
			if (new SigComparer().Equals(sa, sb))
				return true;
			return a.DeclaringType.HasGenericParameters || b.DeclaringType.HasGenericParameters;
		}

		/// <summary>
		/// The declarations <paramref name="method"/> overrides or implements: the base-class chain up to the method that
		/// introduced the slot, matching methods of every implemented interface, and explicit '.override' targets.
		/// </summary>
		public static List<MethodDef> Overridden(MethodDef method, bool includeExplicit = true) {
			var result = new List<MethodDef>();
			if (!method.IsVirtual || method.DeclaringType == null)
				return result;
			if (includeExplicit && method.HasOverrides) {
				foreach (var o in method.Overrides) {
					var declaration = SafeResolve(o.MethodDeclaration);
					if (declaration != null && declaration != method && !result.Contains(declaration))
						result.Add(declaration);
				}
			}
			if (!method.IsNewSlot) {
				var seen = new HashSet<TypeDef>();
				for (var t = SafeResolve(method.DeclaringType.BaseType); t != null && seen.Add(t); t = SafeResolve(t.BaseType)) {
					MethodDef match = null;
					foreach (var m in t.Methods) {
						if (m.IsVirtual && SameSlot(m, method)) {
							match = m;
							break;
						}
					}
					if (match == null)
						continue;
					if (!result.Contains(match))
						result.Add(match);
					if (match.IsNewSlot)
						break;
				}
			}
			// Interface methods are implemented by public instance methods of the same name, wherever in the chain they sit.
			if (method.IsPublic && !method.IsStatic) {
				foreach (var parent in BaseTypesAndInterfaces(method.DeclaringType)) {
					if (!parent.IsInterface)
						continue;
					foreach (var m in parent.Methods) {
						if (m.IsVirtual && SameSlot(m, method) && !result.Contains(m))
							result.Add(m);
					}
				}
			}
			return result;
		}

		static List<MethodDef> SameNameVirtuals(MethodDef method, IEnumerable<ModuleDef> modules) {
			var candidates = new List<MethodDef>();
			var name = method.Name;
			foreach (var module in modules) {
				foreach (var type in module.GetTypes()) {
					foreach (var m in type.Methods) {
						if (m != method && m.IsVirtual && m.Name == name)
							candidates.Add(m);
					}
				}
			}
			return candidates;
		}

		/// <summary>Methods in <paramref name="modules"/> that override or implement <paramref name="method"/>, directly or through intermediate overrides.</summary>
		public static List<MethodDef> Overriders(MethodDef method, IEnumerable<ModuleDef> modules) {
			var result = new List<MethodDef>();
			if (!method.IsVirtual)
				return result;
			foreach (var c in SameNameVirtuals(method, modules)) {
				if (Overridden(c, false).Contains(method))
					result.Add(c);
			}
			return result;
		}

		/// <summary>
		/// Every method that must keep the same name as <paramref name="method"/> for overriding and interface implementation
		/// to keep working: the declarations it overrides or implements (in any loaded module) and, within
		/// <paramref name="modules"/>, everything else that overrides or implements one of those.
		/// </summary>
		public static HashSet<MethodDef> VirtualGroup(MethodDef method, IEnumerable<ModuleDef> modules) {
			var group = new HashSet<MethodDef> { method };
			if (!method.IsVirtual)
				return group;
			var candidates = SameNameVirtuals(method, modules);
			var overridden = new Dictionary<MethodDef, List<MethodDef>>();
			List<MethodDef> Up(MethodDef m) {
				if (!overridden.TryGetValue(m, out var list))
					overridden[m] = list = Overridden(m, false);
				return list;
			}
			var pending = new Queue<MethodDef>();
			pending.Enqueue(method);
			while (pending.Count > 0) {
				var current = pending.Dequeue();
				foreach (var up in Up(current)) {
					if (group.Add(up))
						pending.Enqueue(up);
				}
				foreach (var c in candidates) {
					if (group.Contains(c))
						continue;
					if (Up(c).Contains(current)) {
						group.Add(c);
						pending.Enqueue(c);
					}
				}
			}
			return group;
		}

		/// <summary>Loaded modules that can contain references to members of <paramref name="definingModule"/> (itself first).</summary>
		public static List<LoadedModule> ReferencingModules(Workspace workspace, ModuleDef definingModule) {
			var result = new List<LoadedModule>();
			var asm = definingModule.Assembly;
			var asmName = asm?.Name;
			foreach (var lm in workspace.AllModules()) {
				if (lm.Module == definingModule) {
					result.Insert(0, lm);
					continue;
				}
				if (asm != null && lm.Module.Assembly == asm) {
					result.Add(lm);
					continue;
				}
				if (!UTF8String.IsNullOrEmpty(asmName) && lm.Module.GetAssemblyRefs().Any(r => r.Name == asmName))
					result.Add(lm);
			}
			return result;
		}

		/// <summary>True when <paramref name="sig"/> mentions <paramref name="type"/> anywhere (element type, generic argument, …).</summary>
		public static bool Mentions(TypeSig sig, TypeDef type, int depth = 0) {
			if (sig == null || depth > 16)
				return false;
			switch (sig) {
			case TypeDefOrRefSig tdr:
				return Is(tdr.TypeDefOrRef, type);
			case GenericInstSig gis:
				if (gis.GenericType != null && Is(gis.GenericType.TypeDefOrRef, type))
					return true;
				foreach (var arg in gis.GenericArguments) {
					if (Mentions(arg, type, depth + 1))
						return true;
				}
				return false;
			case FnPtrSig fn:
				return fn.MethodSig != null && (Mentions(fn.MethodSig.RetType, type, depth + 1) || fn.MethodSig.Params.Any(p => Mentions(p, type, depth + 1)));
			case ModifierSig mod:
				return Is(mod.Modifier, type) || Mentions(mod.Next, type, depth + 1);
			default:
				return Mentions(sig.Next, type, depth + 1);
			}
		}

		/// <summary>Whether a type reference denotes <paramref name="type"/> (cheap name test before resolving).</summary>
		public static bool Is(ITypeDefOrRef reference, TypeDef type) {
			if (reference == null)
				return false;
			if (reference == type)
				return true;
			if (reference is TypeSpec spec)
				return Mentions(spec.TypeSig, type, 1);
			if (reference is TypeDef)
				return false;
			if (reference.Name != type.Name)
				return false;
			return SafeResolve(reference) == type;
		}
	}
}
