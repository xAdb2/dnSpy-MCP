using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Debugger.Breakpoints.Code;
using dnSpy.Contracts.Debugger.DotNet.Evaluation;
using dnSpy.Contracts.Debugger.Exceptions;
using Microsoft.Win32.SafeHandles;

namespace DnSpyMcp.Core {
	/// <summary>Why the program is paused.</summary>
	sealed class StopInfo {
		public string Detail;
		public DbgThread Thread;
		/// <summary>The exception it stopped for, or null.</summary>
		public DbgException Exception;
		/// <summary>Stopped at the managed entry point (and for no other reason).</summary>
		public bool IsEntryPoint;
	}

	enum WaitOutcome {
		/// <summary>The program is paused and can be inspected.</summary>
		Paused,
		/// <summary>The debug session is over.</summary>
		Ended,
		/// <summary>The time is up; the program is still running.</summary>
		Timeout,
		/// <summary>The caller's own condition became true.</summary>
		Aborted,
	}

	/// <summary>A point in the debugger's history: take one before an action, then wait for something newer.</summary>
	struct SessionMark {
		public int Started;
		public int Ended;
		public int Paused;
	}

	/// <summary>
	/// Bridges dnSpy's asynchronous debugger to the synchronous MCP tools. It counts the debugger's state changes (all of
	/// them are raised on the debugger thread), so a tool can start or resume the program and block until the next stop
	/// without mistaking a late event of the past for the answer, and it collects what the program reports meanwhile.
	/// </summary>
	sealed class DebugSession {
		const int MaxOutputChars = 64 * 1024;

		readonly object gate = new object();
		readonly DbgManager manager;

		// protected by 'gate'
		int started, ended, paused;
		string startError;
		/// <summary>Our own handle to the debugged process: dnSpy's 'process exited' event does not deliver the exit code (it is always 0).</summary>
		SafeProcessHandle process;
		bool processLeft;
		readonly StringBuilder output = new StringBuilder();
		long droppedOutput;
		readonly List<string> problems = new List<string>();
		readonly List<KeyValuePair<string, int>> thrown = new List<KeyValuePair<string, int>>();
		readonly List<string[]> messageBoxes = new List<string[]>();

		public DbgManager Manager => manager;

		public DebugSession(DbgManager manager) {
			this.manager = manager;
			// Subscribing on the debugger thread makes "is a session active?" and "which events come next?" one consistent step.
			var ready = new ManualResetEventSlim();
			manager.Dispatcher.BeginInvoke(() => {
				lock (gate) {
					if (manager.IsDebugging)
						started = 1;
					foreach (var running in manager.Processes)
						Follow(running.Id);
				}
				manager.Message += OnMessage;
				manager.DbgManagerMessage += OnManagerMessage;
				manager.IsRunningChanged += OnRunningChanged;
				manager.IsDebuggingChanged += OnDebuggingChanged;
				ready.Set();
			});
			ready.Wait(TimeSpan.FromSeconds(10));
		}

		public bool IsDebugging => manager.IsDebugging;

		/// <summary>True when everything is paused. (IsRunning is null while only some processes are paused.)</summary>
		public bool IsPaused => manager.IsDebugging && manager.IsRunning == false;

		/// <summary>Exit code of the program of the current or last session; null while it is running or if it is unknown.</summary>
		public int? ExitCode {
			get {
				lock (gate) {
					if (process == null || process.IsInvalid)
						return null;
					// The session can be over a moment before the process is completely gone. (After detaching it just runs on.)
					uint wait = manager.IsDebugging || processLeft ? 0u : 1000u;
					if (WaitForSingleObject(process, wait) != 0) {
						processLeft = !manager.IsDebugging;
						return null;
					}
					return GetExitCodeProcess(process, out int code) ? code : (int?)null;
				}
			}
		}

		/// <summary>True if the debugged process was left running when the session ended (the debugger was detached).</summary>
		public bool WasDetached {
			get {
				lock (gate)
					return !manager.IsDebugging && process != null && !process.IsInvalid && ExitCode == null;
			}
		}

		void Follow(int processId) {
			process?.Dispose();
			process = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
			processLeft = false;
		}

		const uint SYNCHRONIZE = 0x00100000, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);
		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool GetExitCodeProcess(SafeProcessHandle process, out int exitCode);
		[DllImport("kernel32.dll", SetLastError = true)]
		static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

