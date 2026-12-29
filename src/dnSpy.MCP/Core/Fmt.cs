using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using dnlib.DotNet;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Text;

namespace DnSpyMcp.Core {
	sealed class PlainTextWriter : ITextColorWriter {
		readonly StringBuilder sb = new StringBuilder();
		public void Write(object color, string text) => sb.Append(text);
		public void Write(TextColor color, string text) => sb.Append(text);
		public override string ToString() => sb.ToString();
	}

	/// <summary>Compact, C#-flavoured one-line descriptions of metadata.</summary>
	static class Fmt {
		public static string Token(IMDTokenProvider provider) => provider == null ? "0x00000000" : "0x" + provider.MDToken.Raw.ToString("X8");

		public static string Hex(uint value) => "0x" + value.ToString("X", CultureInfo.InvariantCulture);
		public static string IL(uint offset) => "IL_" + offset.ToString("X4", CultureInfo.InvariantCulture);

		/// <summary>A type as C# would write it ('int', 'List&lt;string&gt;', 'ref byte[]'), without namespaces unless asked.</summary>
		public static string TypeText(Services s, TypeSig sig, ParamDef paramDef = null, bool includeNamespace = false) {
			if (sig == null)
				return "?";
			try {
				var w = new PlainTextWriter();
				s.Workspace.CSharp.WriteType(w, sig.ToTypeDefOrRef(), includeNamespace, paramDef);
				var text = w.ToString();
				if (!string.IsNullOrEmpty(text))
					return text;
			}
			catch (Exception) {
			}
			return Workspace.SimplifyTypeName(sig.FullName);
		}

		static string GenericArguments(Services s, IList<TypeSig> args) =>
			args == null || args.Count == 0 ? string.Empty : "<" + string.Join(", ", args.Select(a => TypeText(s, a))) + ">";

		/// <param name="definition">The resolved definition of a reference, when known: its parameter names and generic parameter names read better than '!!0'.</param>
		static string MethodSignature(Services s, IMethod method, MethodDef definition = null) {
			IList<TypeSig> instantiation = null;
			if (method is MethodSpec spec) {
				instantiation = spec.GenericInstMethodSig?.GenericArguments;
				method = spec.Method;
			}
			var def = method as MethodDef ?? definition;
			var sb = new StringBuilder();
			sb.Append(method.Name);
			var sig = method.MethodSig;
			if (instantiation != null)
				sb.Append(GenericArguments(s, instantiation));
			else if (def != null && def.HasGenericParameters)
				sb.Append('<').Append(string.Join(", ", def.GenericParameters.Select(g => g.Name.String))).Append('>');
			else if (sig != null && sig.GenParamCount > 0)
				sb.Append('`').Append(sig.GenParamCount);
			sb.Append('(');
			if (def != null) {
				bool first = true;
				foreach (var p in def.Parameters) {
					if (p.IsHiddenThisParameter)
						continue;
					if (!first)
						sb.Append(", ");
					first = false;
					sb.Append(TypeText(s, p.Type, p.ParamDef));
					if (!string.IsNullOrEmpty(p.Name))
						sb.Append(' ').Append(p.Name);
				}
			}
			else if (sig != null)
				sb.Append(string.Join(", ", sig.Params.Select(p => TypeText(s, p))));
			if (sig != null && sig.CallingConvention.HasFlag(CallingConvention.VarArg) && sig.ParamsAfterSentinel != null)
				sb.Append(sig.Params.Count > 0 ? ", ..." : "...");
			sb.Append(')');
			bool isCtor = method.Name == ".ctor" || method.Name == ".cctor";
			var returnType = def != null ? def.MethodSig?.RetType : sig?.RetType;
			if (returnType != null && !isCtor)
				sb.Append(" : ").Append(TypeText(s, returnType));
			return sb.ToString();
		}

