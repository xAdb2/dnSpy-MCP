using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using dnlib.DotNet;
using dnSpy.Contracts.Debugger.Breakpoints.Code;
using dnSpy.Contracts.Debugger.DotNet.Breakpoints.Code;
using dnSpy.Contracts.Debugger.DotNet.Code;
using dnSpy.Contracts.Debugger.Exceptions;
using dnSpy.Contracts.Output;
using DnSpyMcp.Core;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Tools {
	// Breakpoints, log points and "break when this exception is thrown".
	partial class DebugTools {
		DbgCodeBreakpointsService Breakpoints() => Settled(S.GetService<DbgCodeBreakpointsService>());

		/// <summary>
		/// dnSpy loads the saved breakpoints and exception settings, and applies changes to them, later on its debugger thread
		/// (and what runs there may queue one more step). Lets that finish, so that the state read next is the current one.
		/// </summary>
		T Settled<T>(T service) {
			for (int i = 0; i < 3; i++)
				S.Debug?.Synchronize();
			return service;
		}

		// ---- log points ---------------------------------------------------------------------

		/// <summary>dnSpy writes the messages of log points ("tracepoints") to this pane of its Output window; the prefix identifies ours.</summary>
		static readonly Guid debugOutputPane = new Guid("7B6E802A-B58C-4689-877E-3358FCDCEFAC");
		const string LogPrefix = "[log] ";

		/// <summary>dnSpy can put the time in front of each line, e.g. "16:32:49.002 " (the exact form depends on the culture).</summary>
		static readonly Regex timestamp = new Regex(@"^\d{1,2}\D\d{2}\D\d{2}\D\d{1,7} ", RegexOptions.CultureInvariant);

		readonly object logLock = new object();
		int logPosition, logSession = -1;
		/// <summary>There is or was a log point: messages can still be waiting although it was removed meanwhile.</summary>
		volatile bool logUsed;

		string ReadDebugPane() {
			var output = S.TryGetService<IOutputService>();
			if (output == null)
				return string.Empty;
			// ContextIdle: after the messages that are still on their way to the pane.
			return S.Dispatcher.Invoke(() => output.GetTextPane(debugOutputPane)?.GetText(), DispatcherPriority.ContextIdle) ?? string.Empty;
		}

		bool HasLogPoints() => Breakpoints().Breakpoints.Any(b => b.Trace?.Message?.StartsWith(LogPrefix, StringComparison.Ordinal) == true);

		/// <summary>The log point messages since the last call, or null.</summary>
		string DrainLog(DebugSession session) {
			if (!logUsed && !(logUsed = HasLogPoints()))
				return null;
			lock (logLock) {
				int current = session.Mark().Started;
				var text = ReadDebugPane();
				// dnSpy clears the pane when a session starts (and the user can clear it at any time).
				if (logSession != current || text.Length < logPosition)
					logPosition = 0;
				logSession = current;
				var lines = text.Substring(logPosition).Replace("\r\n", "\n").Split('\n');
				logPosition = text.Length;
				var result = new List<string>();
				bool inLog = false;
				foreach (var raw in lines) {
					var line = timestamp.Replace(raw, string.Empty);
					// A message can span lines ($CALLSTACK): the continuation lines start with a tab.
					if (line.StartsWith(LogPrefix, StringComparison.Ordinal)) {
						inLog = true;
						result.Add(line.Substring(LogPrefix.Length));
					}
					else if (inLog && line.StartsWith("\t", StringComparison.Ordinal) && line.Trim().Length > 0)
						result.Add(line);
					else
						inLog = false;
				}
				if (result.Count == 0)
					return null;
				const int shown = 200;
				return (result.Count > shown ? "… (" + (result.Count - shown) + " earlier lines; they are in dnSpy's Output window, pane 'Debug')\n" : string.Empty) +
					string.Join("\n", result.Skip(Math.Max(0, result.Count - shown)).Select(l => l.Length > 600 ? l.Substring(0, 600) + "…" : l));
			}
		}

		static readonly Regex formatSpecifier = new Regex(@",\s*[a-z]{1,8}\s*$", RegexOptions.CultureInvariant);

		/// <summary>
		/// Makes the {expressions} of a log message print decimal numbers like all other tools do (dnSpy's own setting is
		/// hexadecimal by default), unless they already have a format specifier such as ",h".
		/// </summary>
		static string WithDecimalNumbers(string message) {
			var sb = new StringBuilder();
			for (int i = 0; i < message.Length; i++) {
				char c = message[i];
				if (c == '\\' && i + 1 < message.Length) {
					sb.Append(c).Append(message[++i]);
					continue;
				}
				if (c != '{') {
					sb.Append(c);
					continue;
				}
				int depth = 0, end = i;
				char quote = '\0';
				for (; end < message.Length; end++) {
					char d = message[end];
					if (quote != '\0') {
						if (d == '\\')
							end++;
						else if (d == quote)
							quote = '\0';
					}
					else if (d == '"' || d == '\'')
						quote = d;
					else if (d == '{')
						depth++;
					else if (d == '}' && --depth == 0)
						break;
				}
				if (end >= message.Length)
					throw new ToolException("The log message has a '{' without the matching '}'. Write \\{ for a literal brace.");
				var expression = message.Substring(i + 1, end - i - 1);
				sb.Append('{').Append(expression).Append(formatSpecifier.IsMatch(expression) ? string.Empty : ",d").Append('}');
				i = end;
			}
			return sb.ToString();
		}

		// ---- breakpoints --------------------------------------------------------------------

		string DescribeBreakpoint(DbgCodeBreakpoint bp) {
			var sb = new StringBuilder();
			sb.Append('#').Append(bp.Id).Append("  ");
			if (bp.Location is DbgDotNetCodeLocation location) {
				var method = ResolveFunction(location.Module, location.Token);
				sb.Append(method != null ? Fmt.FullSignature(S, method) : "method 0x" + location.Token.ToString("X8")).Append(" + ").Append(Fmt.IL(location.Offset))
					.Append("  [").Append(System.IO.Path.GetFileName(location.Module.ModuleName)).Append(']');
			}
			else
				sb.Append(bp.Location);
			if (!bp.IsEnabled)
				sb.Append("  DISABLED");
			if (bp.Condition != null)
				sb.Append("  condition: ").Append(bp.Condition.Value.Condition);
			if (bp.HitCount != null)
				sb.Append("  from hit ").Append(bp.HitCount.Value.Count);
			if (bp.Trace != null) {
				var message = bp.Trace.Value.Message ?? string.Empty;
				sb.Append(bp.Trace.Value.Continue ? "  logs: " : "  logs and stops: ").Append(message.StartsWith(LogPrefix, StringComparison.Ordinal) ? message.Substring(LogPrefix.Length).Replace(",d}", "}") : message);
			}
			if (S.Debug?.IsDebugging == true) {
				var hits = S.TryGetService<DbgCodeBreakpointHitCountService>()?.GetHitCount(bp);
				if (hits != null)
					sb.Append("  hits: ").Append(hits);
				var bound = bp.BoundBreakpoints;
				var problem = bound.Select(b => b.Message).FirstOrDefault(m => m.Severity != DbgBoundCodeBreakpointSeverity.None && !string.IsNullOrEmpty(m.Message));
				if (!string.IsNullOrEmpty(problem.Message))
					sb.Append("  (").Append(problem.Message).Append(')');
				else if (bound.Length == 0 && bp.IsEnabled)
					sb.Append("  (its module is not loaded yet)");
			}
			return sb.ToString();
		}

		static void CheckInstructionOffset(MethodDef method, uint offset) {
			var instructions = method.Body?.Instructions;
			if (instructions == null || instructions.Any(i => i.Offset == offset))
				return;
			var before = instructions.LastOrDefault(i => i.Offset < offset);
			var after = instructions.FirstOrDefault(i => i.Offset > offset);
			throw new ToolException(Fmt.IL(offset) + " is not the start of an instruction in " + method.Name + ". Nearest: " +
				string.Join(", ", new[] { before, after }.Where(i => i != null).Select(i => Fmt.IL(i.Offset))) + ". See decompile_method with il_offsets=true.");
		}

		[McpTool("breakpoint_set", "Sets a breakpoint at the start of a method or at an IL offset inside it, before or during a debug session. With 'log' it becomes a log point: it records a message on every hit and the program runs on, which is the quickest way to watch many calls. Setting it again at the same place replaces its options.",
			Title = "Set breakpoint", Kind = ToolKind.Debug, Idempotent = true)]
		string BreakpointSet(
			[Desc("Method: 'Ns.Type::Method' or a MethodDef token.")] string method,
			[Desc("IL offset within the method, e.g. 0x1C (statement offsets: decompile_method il_offsets=true). Default 0, the start.")] string ilOffset = null,
			[Desc("Assembly that contains it. Optional when unambiguous.")] string assembly = null,
			[Desc("Stop (or log) only when this C# expression is true, e.g. 'key == \"test\"'.")] string condition = null,
			[Desc("Stop only from this hit on, counting from 1.")] int hitCount = 0,
			[Desc("Record this message instead of stopping. {expression} is replaced by its value ({n,h} for hexadecimal), $CALLER by the calling method, $CALLSTACK by the call stack, $MID by the managed thread id. Example: 'key={key} from $CALLER'. The log is part of the next debug_* result.")] string log = null) {
			var m = S.Workspace.GetMethod(assembly, method);
			if (m.Body == null)
				throw new ToolException(Fmt.FullSignature(S, m) + " has no IL code (abstract, P/Invoke or native), so a breakpoint cannot be set in it.");
			uint offset = string.IsNullOrWhiteSpace(ilOffset) ? 0 : ParseOffset(ilOffset, "il_offset");
			CheckInstructionOffset(m, offset);
			if (string.IsNullOrEmpty(m.Module.Location))
				throw new ToolException(Workspace.Label(m.Module) + " is not loaded from a file, so the debugger cannot recognise it in a program.");

			var settings = new DbgCodeBreakpointSettings { IsEnabled = true };
			if (!string.IsNullOrWhiteSpace(condition))
				settings.Condition = new DbgCodeBreakpointCondition(DbgCodeBreakpointConditionKind.IsTrue, condition.Trim());
			if (hitCount > 1)
				settings.HitCount = new DbgCodeBreakpointHitCount(DbgCodeBreakpointHitCountKind.GreaterThanOrEquals, hitCount);
			if (!string.IsNullOrWhiteSpace(log))
				settings.Trace = new DbgCodeBreakpointTrace(LogPrefix + WithDecimalNumbers(log.Trim()), true);

			var service = Breakpoints();
			var factory = S.GetService<DbgDotNetBreakpointFactory>();
			var moduleId = ModuleIdOf(m.Module);
			var bp = factory.TryGetBreakpoint(moduleId, m.MDToken.Raw, offset);
			bool existed = bp != null;
			if (existed)
				service.Modify(bp, settings);
			else {
				try {
					bp = factory.Create(moduleId, m.MDToken.Raw, offset, settings);
				}
				catch (Exception ex) {
					throw new ToolException("Could not set the breakpoint: " + ex.Message);
				}
				if (bp == null)
					throw new ToolException("dnSpy did not create the breakpoint.");
			}
			Settled(service);
			var text = (existed ? "Updated the existing breakpoint:\n" : settings.Trace != null ? "Log point set:\n" : "Breakpoint set:\n") + DescribeBreakpoint(bp);
			if (S.Edits.IsBodyModified(m))
				text += "\nNote: this method was patched in memory, but the program runs the file on disk, where IL offsets can differ. Save the patched assembly and debug that file.";
			return text;
		}

		[McpTool("breakpoint_list", "Lists the breakpoints and log points with their number, location, conditions and hit counts.",
			Title = "List breakpoints", Kind = ToolKind.Debug, ReadOnly = true)]
		string BreakpointList() {
			var rows = Breakpoints().VisibleBreakpoints.OrderBy(b => b.Id).Select(DescribeBreakpoint).ToList();
			return rows.Count == 0 ? "No breakpoints are set. Use breakpoint_set." : Pager.Items(rows, 0, 300, "breakpoints");
		}

		static DbgCodeBreakpoint[] FindBreakpoints(DbgCodeBreakpointsService service, string id) {
			var visible = service.VisibleBreakpoints.ToArray();
			if (string.IsNullOrWhiteSpace(id))
				throw new ToolException("'id' is required: a number from breakpoint_list, or '*' for all.");
			if (id.Trim() == "*")
				return visible;
			if (!ToolRegistry.TryParseInteger(id.Trim().TrimStart('#'), out var value))
				throw new ToolException("The breakpoint id must be a number (see breakpoint_list), or '*' for all.");
			var bp = visible.FirstOrDefault(b => b.Id == value) ?? throw new ToolException("There is no breakpoint #" + value + ". See breakpoint_list.");
			return new[] { bp };
		}

		[McpTool("breakpoint_remove", "Removes a breakpoint by its number, or all of them with '*'.",
			Title = "Remove breakpoint", Kind = ToolKind.Debug)]
		string BreakpointRemove(
			[Desc("Breakpoint number (see breakpoint_list), or '*' for all.")] string id) {
			var service = Breakpoints();
			var breakpoints = FindBreakpoints(service, id);
			if (breakpoints.Length == 0)
				return "There are no breakpoints to remove.";
			var text = string.Join("\n", breakpoints.Take(20).Select(DescribeBreakpoint));
			service.Remove(breakpoints);
			Settled(service);
			return "Removed " + breakpoints.Length + " breakpoint(s):\n" + text + (breakpoints.Length > 20 ? "\n…" : string.Empty);
		}

		[McpTool("breakpoint_toggle", "Enables or disables a breakpoint without removing it.",
			Title = "Enable/disable breakpoint", Kind = ToolKind.Debug, Idempotent = true)]
		string BreakpointToggle(
			[Desc("Breakpoint number (see breakpoint_list), or '*' for all.")] string id,
			[Desc("True to enable, false to disable.")] bool enabled) {
			var service = Breakpoints();
			var breakpoints = FindBreakpoints(service, id);
			service.Modify(breakpoints.Select(b => {
				var settings = b.Settings;
				settings.IsEnabled = enabled;
				return new DbgCodeBreakpointAndSettings(b, settings);
			}).ToArray());
			Settled(service);
			return (enabled ? "Enabled " : "Disabled ") + breakpoints.Length + " breakpoint(s):\n" + string.Join("\n", breakpoints.Take(20).Select(DescribeBreakpoint));
		}

		// ---- exceptions ---------------------------------------------------------------------

		[McpTool("debug_exceptions", "Chooses which .NET exceptions pause the program at the moment they are thrown, even if the program catches them. (Unhandled exceptions always pause it.) Without a type it lists the current choice. The choice is a dnSpy setting and stays until it is changed.",
			Title = "Break on exceptions", Kind = ToolKind.Debug, Idempotent = true)]
		string DebugExceptions(
			[Desc("Full type name, e.g. 'System.FormatException', or '*' for all .NET exceptions. Omit to list.")] string type = null,
			[Desc("True: pause when it is thrown. False: pause only if it is unhandled ('*': back to dnSpy's defaults). Default true.")] bool pause = true) {
			var service = Settled(S.GetService<DbgExceptionSettingsService>());
			var known = service.Exceptions.Where(e => e.Definition.Id.Category == PredefinedExceptionCategories.DotNet).ToList();
			if (string.IsNullOrWhiteSpace(type)) {
				var names = known.Where(e => (e.Settings.Flags & DbgExceptionDefinitionFlags.StopFirstChance) != 0).Select(e => e.Definition.Id.IsDefaultId ? "(all exceptions not in dnSpy's list)" : e.Definition.Id.Name).ToList();
				if (names.Count == 0)
					return "The program pauses only for unhandled exceptions.";
				return names.Count == known.Count ? "The program pauses whenever any .NET exception is thrown." : Pager.Items(names, 0, 200, "exceptions", "The program pauses when one of these is thrown:");
			}
			type = type.Trim();
			DbgExceptionSettings Change(DbgExceptionSettings old) =>
				new DbgExceptionSettings(pause ? old.Flags | DbgExceptionDefinitionFlags.StopFirstChance : old.Flags & ~DbgExceptionDefinitionFlags.StopFirstChance, old.Conditions);
			if (type == "*") {
				service.Modify(known.Select(e => new DbgExceptionIdAndSettings(e.Definition.Id, pause ? Change(e.Settings) : new DbgExceptionSettings(e.Definition.Flags, e.Settings.Conditions))).ToArray());
				return pause ? "The program now pauses whenever any .NET exception is thrown." : "Back to dnSpy's defaults: the program pauses for unhandled exceptions, and for a few special ones when they are thrown.";
			}
			var matches = known.Where(e => e.Definition.Id.HasName && e.Definition.Id.Name == type).ToList();
			if (matches.Count == 0)
				matches = known.Where(e => e.Definition.Id.HasName && e.Definition.Id.Name.EndsWith("." + type, StringComparison.Ordinal)).ToList();
			if (matches.Count > 1)
				throw new ToolException("Several exceptions are called '" + type + "': " + string.Join(", ", matches.Select(e => e.Definition.Id.Name)) + ". Use the full name.");
			string name;
			if (matches.Count == 1) {
				name = matches[0].Definition.Id.Name;
				service.Modify(matches[0].Definition.Id, Change(matches[0].Settings));
			}
			else {
				// An exception type of the program itself
				name = type;
				var id = new DbgExceptionId(PredefinedExceptionCategories.DotNet, type);
				service.Add(new[] { new DbgExceptionSettingsInfo(new DbgExceptionDefinition(id, DbgExceptionDefinitionFlags.StopSecondChance), Change(new DbgExceptionSettings(DbgExceptionDefinitionFlags.StopSecondChance))) });
			}
			return pause ? "The program now pauses when " + name + " is thrown." : "The program now pauses for " + name + " only if it is unhandled.";
		}
	}
}
