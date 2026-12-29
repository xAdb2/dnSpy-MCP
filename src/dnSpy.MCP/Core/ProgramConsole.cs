using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace DnSpyMcp.Core {
	/// <summary>
	/// The console window of a debugged program: what it shows, and typing into it. The work is done by a helper process
	/// (dnspy-mcp.exe --console-agent), see ConsoleAgent.cs of the bridge for the reason. While the helper is attached the
	/// window outlives the program, so the last output of a program that has just ended can still be read.
	/// </summary>
	sealed class ProgramConsole {
		readonly object lockObj = new object();
		Process helper;
		string finalText = string.Empty;
		string shownText = string.Empty;

		public int ProcessId { get; }

		ProgramConsole(Process helper, int pid) {
			this.helper = helper;
			ProcessId = pid;
		}

		/// <summary>Attaches to the console of a process. Returns null and the reason when it has none.</summary>
		public static ProgramConsole Attach(string helperExe, int pid, out string error) {
			if (helperExe == null) {
				error = "the helper program dnspy-mcp.exe is not next to the extension";
				return null;
			}
			Process process;
			try {
				process = Process.Start(new ProcessStartInfo {
					FileName = helperExe,
					Arguments = "--console-agent " + pid,
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardInput = true,
					RedirectStandardOutput = true,
					StandardInputEncoding = new UTF8Encoding(false),
					StandardOutputEncoding = new UTF8Encoding(false),
				});
			}
			catch (Exception ex) {
				error = "the console helper could not be started: " + ex.Message;
				return null;
			}
			var console = new ProgramConsole(process, pid);
			try {
				var greeting = console.ReadReply();
				if (greeting == "ok") {
					error = null;
					return console;
				}
				error = greeting.StartsWith("err ", StringComparison.Ordinal) ? greeting.Substring(4) : greeting;
			}
			catch (IOException ex) {
				error = ex.Message;
			}
			console.StopHelper();
			return null;
		}

		string ReadReply() {
			var task = helper.StandardOutput.ReadLineAsync();
			if (!task.Wait(TimeSpan.FromSeconds(10)))
				throw new IOException("the console helper does not answer");
			return task.Result ?? throw new IOException("the console helper has ended");
		}

		string Request(string command) {
			helper.StandardInput.WriteLine(command);
			helper.StandardInput.Flush();
			var reply = ReadReply();
			if (reply.StartsWith("err ", StringComparison.Ordinal))
				throw new IOException(reply.Substring(4));
			return reply.Length > 3 ? reply.Substring(3) : string.Empty;
		}

		void StopHelper() {
			var process = helper;
			helper = null;
			if (process == null)
				return;
			try { process.StandardInput.Close(); } catch (Exception) { }
			try {
				if (!process.WaitForExit(2000))
					process.Kill();
			}
			catch (Exception) {
			}
			process.Dispose();
		}

		/// <summary>The program is gone: keeps the final text and lets the window close.</summary>
		public void Finish() {
			lock (lockObj) {
				if (helper == null)
					return;
				ReadText();
				StopHelper();
			}
		}

		public bool IsFinished {
			get { lock (lockObj) return helper == null; }
		}

		/// <summary>Everything the window contains, including what has scrolled out of view.</summary>
		public string ReadText() {
			lock (lockObj) {
				if (helper == null)
					return finalText;
				try {
					finalText = Encoding.UTF8.GetString(Convert.FromBase64String(Request("read")));
				}
				catch (Exception ex) when (ex is IOException || ex is FormatException || ex is AggregateException || ex is InvalidOperationException) {
					StopHelper();
				}
				return finalText;
			}
		}

		public void Type(string text) {
			lock (lockObj) {
				if (helper == null)
					throw new IOException("the console is closed");
				Request("write " + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));
			}
		}

		/// <summary>What appeared since the last call, or null. Continues a partly shown line from its beginning.</summary>
		public string TakeNew(int maxLines) {
			lock (lockObj) {
				var text = ReadText();
				var before = shownText;
				shownText = text;
				if (text == before || text.Length == 0)
					return null;
				if (before.Length > 0 && text.StartsWith(before, StringComparison.Ordinal)) {
					int start = before.Length;
					if (text[start] == '\n')
						start++;
					else
						start = before.LastIndexOf('\n') + 1;
					text = text.Substring(start);
				}
				return Tail(text, maxLines);
			}
		}

		/// <summary>Marks the current text as already shown.</summary>
		public void MarkShown(string text) {
			lock (lockObj)
				shownText = text;
		}

		public static string Tail(string text, int maxLines) {
			var lines = text.Split('\n');
			if (lines.Length <= maxLines)
				return text;
			return "… (" + (lines.Length - maxLines) + " earlier lines)\n" + string.Join("\n", lines.Skip(lines.Length - maxLines));
		}
	}
}