		/// <summary>'Check(string key) : bool' — the member without its declaring type. Names are the real metadata names.</summary>
		public static string Signature(Services s, IMemberRef member) {
			try {
				switch (member) {
				case ITypeDefOrRef type:
					return Workspace.TypeName(type);
				case PropertyDef property: {
					var sig = property.PropertySig;
					var sb = new StringBuilder(property.Name);
					if (sig != null && sig.Params.Count > 0)
						sb.Append('[').Append(string.Join(", ", sig.Params.Select(p => TypeText(s, p)))).Append(']');
					return sb.Append(" : ").Append(TypeText(s, sig?.RetType)).ToString();
				}
				case EventDef ev:
					return ev.Name + " : " + (ev.EventType == null ? "?" : TypeText(s, ev.EventType.ToTypeSig()));
				case IField field when field.IsField:
					return field.Name + " : " + TypeText(s, field.FieldSig?.Type);
				case IMethod method when method.IsMethod || method is MethodSpec:
					return MethodSignature(s, method);
				}
			}
			catch (Exception) {
			}
			return member.Name;
		}

		/// <summary>'Ns.Type::Check(string key) : bool'</summary>
		/// <param name="definition">For a reference (MemberRef / MethodSpec): its resolved definition, if the caller has it.</param>
		public static string FullSignature(Services s, IMemberRef member, IMemberDef definition = null) {
			if (member is ITypeDefOrRef type)
				return Workspace.TypeName(type);
			ITypeDefOrRef declaring = member.DeclaringType;
			if (declaring == null && member is MethodSpec spec)
				declaring = spec.Method?.DeclaringType;
			string owner = string.Empty;
			if (declaring is TypeSpec typeSpec && typeSpec.TypeSig != null)
				owner = TypeText(s, typeSpec.TypeSig, null, true) + "::";
			else if (declaring != null)
				owner = Workspace.TypeName(declaring) + "::";
			if (definition is MethodDef methodDef && member is IMethod method && !(member is MethodDef)) {
				try {
					return owner + MethodSignature(s, method, methodDef);
				}
				catch (Exception) {
				}
			}
			return owner + Signature(s, member);
		}

		/// <summary>'0x06000012  method  Ns.Type::Check(string key) : bool'</summary>
		public static string Describe(Services s, IMemberDef member) =>
			Token(member) + "  " + Workspace.KindName(member).PadRight(8) + "  " + FullSignature(s, member);

		// ---- modifiers ----------------------------------------------------------------------

		public static string Access(MethodDef m) {
			switch (m.Access) {
			case MethodAttributes.Public: return "public";
			case MethodAttributes.Private: return "private";
			case MethodAttributes.Family: return "protected";
			case MethodAttributes.Assembly: return "internal";
			case MethodAttributes.FamORAssem: return "protected internal";
			case MethodAttributes.FamANDAssem: return "private protected";
			default: return "privatescope";
			}
		}

		public static string Access(FieldDef f) {
			switch (f.Access) {
			case FieldAttributes.Public: return "public";
			case FieldAttributes.Private: return "private";
			case FieldAttributes.Family: return "protected";
			case FieldAttributes.Assembly: return "internal";
			case FieldAttributes.FamORAssem: return "protected internal";
			case FieldAttributes.FamANDAssem: return "private protected";
			default: return "privatescope";
			}
		}

		public static string Access(TypeDef t) {
			switch (t.Visibility) {
			case TypeAttributes.Public: case TypeAttributes.NestedPublic: return "public";
			case TypeAttributes.NotPublic: case TypeAttributes.NestedAssembly: return "internal";
			case TypeAttributes.NestedPrivate: return "private";
			case TypeAttributes.NestedFamily: return "protected";
			case TypeAttributes.NestedFamORAssem: return "protected internal";
			case TypeAttributes.NestedFamANDAssem: return "private protected";
			default: return "internal";
			}
		}

		public static string TypeKind(TypeDef t) {
			if (t.IsInterface) return "interface";
			if (t.IsEnum) return "enum";
			if (t.IsDelegate) return "delegate";
			if (t.IsValueType) return "struct";
			return "class";
		}

		public static string Modifiers(TypeDef t) {
			var sb = new StringBuilder(Access(t));
			if (t.IsClass && !t.IsValueType && !t.IsDelegate && !t.IsInterface) {
				if (t.IsAbstract && t.IsSealed)
					sb.Append(" static");
				else if (t.IsAbstract)
					sb.Append(" abstract");
				else if (t.IsSealed)
					sb.Append(" sealed");
			}
			sb.Append(' ').Append(TypeKind(t));
			return sb.ToString();
		}

