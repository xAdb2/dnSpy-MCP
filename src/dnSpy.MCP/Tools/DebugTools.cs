using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using dnlib.DotNet;
using dnlib.PE;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Debugger.CallStack;
using dnSpy.Contracts.Debugger.DotNet.Code;
using dnSpy.Contracts.Debugger.DotNet.CorDebug;
using dnSpy.Contracts.Debugger.DotNet.Evaluation;
using dnSpy.Contracts.Debugger.DotNet.Metadata;
using dnSpy.Contracts.Debugger.Exceptions;
using dnSpy.Contracts.Debugger.Steppers;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Metadata;
using DnSpyMcp.Core;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Tools {
	/// <summary>
	/// Live debugging: run a .NET program under dnSpy's debugger, set breakpoints, step, inspect the stack, locals and expressions.
	/// This file: sessions and execution control. DebugInspect.cs: looking at a paused program. DebugBreakpoints.cs, DebugConsole.cs.
	/// </summary>
	[ToolOrder(70)]
	sealed partial class DebugTools : ToolSet {
		// ---- state helpers used by other tool groups ----------------------------------------

		internal static string DescribeState(Services s) {
			var session = s.Debug;
			if (session == null)
				return "not available (debugger extension not loaded)";
			if (!session.IsDebugging)
				return "not debugging";
			return session.IsPaused ? "paused (" + session.GetStop().Detail + ")" : "running";
		}

		internal static void ThrowIfDebugging(Services s, string action) {
			var session = s.Debug;
			if (session != null && session.IsDebugging)
				throw new ToolException("Cannot " + action + " while a debug session is active. Call debug_stop first.");
		}

		// ---- local helpers ------------------------------------------------------------------

		/// <summary>Longest time a tool may wait for the program: it must answer before the client gives up on the call.</summary>
		const double MaxWaitSeconds = 150;

		DebugSession Session() =>
			S.Debug ?? throw new ToolException("The debugger is not available in this dnSpy (the debugger extension is not loaded).");

		DebugSession Active() {
			var session = Session();
			if (!session.IsDebugging)
				throw new ToolException("Not debugging. Start a program with debug_start or attach with debug_attach.");
			return session;
		}

		DebugSession Paused() {
			var session = Active();
			if (!session.IsPaused)
				throw new ToolException("The program is running. Pause it with debug_break (or let it hit a breakpoint) before inspecting it.");
			return session;
		}

		static TimeSpan WaitTime(double seconds, double defaultSeconds = 30) =>
			TimeSpan.FromSeconds(Math.Max(0.1, Math.Min(MaxWaitSeconds, seconds <= 0 || double.IsNaN(seconds) ? defaultSeconds : seconds)));

		internal static uint ParseOffset(string text, string name) {
			var t = (text ?? string.Empty).Trim();
			if (t.StartsWith("IL_", StringComparison.OrdinalIgnoreCase))
				t = "0x" + t.Substring(3);
			if (!ToolRegistry.TryParseInteger(t, out var value) || value < 0 || value > uint.MaxValue)
				throw new ToolException("'" + name + "' must be an IL offset such as 0x1C, IL_001C or 28.");
			return (uint)value;
		}

		DbgThread ResolveThread(DebugSession session, string threadId) {
			var threads = session.Manager.Processes.SelectMany(p => p.Runtimes).SelectMany(r => r.Threads).ToList();
			if (string.IsNullOrWhiteSpace(threadId)) {
				return session.GetStop().Thread ?? session.Manager.CurrentThread.Break ?? session.Manager.CurrentThread.Current ??
					threads.FirstOrDefault() ?? throw new ToolException("The program has no managed threads yet.");
			}
			if (!ToolRegistry.TryParseInteger(threadId.Trim(), out var id) || id < 0)
				throw new ToolException("thread must be a thread id (a number); see debug_threads.");
			return threads.FirstOrDefault(t => t.Id == (ulong)id) ?? threads.FirstOrDefault(t => t.ManagedId == (ulong)id) ??
				throw new ToolException("No thread with id " + threadId + ". See debug_threads.");
		}

		ModuleId ModuleIdOf(ModuleDef module) {
			var provider = S.TryGetService<IModuleIdProvider>();
			if (provider != null) {
				try {
					return provider.Create(module);
				}
				catch (Exception) {
				}
			}
			return ModuleId.CreateFromFile(module);
		}

		/// <summary>The dnlib method a debugger stack frame or breakpoint points at, via its module id and token.</summary>
		MethodDef ResolveFunction(ModuleId moduleId, uint token) {
			// A module that is open in dnSpy wins: it carries the renames made there.
			ModuleDef module = S.Workspace.AllModules().Select(m => m.Module).FirstOrDefault(m => {
				try { return ModuleIdOf(m).Equals(moduleId); } catch (Exception) { return false; }
			});
			if (module == null) {
				var metadata = S.TryGetService<DbgMetadataService>();
				try { module = metadata?.TryGetMetadata(moduleId); } catch (Exception) { }
			}
			return module == null ? null : Workspace.ResolveToken(module, token) as MethodDef;
		}

		// ---- stack frames -------------------------------------------------------------------

		/// <summary>The innermost frames of a thread. The caller closes them with <see cref="CloseFrames"/>.</summary>
		static DbgStackFrame[] GetFrames(DbgThread thread, int count) {
			DbgStackFrame[] Get() {
				try { return thread.GetFrames(count); } catch (Exception) { return Array.Empty<DbgStackFrame>(); }
			}
			// On the runtime's own thread: from elsewhere, an evaluation for one of dnSpy's windows (Locals, Watch) can slip in
			// between, and then the list is empty.
			var runtime = thread.Runtime.InternalRuntime as IDbgDotNetRuntime;
			if (runtime == null)
				return Get();
			return runtime.Dispatcher.TryInvoke(Get, out var frames) ? frames : Array.Empty<DbgStackFrame>();
		}

		static void CloseFrames(DebugSession session, IEnumerable<DbgStackFrame> frames) {
			try { session.Manager.Close(frames); } catch (Exception) { }
		}

		/// <summary>Which method and IL offset a frame is at. False for native frames and for code without metadata.</summary>
		bool TryGetCode(DbgStackFrame frame, out MethodDef method, out uint offset) {
			method = null;
			offset = 0;
			if (!(frame.Location is IDbgDotNetCodeLocation location))
				return false;
			offset = location.Offset;
			try { method = ResolveFunction(location.Module, location.Token); } catch (Exception) { }
			return method != null;
		}

		string DescribeFrame(DbgStackFrame frame) {
			var sb = new StringBuilder();
			if (TryGetCode(frame, out var method, out var offset))
				sb.Append(Fmt.FullSignature(S, method)).Append(" + ").Append(Fmt.IL(offset));
			else if (frame.HasFunctionToken)
				sb.Append("method 0x").Append(frame.FunctionToken.ToString("X8")).Append(" + ").Append(Fmt.IL(frame.FunctionOffset));
			else
				sb.Append("(native code)");
			if (frame.Module != null)
				sb.Append("  [").Append(frame.Module.Name).Append(']');
			return sb.ToString();
		}

		/// <summary>The C# statement a frame is about to execute, so that a stop can be understood without another call.</summary>
		string CurrentStatement(MethodDef method, uint offset, CancellationToken token) {
			try {
				using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token)) {
					limit.CancelAfter(TimeSpan.FromSeconds(4));
					var code = S.Decompilation.Decompile(method, S.Workspace.CSharp, limit.Token);
					var statement = code.Statements.Where(st => st.Method == method && offset >= st.ILStart && offset < st.ILEnd).OrderBy(st => st.ILEnd - st.ILStart).FirstOrDefault();
					if (statement.Method == null)
						return null;
					var lines = code.Text.Split('\n');
					return statement.Line >= 1 && statement.Line <= lines.Length ? lines[statement.Line - 1].Trim() : null;
				}
			}
			catch (Exception) {
				return null; // only a convenience
			}
		}

		static bool IsFrameworkFrame(DbgStackFrame frame) =>
			frame.Module == null || Workspace.IsFrameworkName(Path.GetFileNameWithoutExtension(frame.Module.Name));

		void AppendTopFrame(StringBuilder sb, DebugSession session, DbgThread thread, CancellationToken token) {
			var frames = GetFrames(thread, 25);
			try {
				if (frames.Length == 0) {
					sb.Append("  (no managed code on thread ").Append(thread.Id).AppendLine(")");
					return;
				}
				sb.Append("  at ").Append(DescribeFrame(frames[0])).Append("  [thread ").Append(thread.Id).AppendLine("]");
				if (TryGetCode(frames[0], out var method, out var offset)) {
					var statement = CurrentStatement(method, offset, token);
					if (!string.IsNullOrEmpty(statement))
						sb.Append("  next: ").AppendLine(statement);
				}
				// Stopped inside the framework (typically for an exception): name the application's code that got there.
				int own = IsFrameworkFrame(frames[0]) ? Array.FindIndex(frames, f => !IsFrameworkFrame(f)) : 0;
				if (own > 0)
					sb.Append("  called from frame #").Append(own).Append("  ").AppendLine(DescribeFrame(frames[own]));
			}
			finally {
				CloseFrames(session, frames);
			}
		}

		// ---- reporting ----------------------------------------------------------------------

		/// <summary>
		/// dnSpy shows an unhandled exception, or a breakpoint condition that does not compile, in a modal message box. Once a tool
		/// has reported the same to the client, the box would only block dnSpy's window until somebody clicks it away.
		/// </summary>
		void CloseReportedMessageBoxes(DebugSession session) {
			var boxes = session.TakeMessageBoxes();
			if (boxes.Count == 0)
				return;
			try {
				// ContextIdle: after the box that may be about to open.
				S.Dispatcher.Invoke(() => {
					foreach (var window in System.Windows.Application.Current.Windows.OfType<System.Windows.Window>().Where(w => w.GetType().Name == "MsgBoxDlg").ToList()) {
						var text = window.DataContext?.GetType().GetProperty("Message")?.GetValue(window.DataContext) as string;
						if (text != null && boxes.Any(box => box.All(part => !string.IsNullOrEmpty(part) && text.Contains(part))))
							window.Close();
					}
				}, System.Windows.Threading.DispatcherPriority.ContextIdle, CancellationToken.None, TimeSpan.FromSeconds(3));
			}
			catch (Exception ex) {
				S.Log("Could not close a debugger message box: " + ex.Message);
			}
		}

		/// <summary>What the program printed or reported since the last time.</summary>
		void AppendNews(StringBuilder sb, DebugSession session, DbgException current = null) {
			var log = DrainLog(session);
			if (log != null)
				sb.AppendLine("--- breakpoint log ---").AppendLine(log);
			var report = session.DrainReport(current);
			if (report != null)
				sb.AppendLine(report);
			var text = console?.TakeNew(60);
			if (text != null)
				sb.AppendLine("--- console ---").AppendLine(text);
			CloseReportedMessageBoxes(session);
		}

		/// <summary>Large codes are mostly NTSTATUS or HRESULT values, which are known by their hex form (0xE0434352 = unhandled .NET exception).</summary>
		static string FormatExitCode(int code) => code + (code < 0 || code > 0xFFFF ? " (0x" + code.ToString("X8") + ")" : string.Empty);

		string Report(DebugSession session, WaitOutcome outcome, CancellationToken token) {
			var sb = new StringBuilder();
			DbgException exception = null;
			switch (outcome) {
			case WaitOutcome.Timeout:
				sb.AppendLine("The program is running; it did not stop within the time limit. Use debug_break to pause it, debug_console to see or answer its console, or debug_status to check again.");
				break;
			case WaitOutcome.Ended:
				console?.Finish();
				var exitCode = session.ExitCode;
				if (session.WasDetached)
					sb.AppendLine("The debugger was detached and the debug session is over. The program keeps running.");
				else
					sb.Append("The program has ended").Append(exitCode == null ? string.Empty : " with exit code " + FormatExitCode(exitCode.Value)).AppendLine(". The debug session is over.");
				break;
			case WaitOutcome.Paused:
				var stop = session.GetStop();
				sb.Append("Paused: ").Append(stop.Detail).AppendLine();
				AppendTopFrame(sb, session, stop.Thread ?? ResolveThread(session, null), token);
				exception = stop.Exception;
				break;
			}
			AppendNews(sb, session, exception);
			return sb.ToString().TrimEnd();
		}

		// ---- starting -----------------------------------------------------------------------

		sealed class LaunchTarget {
			/// <summary>The file to execute.</summary>
			public string Path;
			/// <summary>The managed main module; null for a single-file bundle.</summary>
			public ModuleDef Module;
			/// <summary>.NET / .NET Core rather than .NET Framework.</summary>
			public bool IsCore;
			/// <summary>.NET: a dll that must be started with dotnet.exe.</summary>
			public bool UseHost;
			public bool IsConsole;
		}

		/// <summary>dnSpy only reports a timeout when a .NET program ends before its runtime is loaded.</summary>
		static string DescribeMissingRuntime(LaunchTarget target) {
			if (!target.IsCore)
				return string.Empty;
			var missing = target.Module == null ? null : new[] { ".runtimeconfig.json", ".deps.json" }.Select(e => Path.ChangeExtension(target.Path, e)).FirstOrDefault(f => !File.Exists(f));
			return "\nWhen a .NET program ends before its runtime is loaded, the .NET runtime it was built for is usually not installed" +
				(missing == null ? "" : ", or a file is missing next to it (" + Path.GetFileName(missing) + " does not exist)") +
				". Started once outside of the debugger, in a console, it shows its own error message.";
		}

		LaunchTarget FindLaunchTarget(string assembly) {
			string path = null;
			ModuleDef module;
			var text = (assembly ?? string.Empty).Trim().Trim('"');
			if (text.IndexOfAny(new[] { '\\', '/' }) >= 0 || (text.Length > 0 && File.Exists(text))) {
				try { path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(text)); }
				catch (Exception ex) { throw new ToolException("Invalid path '" + text + "': " + ex.Message); }
				if (!File.Exists(path))
					throw new ToolException("File not found: " + path);
				module = OpenDocument(path);
			}
			else {
				module = S.Workspace.GetModule(assembly);
				path = module.Location;
				if (string.IsNullOrEmpty(path) || !File.Exists(path))
					throw new ToolException(Workspace.Label(module) + " exists only in memory; there is no file to start. Write it with save_assembly first.");
			}

			if (module == null) {
				// A native exe: either the launcher ("apphost") of a .NET app, or a single-file bundle, or not .NET at all.
				var dll = Path.ChangeExtension(path, ".dll");
				if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(dll) && (module = OpenDocument(dll)) != null)
					return new LaunchTarget { Path = path, Module = module, IsCore = true, IsConsole = IsConsoleImage(path) };
				if (IsSingleFileBundle(path))
					return new LaunchTarget { Path = path, IsCore = true, IsConsole = IsConsoleImage(path) };
				throw new ToolException("'" + path + "' is not a .NET program.");
			}
			if (module.EntryPoint == null && !(module.NativeEntryPoint != 0))
				throw new ToolException(Workspace.Label(module) + " is a library, not a program. Give the executable that uses it; breakpoints in the library work as soon as the program loads it.");

			if (!IsDotNetCore(module))
				return new LaunchTarget { Path = path, Module = module, IsConsole = module.Kind != ModuleKind.Windows };
			// Prefer the app's own launcher: a self-contained app cannot be started with dotnet.exe.
			var launcher = Path.ChangeExtension(path, ".exe");
			if (!string.Equals(launcher, path, StringComparison.OrdinalIgnoreCase) && File.Exists(launcher) && !HasClrHeader(launcher))
				return new LaunchTarget { Path = launcher, Module = module, IsCore = true, IsConsole = IsConsoleImage(launcher) };
			return new LaunchTarget { Path = path, Module = module, IsCore = true, UseHost = true, IsConsole = true };
		}

		ModuleDef OpenDocument(string path) => S.Workspace.Open(path)?.ModuleDef;

		static T ReadImage<T>(string path, Func<PEImage, T> read, T fallback) {
			try {
				using (var image = new PEImage(path))
					return read(image);
			}
			catch (Exception) {
				return fallback;
			}
		}

		static bool HasClrHeader(string path) => ReadImage(path, image => image.ImageNTHeaders.OptionalHeader.DataDirectories[14].VirtualAddress != 0, false);
		static bool IsConsoleImage(string path) => ReadImage(path, image => image.ImageNTHeaders.OptionalHeader.Subsystem != Subsystem.WindowsGui, true);
		static int ImageBitness(string path) => ReadImage(path, image => image.ImageNTHeaders.OptionalHeader is ImageOptionalHeader64 ? 64 : 32, 0);

		/// <summary>The marker that every .NET Core 3+ launcher contains in front of the offset of its bundle header.</summary>
		static readonly byte[] bundleSignature = {
			0x8B, 0x12, 0x02, 0xB9, 0x6A, 0x61, 0x20, 0x38, 0x72, 0x7B, 0x93, 0x02, 0x14, 0xD7, 0xA0, 0x32,
			0x13, 0xF5, 0xB9, 0xE6, 0xEF, 0xAE, 0x33, 0x18, 0xEE, 0x3B, 0x2D, 0xCE, 0x24, 0xB3, 0x6A, 0xAE,
		};

		static bool IsSingleFileBundle(string path) {
			try {
				using (var file = File.OpenRead(path)) {
					// The launcher itself is at the start of the file, the bundled assemblies follow.
					var data = new byte[(int)Math.Min(file.Length, 32 * 1024 * 1024)];
					int read = 0, n;
					while (read < data.Length && (n = file.Read(data, read, data.Length - read)) > 0)
						read += n;
					return new ReadOnlySpan<byte>(data, 0, read).IndexOf(bundleSignature) >= 0;
				}
			}
			catch (IOException) {
				return false;
			}
		}

		static bool IsDotNetCore(ModuleDef module) {
			var corlib = module.CorLibTypes?.AssemblyRef?.Name.String;
			if (corlib == "System.Runtime" || corlib == "System.Private.CoreLib")
				return true;
			var framework = module.Assembly?.CustomAttributes.Find("System.Runtime.Versioning.TargetFrameworkAttribute");
			var value = framework != null && framework.ConstructorArguments.Count > 0 ? framework.ConstructorArguments[0].Value?.ToString() : null;
			return value != null && value.StartsWith(".NETCoreApp", StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>A 64-bit dnSpy cannot debug 32-bit processes and vice versa; dnSpy itself would only show a message box.</summary>
		static void CheckBitness(LaunchTarget target) {
			int own = IntPtr.Size * 8;
			int bits = target.IsCore && !target.UseHost ? ImageBitness(target.Path) : target.Module.GetPointerSize(IntPtr.Size, 4) * 8;
			if (bits == 0 || bits == own)
				return;
			var name = Path.GetFileName(target.Path);
			var message = name + " runs as a " + bits + "-bit process, but this dnSpy is " + own + "-bit and can only debug " + own + "-bit processes.";
			if (own == 64 && !target.IsCore && target.Module.IsILOnly) {
				message += target.Module.Is32BitPreferred
					? " The program is only marked '32-bit preferred', so a 64-bit copy normally works:"
					: " The program is marked x86; if it does not depend on 32-bit native libraries, a 64-bit copy works:";
				message += " save_assembly with any_cpu=true to a new name in the same folder (e.g. " + Path.GetFileNameWithoutExtension(target.Path) + ".x64.exe), then debug_start that file." +
					" Otherwise use the " + bits + "-bit build of dnSpy.";
			}
			else
				message += " Use the " + bits + "-bit build of dnSpy.";
			throw new ToolException(message);
		}

		static StartDebuggingOptions CreateStartOptions(LaunchTarget target, string arguments, string workingDirectory) {
			CorDebugStartDebuggingOptions options;
			if (target.IsCore)
				options = new DotNetStartDebuggingOptions { UseHost = target.UseHost, HostArguments = target.UseHost ? "exec" : string.Empty };
			else
				options = new DotNetFrameworkStartDebuggingOptions();
			options.Filename = target.Path;
			options.CommandLine = arguments ?? string.Empty;
			options.WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Path.GetDirectoryName(target.Path) : Path.GetFullPath(workingDirectory.Trim().Trim('"'));
			if (!Directory.Exists(options.WorkingDirectory))
				throw new ToolException("The working directory does not exist: " + options.WorkingDirectory);
			options.BreakKind = PredefinedBreakKinds.EntryPoint;
			return options;
		}

		static void EnsureIdle(DebugSession session) {
			if (session.IsDebugging)
				throw new ToolException("Already debugging. Call debug_stop first.");
			if (!session.PrepareStart(TimeSpan.FromSeconds(10)))
				throw new ToolException("The previous debug session is still shutting down. Try again in a moment.");
		}

		[McpTool("debug_start", "Starts a .NET program under dnSpy's debugger and pauses at its entry point, so that breakpoints can be set before anything runs (continue with debug_continue). This executes the program on this machine. Works for .NET Framework and .NET (Core) programs; console programs get their own window, see debug_console.",
			Title = "Start debugging", Kind = ToolKind.Debug)]
		string DebugStart(
			[Desc("The executable to debug (path, or the name of an assembly already open). Optional when exactly one executable is open.")] string assembly = null,
			[Desc("Command-line arguments to pass to the program.")] string arguments = null,
			[Desc("Working directory. Defaults to the executable's folder.")] string workingDirectory = null,
			[Desc("Pause at the entry point (Main). Default true. False runs on until a breakpoint, an unhandled exception or the end.")] bool breakAtEntry = true,
			[Desc("Seconds to wait for the first stop (max 150). Default 30.")] double timeoutSeconds = 0,
			ToolContext context = null) {
			var session = Session();
			EnsureIdle(session);
			var target = FindLaunchTarget(assembly);
			CheckBitness(target);
			var options = CreateStartOptions(target, arguments, workingDirectory);

			CloseConsole();
			var token = context.Cancellation;
			var mark = session.Mark();
			var error = session.Manager.Start(options);
			if (error != null)
				throw new ToolException("The debugger could not start the program: " + error);
			var outcome = session.Wait(mark, WaitTime(timeoutSeconds), token);
			if (outcome == WaitOutcome.Ended && session.StartError != null) {
				CloseReportedMessageBoxes(session);
				throw new ToolException("The debugger could not start the program: " + session.StartError + DescribeMissingRuntime(target));
			}

			// The program always stops at the entry point first: from here on its console can be read reliably.
			if (target.IsConsole && outcome != WaitOutcome.Ended)
				AttachConsole(session, false);
			if (outcome == WaitOutcome.Paused && !breakAtEntry && session.GetStop().IsEntryPoint) {
				mark = session.Mark();
				Resume(session, session.Manager.RunAll);
				outcome = session.Wait(mark, WaitTime(timeoutSeconds), token);
			}

			var sb = new StringBuilder();
			sb.Append("Started ").Append(Path.GetFileName(target.Path)).AppendLine(" under the debugger.");
			if (target.Module != null) {
				int unsaved = S.Edits.UnsavedCount(target.Module);
				if (unsaved > 0)
					sb.Append("Note: the file on disk is what runs. The ").Append(unsaved).AppendLine(" unsaved in-memory edit(s) are not in it; to test them, save_assembly and debug the new file.");
			}
			sb.Append(Report(session, outcome, token));
			return sb.ToString();
		}

		[McpTool("debug_attach", "Attaches dnSpy's debugger to a running .NET process. The process keeps running until it hits a breakpoint or debug_break. Without a pid it lists the processes that can be attached to.",
			Title = "Attach to a process", Kind = ToolKind.Debug)]
		string DebugAttach(
			[Desc("The process id to attach to. Omit to list the running .NET processes.")] int pid = 0,
			[Desc("When listing: only processes whose name contains this text.")] string filter = null,
			ToolContext context = null) {
			var session = Session();
			var service = S.GetService<dnSpy.Contracts.Debugger.Attach.AttachableProcessesService>();
			dnSpy.Contracts.Debugger.Attach.AttachableProcess[] processes;
			try {
				processes = service.GetAttachableProcessesAsync(null, pid == 0 ? null : new[] { pid }, null, context.Cancellation).GetAwaiter().GetResult();
			}
			catch (OperationCanceledException) {
				throw;
			}
			catch (Exception ex) {
				throw new ToolException("Could not enumerate the processes: " + ex.Message);
			}
			if (pid == 0) {
				var rows = processes.Where(p => string.IsNullOrWhiteSpace(filter) || (p.Name + " " + p.Title).IndexOf(filter.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
					.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.ProcessId)
					.Select(p => p.ProcessId.ToString().PadLeft(6) + "  " + p.Name + "  " + p.RuntimeName + "  " + p.Architecture + (string.IsNullOrEmpty(p.Title) ? string.Empty : "  \"" + p.Title + "\"") + "  " + p.Filename).ToList();
				return Pager.Items(rows, 0, 200, ".NET processes that this " + IntPtr.Size * 8 + "-bit dnSpy can attach to", null);
			}

			EnsureIdle(session);
			var target = processes.FirstOrDefault(p => p.ProcessId == pid);
			if (target == null)
				throw new ToolException("Process " + pid + " cannot be attached to: it is not running, has not loaded the .NET runtime, is not a " + IntPtr.Size * 8 + "-bit process like this dnSpy, or belongs to a user or an elevation level that dnSpy has no access to.");
			CloseConsole();
			var mark = session.Mark();
			var started = false;
			void OnRuntimeCreated(object sender, DbgMessageRuntimeCreatedEventArgs e) {
				started = true;
				session.Pulse();
			}
			session.Manager.MessageRuntimeCreated += OnRuntimeCreated;
			WaitOutcome outcome;
			try {
				target.Attach();
				outcome = session.Wait(mark, TimeSpan.FromSeconds(30), context.Cancellation, () => started);
			}
			finally {
				session.Manager.MessageRuntimeCreated -= OnRuntimeCreated;
			}
			if (outcome == WaitOutcome.Ended) {
				CloseReportedMessageBoxes(session);
				throw new ToolException("The debugger could not attach to process " + pid + ": " + (session.StartError ?? "the process has ended"));
			}
			if (outcome == WaitOutcome.Timeout)
				throw new ToolException("The debugger did not attach to process " + pid + " within 30 s. Check debug_status.");
			return "Attached to process " + pid + " (" + target.Name + ", " + target.RuntimeName + "). " +
				(session.IsPaused ? "It is paused." : "It keeps running: set breakpoints, or pause it with debug_break.");
		}

		[McpTool("debug_stop", "Ends the debug session. A program started with debug_start is terminated; a process that was attached to is left running, unless told otherwise.",
			Title = "Stop debugging", Kind = ToolKind.Debug, Destructive = true, Idempotent = true)]
		string DebugStop(
			[Desc("true: terminate the process; false: detach from it and leave it running. Default: terminate only what debug_start has started.")] bool? terminate = null,
			ToolContext context = null) {
			var session = Session();
			if (!session.IsDebugging)
				return "Not debugging; nothing to stop.";
			var mark = session.Mark();
			// dnSpy marks the processes that it should leave alone at the end: those it has attached to.
			bool end = terminate ?? !session.Manager.Processes.Any(p => p.ShouldDetach);
			if (end)
				session.Manager.TerminateAll();
			else if (session.Manager.CanDetachWithoutTerminating)
				session.Manager.DetachAll();
			else
				throw new ToolException("This runtime does not support detaching without ending the process. Pass terminate=true to stop it.");
			var outcome = session.Wait(mark, TimeSpan.FromSeconds(15), context.Cancellation);
			console?.Finish();
			var sb = new StringBuilder();
			if (outcome == WaitOutcome.Ended)
				sb.AppendLine(end ? "The program was terminated and the debug session is over." : "Detached; the program keeps running.");
			else
				sb.AppendLine("The debugger was told to stop, but the session has not ended yet. Check debug_status.");
			AppendNews(sb, session);
			return sb.ToString().TrimEnd();
		}

		[McpTool("debug_status", "The state of the debug session: running or paused, why it stopped, where, and what the program printed or reported since the last call.",
			Title = "Debug status", Kind = ToolKind.Debug, ReadOnly = true)]
		string DebugStatus(ToolContext context = null) {
			var session = Session();
			var sb = new StringBuilder();
			if (!session.IsDebugging) {
				sb.Append("Not debugging.");
				var exitCode = session.ExitCode;
				if (exitCode != null)
					sb.Append(" The last program ended with exit code ").Append(FormatExitCode(exitCode.Value)).Append('.');
				sb.AppendLine(" Use debug_start or debug_attach.");
				AppendNews(sb, session);
				return sb.ToString().TrimEnd();
			}
			bool paused = session.IsPaused;
			sb.Append("State: ").AppendLine(paused ? "paused" : "running");
			foreach (var process in session.Manager.Processes) {
				sb.Append("Process ").Append(process.Id).Append("  ").Append(process.Name).Append("  ").Append(process.Bitness).Append("-bit");
				foreach (var runtime in process.Runtimes)
					sb.Append("  ").Append(runtime.Name).Append("  ").Append(runtime.Threads.Length).Append(" thread(s), ").Append(runtime.Modules.Length).Append(" module(s)");
				sb.AppendLine();
			}
			if (paused)
				sb.AppendLine(Report(session, WaitOutcome.Paused, context.Cancellation));
			else
				AppendNews(sb, session);
			return sb.ToString().TrimEnd();
		}

		// ---- execution control --------------------------------------------------------------

		/// <summary>Held while a tool looks at the paused program, so that a parallel call does not resume it in between.</summary>
		readonly object inspecting = new object();

		void Resume(DebugSession session, Action command) {
			lock (inspecting)
				session.Command(command);
		}

		[McpTool("debug_continue", "Resumes the program and waits until it stops again (breakpoint, unhandled exception, end) or the time is up. If the program waits for console input meanwhile, answer it with debug_console.",
			Title = "Continue", Kind = ToolKind.Debug)]
		string DebugContinue(
			[Desc("Seconds to wait for the next stop (max 150). Default 30. The program keeps running when they are over.")] double timeoutSeconds = 0,
			ToolContext context = null) {
			var session = Active();
			var mark = session.Mark();
			// Already running (an earlier call timed out): just keep waiting.
			if (session.IsPaused)
				Resume(session, session.Manager.RunAll);
			var outcome = session.Wait(mark, WaitTime(timeoutSeconds), context.Cancellation);
			return Report(session, outcome, context.Cancellation);
		}

		[McpTool("debug_break", "Pauses the running program so that it can be inspected.",
			Title = "Break (pause)", Kind = ToolKind.Debug, Idempotent = true)]
		string DebugBreak(ToolContext context = null) {
			var session = Active();
			if (session.IsPaused)
				return "It is already paused.\n" + Report(session, WaitOutcome.Paused, context.Cancellation);
			var mark = session.Mark();
			session.Manager.BreakAll();
			var outcome = session.Wait(mark, TimeSpan.FromSeconds(20), context.Cancellation);
			return outcome == WaitOutcome.Timeout ? "The program did not pause within 20 s." : Report(session, outcome, context.Cancellation);
		}

		[McpTool("debug_step", "Steps the current thread by C# statements: 'into' enters called methods, 'over' runs them as a whole, 'out' runs until the current method returns. Several steps can be made in one call; every stop is listed.",
			Title = "Step", Kind = ToolKind.Debug)]
		string DebugStep(
			[Desc("How to step.", OneOf = new[] { "over", "into", "out" })] string kind = "over",
			[Desc("Number of steps to make (1-50). Default 1. Ends early when anything else stops the program.")] int count = 1,
			[Desc("Seconds to wait for all steps together (max 150). Default 30.")] double timeoutSeconds = 0,
			ToolContext context = null) {
			var session = Paused();
			DbgStepKind stepKind;
			switch (kind) {
			case "into": stepKind = DbgStepKind.StepInto; break;
			case "out": stepKind = DbgStepKind.StepOut; break;
			default: stepKind = DbgStepKind.StepOver; break;
			}
			count = Math.Max(1, Math.Min(50, count));
			var deadline = DateTime.UtcNow + WaitTime(timeoutSeconds);
			var sb = new StringBuilder();
			for (int i = 1; ; i++) {
				var thread = ResolveThread(session, null);
				var stepper = thread.CreateStepper();
				string stepError = null;
				stepper.StepComplete += (sender, e) => {
					if (e.HasError) {
						stepError = e.Error;
						session.Pulse();
					}
				};
				var mark = session.Mark();
				// The stepper closes itself when the step completes, even if that is after our time limit.
				Resume(session, () => stepper.Step(stepKind, autoClose: true));
				var outcome = session.Wait(mark, deadline - DateTime.UtcNow, context.Cancellation, () => stepError != null);
				if (outcome == WaitOutcome.Aborted)
					throw new ToolException((i > 1 ? sb + "Step " + i + " failed: " : "The step failed: ") + stepError);
				if (i == count || outcome != WaitOutcome.Paused || session.GetStop().Detail != "step complete") {
					if (count > 1)
						sb.Append("Step ").Append(i).Append(": ");
					if (outcome == WaitOutcome.Timeout)
						sb.Append("not finished yet, the program is still running. The step stays active: debug_continue waits for it.\n");
					sb.Append(Report(session, outcome, context.Cancellation));
					return sb.ToString();
				}
				sb.Append("Step ").Append(i).AppendLine(":");
				AppendTopFrame(sb, session, ResolveThread(session, null), context.Cancellation);
			}
		}

		[McpTool("debug_set_next", "Moves the execution point of the paused thread to another IL offset of the current method without running the code in between: skip a check or repeat a call. Only offsets where the evaluation stack is empty (statement starts, see decompile_method il_offsets=true) are safe.",
			Title = "Set next statement", Kind = ToolKind.Debug)]
		string DebugSetNext(
			[Desc("IL offset in the current method, e.g. 0x1C.")] string ilOffset,
			ToolContext context = null) {
			var session = Paused();
			var thread = ResolveThread(session, null);
			var offset = ParseOffset(ilOffset, "il_offset");
			var frames = GetFrames(thread, 1);
			try {
				if (frames.Length == 0 || !(frames[0].Location is IDbgDotNetCodeLocation current))
					throw new ToolException("The thread is not in managed code.");
				var method = ResolveFunction(current.Module, current.Token);
				if (method != null)
					CheckInstructionOffset(method, offset);
				var location = S.GetService<DbgDotNetCodeLocationFactory>().Create(current.Module, current.Token, offset);
				try {
					if (!thread.CanSetIP(location))
						throw new ToolException("The execution point cannot be moved to " + Fmt.IL(offset) + ".");
					bool done = false;
					string error = null;
					void OnComplete(object sender, DbgMessageSetIPCompleteEventArgs e) {
						error = e.Error;
						done = true;
						session.Pulse();
					}
					session.Manager.MessageSetIPComplete += OnComplete;
					try {
						var mark = session.Mark();
						Resume(session, () => thread.SetIP(location));
						session.Wait(mark, TimeSpan.FromSeconds(10), context.Cancellation, () => done);
					}
					finally {
						session.Manager.MessageSetIPComplete -= OnComplete;
					}
					CloseReportedMessageBoxes(session);
					if (error != null)
						throw new ToolException("The execution point could not be moved to " + Fmt.IL(offset) + ": " + error);
					if (!done)
						throw new ToolException("The debugger did not confirm the move to " + Fmt.IL(offset) + ". Check debug_status.");
				}
				finally {
					session.Manager.Close(location);
				}
			}
			finally {
				CloseFrames(session, frames);
			}
			var sb = new StringBuilder("Moved the execution point.\n");
			AppendTopFrame(sb, session, ResolveThread(session, null), context.Cancellation);
			return sb.ToString().TrimEnd();
		}
	}
}
