using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using dnSpy.Contracts.Debugger;
using DnSpyMcp.Core;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Tools {
	// The console window of a debugged console program.
	partial class DebugTools {
		/// <summary>The console of the current (or the last) debugged program; null when it has none.</summary>
		volatile ProgramConsole console;
		readonly object consoleLock = new object();
		DebugSession watchedSession;

		void CloseConsole() {
			lock (consoleLock) {
				console?.Finish();
				console = null;
			}
		}

		/// <summary>Connects to the console of the debugged program, once. Returns null if it has none and <paramref name="required"/> is false.</summary>
		ProgramConsole AttachConsole(DebugSession session, bool required) {
			lock (consoleLock) {
				var process = session.Manager.CurrentProcess.Current ?? session.Manager.Processes.FirstOrDefault();
				if (process == null)
					return required ? throw new ToolException("The program is not running yet.") : (ProgramConsole)null;
				if (console != null && console.ProcessId == process.Id && !console.IsFinished)
					return console;
				console?.Finish();
				console = ProgramConsole.Attach(S.BridgeExePath, process.Id, out var error);
				if (console == null) {
					if (required)
						throw new ToolException("The console of the program cannot be used: " + error + ".");
					S.Log("Console of process " + process.Id + ": " + error);
				}
				else if (watchedSession != session) {
					// The helper keeps the window open: let it close as soon as the program is gone, however the session ends.
					watchedSession = session;
					session.Manager.IsDebuggingChanged += (sender, e) => {
						if (!((DbgManager)sender).IsDebugging)
							Task.Run(() => console?.Finish());
					};
				}
				return console;
			}
		}

		[McpTool("debug_console", "Shows the console window of the debugged program and optionally types into it, e.g. to answer Console.ReadLine. After typing it waits for the reaction: new output, a breakpoint or the end of the program.",
			Title = "Program console", Kind = ToolKind.Debug)]
		string DebugConsole(
			[Desc("Text to type. Omit to only read the window.")] string input = null,
			[Desc("Press Enter after the text. Default true; use false for single key presses (Console.ReadKey).")] bool enter = true,
			[Desc("Number of lines to show, from the end. Default 80.")] int lines = 80,
			[Desc("After typing: longest time to wait for the reaction, in seconds (max 150). Default 5.")] double timeoutSeconds = 0,
			ToolContext context = null) {
			var session = Session();
			lines = Math.Max(1, Math.Min(3000, lines));
			var current = console;
			if (!session.IsDebugging) {
				if (input != null)
					throw new ToolException("The program is not running, so nothing can be typed. Start it with debug_start.");
				if (current == null)
					throw new ToolException("Not debugging, and there is no console output of an earlier program.");
				current.Finish();
				return "The program has ended. Final console text:\n" + Show(current, lines);
			}
			current = AttachConsole(session, true);
			if (input == null)
				return "The program is " + (session.IsPaused ? "paused" : "running") + ". Console text:\n" + Show(current, lines);

			var mark = session.Mark();
			var before = current.ReadText();
			try {
				current.Type(input + (enter ? "\n" : string.Empty));
			}
			catch (IOException ex) {
				throw new ToolException("Could not type into the console: " + ex.Message);
			}
			if (session.IsPaused)
				return "Typed. The program is paused and will read the text when it continues (debug_continue).";

			// Wait until the program has reacted and is quiet again: it probably waits for the next input then.
			var clock = Stopwatch.StartNew();
			var limit = WaitTime(timeoutSeconds, 5);
			var last = before;
			var lastChange = TimeSpan.Zero;
			WaitOutcome outcome;
			while (true) {
				outcome = session.Wait(mark, TimeSpan.FromMilliseconds(120), context.Cancellation);
				if (outcome != WaitOutcome.Timeout)
					break;
				var text = current.ReadText();
				if (text != last) {
					last = text;
					lastChange = clock.Elapsed;
				}
				if (clock.Elapsed >= limit || (last != before && clock.Elapsed - lastChange > TimeSpan.FromMilliseconds(700)))
					break;
			}
			if (outcome != WaitOutcome.Timeout)
				return Report(session, outcome, context.Cancellation);
			var sb = new StringBuilder("The program is running. ");
			sb.AppendLine(last == before ? "Its console has not changed yet:" : "Console text:");
			sb.AppendLine(Show(current, lines));
			AppendNews(sb, session);
			return sb.ToString().TrimEnd();
		}

		static string Show(ProgramConsole console, int lines) {
			var text = console.ReadText();
			console.MarkShown(text);
			return text.Length == 0 ? "(empty)" : ProgramConsole.Tail(text, lines);
		}
	}
}
