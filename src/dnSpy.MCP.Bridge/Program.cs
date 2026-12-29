// dnspy-mcp.exe: MCP stdio server that relays to the MCP endpoint hosted inside a running dnSpy.
//
//   MCP client (Claude Code, Codex, ...)  <-- stdio, JSON-RPC lines -->  dnspy-mcp.exe  <-- HTTP, loopback -->  dnSpy + dnSpy.MCP.x.dll
//
// The bridge answers the handshake and tools/list by itself, so registering it with a client never starts
// dnSpy. dnSpy is located (or launched) the first time a tool is actually called.
//
// Targets .NET Framework 4.x on purpose: it is part of every supported Windows, so the exe has no runtime to install.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;

[assembly: AssemblyTitle("dnSpy MCP stdio bridge")]
[assembly: AssemblyProduct("dnSpy MCP")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.7.2", FrameworkDisplayName = ".NET Framework 4.7.2")]

namespace DnSpyMcp.Bridge {
	sealed class Options {
		public bool AutoStart = true;
		public string DnSpyExe;
		public string Url;
		public string Token;
		public int InstancePid;
		public int StartTimeoutSeconds = 120;
		public string DnSpyArguments;
	}

	sealed class BridgeException : Exception {
		public BridgeException(string message) : base(message) { }
	}

	static class Program {
		static readonly object stdoutLock = new object();
		static Stream stdout;
		static Options options;

		static int Main(string[] args) {
			if (args.Length == 2 && args[0] == "--console-agent" && int.TryParse(args[1], out int consolePid))
				return ConsoleAgent.Run(consolePid);
			EnvironmentRepair.Run();
			try {
				options = ParseOptions(args, out var command);
				switch (command) {
				case "help":
					PrintHelp();
					return 0;
				case "version":
					Console.WriteLine(ProductInfo.ServerName + " " + ProductInfo.Version);
					return 0;
				case "status":
					return PrintStatus();
				}
			}
			catch (BridgeException ex) {
				Console.Error.WriteLine("dnspy-mcp: " + ex.Message);
				return 2;
			}

			ServicePointManager.DefaultConnectionLimit = 32;
			ServicePointManager.Expect100Continue = false;
			ServicePointManager.UseNagleAlgorithm = false;
			ThreadPool.SetMinThreads(8, 8);

			stdout = Console.OpenStandardOutput();
			var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), false, 64 * 1024);
			Log("started (pid " + Process.GetCurrentProcess().Id + ", home " + McpPaths.HomeDir + ")");

			string line;
			while ((line = stdin.ReadLine()) != null) {
				line = line.Trim().TrimStart('\uFEFF');
				if (line.Length == 0)
					continue;
				HandleLine(line);
			}
			// stdin closed: the client is gone. dnSpy keeps running on purpose.
			return 0;
		}

		// ---- command line -------------------------------------------------------------------

		static Options ParseOptions(string[] args, out string command) {
			command = "serve";
			var o = new Options();

			var env = Environment.GetEnvironmentVariable("DNSPY_MCP_AUTOSTART");
			if (env != null && (env == "0" || env.Equals("false", StringComparison.OrdinalIgnoreCase) || env.Equals("no", StringComparison.OrdinalIgnoreCase)))
				o.AutoStart = false;
			o.DnSpyExe = NullIfEmpty(Environment.GetEnvironmentVariable("DNSPY_EXE"));
			o.Url = NullIfEmpty(Environment.GetEnvironmentVariable("DNSPY_MCP_URL"));
			o.Token = NullIfEmpty(Environment.GetEnvironmentVariable("DNSPY_MCP_TOKEN"));
			int.TryParse(Environment.GetEnvironmentVariable("DNSPY_MCP_INSTANCE"), out o.InstancePid);
			if (int.TryParse(Environment.GetEnvironmentVariable("DNSPY_MCP_START_TIMEOUT"), out int timeout) && timeout > 0)
				o.StartTimeoutSeconds = timeout;
			o.DnSpyArguments = Environment.GetEnvironmentVariable("DNSPY_MCP_DNSPY_ARGS");

			for (int i = 0; i < args.Length; i++) {
				var a = args[i];
				string Next() {
					if (i + 1 >= args.Length)
						throw new BridgeException("Missing value after " + a);
					return args[++i];
				}
				switch (a.ToLowerInvariant()) {
				case "-h": case "--help": case "/?": command = "help"; break;
				case "--version": command = "version"; break;
				case "--status": command = "status"; break;
				case "--no-autostart": o.AutoStart = false; break;
				case "--dnspy": o.DnSpyExe = Next(); break;
				case "--dnspy-args": o.DnSpyArguments = Next(); break;
				case "--url": o.Url = Next(); break;
				case "--token": o.Token = Next(); break;
				case "--instance":
					if (!int.TryParse(Next(), out o.InstancePid))
						throw new BridgeException("--instance expects a process id");
					break;
				case "--start-timeout":
					if (!int.TryParse(Next(), out o.StartTimeoutSeconds) || o.StartTimeoutSeconds <= 0)
						throw new BridgeException("--start-timeout expects a number of seconds");
					break;
				default:
					throw new BridgeException("Unknown argument: " + a + "  (--help lists the options)");
				}
			}
			return o;
		}

		static string NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Trim('"');

		static void PrintHelp() {
			var exe = Assembly.GetExecutingAssembly().Location;
			Console.WriteLine(ProductInfo.DisplayName + " " + ProductInfo.Version + " - stdio bridge to the MCP server inside dnSpy");
			Console.WriteLine();
			Console.WriteLine("Usage: dnspy-mcp.exe [options]        (normally started by an MCP client, not by hand)");
			Console.WriteLine();
			Console.WriteLine("  --status               Show the configuration and the dnSpy instances that can be reached, then exit.");
			Console.WriteLine("  --no-autostart         Never launch dnSpy; tool calls fail until you start it yourself.   [DNSPY_MCP_AUTOSTART=0]");
			Console.WriteLine("  --dnspy <dnSpy.exe>    dnSpy to launch when none is running.                              [DNSPY_EXE]");
			Console.WriteLine("  --dnspy-args <args>    Extra command-line arguments for a launched dnSpy.                 [DNSPY_MCP_DNSPY_ARGS]");
			Console.WriteLine("  --instance <pid>       Talk to this dnSpy process when several are running.               [DNSPY_MCP_INSTANCE]");
			Console.WriteLine("  --url <url>            Use this MCP endpoint instead of discovering a local dnSpy.        [DNSPY_MCP_URL]");
			Console.WriteLine("  --token <token>        Bearer token for --url (default: the one in config.json).          [DNSPY_MCP_TOKEN]");
			Console.WriteLine("  --start-timeout <sec>  How long to wait for a launched dnSpy (default 120).                [DNSPY_MCP_START_TIMEOUT]");
			Console.WriteLine("  --version, --help");
			Console.WriteLine();
			Console.WriteLine("Connect Claude Code:");
			Console.WriteLine("  " + ProductInfo.GetClaudeCommand(exe));
			Console.WriteLine();
			Console.WriteLine("Connect Codex: add this to ~/.codex/config.toml");
			Console.WriteLine("  " + ProductInfo.GetCodexTable(exe).TrimEnd().Replace("\n", Environment.NewLine + "  "));
			Console.WriteLine();
			Console.WriteLine("Settings and the access token: " + McpPaths.ConfigFile);
		}

		static int PrintStatus() {
			Console.WriteLine(ProductInfo.DisplayName + " bridge " + ProductInfo.Version);
			Console.WriteLine("Home:        " + McpPaths.HomeDir);
			Console.WriteLine("Config:      " + McpPaths.ConfigFile + (File.Exists(McpPaths.ConfigFile) ? "" : "  (not created yet: dnSpy has not run with the extension)"));
			Console.WriteLine("Auto-start:  " + (options.AutoStart ? "yes" : "no"));
			string exe = null, reason = null;
			try { exe = FindDnSpyExe(out _); } catch (BridgeException ex) { reason = ex.Message; }
			Console.WriteLine("dnSpy.exe:   " + (exe ?? "not found (" + reason + ")"));
			if (options.Url != null)
				Console.WriteLine("Endpoint:    " + options.Url + "  (explicit)");
			var instances = InstanceInfo.ListAlive();
			Console.WriteLine("Instances:   " + instances.Count);
			int healthy = 0;
			foreach (var i in instances) {
				bool ok = IsHealthy(i.BaseUrl, 3000);
				if (ok)
					healthy++;
				Console.WriteLine("  pid " + i.Pid + "  " + i.McpUrl + "  started " + i.Started + "  " + (ok ? "OK" : "NOT RESPONDING") + "  " + i.DnSpyPath);
			}
			if (instances.Count == 0)
				Console.WriteLine("  (no dnSpy with the MCP extension is running" + (options.AutoStart && exe != null ? "; one will be started on the first tool call)" : ")"));
			return healthy > 0 || options.Url != null ? 0 : 1;
		}

		// ---- stdio --------------------------------------------------------------------------

		static void Log(string message) {
			try {
				Console.Error.WriteLine("[dnspy-mcp] " + message);
			}
			catch (Exception) {
			}
		}

		static void Send(string json) {
			if (json == null)
				return;
			// One message per line: make sure nothing in the payload can be read as a line break.
			json = json.Replace("\r", "").Replace("\n", "").Replace("\u0085", "\\u0085").Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029");
			var bytes = Encoding.UTF8.GetBytes(json + "\n");
			lock (stdoutLock) {
				try {
					stdout.Write(bytes, 0, bytes.Length);
					stdout.Flush();
				}
				catch (IOException) {
					// the client closed its end
				}
			}
		}

		static string Response(object id, object result) =>
			MiniJson.Serialize(new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });

		static string ErrorResponse(object id, int code, string message) =>
			MiniJson.Serialize(new Dictionary<string, object> {
				["jsonrpc"] = "2.0",
				["id"] = id,
				["error"] = new Dictionary<string, object> { ["code"] = (long)code, ["message"] = message },
			});

		static string ToolError(object id, string text) =>
			Response(id, new Dictionary<string, object> {
				["content"] = new List<object> { new Dictionary<string, object> { ["type"] = "text", ["text"] = text } },
				["isError"] = true,
			});

		static void HandleLine(string line) {
			object parsed;
			try {
				parsed = MiniJson.Parse(line);
			}
			catch (FormatException ex) {
				Send(ErrorResponse(null, -32700, "Parse error: " + ex.Message));
				return;
			}
			if (parsed is List<object> batch) {
				// JSON-RPC batch (only in protocol 2025-03-26): answer with one array.
				ThreadPool.QueueUserWorkItem(_ => {
					var responses = new List<string>();
					foreach (var item in batch) {
						if (item is Dictionary<string, object> m) {
							var r = HandleMessage(m, MiniJson.Serialize(m));
							if (r != null)
								responses.Add(r);
						}
						else
							responses.Add(ErrorResponse(null, -32600, "Invalid request"));
					}
					if (responses.Count > 0)
						Send("[" + string.Join(",", responses) + "]");
				});
				return;
			}
			var msg = parsed as Dictionary<string, object>;
			if (msg == null) {
				Send(ErrorResponse(null, -32600, "Invalid request"));
				return;
			}

			var method = MiniJson.GetString(msg, "method");
			if (method == "tools/call" || method == "tools/list" || (method != null && method.StartsWith("notifications/", StringComparison.Ordinal))) {
				// Anything that may touch the network runs off the reader thread so that pings and other calls are not held up.
				ThreadPool.QueueUserWorkItem(_ => {
					try {
						Send(HandleMessage(msg, line));
					}
					catch (Exception ex) {
						Log("unexpected failure: " + ex);
						if (msg.ContainsKey("id"))
							Send(ErrorResponse(msg["id"], -32603, "Internal bridge error: " + ex.Message));
					}
				});
			}
			else
				Send(HandleMessage(msg, line));
		}

		/// <summary>Returns the JSON response for one message, or null for notifications.</summary>
		static string HandleMessage(Dictionary<string, object> msg, string raw) {
			var method = MiniJson.GetString(msg, "method");
			bool hasId = msg.TryGetValue("id", out var id) && id != null;
			if (method == null)
				return hasId && !msg.ContainsKey("result") && !msg.ContainsKey("error") ? ErrorResponse(id, -32600, "Invalid request: missing method") : null;

			if (!hasId) {
				if (method == "notifications/cancelled") {
					// Only meaningful if a dnSpy is already running a call for us.
					var endpoint = Endpoint.Current;
					if (endpoint != null) {
						try { endpoint.Post(raw, 5000); } catch (Exception) { }
					}
				}
				return null;
			}

			switch (method) {
			case "initialize": {
				var prms = MiniJson.Get(msg, "params") as Dictionary<string, object>;
				return Response(id, new Dictionary<string, object> {
					["protocolVersion"] = ProductInfo.NegotiateProtocolVersion(MiniJson.GetString(prms, "protocolVersion")),
					["capabilities"] = new Dictionary<string, object> {
						["tools"] = new Dictionary<string, object> { ["listChanged"] = false },
					},
					["serverInfo"] = new Dictionary<string, object> {
						["name"] = ProductInfo.ServerName,
						["title"] = ProductInfo.DisplayName,
						["version"] = ProductInfo.Version,
					},
					["instructions"] = ProductInfo.Instructions,
				});
			}
			case "ping":
				return Response(id, new Dictionary<string, object>());
			case "tools/list":
				return ListTools(id, raw);
			case "tools/call":
				return CallTool(id, raw);
			case "resources/list":
				return Response(id, new Dictionary<string, object> { ["resources"] = new List<object>() });
			case "resources/templates/list":
				return Response(id, new Dictionary<string, object> { ["resourceTemplates"] = new List<object>() });
			case "prompts/list":
				return Response(id, new Dictionary<string, object> { ["prompts"] = new List<object>() });
			default:
				return ErrorResponse(id, -32601, "Method not found: " + method);
			}
		}

		static string ListTools(object id, string raw) {
			// Prefer the live list when a dnSpy is already up, but never start dnSpy just to list tools.
			try {
				var endpoint = Endpoint.Find(false);
				if (endpoint != null) {
					var live = endpoint.Post(raw, 10000);
					if (live != null && live.IndexOf("\"tools\"", StringComparison.Ordinal) >= 0)
						return live;
				}
			}
			catch (Exception ex) {
				Log("live tools/list failed, using the built-in list: " + ex.Message);
				Endpoint.Invalidate();
			}
			return "{\"jsonrpc\":\"2.0\",\"id\":" + MiniJson.Serialize(id) + ",\"result\":{\"tools\":" + EmbeddedManifest() + "}}";
		}

		static string EmbeddedManifest() {
			using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("tools.json")) {
				if (stream == null)
					return "[]";
				using (var reader = new StreamReader(stream, Encoding.UTF8))
					return reader.ReadToEnd();
			}
		}

		static string CallTool(object id, string raw) {
			for (int attempt = 0; ; attempt++) {
				Endpoint endpoint;
				try {
					endpoint = Endpoint.Find(options.AutoStart);
				}
				catch (BridgeException ex) {
					return ToolError(id, ex.Message);
				}
				if (endpoint == null) {
					return ToolError(id, "dnSpy is not running (or was started without the dnSpy MCP extension) and auto-start is disabled. " +
						"Start dnSpy, then try again.");
				}
				try {
					var response = endpoint.Post(raw, Timeout.Infinite);
					return response ?? ErrorResponse(id, -32603, "dnSpy returned no response");
				}
				catch (WebException ex) {
					Endpoint.Invalidate();
					var http = ex.Response as HttpWebResponse;
					if (http != null) {
						var status = (int)http.StatusCode;
						string body = string.Empty;
						try {
							using (var reader = new StreamReader(http.GetResponseStream(), Encoding.UTF8))
								body = reader.ReadToEnd();
						}
						catch (Exception) {
						}
						http.Close();
						if (status == 401 && attempt == 0)
							continue; // the token was regenerated: re-read it and retry once
						return ToolError(id, "dnSpy's MCP server rejected the request (HTTP " + status + "): " + body);
					}
					// Nothing was delivered when the connection could not even be opened, so retrying is safe.
					if (ex.Status == WebExceptionStatus.ConnectFailure && attempt == 0)
						continue;
					return ToolError(id, "Lost the connection to dnSpy while running the tool (" + ex.Status + ": " + ex.Message + "). " +
						"dnSpy may have been closed or may have crashed; the next call will reconnect" + (options.AutoStart ? " or start it again." : "."));
				}
			}
		}

		// ---- finding / starting dnSpy --------------------------------------------------------

		internal static bool IsHealthy(string baseUrl, int timeoutMs) {
			try {
				var request = (HttpWebRequest)WebRequest.Create(baseUrl + "/health");
				request.Method = "GET";
				request.Proxy = null;
				request.Timeout = timeoutMs;
				request.ReadWriteTimeout = timeoutMs;
				request.KeepAlive = false;
				using (var response = (HttpWebResponse)request.GetResponse())
				using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8)) {
					var body = reader.ReadToEnd();
					return response.StatusCode == HttpStatusCode.OK && body.IndexOf(ProductInfo.ServerName, StringComparison.Ordinal) >= 0;
				}
			}
			catch (Exception) {
				return false;
			}
		}

		internal static string FindDnSpyExe(out string extensionDirectory) {
			extensionDirectory = null;
			var bridgeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
			string exe = null;

			if (options.DnSpyExe != null) {
				exe = options.DnSpyExe;
				if (Directory.Exists(exe))
					exe = Path.Combine(exe, "dnSpy.exe");
				if (!File.Exists(exe))
					throw new BridgeException("DNSPY_EXE / --dnspy points to '" + options.DnSpyExe + "', which does not exist.");
			}
			if (exe == null) {
				// Installed layout: <dnSpy>\bin\Extensions\dnSpy.MCP\dnspy-mcp.exe
				var dir = bridgeDir;
				for (int i = 0; i < 5 && dir != null; i++) {
					var candidate = Path.Combine(dir, "dnSpy.exe");
					if (File.Exists(candidate)) {
						exe = candidate;
						break;
					}
					dir = Path.GetDirectoryName(dir);
				}
			}
			if (exe == null) {
				var remembered = McpConfig.Load(false).DnSpyPath;
				if (!string.IsNullOrEmpty(remembered) && File.Exists(remembered))
					exe = remembered;
			}
			if (exe == null)
				throw new BridgeException("dnSpy.exe was not found. Set the DNSPY_EXE environment variable (or pass --dnspy) to its path, or start dnSpy yourself.");

			exe = Path.GetFullPath(exe);
			// Portable use: when the extension is not installed inside that dnSpy, load it from next to the bridge.
			var extensionsDir = Path.Combine(Path.GetDirectoryName(exe), "bin", "Extensions");
			bool installed = false;
			try {
				installed = Directory.Exists(extensionsDir) && Directory.GetFiles(extensionsDir, "dnSpy.MCP.x.dll", SearchOption.AllDirectories).Length > 0;
			}
			catch (Exception) {
			}
			if (!installed) {
				if (File.Exists(Path.Combine(bridgeDir, "dnSpy.MCP.x.dll")))
					extensionDirectory = bridgeDir;
				else
					throw new BridgeException("The dnSpy MCP extension is not installed in '" + Path.GetDirectoryName(exe) + "' (run install.ps1), and dnSpy.MCP.x.dll is not next to dnspy-mcp.exe either.");
			}
			return exe;
		}

		sealed class Endpoint {
			/// <summary>Tells the clients of one dnSpy apart: their request ids may be equal, and cancelling must hit the right call.</summary>
			static readonly string clientId = Guid.NewGuid().ToString("N");
			static readonly object lockObj = new object();
			static Endpoint current;

			readonly string url;
			readonly string token;

			Endpoint(string url, string token) {
				this.url = url;
				this.token = token;
			}

			public static Endpoint Current {
				get {
					lock (lockObj)
						return current;
				}
			}

			public static void Invalidate() {
				lock (lockObj)
					current = null;
			}

			/// <summary>The endpoint to use, discovering (and optionally starting) dnSpy when there is none yet.</summary>
			public static Endpoint Find(bool allowStart) {
				lock (lockObj) {
					if (current != null)
						return current;
					if (options.Url != null) {
						var token = options.Token ?? McpConfig.Load(false).Token;
						return current = new Endpoint(options.Url, token);
					}
					var found = Discover();
					if (found == null && allowStart)
						found = Start();
					return current = found;
				}
			}

			static Endpoint Discover() {
				foreach (var instance in InstanceInfo.ListAlive()) {
					if (options.InstancePid != 0 && instance.Pid != options.InstancePid)
						continue;
					if (!IsHealthy(instance.BaseUrl, 3000))
						continue;
					Log("using dnSpy pid " + instance.Pid + " at " + instance.McpUrl);
					return new Endpoint(instance.McpUrl, options.Token ?? instance.Token);
				}
				return null;
			}

			static Endpoint Start() {
				if (options.InstancePid != 0)
					throw new BridgeException("dnSpy process " + options.InstancePid + " (DNSPY_MCP_INSTANCE) is not running the MCP server.");
				if (!McpConfig.Load(false).Enabled)
					throw new BridgeException("The MCP server is switched off (\"enabled\": false in " + McpPaths.ConfigFile + "). In dnSpy use the menu MCP > Start Server.");

				// Several bridges (or several parallel tool calls) must not each launch their own dnSpy.
				using (var mutex = new Mutex(false, "Local\\dnSpy.MCP.autostart")) {
					bool owned = false;
					try {
						try {
							owned = mutex.WaitOne(TimeSpan.FromSeconds(options.StartTimeoutSeconds + 10));
						}
						catch (AbandonedMutexException) {
							owned = true;
						}
						var existing = Discover();
						if (existing != null)
							return existing;

						var exe = FindDnSpyExe(out var extensionDirectory);
						// --multiple: otherwise a dnSpy that is already open without the MCP extension would swallow the start.
						var arguments = "--multiple";
						if (extensionDirectory != null)
							arguments += " --extension-directory \"" + extensionDirectory + "\"";
						if (!string.IsNullOrWhiteSpace(options.DnSpyArguments))
							arguments += " " + options.DnSpyArguments.Trim();
						Log("starting " + exe + " " + arguments);
						Process process;
						try {
							// ShellExecute: the child must not inherit our stdin/stdout pipes, or the client would
							// never see them close.
							process = Process.Start(new ProcessStartInfo {
								FileName = exe,
								Arguments = arguments,
								WorkingDirectory = Path.GetDirectoryName(exe),
								UseShellExecute = true,
							});
						}
						catch (Exception ex) {
							throw new BridgeException("Could not start dnSpy (" + exe + "): " + ex.Message);
						}

						var deadline = DateTime.UtcNow.AddSeconds(options.StartTimeoutSeconds);
						while (DateTime.UtcNow < deadline) {
							Thread.Sleep(400);
							var found = Discover();
							if (found != null)
								return found;
							bool exited;
							try { exited = process == null || process.HasExited; } catch (Exception) { exited = true; }
							if (exited) {
								throw new BridgeException("dnSpy exited right after it was started (" + exe + " " + arguments + "). Start it by hand to see what is wrong.");
							}
						}
						throw new BridgeException("dnSpy was started but its MCP server did not come up within " + options.StartTimeoutSeconds + " s. " +
							"Check dnSpy's Output window (pane 'MCP'), the menu MCP > Start Server, and " + McpPaths.LogFile + ".");
					}
					finally {
						if (owned)
							mutex.ReleaseMutex();
					}
				}
			}

			/// <summary>POSTs one JSON-RPC message. Returns the response body, or null when the server accepted a notification.</summary>
			public string Post(string json, int timeoutMs) {
				var request = (HttpWebRequest)WebRequest.Create(url);
				request.Method = "POST";
				request.Proxy = null; // never send loopback traffic through a system proxy
				request.ContentType = "application/json";
				request.Accept = "application/json, text/event-stream";
				request.KeepAlive = true;
				request.Timeout = timeoutMs;
				request.ReadWriteTimeout = timeoutMs;
				request.AllowAutoRedirect = false;
				request.UserAgent = ProductInfo.ServerName + "-bridge/" + ProductInfo.Version;
				request.Headers[ProductInfo.ClientIdHeader] = clientId;
				if (!string.IsNullOrEmpty(token))
					request.Headers[HttpRequestHeader.Authorization] = "Bearer " + token;
				var body = Encoding.UTF8.GetBytes(json);
				request.ContentLength = body.Length;
				using (var stream = request.GetRequestStream())
					stream.Write(body, 0, body.Length);
				using (var response = (HttpWebResponse)request.GetResponse()) {
					if (response.StatusCode == HttpStatusCode.Accepted || response.StatusCode == HttpStatusCode.NoContent)
						return null;
					using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
						return reader.ReadToEnd();
				}
			}
		}
	}
}
