using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using dnlib.DotNet;
using dnlib.PE;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Debugger.DotNet.Metadata;
using dnSpy.Contracts.Debugger.Evaluation;
using dnSpy.Contracts.Debugger.Text;
using DnSpyMcp.Core;
using DnSpyMcp.Mcp;
using Microsoft.Win32.SafeHandles;

namespace DnSpyMcp.Tools {
	// Looking at a paused program: threads, call stack, variables, expressions, memory and modules.
	partial class DebugTools {
		static string DescribeThread(DbgThread thread) {
			var sb = new StringBuilder();
			sb.Append("id ").Append(thread.Id);
			if (thread.ManagedId != null)
				sb.Append(" (managed ").Append(thread.ManagedId).Append(')');
			sb.Append("  ").Append(thread.IsMain ? "main" : thread.Kind);
			var name = thread.HasName() ? thread.UIName : null;
			if (!string.IsNullOrEmpty(name))
				sb.Append("  '").Append(name).Append('\'');
			var state = thread.State?.Select(st => st.LocalizedState ?? st.State).Where(st => !string.IsNullOrEmpty(st)).ToList();
			if (state != null && state.Count > 0)
				sb.Append("  [").Append(string.Join(", ", state)).Append(']');
			return sb.ToString();
		}

		[McpTool("debug_threads", "Lists the threads of the debugged program and, while it is paused, where each of them is. '>' marks the current thread.",
			Title = "List threads", Kind = ToolKind.Debug, ReadOnly = true)]
		string DebugThreads() {
			var session = Active();
			bool paused = session.IsPaused;
			var current = paused ? ResolveThread(session, null) : null;
			var rows = new List<string>();
			foreach (var thread in session.Manager.Processes.SelectMany(p => p.Runtimes).SelectMany(r => r.Threads)) {
				var row = (thread == current ? "> " : "  ") + DescribeThread(thread);
				if (paused) {
					var frames = GetFrames(thread, 1);
					row += frames.Length == 0 ? "  (no managed code)" : "  at " + DescribeFrame(frames[0]);
					CloseFrames(session, frames);
				}
				rows.Add(row);
			}
			return Pager.Items(rows, 0, 300, "threads");
		}

		[McpTool("debug_stack", "The call stack of a thread while the program is paused: method, IL offset and module of each frame. The frame number is what debug_locals and debug_evaluate take.",
			Title = "Call stack", Kind = ToolKind.Debug, ReadOnly = true)]
		string DebugStack(
			[Desc("Thread id (see debug_threads). Default: the thread that stopped.")] string thread = null,
			[Desc("Maximum number of frames. Default 40.")] int maxFrames = 40) {
			var session = Paused();
			var dbgThread = ResolveThread(session, thread);
			maxFrames = Math.Max(1, Math.Min(1000, maxFrames));
			var frames = GetFrames(dbgThread, maxFrames + 1);
			try {
				if (frames.Length == 0)
					return "Thread " + dbgThread.Id + " has no managed frames.";
				var sb = new StringBuilder();
				sb.Append("Thread ").Append(dbgThread.Id).AppendLine(", innermost frame first:");
				for (int i = 0; i < Math.Min(frames.Length, maxFrames); i++)
					sb.Append('#').Append(i).Append("  ").AppendLine(DescribeFrame(frames[i]));
				if (frames.Length > maxFrames)
					sb.AppendLine("… more frames follow (raise max_frames)");
				return sb.ToString().TrimEnd();
			}
			finally {
				CloseFrames(session, frames);
			}
		}

		// ---- evaluation ---------------------------------------------------------------------

		const DbgValueFormatterOptions ValueOptions = DbgValueFormatterOptions.FuncEval | DbgValueFormatterOptions.ToString | DbgValueFormatterOptions.Decimal;
		const DbgValueFormatterTypeOptions TypeOptions = DbgValueFormatterTypeOptions.IntrinsicTypeKeywords | DbgValueFormatterTypeOptions.Namespaces;
		// Compiler-generated members are the backing fields of auto-properties: the property already shows the value.
		const DbgValueNodeEvaluationOptions NodeOptions = DbgValueNodeEvaluationOptions.HideCompilerGeneratedMembers;
		const int MaxNodes = 400;