		public static string Modifiers(MethodDef m) {
			var sb = new StringBuilder(Access(m));
			if (m.IsStatic)
				sb.Append(" static");
			if (m.IsAbstract)
				sb.Append(" abstract");
			else if (m.IsVirtual) {
				if (m.IsFinal && !m.IsNewSlot)
					sb.Append(" sealed override");
				else if (!m.IsNewSlot)
					sb.Append(" override");
				else if (!m.IsFinal)
					sb.Append(" virtual");
			}
			if (m.IsPinvokeImpl || (!m.HasBody && !m.IsAbstract && (m.IsInternalCall || m.ImplMap != null)))
				sb.Append(" extern");
			return sb.ToString();
		}

		public static string Modifiers(FieldDef f) {
			var sb = new StringBuilder(Access(f));
			if (f.IsLiteral)
				sb.Append(" const");
			else {
				if (f.IsStatic)
					sb.Append(" static");
				if (f.IsInitOnly)
					sb.Append(" readonly");
			}
			return sb.ToString();
		}

		static int AccessRank(MethodDef m) {
			if (m == null)
				return -1;
			switch (m.Access) {
			case MethodAttributes.Public: return 5;
			case MethodAttributes.FamORAssem: return 4;
			case MethodAttributes.Family: case MethodAttributes.Assembly: return 3;
			case MethodAttributes.FamANDAssem: return 2;
			case MethodAttributes.Private: return 1;
			default: return 0;
			}
		}

		public static MethodDef MostAccessible(params MethodDef[] methods) =>
			methods.Where(m => m != null).OrderByDescending(AccessRank).FirstOrDefault();

		public static string Modifiers(PropertyDef p) {
			var m = MostAccessible(p.GetMethod, p.SetMethod);
			return m == null ? "private" : Modifiers(m);
		}

		public static string Modifiers(EventDef e) {
			var m = MostAccessible(e.AddMethod, e.RemoveMethod, e.InvokeMethod);
			return m == null ? "private" : Modifiers(m);
		}

		public static string Modifiers(IMemberDef member) {
			switch (member) {
			case TypeDef t: return Modifiers(t);
			case MethodDef m: return Modifiers(m);
			case FieldDef f: return Modifiers(f);
			case PropertyDef p: return Modifiers(p);
			case EventDef e: return Modifiers(e);
			default: return string.Empty;
			}
		}

		// ---- literals -----------------------------------------------------------------------

		/// <summary>A C#-style string literal, shortened to <paramref name="maxLength"/> characters.</summary>
		public static string Literal(string value, int maxLength = 200) {
			if (value == null)
				return "null";
			var sb = new StringBuilder(Math.Min(value.Length, maxLength) + 8);
			sb.Append('"');
			int n = 0;
			foreach (char c in value) {
				if (n++ >= maxLength) {
					sb.Append("\"…(+").Append(value.Length - maxLength).Append(" chars)");
					return sb.ToString();
				}
				switch (c) {
				case '"': sb.Append("\\\""); break;
				case '\\': sb.Append("\\\\"); break;
				case '\n': sb.Append("\\n"); break;
				case '\r': sb.Append("\\r"); break;
				case '\t': sb.Append("\\t"); break;
				case '\0': sb.Append("\\0"); break;
				default:
					if (c < 0x20 || (c >= 0x7F && c <= 0x9F) || c == '\u2028' || c == '\u2029')
						sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
					else
						sb.Append(c);
					break;
				}
			}
			sb.Append('"');
			return sb.ToString();
		}

		public static string Constant(object value) {
			switch (value) {
			case null: return "null";
			case string str: return Literal(str);
			case bool b: return b ? "true" : "false";
			case char c: return "'" + (c < 0x20 || c == '\'' || c == '\\' ? "\\u" + ((int)c).ToString("X4") : c.ToString()) + "'";
			case IFormattable f: return f.ToString(null, CultureInfo.InvariantCulture);
			default: return value.ToString();
			}
		}

		public static string Size(long bytes) {
			if (bytes < 1024)
				return bytes + " B";
			if (bytes < 1024 * 1024)
				return (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
			return (bytes / (1024.0 * 1024.0)).ToString("0.##", CultureInfo.InvariantCulture) + " MB";
		}
	}

