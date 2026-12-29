using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnSpy.Contracts.Decompiler;
using DnSpyMcp.Core;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Tools {
	/// <summary>One decompiled statement: where it is in the text and which IL it covers.</summary>
	struct StatementMap {
		public MethodDef Method;
		public int Line;
		public uint ILStart;
		public uint ILEnd;
	}

	sealed class DecompiledCode {
		public string Text;
		public List<StatementMap> Statements = new List<StatementMap>();
	}

	/// <summary>Runs dnSpy's decompilers and keeps the last results so that paging through a long type is cheap.</summary>
	sealed class Decompilation {
		const int CacheSize = 12;

		readonly Services s;
		readonly object cacheLock = new object();
		readonly LinkedList<KeyValuePair<string, DecompiledCode>> cache = new LinkedList<KeyValuePair<string, DecompiledCode>>();

		public Decompilation(Services s) => this.s = s;

		/// <summary>Text output that also collects the debug info (statement to IL ranges) the decompiler reports.</summary>
		sealed class CapturingOutput : StringBuilderDecompilerOutput, IDecompilerOutput {
			public readonly List<MethodDebugInfo> DebugInfos = new List<MethodDebugInfo>();

			bool IDecompilerOutput.UsesCustomData => true;

			void IDecompilerOutput.AddCustomData<TData>(string id, TData data) {
				if (id == PredefinedCustomDataIds.DebugInfo && data is MethodDebugInfo info)
					DebugInfos.Add(info);
			}
		}

		public DecompilationContext CreateContext(CancellationToken token) => new DecompilationContext {
			CancellationToken = token,
			CalculateILSpans = true,
			GetDisableAssemblyLoad = () => s.Documents.DisableAssemblyLoad(),
			IsBodyModified = m => s.Edits.IsBodyModified(m),
		};

		public DecompiledCode Decompile(IMemberDef member, IDecompiler language, CancellationToken token) {
			var module = member.Module;
			var key = (module?.Mvid?.ToString() ?? RuntimeHelpers.GetHashCode(module).ToString(CultureInfo.InvariantCulture)) + ":" + RuntimeHelpers.GetHashCode(member) + ":" +
				member.MDToken.Raw.ToString("X8") + ":" + language.UniqueGuid + ":" + language.Settings.Version + ":" + s.Edits.Version;
			lock (cacheLock) {
				for (var node = cache.First; node != null; node = node.Next) {
					if (node.Value.Key == key) {
						cache.Remove(node);
						cache.AddFirst(node);
						return node.Value.Value;
					}
				}
			}

			var output = new CapturingOutput();
			var context = CreateContext(token);
			switch (member) {
			case MethodDef m: language.Decompile(m, output, context); break;
			case PropertyDef p: language.Decompile(p, output, context); break;
			case EventDef e: language.Decompile(e, output, context); break;
			case FieldDef f: language.Decompile(f, output, context); break;
			case TypeDef t: language.Decompile(t, output, context); break;
			default: throw new ToolException("Cannot decompile a " + Workspace.KindName(member) + ".");
			}

			var result = new DecompiledCode { Text = output.GetText().Replace("\r\n", "\n") };
			if (output.DebugInfos.Count > 0) {
				// Statement positions are offsets into the raw output; translate them to 1-based line numbers.
				var raw = output.GetText();
				var lineStarts = new List<int> { 0 };
				for (int i = 0; i < raw.Length; i++) {
					if (raw[i] == '\n')
						lineStarts.Add(i + 1);
				}
				foreach (var info in output.DebugInfos) {
					foreach (var st in info.Statements) {
						int index = lineStarts.BinarySearch(st.TextSpan.Start);
						if (index < 0)
							index = ~index - 1;
						result.Statements.Add(new StatementMap { Method = info.Method, Line = index + 1, ILStart = st.ILSpan.Start, ILEnd = st.ILSpan.End });
					}
				}
				result.Statements.Sort((a, b) => a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.ILStart.CompareTo(b.ILStart));
			}

			lock (cacheLock) {
				cache.AddFirst(new KeyValuePair<string, DecompiledCode>(key, result));
				while (cache.Count > CacheSize)
					cache.RemoveLast();
			}
			return result;
		}

		public void Clear() {
			lock (cacheLock)
				cache.Clear();
		}
	}

	[ToolOrder(30)]
	sealed class DecompileTools : ToolSet {
		string Header(IMemberDef member, IDecompiler language) {
			var sb = new StringBuilder("// ");
			sb.Append(Fmt.Token(member)).Append("  ").Append(Workspace.KindName(member)).Append(' ').Append(Fmt.FullSignature(S, member))
				.Append("  [").Append(Workspace.Label(member.Module)).Append("]");
			if (language.GenericGuid != DecompilerConstants.LANGUAGE_CSHARP)
				sb.Append("  (").Append(language.GenericNameUI).Append(')');
			if (member is MethodDef m && S.Edits.IsBodyModified(m))
				sb.Append("  (body patched in memory, not saved)");
			return sb.ToString();
		}

		string Render(IMemberDef member, string language, int startLine, int maxLines, bool lineNumbers, bool ilOffsets, ToolContext context) {
			var decompiler = S.Workspace.GetDecompiler(language);
			var code = S.Decompilation.Decompile(member, decompiler, context.Cancellation);
			var what = "the decompiled " + Workspace.KindName(member);
			var sb = new StringBuilder();
			sb.AppendLine(Header(member, decompiler));
			sb.Append(Pager.Lines(code.Text, startLine, maxLines <= 0 ? Pager.DefaultLines : maxLines, lineNumbers || ilOffsets, what));
			if (ilOffsets) {
				int first = Math.Max(1, startLine);
				int last = first + (maxLines <= 0 ? Pager.DefaultLines : maxLines) - 1;
				var visible = code.Statements.Where(a => a.Line >= first && a.Line <= last).ToList();
				sb.Append("\n\n// statement → IL range (use the start offset with breakpoint_set il_offset, or with patch_il):");
				if (visible.Count == 0)
					sb.Append("\n//   (no statement information for these lines; ").Append(code.Statements.Count == 0 ? "this language does not provide it" : "see other pages").Append(')');
				bool many = code.Statements.Select(a => a.Method).Distinct().Count() > 1;
				foreach (var st in visible.Take(600)) {
					sb.Append("\n//   line ").Append(st.Line).Append(": ").Append(Fmt.IL(st.ILStart)).Append('-').Append(Fmt.IL(st.ILEnd));
					if (many && st.Method != null)
						sb.Append("  in ").Append(Fmt.Token(st.Method)).Append(' ').Append(st.Method.Name);
				}
			}
			return sb.ToString();
		}

		[McpTool("decompile_method", "Decompiles one method (or property, event, field) to C#, IL or VB. This is the main way to read code: prefer it over decompile_type. Long output is paged with start_line.",
			Title = "Decompile method", Kind = ToolKind.Read)]
		string DecompileMethod(
			[Desc("Member: 'Ns.Type::Method', 'Ns.Type::Method(int,string)' for an overload, or a token ('0x06000012').")] string method,
			[Desc("Assembly that contains it. Optional when unambiguous.")] string assembly = null,
			[Desc("Output language.", OneOf = new[] { "csharp", "il", "vb" })] string language = "csharp",
			[Desc("First line to return (1-based).")] int startLine = 1,
			[Desc("Maximum number of lines (default 400).")] int maxLines = 0,
			[Desc("Prefix each line with its line number.")] bool lineNumbers = false,
			[Desc("Append the IL offset range of every statement (implies line_numbers). Use it to choose breakpoint or patch locations.")] bool ilOffsets = false,
			ToolContext context = null) {
			var member = S.Workspace.GetMember(assembly, method);
			return Render(member, language, startLine, maxLines, lineNumbers, ilOffsets, context);
		}

		[McpTool("decompile_type", "Decompiles a whole type (all members and nested types) to C#, IL or VB. Can be long: check get_type first and use decompile_method for single members. Paged with start_line.",
			Title = "Decompile type", Kind = ToolKind.Read)]
		string DecompileType(
			[Desc("Type full name ('Ns.Outer+Inner'), unique simple name, or TypeDef token ('0x02000005').")] string type,
			[Desc("Assembly that contains it. Optional when unambiguous.")] string assembly = null,
			[Desc("Output language.", OneOf = new[] { "csharp", "il", "vb" })] string language = "csharp",
			[Desc("First line to return (1-based).")] int startLine = 1,
			[Desc("Maximum number of lines (default 400).")] int maxLines = 0,
			[Desc("Prefix each line with its line number.")] bool lineNumbers = false,
			ToolContext context = null) {
			var t = S.Workspace.GetType(assembly, type);
			return Render(t, language, startLine, maxLines, lineNumbers, false, context);
		}

		// ---- raw IL -------------------------------------------------------------------------

		internal static string FormatOperand(Services s, MethodDef method, Instruction instr, out string comment) {
			comment = null;
			var operand = instr.Operand;
			switch (operand) {
			case null:
				return string.Empty;
			case string str:
				return Fmt.Literal(str, 400);
			case Instruction target:
				return Fmt.IL(target.Offset);
			case IList<Instruction> targets:
				return "(" + string.Join(", ", targets.Select(t => t == null ? "null" : Fmt.IL(t.Offset))) + ")";
			case Local local:
				return string.IsNullOrEmpty(local.Name) ? "V_" + local.Index : local.Name + " (V_" + local.Index + ")";
			case Parameter parameter:
				return parameter.IsHiddenThisParameter ? "this" : (string.IsNullOrEmpty(parameter.Name) ? "A_" + parameter.Index : parameter.Name + " (A_" + parameter.Index + ")");
			case IMethod m when m.IsMethod || operand is MethodSpec || operand is MethodDef:
				comment = Fmt.Token(m);
				return Fmt.FullSignature(s, m);
			case IField f when f.IsField:
				comment = Fmt.Token(f);
				return Fmt.FullSignature(s, f);
			case ITypeDefOrRef t:
				comment = Fmt.Token(t);
				return Workspace.TypeName(t);
			case MethodSig sig:
				return sig.ToString();
			case int i:
				return i.ToString(CultureInfo.InvariantCulture) + (i > 9 || i < -9 ? "  (0x" + i.ToString("X") + ")" : "");
			case long l:
				return l.ToString(CultureInfo.InvariantCulture) + (l > 9 || l < -9 ? "  (0x" + l.ToString("X") + ")" : "");
			case sbyte sb8:
				return sb8.ToString(CultureInfo.InvariantCulture);
			case byte b8:
				return b8.ToString(CultureInfo.InvariantCulture);
			case float fl:
				return fl.ToString("R", CultureInfo.InvariantCulture);
			case double d:
				return d.ToString("R", CultureInfo.InvariantCulture);
			case IMDTokenProvider tp:
				comment = Fmt.Token(tp);
				return operand.ToString();
			default:
				return operand.ToString();
			}
		}

		internal static string FormatInstruction(Services s, MethodDef method, Instruction instr) {
			var operand = FormatOperand(s, method, instr, out var comment);
			var sb = new StringBuilder();
			sb.Append(Fmt.IL(instr.Offset)).Append(": ").Append(instr.OpCode.Name);
			if (operand.Length > 0)
				sb.Append(' ', Math.Max(1, 11 - instr.OpCode.Name.Length)).Append(operand);
			if (comment != null)
				sb.Append("    // ").Append(comment);
			return sb.ToString();
		}

		[McpTool("get_method_il", "Lists the IL of a method exactly as stored: offsets, opcodes, operands (with the metadata token of every referenced member), locals and exception handlers. Use it for precise analysis and before patch_il or breakpoint_set.",
			Title = "Get method IL", Kind = ToolKind.Read)]
		string GetMethodIL(
			[Desc("Method: 'Ns.Type::Method' or a MethodDef token ('0x06000012').")] string method,
			[Desc("Assembly that contains it. Optional when unambiguous.")] string assembly = null,
			[Desc("First line to return (1-based).")] int startLine = 1,
			[Desc("Maximum number of lines (default 400).")] int maxLines = 0) {
			var m = S.Workspace.GetMethod(assembly, method);
			var sb = new StringBuilder();
			sb.Append("// ").Append(Fmt.Token(m)).Append("  ").Append(Fmt.Modifiers(m)).Append(' ').Append(Fmt.FullSignature(S, m)).Append("  [").Append(Workspace.Label(m.Module)).AppendLine("]");
			if (S.Edits.IsBodyModified(m))
				sb.AppendLine("// body patched in memory, not saved");
			var body = m.Body;
			if (body == null) {
				sb.Append("// no IL body: ").Append(m.ImplMap != null ? "P/Invoke into " + m.ImplMap.Module?.Name + "!" + m.ImplMap.Name
					: m.IsAbstract ? "abstract" : m.IsNative || m.IsUnmanaged ? "native code at RVA 0x" + ((uint)m.RVA).ToString("X8") : m.IsRuntime ? "implemented by the runtime" : "none");
				return sb.ToString();
			}

			sb.Append("// code size ").Append(MetadataTools.CodeSize(m)).Append(", max stack ").Append(body.MaxStack).Append(", ").Append(body.Instructions.Count).Append(" instructions")
				.Append(body.InitLocals ? ", init locals" : "").Append(", RVA 0x").Append(((uint)m.RVA).ToString("X8")).AppendLine();
			if (m.Parameters.Count > 0)
				sb.Append("// args: ").AppendLine(string.Join(", ", m.Parameters.Select(p => "[" + p.Index + "] " + (p.IsHiddenThisParameter ? "this" : Fmt.TypeText(S, p.Type) + " " + (string.IsNullOrEmpty(p.Name) ? "A_" + p.Index : p.Name)))));
			if (body.Variables.Count > 0)
				sb.Append("// locals: ").AppendLine(string.Join(", ", body.Variables.Select(v => "[" + v.Index + "] " + Fmt.TypeText(S, v.Type) + (string.IsNullOrEmpty(v.Name) ? "" : " " + v.Name))));
			foreach (var instr in body.Instructions)
				sb.AppendLine(FormatInstruction(S, m, instr));
			if (body.ExceptionHandlers.Count > 0) {
				sb.AppendLine("// exception handlers:");
				uint end = MetadataTools.CodeSize(m);
				string Off(Instruction i) => i == null ? Fmt.IL(end) : Fmt.IL(i.Offset);
				foreach (var eh in body.ExceptionHandlers) {
					sb.Append("//   .try ").Append(Off(eh.TryStart)).Append('-').Append(Off(eh.TryEnd)).Append("  ").Append(eh.HandlerType.ToString().ToLowerInvariant());
					if (eh.CatchType != null)
						sb.Append(' ').Append(Workspace.TypeName(eh.CatchType));
					if (eh.FilterStart != null)
						sb.Append(" filter ").Append(Off(eh.FilterStart));
					sb.Append("  handler ").Append(Off(eh.HandlerStart)).Append('-').Append(Off(eh.HandlerEnd)).AppendLine();
				}
			}
			return Pager.Lines(sb.ToString(), startLine, maxLines <= 0 ? Pager.DefaultLines : maxLines, false, "the IL of " + m.Name);
		}

		internal static string SimpleType(TypeSig sig) => sig == null ? "?" : Workspace.SimplifyTypeName(sig.FullName);
	}
}