		/// <summary>Runs <paramref name="action"/> with an evaluation context for a stack frame and releases everything afterwards.</summary>
		string Evaluate(DebugSession session, string thread, int frameIndex, CancellationToken token, Func<DbgLanguage, DbgEvaluationInfo, string> action) {
			lock (inspecting) {
				Paused(); // still?
				try {
					return EvaluateCore(session, thread, frameIndex, token, action);
				}
				catch (Exception ex) when (!(ex is OperationCanceledException) && !session.IsPaused) {
					throw new ToolException("The program was resumed or has ended while the value was being read. See debug_status.");
				}
			}
		}

		string EvaluateCore(DebugSession session, string thread, int frameIndex, CancellationToken token, Func<DbgLanguage, DbgEvaluationInfo, string> action) {
			var dbgThread = ResolveThread(session, thread);
			if (frameIndex < 0)
				throw new ToolException("'frame' must be 0 or more.");
			var frames = GetFrames(dbgThread, frameIndex + 1);
			try {
				if (frameIndex >= frames.Length)
					throw new ToolException(frames.Length == 0 ? "Thread " + dbgThread.Id + " is not in managed code." : "Frame #" + frameIndex + " does not exist: the thread has " + frames.Length + " frame(s), see debug_stack.");
				var frame = frames[frameIndex];
				var language = S.GetService<DbgLanguageService>().GetCurrentLanguage(frame.Runtime.RuntimeKindGuid);
				if (language == null)
					throw new ToolException("No expression evaluator is available for this runtime.");
				var context = language.CreateContext(frame, cancellationToken: token);
				try {
					return action(language, new DbgEvaluationInfo(context, frame, token));
				}
				finally {
					context.Close();
				}
			}
			finally {
				CloseFrames(session, frames);
			}
		}

		static string Write(Action<IDbgTextWriter> write) {
			var writer = new DbgStringBuilderTextWriter();
			try {
				write(writer);
			}
			catch (OperationCanceledException) {
				throw;
			}
			catch (Exception ex) {
				return "<" + ex.Message + ">";
			}
			return writer.Text;
		}

		sealed class NodePrinter {
			readonly DebugSession session;
			readonly DbgEvaluationInfo evalInfo;
			readonly StringBuilder sb;
			int count;

			public NodePrinter(DebugSession session, DbgEvaluationInfo evalInfo, StringBuilder sb) {
				this.session = session;
				this.evalInfo = evalInfo;
				this.sb = sb;
			}

			static string ShortValue(string value) => value.Length <= 2000 ? value : value.Substring(0, 2000) + "… (" + value.Length + " characters)";