	/// <summary>Keeps tool results inside a context-friendly size and tells the model how to get the rest.</summary>
	static class Pager {
		/// <summary>Hard cap for a single tool result.</summary>
		public const int MaxChars = 48000;
		public const int DefaultLines = 400;
		public const int DefaultItems = 200;

		/// <summary>Returns a window of <paramref name="text"/> by line. Lines are 1-based.</summary>
		public static string Lines(string text, int startLine, int maxLines, bool numbered, string what) {
			var lines = SplitLines(text);
			int total = lines.Count;
			if (startLine < 1)
				startLine = 1;
			if (maxLines < 1)
				maxLines = DefaultLines;
			if (startLine > total)
				return "(start_line " + startLine + " is past the end: " + what + " has " + total + " lines)";

			var sb = new StringBuilder();
			int width = total.ToString(CultureInfo.InvariantCulture).Length;
			int i = startLine - 1;
			int end = Math.Min(total, i + maxLines);
			for (; i < end; i++) {
				var line = lines[i];
				if (line.Length > 2000)
					line = line.Substring(0, 2000) + " …(line truncated, " + (line.Length - 2000) + " more chars)";
				if (sb.Length + line.Length + 16 > MaxChars && i > startLine - 1)
					break;
				if (numbered)
					sb.Append((i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(width)).Append("  ");
				sb.Append(line).Append('\n');
			}
			if (i < total || startLine > 1) {
				sb.Append("\n[lines ").Append(startLine).Append('-').Append(i).Append(" of ").Append(total).Append(" of ").Append(what);
				if (i < total)
					sb.Append("; continue with start_line=").Append(i + 1);
				sb.Append(']');
			}
			return sb.ToString().TrimEnd('\n');
		}

		public static List<string> SplitLines(string text) {
			var result = new List<string>();
			int start = 0;
			for (int i = 0; i < text.Length; i++) {
				if (text[i] == '\n') {
					int end = i > start && text[i - 1] == '\r' ? i - 1 : i;
					result.Add(text.Substring(start, end - start));
					start = i + 1;
				}
			}
			if (start < text.Length)
				result.Add(text.Substring(start));
			// drop trailing blank lines
			while (result.Count > 0 && result[result.Count - 1].Trim().Length == 0)
				result.RemoveAt(result.Count - 1);
			return result;
		}

		/// <summary>Formats a window of a list and appends a continuation hint. <paramref name="offset"/> is 0-based.</summary>
		public static string Items(IReadOnlyList<string> rows, int offset, int limit, string noun, string header = null, bool complete = true) {
			if (offset < 0)
				offset = 0;
			if (limit < 1)
				limit = DefaultItems;
			var sb = new StringBuilder();
			if (!string.IsNullOrEmpty(header))
				sb.Append(header).Append('\n');
			if (rows.Count == 0) {
				sb.Append("(no ").Append(noun).Append(')');
				return sb.ToString();
			}
			if (offset >= rows.Count) {
				sb.Append("(offset ").Append(offset).Append(" is past the end: ").Append(rows.Count).Append(' ').Append(noun).Append(')');
				return sb.ToString();
			}
			int i = offset;
			int end = Math.Min(rows.Count, offset + limit);
			for (; i < end; i++) {
				if (sb.Length + rows[i].Length > MaxChars && i > offset)
					break;
				sb.Append(rows[i]).Append('\n');
			}
			bool more = i < rows.Count;
			if (more || offset > 0 || !complete) {
				sb.Append("\n[").Append(offset + 1).Append('-').Append(i).Append(" of ").Append(rows.Count).Append(complete ? " " : "+ ").Append(noun);
				if (more)
					sb.Append("; continue with offset=").Append(i);
				sb.Append(']');
			}
			return sb.ToString().TrimEnd('\n');
		}

		public static string Truncate(string text) {
			if (text.Length <= MaxChars)
				return text;
			int cut = text.LastIndexOf('\n', MaxChars);
			if (cut < MaxChars / 2)
				cut = MaxChars;
			return text.Substring(0, cut) + "\n[output truncated: " + (text.Length - cut) + " more characters]";
		}
	}
}
