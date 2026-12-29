using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Core {
	sealed class AssembledCode {
		public readonly List<Instruction> Instructions = new List<Instruction>();
		public readonly List<Local> NewLocals = new List<Local>();
	}

	/// <summary>
	/// Turns IL text into dnlib instructions for one method. The accepted syntax is what get_method_il prints,
	/// so lines can be copied from a listing, edited and sent back:
	///
	///     [label:] opcode [operand]        // comment
	///
	/// Member and type operands are a metadata token of the method's module (0x0A000012, also taken from a
	/// trailing "// 0x0A000012" comment) or a name ('Ns.Type::Member', 'Ns.Type'), which is imported when
	/// it lives in another assembly. Branch targets are labels defined in the text or IL_XXXX offsets of
	/// instructions that are kept. '.locals T1, T2' declares local variables after the ones the assembler was given.
	/// </summary>
	sealed class ILAssembler {
		static readonly Dictionary<string, OpCode> opcodes = CreateOpCodeTable();
		static readonly Regex labelRegex = new Regex(@"^([A-Za-z_][\w$]*)\s*:(?!:)\s*(.*)$", RegexOptions.CultureInvariant);
		static readonly Regex tokenCommentRegex = new Regex(@"//\s*(0x[0-9A-Fa-f]{8})\s*$", RegexOptions.CultureInvariant);
		static readonly Regex offsetLabelRegex = new Regex(@"^IL_([0-9A-Fa-f]{1,8})$", RegexOptions.CultureInvariant);

		readonly Services s;
		readonly MethodDef method;
		readonly ModuleDef module;
		readonly IList<Local> existingLocals;
		readonly Importer importer;

		public ILAssembler(Services s, MethodDef method, IList<Local> existingLocals) {
			this.s = s;
			this.method = method;
			module = method.Module;
			this.existingLocals = existingLocals;
			importer = new Importer(module, ImporterOptions.TryToUseDefs);
		}

		static Dictionary<string, OpCode> CreateOpCodeTable() {
			var table = new Dictionary<string, OpCode>(StringComparer.OrdinalIgnoreCase);
			foreach (var array in new[] { OpCodes.OneByteOpCodes, OpCodes.TwoByteOpCodes }) {
				foreach (var op in array) {
					if (op == null || op.Name.StartsWith("UNKNOWN", StringComparison.OrdinalIgnoreCase) || op.OpCodeType == OpCodeType.Nternal)
						continue;
					table[op.Name] = op;
					// prefix opcodes are often written without the trailing dot
					if (op.Name.EndsWith(".", StringComparison.Ordinal))
						table[op.Name.TrimEnd('.')] = op;
				}
			}
			return table;
		}

		sealed class Pending {
			public Instruction Instruction;
			public string[] Targets;
			public int Line;
		}

		ToolException Error(int line, string message) => new ToolException("IL line " + line + ": " + message);

		/// <param name="text">The IL source.</param>
		/// <param name="keptInstructionAt">Returns the existing instruction at an IL offset if it survives the patch, else null.</param>
		/// <param name="fallThrough">The first kept instruction after the replaced range: what a label at the very end of the text binds to. Null for a whole-body patch.</param>
		public AssembledCode Assemble(string text, Func<uint, Instruction> keptInstructionAt, Instruction fallThrough = null) {
			var result = new AssembledCode();
			var labels = new Dictionary<string, Instruction>(StringComparer.OrdinalIgnoreCase);
			var pendingLabels = new List<string>();
			var pending = new List<Pending>();

			var lines = (text ?? string.Empty).Replace("\r\n", "\n").Split('\n');
			for (int n = 0; n < lines.Length; n++) {
				int lineNo = n + 1;
				var line = lines[n];
				uint? tokenHint = null;
				var tm = tokenCommentRegex.Match(line);
				if (tm.Success)
					tokenHint = uint.Parse(tm.Groups[1].Value.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
				line = StripComment(line).Trim();
				if (line.Length == 0)
					continue;

				if (line.StartsWith(".", StringComparison.Ordinal)) {
					ParseDirective(line, lineNo, result);
					continue;
				}

				for (;;) {
					var lm = labelRegex.Match(line);
					if (!lm.Success || opcodes.ContainsKey(lm.Groups[1].Value))
						break;
					pendingLabels.Add(lm.Groups[1].Value);
					line = lm.Groups[2].Value.Trim();
				}
				if (line.Length == 0)
					continue;

				int space = line.IndexOfAny(new[] { ' ', '\t' });
				var mnemonic = space < 0 ? line : line.Substring(0, space);
				var operandText = space < 0 ? string.Empty : line.Substring(space + 1).Trim();
				if (!opcodes.TryGetValue(mnemonic, out var opcode))
					throw Error(lineNo, "unknown opcode '" + mnemonic + "'.");

				var instr = new Instruction(opcode);
				var p = new Pending { Instruction = instr, Line = lineNo };
				ParseOperand(instr, operandText, tokenHint, lineNo, result, p);
				result.Instructions.Add(instr);
				pending.Add(p);
				foreach (var label in pendingLabels) {
					if (labels.ContainsKey(label))
						throw Error(lineNo, "label '" + label + "' is defined twice.");
					labels[label] = instr;
				}
				pendingLabels.Clear();
			}
			// A label with nothing after it means "continue past the patch": bind it to the instruction that follows the range.
			if (pendingLabels.Count > 0) {
				if (fallThrough == null)
					throw new ToolException("Label '" + pendingLabels[0] + "' is not followed by an instruction. A label at the very end only works for a range patch, where it means the instruction after the range.");
				foreach (var label in pendingLabels) {
					if (labels.ContainsKey(label))
						throw new ToolException("Label '" + label + "' is defined twice.");
					labels[label] = fallThrough;
				}
			}

			foreach (var p in pending) {
				if (p.Targets == null)
					continue;
				var resolved = new Instruction[p.Targets.Length];
				for (int i = 0; i < resolved.Length; i++) {
					var name = p.Targets[i];
					if (!labels.TryGetValue(name, out var target)) {
						var om = offsetLabelRegex.Match(name);
						if (!om.Success)
							throw Error(p.Line, "unknown label '" + name + "'. Define it as 'name:' before an instruction, or use IL_XXXX for an existing instruction.");
						uint offset = uint.Parse(om.Groups[1].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
						target = keptInstructionAt?.Invoke(offset);
						if (target == null)
							throw Error(p.Line, "branch target " + name + " is not the start of an instruction that remains after the patch.");
					}
					resolved[i] = target;
				}
				if (p.Instruction.OpCode.OperandType == OperandType.InlineSwitch)
					p.Instruction.Operand = resolved;
				else
					p.Instruction.Operand = resolved[0];
			}
			return result;
		}

		static string StripComment(string line) {
			bool inString = false;
			for (int i = 0; i < line.Length; i++) {
				char c = line[i];
				if (inString) {
					if (c == '\\')
						i++;
					else if (c == '"')
						inString = false;
				}
				else if (c == '"')
					inString = true;
				else if (c == '/' && i + 1 < line.Length && line[i + 1] == '/')
					return line.Substring(0, i);
			}
			return line;
		}

		void ParseDirective(string line, int lineNo, AssembledCode result) {
			if (line.StartsWith(".maxstack", StringComparison.OrdinalIgnoreCase))
				return; // recomputed when the module is written
			if (!line.StartsWith(".locals", StringComparison.OrdinalIgnoreCase))
				throw Error(lineNo, "unknown directive '" + line + "'. Supported: .locals <type>[, <type>…]");
			var rest = line.Substring(7).Trim();
			if (rest.StartsWith("init", StringComparison.OrdinalIgnoreCase))
				rest = rest.Substring(4).Trim();
			if (rest.StartsWith("(", StringComparison.Ordinal) && rest.EndsWith(")", StringComparison.Ordinal))
				rest = rest.Substring(1, rest.Length - 2);
			foreach (var raw in SplitTopLevel(rest)) {
				var entry = Regex.Replace(raw.Trim(), @"^\[\d+\]\s*", string.Empty);
				if (entry.Length == 0)
					continue;
				string name = null;
				int sp = entry.LastIndexOf(' ');
				if (sp > 0 && entry.IndexOf('<', sp) < 0) {
					name = entry.Substring(sp + 1);
					entry = entry.Substring(0, sp).Trim();
				}
				var local = new Local(ResolveTypeSig(entry, lineNo));
				if (!string.IsNullOrEmpty(name))
					local.Name = name;
				result.NewLocals.Add(local);
			}
		}

		static IEnumerable<string> SplitTopLevel(string list) {
			int depth = 0, start = 0;
			for (int i = 0; i < list.Length; i++) {
				char c = list[i];
				if (c == '<' || c == '[' || c == '(')
					depth++;
				else if (c == '>' || c == ']' || c == ')')
					depth--;
				else if (c == ',' && depth == 0) {
					yield return list.Substring(start, i - start);
					start = i + 1;
				}
			}
			yield return list.Substring(start);
		}

		void ParseOperand(Instruction instr, string text, uint? tokenHint, int lineNo, AssembledCode result, Pending pending) {
			var opcode = instr.OpCode;
			switch (opcode.OperandType) {
			case OperandType.InlineNone:
				if (text.Length != 0)
					throw Error(lineNo, opcode.Name + " takes no operand.");
				return;

			case OperandType.InlineBrTarget:
			case OperandType.ShortInlineBrTarget:
				if (text.Length == 0)
					throw Error(lineNo, opcode.Name + " needs a branch target label.");
				pending.Targets = new[] { FirstToken(text) };
				return;

			case OperandType.InlineSwitch:
				var list = text.Trim().TrimStart('(').TrimEnd(')');
				pending.Targets = list.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(a => a.Trim()).Where(a => a.Length > 0).ToArray();
				if (pending.Targets.Length == 0)
					throw Error(lineNo, "switch needs a list of labels: switch (L1, L2)");
				return;

			case OperandType.InlineI:
				instr.Operand = checked((int)ParseInteger(text, lineNo, int.MinValue, uint.MaxValue));
				return;

			case OperandType.ShortInlineI:
				if (opcode.Code == Code.Ldc_I4_S)
					instr.Operand = (sbyte)ParseInteger(text, lineNo, sbyte.MinValue, sbyte.MaxValue);
				else
					instr.Operand = (byte)ParseInteger(text, lineNo, 0, byte.MaxValue);
				return;

			case OperandType.InlineI8:
				instr.Operand = ParseInteger(text, lineNo, long.MinValue, long.MaxValue);
				return;

			case OperandType.InlineR:
				instr.Operand = ParseDouble(text, lineNo);
				return;

			case OperandType.ShortInlineR:
				instr.Operand = (float)ParseDouble(text, lineNo);
				return;

			case OperandType.InlineString:
				instr.Operand = ParseString(text, lineNo);
				return;

			case OperandType.InlineVar:
			case OperandType.ShortInlineVar:
				switch (opcode.Code) {
				case Code.Ldarg: case Code.Ldarg_S: case Code.Ldarga: case Code.Ldarga_S: case Code.Starg: case Code.Starg_S:
					instr.Operand = ResolveParameter(text, lineNo);
					return;
				default:
					instr.Operand = ResolveLocal(text, lineNo, result);
					return;
				}

			case OperandType.InlineField:
				instr.Operand = ResolveField(text, tokenHint, lineNo);
				return;

			case OperandType.InlineMethod:
				instr.Operand = ResolveMethod(text, tokenHint, lineNo);
				return;

			case OperandType.InlineType:
				instr.Operand = ResolveType(text, tokenHint, lineNo);
				return;

			case OperandType.InlineTok:
				instr.Operand = ResolveTokenOperand(text, tokenHint, lineNo);
				return;

			case OperandType.InlineSig: {
				uint token = tokenHint ?? 0;
				if (token == 0 && !Workspace.TryParseToken(FirstToken(text), out token))
					throw Error(lineNo, "calli needs the token of an existing StandAloneSig (0x11xxxxxx).");
				var sig = (module as ModuleDefMD)?.ResolveToken(token) as StandAloneSig;
				if (sig?.MethodSig == null)
					throw Error(lineNo, "0x" + token.ToString("X8") + " is not a method signature token.");
				instr.Operand = sig.MethodSig;
				return;
			}

			default:
				throw Error(lineNo, "opcode " + opcode.Name + " is not supported.");
			}
		}

		static string FirstToken(string text) {
			text = text.Trim();
			int i = text.IndexOfAny(new[] { ' ', '\t', ',' });
			return i < 0 ? text : text.Substring(0, i);
		}

		long ParseInteger(string text, int lineNo, long min, long max) {
			var token = FirstToken(text);
			if (token.Equals("true", StringComparison.OrdinalIgnoreCase))
				return 1;
			if (token.Equals("false", StringComparison.OrdinalIgnoreCase))
				return 0;
			if (!ToolRegistry.TryParseInteger(token, out var value))
				throw Error(lineNo, "'" + text + "' is not an integer (decimal or 0x hex).");
			if (value < min || value > max)
				throw Error(lineNo, "integer " + token + " is out of range for this opcode.");
			// 0x80000000..0xFFFFFFFF for a 32-bit operand means the bit pattern
			if (max == uint.MaxValue && value > int.MaxValue)
				return unchecked((int)(uint)value);
			return (long)value;
		}

		double ParseDouble(string text, int lineNo) {
			var token = FirstToken(text);
			if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
				return d;
			throw Error(lineNo, "'" + text + "' is not a number.");
		}

		string ParseString(string text, int lineNo) {
			text = text.Trim();
			if (text == "null")
				throw Error(lineNo, "ldstr cannot load null; use ldnull.");
			if (!text.StartsWith("\"", StringComparison.Ordinal))
				return text;
			var sb = new StringBuilder();
			for (int i = 1; i < text.Length; i++) {
				char c = text[i];
				if (c == '"')
					return sb.ToString();
				if (c != '\\') {
					sb.Append(c);
					continue;
				}
				if (++i >= text.Length)
					break;
				switch (text[i]) {
				case 'n': sb.Append('\n'); break;
				case 'r': sb.Append('\r'); break;
				case 't': sb.Append('\t'); break;
				case '0': sb.Append('\0'); break;
				case 'a': sb.Append('\a'); break;
				case 'b': sb.Append('\b'); break;
				case 'f': sb.Append('\f'); break;
				case 'v': sb.Append('\v'); break;
				case 'u':
					if (i + 4 < text.Length && ushort.TryParse(text.Substring(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)) {
						sb.Append((char)code);
						i += 4;
					}
					else
						throw Error(lineNo, "bad \\u escape in string literal.");
					break;
				default: sb.Append(text[i]); break;
				}
			}
			throw Error(lineNo, "unterminated string literal.");
		}

		Parameter ResolveParameter(string text, int lineNo) {
			text = text.Trim();
			var ps = method.Parameters;
			var m = Regex.Match(text, @"\(?A_(\d+)\)?\s*$");
			int index;
			if (m.Success)
				index = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
			else if (!int.TryParse(FirstToken(text), NumberStyles.None, CultureInfo.InvariantCulture, out index)) {
				var name = FirstToken(text);
				var byName = ps.FirstOrDefault(p => name == "this" ? p.IsHiddenThisParameter : p.Name == name);
				if (byName == null)
					throw Error(lineNo, "no parameter named '" + name + "'. Parameters: " + string.Join(", ", ps.Select(p => p.Index + "=" + (p.IsHiddenThisParameter ? "this" : p.Name))));
				return byName;
			}
			if (index < 0 || index >= ps.Count)
				throw Error(lineNo, "argument index " + index + " is out of range (the method has " + ps.Count + " arguments" + (method.HasThis ? ", index 0 is 'this'" : "") + ").");
			return ps[index];
		}

		Local ResolveLocal(string text, int lineNo, AssembledCode result) {
			text = text.Trim();
			var all = existingLocals.Concat(result.NewLocals).ToList();
			var m = Regex.Match(text, @"\(?V_(\d+)\)?\s*$");
			int index;
			if (m.Success)
				index = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
			else if (!int.TryParse(FirstToken(text), NumberStyles.None, CultureInfo.InvariantCulture, out index)) {
				var name = FirstToken(text);
				var byName = all.FirstOrDefault(l => l.Name == name);
				if (byName == null)
					throw Error(lineNo, "no local named '" + name + "'. Use an index (0-" + (all.Count - 1) + ") or declare new locals with '.locals <type>'.");
				return byName;
			}
			if (index < 0 || index >= all.Count)
				throw Error(lineNo, "local index " + index + " is out of range (" + all.Count + " locals). Declare new locals with '.locals <type>' before using them.");
			return all[index];
		}

		// ---- metadata operands ----------------------------------------------------------------

		static string CleanMemberSpec(string text) {
			text = text.Trim();
			// "Type::Name(args) : returnType" (the listing format) -> drop the return type
			int ret = text.LastIndexOf(") : ", StringComparison.Ordinal);
			if (ret >= 0)
				return text.Substring(0, ret + 1);
			int colon = text.IndexOf(" : ", StringComparison.Ordinal);
			if (colon >= 0)
				return text.Substring(0, colon);
			return text;
		}

		IMDTokenProvider ResolveTokenInModule(uint token, int lineNo) {
			var resolved = Workspace.ResolveToken(module, token);
			if (resolved == null)
				throw Error(lineNo, "token 0x" + token.ToString("X8") + " does not exist in " + module.Name + ". Tokens are per module; use a name to reference a member of another assembly.");
			return resolved;
		}

		bool TryGetToken(string text, uint? tokenHint, out uint token) {
			if (Workspace.TryParseToken(FirstToken(text), out token))
				return true;
			if (tokenHint != null) {
				token = tokenHint.Value;
				return true;
			}
			return false;
		}

		List<IMemberDef> FindByName(string spec, int lineNo) {
			try {
				return s.Workspace.FindMembers(null, spec);
			}
			catch (ToolException) {
				// The type may live in a referenced assembly that dnSpy has not loaded yet: load the references and retry once.
				bool loadedAny = false;
				foreach (var asmRef in module.GetAssemblyRefs()) {
					try {
						if (s.Documents.FindAssembly(asmRef) == null && s.UI(() => s.Documents.Resolve(asmRef, module)) != null)
							loadedAny = true;
					}
					catch (Exception) {
					}
				}
				if (!loadedAny)
					throw;
				try {
					return s.Workspace.FindMembers(null, spec);
				}
				catch (ToolException ex) {
					throw Error(lineNo, ex.Message);
				}
			}
		}

		T PickDefinition<T>(string spec, int lineNo, string what) where T : class, IMemberDef {
			var found = FindByName(spec, lineNo).OfType<T>().ToList();
			if (found.Count > 1) {
				var local = found.Where(f => f.Module == module).ToList();
				if (local.Count >= 1)
					found = local;
			}
			if (found.Count == 1)
				return found[0];
			if (found.Count == 0)
				throw Error(lineNo, "no " + what + " matches '" + spec + "'. Use a token from get_method_il, or the full name 'Ns.Type::Name(paramTypes)'.");
			throw Error(lineNo, "'" + spec + "' matches " + found.Count + " " + what + "s; add parameter types or use a token:\n" +
				string.Join("\n", found.Take(12).Select(f => "  " + Fmt.Describe(s, f) + "  [" + Workspace.Label(f.Module) + "]")));
		}

		IMethod ResolveMethod(string text, uint? tokenHint, int lineNo) {
			if (text.Length == 0 && tokenHint == null)
				throw Error(lineNo, "a method operand is required (token or 'Ns.Type::Method').");
			if (TryGetToken(text, tokenHint, out uint token)) {
				if (ResolveTokenInModule(token, lineNo) is IMethod m && (m.IsMethod || m is MethodSpec))
					return m;
				throw Error(lineNo, "token 0x" + token.ToString("X8") + " is not a method.");
			}
			var def = PickDefinition<MethodDef>(CleanMemberSpec(text), lineNo, "method");
			return def.Module == module ? def : importer.Import(def);
		}

		IField ResolveField(string text, uint? tokenHint, int lineNo) {
			if (text.Length == 0 && tokenHint == null)
				throw Error(lineNo, "a field operand is required (token or 'Ns.Type::field').");
			if (TryGetToken(text, tokenHint, out uint token)) {
				if (ResolveTokenInModule(token, lineNo) is IField f && f.IsField)
					return f;
				throw Error(lineNo, "token 0x" + token.ToString("X8") + " is not a field.");
			}
			var def = PickDefinition<FieldDef>(CleanMemberSpec(text), lineNo, "field");
			return def.Module == module ? def : importer.Import(def);
		}

		ITypeDefOrRef ResolveType(string text, uint? tokenHint, int lineNo) {
			if (text.Length == 0 && tokenHint == null)
				throw Error(lineNo, "a type operand is required (token or 'Ns.Type').");
			if (TryGetToken(text, tokenHint, out uint token)) {
				if (ResolveTokenInModule(token, lineNo) is ITypeDefOrRef t)
					return t;
				throw Error(lineNo, "token 0x" + token.ToString("X8") + " is not a type.");
			}
			return ResolveTypeSig(text.Trim(), lineNo).ToTypeDefOrRef();
		}

		TypeSig ResolveTypeSig(string spec, int lineNo) {
			spec = spec.Trim();
			if (spec.EndsWith("[]", StringComparison.Ordinal))
				return new SZArraySig(ResolveTypeSig(spec.Substring(0, spec.Length - 2), lineNo));
			if (spec.EndsWith("&", StringComparison.Ordinal))
				return new ByRefSig(ResolveTypeSig(spec.Substring(0, spec.Length - 1), lineNo));
			if (spec.EndsWith("*", StringComparison.Ordinal))
				return new PtrSig(ResolveTypeSig(spec.Substring(0, spec.Length - 1), lineNo));
			if (Workspace.TryParseToken(spec, out uint token)) {
				if (ResolveTokenInModule(token, lineNo) is ITypeDefOrRef byToken)
					return byToken.ToTypeSig();
				throw Error(lineNo, "token 0x" + token.ToString("X8") + " is not a type.");
			}
			var corlib = module.CorLibTypes;
			switch (spec) {
			case "void": case "System.Void": return corlib.Void;
			case "bool": case "System.Boolean": return corlib.Boolean;
			case "char": case "System.Char": return corlib.Char;
			case "sbyte": case "int8": case "System.SByte": return corlib.SByte;
			case "byte": case "uint8": case "System.Byte": return corlib.Byte;
			case "short": case "int16": case "System.Int16": return corlib.Int16;
			case "ushort": case "uint16": case "System.UInt16": return corlib.UInt16;
			case "int": case "int32": case "System.Int32": return corlib.Int32;
			case "uint": case "uint32": case "System.UInt32": return corlib.UInt32;
			case "long": case "int64": case "System.Int64": return corlib.Int64;
			case "ulong": case "uint64": case "System.UInt64": return corlib.UInt64;
			case "float": case "float32": case "System.Single": return corlib.Single;
			case "double": case "float64": case "System.Double": return corlib.Double;
			case "string": case "System.String": return corlib.String;
			case "object": case "System.Object": return corlib.Object;
			case "nint": case "native int": case "System.IntPtr": return corlib.IntPtr;
			case "nuint": case "native uint": case "System.UIntPtr": return corlib.UIntPtr;
			case "typedref": case "System.TypedReference": return corlib.TypedReference;
			}
			if (spec.IndexOf('<') >= 0)
				throw Error(lineNo, "generic instantiations cannot be written by name ('" + spec + "'). Use the TypeSpec token shown by get_method_il (0x1Bxxxxxx).");
			var def = PickDefinition<TypeDef>(spec, lineNo, "type");
			var tdr = def.Module == module ? (ITypeDefOrRef)def : importer.Import(def);
			return tdr.ToTypeSig();
		}

		ITokenOperand ResolveTokenOperand(string text, uint? tokenHint, int lineNo) {
			if (TryGetToken(text, tokenHint, out uint token)) {
				if (ResolveTokenInModule(token, lineNo) is ITokenOperand op)
					return op;
				throw Error(lineNo, "token 0x" + token.ToString("X8") + " cannot be used with ldtoken.");
			}
			text = text.Trim();
			if (text.StartsWith("field ", StringComparison.OrdinalIgnoreCase))
				return (ITokenOperand)ResolveField(text.Substring(6), null, lineNo);
			if (text.StartsWith("method ", StringComparison.OrdinalIgnoreCase))
				return (ITokenOperand)ResolveMethod(text.Substring(7), null, lineNo);
			if (text.StartsWith("type ", StringComparison.OrdinalIgnoreCase))
				text = text.Substring(5);
			if (text.IndexOf("::", StringComparison.Ordinal) >= 0) {
				var member = PickDefinition<IMemberDef>(CleanMemberSpec(text), lineNo, "member");
				switch (member) {
				case MethodDef md: return (ITokenOperand)(md.Module == module ? md : importer.Import(md));
				case FieldDef fd: return (ITokenOperand)(fd.Module == module ? fd : importer.Import(fd));
				}
			}
			return ResolveType(text, null, lineNo);
		}
	}
}