			/// <summary>Prints 'name = value   (type)' and, down to <paramref name="depth"/> levels, the members or elements.</summary>
			/// <param name="offset">First child to show (only for the outermost node).</param>
			/// <param name="limit">Most children to show; 0 = the usual number.</param>
			public void Print(DbgValueNode node, string name, int indent, int depth, ulong offset, int limit) {
				evalInfo.CancellationToken.ThrowIfCancellationRequested();
				count++;
				sb.Append(' ', indent * 2).Append(name ?? Write(w => node.FormatName(evalInfo, w, DbgValueFormatterOptions.None, null)));
				if (node.HasError) {
					sb.Append(" = <error: ").Append(node.ErrorMessage).AppendLine(">");
					return;
				}
				string type = null;
				if (node.HasValue) {
					sb.Append(" = ").Append(ShortValue(Write(w => node.FormatValue(evalInfo, w, ValueOptions, null))));
					type = Write(w => node.FormatActualType(evalInfo, w, TypeOptions, DbgValueFormatterOptions.None, null));
					if (type.Length > 0)
						sb.Append("   (").Append(type).Append(')');
				}
				if (node.HasValue && (type == "byte[]" || type == "sbyte[]" || type == "char[]") && AppendRawArray(node.Value, type == "char[]" ? 2 : 1, depth > 0 ? limit > 0 ? limit : 256 : 32, offset))
					return;
				if (limit <= 0)
					limit = 64;

				bool expandable = node.HasChildren == true && !(node.HasValue && node.Value.ValueType != DbgSimpleValueType.Other);
				if (!expandable) {
					sb.AppendLine();
					return;
				}
				// The internals of a collection are only of interest when asked for ("list,raw").
				if (depth <= 0 || node.ImageName == PredefinedDbgValueNodeImageNames.RawView) {
					sb.AppendLine("  {…}");
					return;
				}
				sb.AppendLine();
				ulong total = node.GetChildCount(evalInfo);
				if (offset > total)
					offset = total;
				ulong end = Math.Min(total, offset + (ulong)limit);
				for (ulong index = offset; index < end; index++) {
					if (count >= MaxNodes) {
						end = index;
						break;
					}
					// One at a time: dnSpy fails when a range covers both ordinary members and the 'Static members' group.
					var children = node.GetChildren(evalInfo, index, 1, NodeOptions);
					try {
						foreach (var child in children)
							Print(child, null, indent + 1, depth - 1, 0, child.ImageName == PredefinedDbgValueNodeImageNames.StaticMembers ? 64 : 32);
					}
					finally {
						session.Manager.Close(children);
					}
				}
				if (end < total)
					sb.Append(' ', (indent + 1) * 2).Append("… ").Append(total - end).Append(" more of ").Append(total).AppendLine(indent == 0 ? " (continue with offset=" + end + ")" : string.Empty);
			}

			/// <summary>Byte and character arrays are data (keys, buffers): a dump says more than one line per element.</summary>
			bool AppendRawArray(DbgValue value, int elementSize, int maxBytes, ulong offset) {
				DbgRawAddressValue? raw;
				try { raw = value.GetRawAddressValue(true); } catch (Exception) { return false; }
				if (raw == null || raw.Value.Length == 0 || raw.Value.Length > int.MaxValue)
					return false;
				ulong length = raw.Value.Length, start = Math.Min(offset * (ulong)elementSize, length);
				int size = (int)Math.Min((ulong)maxBytes, length - start);
				var bytes = session.Manager.CurrentProcess.Current?.ReadMemory(raw.Value.Address + start, size) ?? value.Process.ReadMemory(raw.Value.Address + start, size);
				sb.Append("  data at 0x").Append(raw.Value.Address.ToString("X")).Append(", ").Append(length).Append(" bytes");
				if (maxBytes <= 32) {
					sb.Append(": ").Append(BitConverter.ToString(bytes).Replace("-", string.Empty)).AppendLine((ulong)size < length ? "…" : string.Empty);
					return true;
				}
				sb.AppendLine().AppendLine(MetadataTools.HexDump(bytes, (long)start, 0, bytes.Length).TrimEnd());
				if (start + (ulong)size < length)
					sb.Append("… ").Append(length - start - (ulong)size).Append(" more bytes (continue with offset=").Append((start + (ulong)size) / (ulong)elementSize).AppendLine(", or raise limit)");
				return true;
			}
		}

		[McpTool("debug_locals", "The parameters and local variables of a stack frame while the program is paused. '{…}' marks a value with members: look inside with debug_evaluate, or raise depth.",
			Title = "Locals", Kind = ToolKind.Debug, ReadOnly = true)]
		string DebugLocals(
			[Desc("Frame number from debug_stack (0 = innermost). Default 0.")] int frame = 0,
			[Desc("Thread id (see debug_threads). Default: the thread that stopped.")] string thread = null,
			[Desc("How many levels of members to expand (0-3). Default 0.")] int depth = 0,
			ToolContext context = null) {
			var session = Paused();
			return Evaluate(session, thread, frame, context.Cancellation, (language, evalInfo) => {
				var infos = language.LocalsProvider.GetNodes(evalInfo, NodeOptions, DbgLocalsValueNodeEvaluationOptions.None);
				try {
					if (infos.Length == 0)
						return "Frame #" + frame + " has no parameters or locals.";
					var sb = new StringBuilder();
					var printer = new NodePrinter(session, evalInfo, sb);
					foreach (var group in infos.GroupBy(i => i.Kind == DbgLocalsValueNodeKind.Parameter)) {
						sb.AppendLine(group.Key ? "parameters:" : "locals:");
						foreach (var info in group)
							printer.Print(info.ValueNode, null, 1, Math.Max(0, Math.Min(3, depth)), 0, 32);
					}
					return sb.ToString().TrimEnd();
				}
				finally {
					session.Manager.Close(infos.Select(i => i.ValueNode));
				}
			});
		}