		/// <summary>The file of a module that the debugged program has loaded, by its name without extension; null if there is none.</summary>
		public string FindModuleFile(string name) {
			try {
				return manager.Processes.SelectMany(p => p.Runtimes).SelectMany(r => r.Modules)
					.Where(m => !m.IsDynamic && !m.IsInMemory && File.Exists(m.Filename))
					.Select(m => m.Filename).FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f), name, StringComparison.OrdinalIgnoreCase));
			}
			catch (Exception) {
				return null; // the session is just ending
			}
		}

		/// <summary>Why the debugger could not start or attach, if it failed.</summary>
		public string StartError {
			get { lock (gate) return startError; }
		}

		// ---- debugger events (debugger thread) ----------------------------------------------

		void OnDebuggingChanged(object sender, EventArgs e) {
			lock (gate) {
				if (manager.IsDebugging)
					started++;
				else
					ended++;
				Monitor.PulseAll(gate);
			}
		}

		void OnRunningChanged(object sender, EventArgs e) {
			lock (gate) {
				if (manager.IsDebugging && manager.IsRunning == false)
					paused++;
				Monitor.PulseAll(gate);
			}
		}

		void OnMessage(object sender, DbgMessageEventArgs e) {
			switch (e) {
			case DbgMessageProcessCreatedEventArgs created:
				lock (gate)
					Follow(created.Process.Id);
				break;
			case DbgMessageUserMessageEventArgs user:
				lock (gate) {
					messageBoxes.Add(new[] { user.Message });
					if (user.MessageKind == UserMessageKind.CouldNotConnect)
						startError = user.Message;
					else
						AddProblem(user.Message);
				}
				break;
			case DbgMessageSetIPCompleteEventArgs setIP:
				if (setIP.HasError) {
					lock (gate)
						messageBoxes.Add(new[] { setIP.Error });
				}
				break;
			case DbgMessageProgramMessageEventArgs program:
				AddOutput(program.Message);
				break;
			case DbgMessageAsyncProgramMessageEventArgs program:
				AddOutput(program.Message);
				break;
			case DbgMessageExceptionThrownEventArgs thrownMessage:
				var exception = thrownMessage.Exception;
				if (exception != null && exception.IsUnhandled) {
					lock (gate)
						messageBoxes.Add(new[] { ExceptionName(exception), "(" + exception.Process.Id + ")" });
				}
				else if (exception != null && exception.IsFirstChance)
					AddThrown(ExceptionText(exception));
				break;
			}
		}

		void OnManagerMessage(object sender, DbgManagerMessageEventArgs e) {
			// For example a breakpoint condition that does not compile: dnSpy pauses and shows the reason to the user.
			if (e.MessageKind == PredefinedDbgManagerMessageKinds.ErrorUser) {
				lock (gate) {
					AddProblem(e.Message);
					messageBoxes.Add(new[] { e.Message });
				}
			}
		}

		void AddProblem(string message) {
			if (!string.IsNullOrWhiteSpace(message) && problems.Count < 20 && !problems.Contains(message.Trim()))
				problems.Add(message.Trim());
		}

		void AddOutput(string text) {
			if (string.IsNullOrEmpty(text))
				return;
			lock (gate) {
				output.Append(text);
				if (output.Length > MaxOutputChars) {
					int excess = output.Length - MaxOutputChars / 2;
					output.Remove(0, excess);
					droppedOutput += excess;
				}
			}
		}

		void AddThrown(string description) {
			lock (gate) {
				int index = thrown.FindIndex(t => t.Key == description);
				if (index >= 0)
					thrown[index] = new KeyValuePair<string, int>(description, thrown[index].Value + 1);
				else if (thrown.Count < 50)
					thrown.Add(new KeyValuePair<string, int>(description, 1));
			}
		}

		// ---- why did it stop? ---------------------------------------------------------------

		static string ExceptionName(DbgException exception) =>
			exception.Id.HasName ? exception.Id.Name : exception.Id.HasCode ? "0x" + exception.Id.Code.ToString("X8") : exception.Id.Category + " exception";

		static string ExceptionText(DbgException exception) =>
			ExceptionName(exception) + (string.IsNullOrEmpty(exception.Message) ? string.Empty : ": " + exception.Message);

		static string DescribeException(DbgException exception) {
			if (exception == null)
				return "an exception was thrown";
			var kind = exception.IsUnhandled ? "unhandled exception " : exception.IsSecondChance ? "second-chance exception " : "exception thrown: ";
			return kind + ExceptionText(exception);
		}

		/// <summary>Describes one entry of dnSpy's own record of why a runtime is paused. Lower rank = more interesting.</summary>
		static int Describe(DbgBreakInfo info, out string detail, out DbgThread thread) {
			thread = null;
			if (info.Kind == DbgBreakInfoKind.Connected) {
				detail = "connected to the process";
				return 8;
			}
			switch (info.Data) {
			case DbgMessageExceptionThrownEventArgs exception:
				thread = exception.Exception?.Thread;
				detail = DescribeException(exception.Exception);
				return 0;
			case DbgMessageBoundBreakpointEventArgs breakpoint:
				thread = breakpoint.Thread;
				detail = "hit breakpoint #" + breakpoint.BoundBreakpoint?.Breakpoint?.Id;
				return 1;
			case DbgMessageEntryPointBreakEventArgs entry:
				thread = entry.Thread;
				detail = "stopped at the entry point";
				return 2;
			case DbgMessageProgramBreakEventArgs programBreak:
				thread = programBreak.Thread;
				detail = "the program executed a break instruction (Debugger.Break)";
				return 3;
			case DbgMessageStepCompleteEventArgs step:
				thread = step.Thread;
				detail = step.HasError ? "the step failed: " + step.Error : "step complete";
				return 4;
			case DbgMessageBreakEventArgs userBreak:
				thread = userBreak.Thread;
				detail = "paused on request";
				return 5;
			case DbgMessageSetIPCompleteEventArgs setIP:
				thread = setIP.Thread;
				detail = setIP.HasError ? "moving the next statement failed: " + setIP.Error : "the next statement was moved";
				return 6;
			case DbgMessageEventArgs other:
				detail = other.Kind.ToString();
				return 7;
			default:
				detail = "paused";
				return 9;
			}
		}

		/// <summary>The reason(s) for the current pause, from dnSpy's own bookkeeping, so it is right even when the user drives the debugger.</summary>
		public StopInfo GetStop() {
			var reasons = new List<Tuple<int, string, DbgThread>>();
			DbgException exception = null;
			foreach (var process in manager.Processes) {
				foreach (var runtime in process.Runtimes) {
					foreach (var info in runtime.BreakInfos) {
						int rank = Describe(info, out var detail, out var thread);
						exception = exception ?? (info.Data as DbgMessageExceptionThrownEventArgs)?.Exception;
						if (!reasons.Any(r => r.Item2 == detail))
							reasons.Add(Tuple.Create(rank, detail, thread));
					}
				}
			}
			if (reasons.Count == 0)
				return new StopInfo { Detail = "paused" };
			reasons.Sort((a, b) => a.Item1.CompareTo(b.Item1));
			return new StopInfo {
				Detail = string.Join("; ", reasons.Select(r => r.Item2)),
				Thread = reasons.Select(r => r.Item3).FirstOrDefault(t => t != null && !t.IsClosed),
				Exception = exception,
				IsEntryPoint = reasons.Count == 1 && reasons[0].Item1 == 2,
			};
		}

		// ---- what happened meanwhile --------------------------------------------------------

		/// <summary>Debug output, exceptions and debugger errors since the last call; null if there was nothing.</summary>
		/// <param name="current">The exception the program is stopped for. It has just been reported, so it is not listed again.</param>
		public string DrainReport(DbgException current = null) {
			lock (gate) {
				var sb = new StringBuilder();
				int known = current == null ? -1 : thrown.FindIndex(t => t.Key == ExceptionText(current));
				if (known >= 0) {
					if (thrown[known].Value > 1)
						thrown[known] = new KeyValuePair<string, int>(thrown[known].Key, thrown[known].Value - 1);
					else
						thrown.RemoveAt(known);
				}
				foreach (var problem in problems)
					sb.Append("dnSpy reported an error: ").AppendLine(problem);
				if (thrown.Count > 0) {
					sb.AppendLine("Exceptions thrown meanwhile (first chance):");
					foreach (var pair in thrown.Take(15))
						sb.Append("  ").Append(pair.Key).AppendLine(pair.Value > 1 ? "  (×" + pair.Value + ")" : string.Empty);
					if (thrown.Count > 15)
						sb.Append("  … ").Append(thrown.Count - 15).AppendLine(" more kinds");
				}
				if (output.Length > 0) {
					sb.AppendLine("--- debug output (Debug/Trace messages) ---");
					var text = output.ToString().Replace("\r\n", "\n").TrimEnd();
					const int shown = 6000;
					long hidden = droppedOutput + Math.Max(0, text.Length - shown);
					if (hidden > 0)
						sb.Append("… (").Append(hidden).AppendLine(" earlier characters omitted)");
					sb.AppendLine(text.Length > shown ? text.Substring(text.Length - shown) : text);
				}
				problems.Clear();
				thrown.Clear();
				output.Clear();
				droppedOutput = 0;
				return sb.Length == 0 ? null : sb.ToString().TrimEnd();
			}
		}

		/// <summary>
		/// The debugger messages since the last call for which dnSpy opens a modal message box. Each entry holds the texts that
		/// identify its box.
		/// </summary>
		public List<string[]> TakeMessageBoxes() {
			lock (gate) {
				var result = messageBoxes.ToList();
				messageBoxes.Clear();
				return result;
			}
		}

		// ---- commands -----------------------------------------------------------------------

		/// <summary>
		/// Executes a command that resumes the paused program or moves its execution point, at a moment when dnSpy is not
		/// evaluating an expression in it (dnSpy's Locals window does so after every stop). A command that arrives in the
		/// middle of an evaluation gets lost: dnSpy then believes that the program is running although it is not.
		/// </summary>
		public void Command(Action command) {
			var dispatchers = manager.Processes.SelectMany(p => p.Runtimes).Select(r => r.InternalRuntime).OfType<IDbgDotNetRuntime>().Select(r => r.Dispatcher).ToArray();
			Exception error = null;
			bool executed = false;
			void Enter(int index) {
				if (index == dispatchers.Length) {
					executed = true;
					try { command(); } catch (Exception ex) { error = ex; }
					// The debugger thread passes the command on to the runtime's thread.
					Synchronize();
					return;
				}
				// Invoke gets its turn between two evaluations, and no other one can start until it returns ...
				dispatchers[index].TryInvoke(() => {
					Enter(index + 1);
					// ... and BeginInvoke, on the runtime's own thread, first executes what is waiting there: our command.
					try { dispatchers[index].BeginInvoke(() => { }); } catch (Exception) { }
				});
			}
			Enter(0);
			if (!executed)
				command(); // a runtime is shutting down
			if (error != null)
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
		}

		// ---- waiting ------------------------------------------------------------------------

		public SessionMark Mark() {
			lock (gate)
				return new SessionMark { Started = started, Ended = ended, Paused = paused };
		}

		public bool HasStartedSince(SessionMark mark) {
			lock (gate)
				return started > mark.Started;
		}

		/// <summary>
		/// Prepares for a new session: waits until the last one is completely over (its final events arrive after IsDebugging
		/// already turned false) and forgets what it reported. Returns false if it is not over in time.
		/// </summary>
		public bool PrepareStart(TimeSpan timeout) {
			var clock = Stopwatch.StartNew();
			lock (gate) {
				while (started != ended) {
					var remaining = timeout - clock.Elapsed;
					if (remaining <= TimeSpan.Zero)
						return false;
					Monitor.Wait(gate, remaining);
				}
				process?.Dispose();
				process = null;
				startError = null;
				problems.Clear();
				thrown.Clear();
				output.Clear();
				droppedOutput = 0;
				return true;
			}
		}

		/// <summary>Wakes up a waiting tool so that it checks its 'abort' condition.</summary>
		public void Pulse() {
			lock (gate)
				Monitor.PulseAll(gate);
		}

		/// <summary>Blocks until the program pauses or the session ends after <paramref name="mark"/>, or the time is up.</summary>
		/// <param name="abort">Optional extra condition that ends the wait; call <see cref="Pulse"/> when it changes.</param>
		public WaitOutcome Wait(SessionMark mark, TimeSpan timeout, CancellationToken token, Func<bool> abort = null) {
			var clock = Stopwatch.StartNew();
			WaitOutcome outcome;
			using (token.Register(Pulse)) {
				lock (gate) {
					while (true) {
						token.ThrowIfCancellationRequested();
						if (ended > mark.Ended) {
							outcome = WaitOutcome.Ended;
							break;
						}
						if (paused > mark.Paused && IsPaused) {
							outcome = WaitOutcome.Paused;
							break;
						}
						if (abort != null && abort()) {
							outcome = WaitOutcome.Aborted;
							break;
						}
						var remaining = timeout - clock.Elapsed;
						if (remaining <= TimeSpan.Zero) {
							outcome = WaitOutcome.Timeout;
							break;
						}
						Monitor.Wait(gate, remaining);
					}
				}
			}
			Synchronize();
			return outcome;
		}

		/// <summary>
		/// Lets the debugger thread finish what it is doing. The state-change events are raised in the middle of its work;
		/// afterwards details such as the current thread are up to date too.
		/// </summary>
		public void Synchronize() {
			if (manager.Dispatcher.CheckAccess())
				return;
			var done = new ManualResetEventSlim();
			manager.Dispatcher.BeginInvoke(() => done.Set());
			done.Wait(TimeSpan.FromSeconds(3));
		}
	}
}