		[McpTool("debug_evaluate", "Evaluates a C# expression in a paused stack frame and lists the members or elements of the result; byte arrays are shown as a hex dump. Private members are accessible; 'list,raw' shows the internals of a collection. Calling methods and assigning (attempts = 0) work too and take effect in the program.",
			Title = "Evaluate expression", Kind = ToolKind.Debug)]
		string DebugEvaluate(
			[Desc("The C# expression, e.g. 'this.secret', 'args[0]', 'checker.Check(\"test\")', 'ok = true'.")] string expression,
			[Desc("Frame number from debug_stack (0 = innermost). Default 0.")] int frame = 0,
			[Desc("Thread id (see debug_threads). Default: the thread that stopped.")] string thread = null,
			[Desc("How many levels of members to expand (0-4). Default 1.")] int depth = 1,
			[Desc("First member or element to list, to page through a large collection. Default 0.")] int offset = 0,
			[Desc("Maximum number of members, elements or (for byte arrays) bytes to show. Default 64, for bytes 256.")] int limit = 0,
			ToolContext context = null) {
			if (string.IsNullOrWhiteSpace(expression))
				throw new ToolException("'expression' is required.");
			expression = expression.Trim().TrimEnd(';');
			var session = Paused();
			return Evaluate(session, thread, frame, context.Cancellation, (language, evalInfo) => {
				var evaluator = language.ExpressionEvaluator;
				var result = language.ValueNodeFactory.Create(evalInfo, expression, NodeOptions, DbgEvaluationOptions.Expression, evaluator.CreateExpressionEvaluatorState());
				var node = result.ValueNode;
				try {
					if (node.HasError)
						throw new ToolException("Cannot evaluate '" + expression + "': " + node.ErrorMessage);
					var sb = new StringBuilder();
					new NodePrinter(session, evalInfo, sb).Print(node, expression, 0, Math.Max(0, Math.Min(4, depth)), (ulong)Math.Max(0, offset), Math.Max(0, Math.Min(4096, limit)));
					return sb.ToString().TrimEnd();
				}
				finally {
					session.Manager.Close(node);
				}
			});
		}

		// ---- memory and modules -------------------------------------------------------------

		DbgProcess CurrentProcess(DebugSession session) =>
			session.Manager.CurrentProcess.Current ?? session.Manager.Processes.FirstOrDefault() ?? throw new ToolException("There is no process to read from yet.");

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);
		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool ReadProcessMemory(SafeProcessHandle process, IntPtr address, byte[] buffer, IntPtr size, IntPtr bytesRead);

		/// <summary>Splits a memory range into parts that can and cannot be read. (dnSpy reads what is not mapped as zeros.)</summary>
		static List<(ulong Address, int Size, bool Readable)> ReadableParts(DbgProcess process, ulong address, int size) {
			const int pageSize = 4096, PROCESS_VM_READ = 0x10;
			var parts = new List<(ulong Address, int Size, bool Readable)>();
			using (var handle = OpenProcess(PROCESS_VM_READ, false, process.Id)) {
				var probe = new byte[1];
				while (size > 0) {
					int length = Math.Min(size, pageSize - (int)(address % pageSize));
					bool readable = handle.IsInvalid || ReadProcessMemory(handle, unchecked((IntPtr)(long)address), probe, (IntPtr)1, IntPtr.Zero);
					int last = parts.Count - 1;
					if (last >= 0 && parts[last].Readable == readable)
						parts[last] = (parts[last].Address, parts[last].Size + length, readable);
					else
						parts.Add((address, length, readable));
					if (address > ulong.MaxValue - (ulong)length)
						break;
					address += (ulong)length;
					size -= length;
				}
			}
			return parts;
		}

		[McpTool("debug_read_memory", "Shows raw memory of the debugged process as a hex dump.",
			Title = "Read process memory", Kind = ToolKind.Debug, ReadOnly = true)]
		string DebugReadMemory(
			[Desc("Start address, e.g. 0x00007FF8AB120000.")] string address,
			[Desc("Number of bytes to read (1-8192). Default 256.")] int size = 256) {
			var session = Active();
			if (!ToolRegistry.TryParseInteger(address, out var start) || start < 0 || start > ulong.MaxValue)
				throw new ToolException("'address' must be a number such as 0x7FF8AB120000.");
			size = Math.Max(1, Math.Min(8192, size));
			var process = CurrentProcess(session);
			var parts = ReadableParts(process, (ulong)start, size);
			if (!parts.Any(p => p.Readable))
				throw new ToolException("There is no readable memory at 0x" + ((ulong)start).ToString("X") + " in process " + process.Id + ".");
			var sb = new StringBuilder();
			foreach (var part in parts) {
				if (part.Readable) {
					var bytes = process.ReadMemory(part.Address, part.Size);
					sb.AppendLine(MetadataTools.HexDump(bytes, (long)part.Address, 0, bytes.Length).TrimEnd());
				}
				else
					sb.Append("0x").Append(part.Address.ToString("X")).Append(": ").Append(part.Size).AppendLine(" bytes that cannot be read");
			}
			return sb.ToString().TrimEnd();
		}

		static bool IsFrameworkModule(DbgModule module) {
			if (module.IsInMemory || module.IsDynamic)
				return false;
			var file = module.Filename ?? string.Empty;
			return file.IndexOf(@"\Windows\Microsoft.NET\", StringComparison.OrdinalIgnoreCase) >= 0 || file.IndexOf(@"\Windows\assembly\", StringComparison.OrdinalIgnoreCase) >= 0 ||
				file.IndexOf(@"\dotnet\shared\", StringComparison.OrdinalIgnoreCase) >= 0;
		}

		[McpTool("debug_modules", "Lists the .NET modules the debugged program has loaded, including modules that exist only in memory (unpacked or generated at run time). Save one to disk with debug_dump_module.",
			Title = "List loaded modules", Kind = ToolKind.Debug, ReadOnly = true)]
		string DebugModules(
			[Desc("Only modules whose name or path contains this text.")] string filter = null,
			[Desc("Also list framework modules. Default false.")] bool includeFramework = false) {
			var session = Active();
			var modules = session.Manager.Processes.SelectMany(p => p.Runtimes).SelectMany(r => r.Modules).OrderBy(m => m.Order).ToList();
			var rows = new List<string>();
			int hidden = 0;
			foreach (var module in modules) {
				if (!string.IsNullOrWhiteSpace(filter) && ((module.Name + " " + module.Filename).IndexOf(filter.Trim(), StringComparison.OrdinalIgnoreCase) < 0))
					continue;
				if (!includeFramework && string.IsNullOrWhiteSpace(filter) && IsFrameworkModule(module)) {
					hidden++;
					continue;
				}
				var sb = new StringBuilder();
				sb.Append('#').Append(module.Order).Append("  ").Append(module.Name);
				if (module.HasAddress)
					sb.Append("  0x").Append(module.Address.ToString("X")).Append(", ").Append(Fmt.Size(module.Size));
				if (module.IsDynamic)
					sb.Append("  DYNAMIC (generated with Reflection.Emit)");
				else if (module.IsInMemory)
					sb.Append("  IN MEMORY ONLY");
				if (!string.IsNullOrEmpty(module.Filename) && module.Filename != module.Name)
					sb.Append("  ").Append(module.Filename);
				rows.Add(sb.ToString());
			}
			return Pager.Items(rows, 0, 500, "modules") + (hidden > 0 ? "\n(" + hidden + " framework modules not listed; include_framework=true shows them)" : string.Empty);
		}

		static DbgModule FindModule(DebugSession session, string text) {
			var modules = session.Manager.Processes.SelectMany(p => p.Runtimes).SelectMany(r => r.Modules).ToList();
			text = (text ?? string.Empty).Trim();
			var matches = new List<DbgModule>();
			if (ToolRegistry.TryParseInteger(text.TrimStart('#'), out var number) && number >= 0) {
				matches = modules.Where(m => m.Order == number).ToList();
				if (matches.Count == 0 || text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
					matches = modules.Where(m => m.HasAddress && number >= m.Address && number < m.Address + m.Size).ToList();
			}
			if (matches.Count == 0)
				matches = modules.Where(m => string.Equals(m.Name, text, StringComparison.OrdinalIgnoreCase) || string.Equals(m.Filename, text, StringComparison.OrdinalIgnoreCase) ||
					string.Equals(Path.GetFileNameWithoutExtension(m.Name), text, StringComparison.OrdinalIgnoreCase)).ToList();
			if (matches.Count == 0)
				throw new ToolException("No loaded module matches '" + text + "'. See debug_modules.");
			if (matches.Count > 1)
				throw new ToolException("Several loaded modules match '" + text + "': " + string.Join(", ", matches.Select(m => "#" + m.Order + " " + m.Name)) + ". Use the number.");
			return matches[0];
		}

		/// <summary>Turns a module as the loader mapped it (sections at their virtual addresses) back into a file.</summary>
		static byte[] MemoryToFileLayout(byte[] memory) {
			using (var image = new PEImage(memory, ImageLayout.Memory, true)) {
				var optional = image.ImageNTHeaders.OptionalHeader;
				uint alignment = Math.Max(1, optional.FileAlignment);
				long size = optional.SizeOfHeaders;
				foreach (var section in image.ImageSectionHeaders)
					size = Math.Max(size, (long)section.PointerToRawData + section.SizeOfRawData);
				size = (size + alignment - 1) / alignment * alignment;
				if (size <= 0 || size > (long)memory.Length + 64 * 1024 * 1024)
					throw new BadImageFormatException("The section table is damaged.");
				var file = new byte[size];
				Buffer.BlockCopy(memory, 0, file, 0, (int)Math.Min(optional.SizeOfHeaders, Math.Min(memory.Length, file.Length)));
				foreach (var section in image.ImageSectionHeaders) {
					long source = (uint)section.VirtualAddress, target = section.PointerToRawData;
					long length = Math.Min(section.SizeOfRawData, Math.Min(memory.Length - source, file.Length - target));
					if (length > 0)
						Buffer.BlockCopy(memory, (int)source, file, (int)target, (int)length);
				}
				RestorePE32Headers(file);
				return file;
			}
		}

		/// <summary>
		/// A 64-bit process converts the headers of an AnyCPU file from PE32 to PE32+ when it loads it. As a file that is not
		/// valid (Windows refuses to start it), so this converts them back.
		/// </summary>
		static void RestorePE32Headers(byte[] file) {
			const int size32 = 0xE0, size64 = 0xF0, sectionSize = 40;
			if (file.Length < 0x200)
				return;
			int pe = BitConverter.ToInt32(file, 0x3C);
			if (pe < 0 || pe > file.Length - 24 - size64 || BitConverter.ToUInt32(file, pe) != 0x4550)
				return;
			int optional = pe + 24;
			// The machine type is still i386; no real PE32+ file has that.
			if (BitConverter.ToUInt16(file, pe + 4) != 0x14C || BitConverter.ToUInt16(file, pe + 20) != size64 || BitConverter.ToUInt16(file, optional) != 0x20B)
				return;
			int sectionBytes = BitConverter.ToUInt16(file, pe + 6) * sectionSize;
			if (optional + size64 + sectionBytes > file.Length)
				return;

			void Put(int offset, uint value, int count = 4) => Buffer.BlockCopy(BitConverter.GetBytes(value), 0, file, offset, count);
			// BaseOfData is missing in PE32+: it is the first section that has no code.
			uint baseOfData = 0;
			for (int i = 0; i < sectionBytes && baseOfData == 0; i += sectionSize) {
				if ((BitConverter.ToUInt32(file, optional + size64 + i + 36) & 0x20) == 0)
					baseOfData = BitConverter.ToUInt32(file, optional + size64 + i + 12);
			}
			uint imageBase = BitConverter.ToUInt32(file, optional + 24);
			Put(pe + 20, size32, 2);
			Put(optional, 0x10B, 2);
			Put(optional + 24, baseOfData);
			Put(optional + 28, imageBase);
			for (int i = 0; i < 4; i++) // stack and heap sizes: 64 -> 32 bits
				Put(optional + 72 + i * 4, BitConverter.ToUInt32(file, optional + 72 + i * 8));
			int rest = 104 - 88; // everything behind them moves up
			Buffer.BlockCopy(file, optional + 104, file, optional + 88, size64 - 104 + sectionBytes);
			Array.Clear(file, optional + size32 + sectionBytes, rest);
		}

		static bool TryDescribeModule(byte[] file, out string description) {
			try {
				using (var module = ModuleDefMD.Load(file)) {
					int methods = module.GetTypes().Sum(t => t.Methods.Count);
					description = module.Name + ", " + module.GetTypes().Count() + " types, " + methods + " methods";
					return true;
				}
			}
			catch (Exception ex) {
				description = ex.Message;
				return false;
			}
		}

		[McpTool("debug_dump_module", "Saves a module of the debugged program from its memory to a new file, the way it is at this moment: use it for modules that only exist in memory, or whose code was decrypted at run time. The file is then opened in dnSpy for analysis.",
			Title = "Save module from memory", Kind = ToolKind.Debug)]
		string DebugDumpModule(
			[Desc("The module: number from debug_modules ('#12'), name, or an address inside it.")] string module,
			[Desc("Absolute path of the file to create.")] string outputPath,
			[Desc("Overwrite the output file if it exists. Default false.")] bool overwrite = false,
			[Desc("Open the file in dnSpy afterwards. Default true.")] bool open = true) {
			var session = Active();
			var target = FindModule(session, module);
			var path = EditTools.PrepareOutputPath(S, outputPath, overwrite);
			byte[] file = null;
			string description = null;
			bool valid = false;
			if (target.IsDynamic || !target.HasAddress) {
				// There is no image in memory: dnSpy reads such modules through the debugger's metadata interface.
				var metadata = S.GetService<DbgMetadataService>().TryGetMetadata(target);
				if (metadata == null)
					throw new ToolException(target.Name + " is generated at run time and its metadata is not available. Pause the program after the module has been created and try again.");
				try {
					var stream = new MemoryStream();
					metadata.Write(stream);
					file = stream.ToArray();
				}
				catch (Exception ex) {
					throw new ToolException(target.Name + " is generated at run time and cannot be written as a file: " + ex.Message);
				}
				valid = TryDescribeModule(file, out description);
			}
			else {
				var memory = CurrentProcess(session).ReadMemory(target.Address, checked((int)target.Size));
				if (target.ImageLayout != DbgImageLayout.File) {
					try {
						file = MemoryToFileLayout(memory);
						valid = TryDescribeModule(file, out description);
					}
					catch (Exception ex) {
						description = ex.Message;
					}
				}
				if (!valid && TryDescribeModule(memory, out var asFile)) {
					// Mapped as a flat file (or already in file layout)
					file = memory;
					description = asFile;
					valid = true;
				}
				file = file ?? memory;
			}
			File.WriteAllBytes(path, file);
			var sb = new StringBuilder();
			sb.Append("Saved ").Append(target.Name).Append(" from memory to ").Append(path).Append(" (").Append(Fmt.Size(file.Length)).AppendLine(").");
			if (!valid)
				return sb.Append("The result is not a loadable .NET module (").Append(description).Append("): the headers in memory are probably damaged on purpose. The raw bytes were saved for further work.").ToString();
			sb.Append("Contents: ").AppendLine(description);
			if (open) {
				var opened = OpenDocument(path);
				sb.Append(opened != null ? "It is open in dnSpy as '" + Workspace.Label(opened) + "'." : "It could not be opened in dnSpy; try open_assembly.");
			}
			return sb.ToString().TrimEnd();
		}
	}
}
