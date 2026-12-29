using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Threading;
using dnSpy.Contracts.App;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.Tabs;
using dnSpy.Contracts.Documents.TreeView;
using dnSpy.Contracts.Extension;
using dnSpy.Contracts.Output;
using dnSpy.Contracts.Scripting;
using dnSpy.Contracts.Text;
using DnSpyMcp.Mcp;

namespace DnSpyMcp {
	/// <summary>Starts the MCP server once dnSpy has finished loading.</summary>
	[ExportAutoLoaded(LoadType = AutoLoadedLoadType.AppLoaded)]
	sealed class McpAutoLoader : IAutoLoaded {
		[ImportingConstructor]
		McpAutoLoader(Services services) => services.Initialize();
	}

	/// <summary>
	/// The extension's hub: dnSpy services, UI-thread marshalling, configuration, logging and the HTTP endpoint.
	/// Debugger services are resolved lazily through dnSpy's service locator so that the MCP server keeps
	/// working (minus the debug tools) when the debugger extensions are not installed.
	/// </summary>
	[Export(typeof(Services))]
	sealed class Services {
		static readonly Guid OutputPaneGuid = new Guid("6C2B7E3A-5F0D-4B8E-9C1A-7D4E2F8A9B10");

		public readonly IAppWindow AppWindow;
		public readonly IDsDocumentService Documents;
		public readonly IDecompilerService Decompilers;
		public readonly IDocumentTabService Tabs;
		readonly IServiceLocator locator;
		readonly IOutputService outputService;

		readonly object logLock = new object();
		readonly object serverLock = new object();
		readonly Dictionary<Type, object> resolved = new Dictionary<Type, object>();
		IOutputTextPane outputPane;
		HttpServer server;
		bool initialized;

		public Dispatcher Dispatcher { get; private set; }
		public Core.Workspace Workspace { get; private set; }
		public Core.EditState Edits { get; private set; }
		public Core.ProjectExports Exports { get; } = new Core.ProjectExports();
		public Tools.Decompilation Decompilation { get; private set; }
		public McpConfig Config { get; private set; }
		public ToolRegistry Registry { get; private set; }
		public McpDispatcher Mcp { get; private set; }
		public DateTime StartedUtc { get; private set; }
		public string LastStartError { get; private set; }

		[ImportingConstructor]
		Services(IAppWindow appWindow, IDsDocumentService documents, IDecompilerService decompilers, IDocumentTabService tabs, IServiceLocator locator, IOutputService outputService) {
			AppWindow = appWindow;
			Documents = documents;
			Decompilers = decompilers;
			Tabs = tabs;
			this.locator = locator;
			this.outputService = outputService;
		}

		public IDocumentTreeView TreeView => Tabs.DocumentTreeView;

		// ---- lifetime -----------------------------------------------------------------------

		internal void Initialize() {
			if (initialized)
				return;
			initialized = true;
			Dispatcher = Dispatcher.CurrentDispatcher;
			Workspace = new Core.Workspace(this);
			Edits = new Core.EditState(this);
			Decompilation = new Tools.Decompilation(this);
			Config = McpConfig.Load(createIfMissing: true);
			try {
				outputPane = outputService.Create(OutputPaneGuid, "MCP");
			}
			catch (Exception ex) {
				LogToFile("Could not create the output pane: " + ex.Message);
			}

			try {
				var tools = ToolRegistry.Discover(typeof(Services).Assembly);
				Registry = new ToolRegistry(tools, type => {
					var set = (ToolSet)Activator.CreateInstance(type, true);
					set.S = this;
					return set;
				});
				Mcp = new McpDispatcher(Registry, CheckAllowed, Log);
			}
			catch (Exception ex) {
				LastStartError = "Tool registration failed: " + ex.Message;
				Log(LastStartError + Environment.NewLine + ex);
				return;
			}

			AppWindow.MainWindowClosed += (s, e) => StopServer();
			AppDomain.CurrentDomain.ProcessExit += (s, e) => InstanceInfo.Delete(Process.GetCurrentProcess().Id);

			RememberDnSpyPath();
			if (Config.Enabled)
				StartServer();
			else
				Log("Server is disabled (MCP > Start Server to enable).");
		}

		void RememberDnSpyPath() {
			try {
				var exe = DnSpyExePath;
				if (exe != null && !string.Equals(Config.DnSpyPath, exe, StringComparison.OrdinalIgnoreCase)) {
					Config.DnSpyPath = exe;
					Config.Save();
				}
			}
			catch (Exception ex) {
				LogToFile("Could not update config: " + ex.Message);
			}
		}

		public static string DnSpyExePath {
			get {
				try {
					return Process.GetCurrentProcess().MainModule?.FileName;
				}
				catch (Exception) {
					return null;
				}
			}
		}

		public bool IsServerRunning {
			get {
				lock (serverLock)
					return server != null;
			}
		}

		public int Port {
			get {
				lock (serverLock)
					return server?.Port ?? 0;
			}
		}

		public string ServerUrl => IsServerRunning ? "http://" + HostForUrl + ":" + Port.ToString(CultureInfo.InvariantCulture) + "/mcp" : null;

		string HostForUrl {
			get {
				var address = BindAddress;
				if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
					return "127.0.0.1";
				return address.AddressFamily == AddressFamily.InterNetworkV6 ? "[" + address + "]" : address.ToString();
			}
		}

		IPAddress BindAddress {
			get {
				var bind = (Config.Bind ?? string.Empty).Trim();
				if (bind.Length == 0 || bind.Equals("localhost", StringComparison.OrdinalIgnoreCase))
					return IPAddress.Loopback;
				return IPAddress.TryParse(bind, out var address) ? address : IPAddress.Loopback;
			}
		}

		bool IsLoopbackOnly => IPAddress.IsLoopback(BindAddress);
		/// <summary>The token is mandatory whenever the server is reachable from other machines.</summary>
		public bool AuthRequired => Config.RequireAuth || !IsLoopbackOnly;

		public bool StartServer() {
			lock (serverLock) {
				if (server != null)
					return true;
				LastStartError = null;
				var address = BindAddress;
				HttpServer newServer = null;
				try {
					try {
						newServer = new HttpServer(address, Config.Port, HandleHttp, Log);
						newServer.Start();
					}
					catch (SocketException ex) {
						newServer?.Dispose();
						Log("Port " + Config.Port + " is unavailable (" + ex.SocketErrorCode + "); using a free port instead.");
						newServer = new HttpServer(address, 0, HandleHttp, Log);
						newServer.Start();
					}
				}
				catch (Exception ex) {
					newServer?.Dispose();
					LastStartError = ex.Message;
					Log("Could not start the MCP server: " + ex.Message);
					return false;
				}
				server = newServer;
				StartedUtc = DateTime.UtcNow;
			}

			try {
				new InstanceInfo {
					Pid = Process.GetCurrentProcess().Id,
					Port = Port,
					Host = HostForUrl,
					Token = Config.Token,
					RequireAuth = AuthRequired,
					Started = StartedUtc.ToString("o", CultureInfo.InvariantCulture),
					DnSpyPath = DnSpyExePath,
					Version = ProductInfo.Version,
				}.Write();
			}
			catch (Exception ex) {
				Log("Could not write the instance file (the stdio bridge will not find this dnSpy): " + ex.Message);
			}

			Log(ProductInfo.DisplayName + " " + ProductInfo.Version + " listening on " + ServerUrl + "  (" + Registry.Tools.Count + " tools, auth " + (AuthRequired ? "on" : "OFF") + ")");
			if (!IsLoopbackOnly)
				Log("WARNING: bound to " + BindAddress + ". Anyone who can reach this port and knows the token controls this dnSpy.");
			return true;
		}

		public void StopServer() {
			HttpServer old;
			lock (serverLock) {
				old = server;
				server = null;
			}
			if (old == null)
				return;
			old.Dispose();
			InstanceInfo.Delete(Process.GetCurrentProcess().Id);
			Log("Server stopped.");
		}

		public void SetEnabled(bool enabled) {
			Config.Enabled = enabled;
			SaveConfig();
			if (enabled)
				StartServer();
			else
				StopServer();
		}

		public void SaveConfig() {
			try {
				Config.Save();
			}
			catch (Exception ex) {
				Log("Could not save " + McpPaths.ConfigFile + ": " + ex.Message);
			}
		}

		string CheckAllowed(ToolDescriptor tool) {
			if (tool.Kind == ToolKind.Edit && !Config.AllowEdit)
				return "Editing tools are turned off in this dnSpy (menu MCP > Allow Editing Tools). Ask the user to enable them.";
			if (tool.Kind == ToolKind.Debug && !Config.AllowDebug)
				return "Debugger tools are turned off in this dnSpy (menu MCP > Allow Debugger Tools). Ask the user to enable them.";
			return null;
		}

		// ---- HTTP endpoint ------------------------------------------------------------------

		HttpResponse HandleHttp(HttpRequest request) {
			// DNS-rebinding / drive-by protection: a web page must not be able to talk to this server.
			var origin = request.Header("Origin");
			if (origin != null && !IsLoopbackOrigin(origin))
				return HttpResponse.Text(403, "Forbidden origin");
			if (IsLoopbackOnly && !IsLoopbackHost(request.Header("Host")))
				return HttpResponse.Text(403, "Forbidden host");

			var path = request.Path.TrimEnd('/');
			if (path == "/health") {
				if (request.Method != "GET")
					return HttpResponse.Empty(405).With("Allow", "GET");
				return HttpResponse.Json(200, "{\"name\":\"" + ProductInfo.ServerName + "\",\"version\":\"" + ProductInfo.Version + "\",\"pid\":" +
					Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) + "}");
			}
			if (path != "/mcp" && path.Length != 0)
				return HttpResponse.Text(404, "Not found. The MCP endpoint is /mcp");

			if (AuthRequired && !IsAuthorized(request.Header("Authorization")))
				return HttpResponse.Text(401, "Missing or invalid bearer token. The token is in " + McpPaths.ConfigFile).With("WWW-Authenticate", "Bearer realm=\"dnspy-mcp\"");

			switch (request.Method) {
			case "POST":
				break;
			case "GET":
				// No server-initiated messages, so there is no SSE stream to open (allowed by the Streamable HTTP spec).
				return HttpResponse.Empty(405).With("Allow", "POST");
			case "DELETE":
				// Stateless server: there is no session to terminate.
				return HttpResponse.Empty(405).With("Allow", "POST");
			default:
				return HttpResponse.Empty(405).With("Allow", "POST");
			}

			var contentType = request.Header("Content-Type") ?? string.Empty;
			if (contentType.IndexOf("application/json", StringComparison.OrdinalIgnoreCase) < 0)
				return HttpResponse.Text(415, "Content-Type must be application/json");
			var version = request.Header("MCP-Protocol-Version");
			if (version != null && Array.IndexOf(ProductInfo.SupportedProtocolVersions, version) < 0)
				return HttpResponse.Text(400, "Unsupported MCP-Protocol-Version: " + version);

			var response = Mcp.Handle(request.Body, request.Header(ProductInfo.ClientIdHeader));
			return response == null ? HttpResponse.Empty(202) : HttpResponse.Json(200, response);
		}

		bool IsAuthorized(string authorization) {
			if (authorization == null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
				return false;
			var presented = Encoding.UTF8.GetBytes(authorization.Substring(7).Trim());
			var expected = Encoding.UTF8.GetBytes(Config.Token ?? string.Empty);
			return expected.Length != 0 && CryptographicOperations.FixedTimeEquals(presented, expected);
		}

		static bool IsLoopbackHost(string host) {
			if (string.IsNullOrEmpty(host))
				return false;
			host = host.Trim();
			string name;
			if (host.StartsWith("[", StringComparison.Ordinal)) {
				int end = host.IndexOf(']');
				if (end < 0)
					return false;
				name = host.Substring(1, end - 1);
			}
			else {
				int colon = host.LastIndexOf(':');
				name = colon < 0 ? host : host.Substring(0, colon);
			}
			if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase))
				return true;
			return IPAddress.TryParse(name, out var address) && IPAddress.IsLoopback(address);
		}

		static bool IsLoopbackOrigin(string origin) {
			if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
				return false;
			if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
				return false;
			return IsLoopbackHost(uri.IsDefaultPort ? uri.Host : uri.Host + ":" + uri.Port);
		}

		// ---- UI thread ----------------------------------------------------------------------

		/// <summary>Runs <paramref name="func"/> on dnSpy's UI thread and returns its result. Exceptions propagate to the caller.</summary>
		public T UI<T>(Func<T> func) {
			if (Dispatcher.CheckAccess())
				return func();
			return Dispatcher.Invoke(func, DispatcherPriority.Normal);
		}

		public void UI(Action action) {
			if (Dispatcher.CheckAccess())
				action();
			else
				Dispatcher.Invoke(action, DispatcherPriority.Normal);
		}

		/// <summary>Resolves an optional dnSpy service (e.g. a debugger service). Returns null when it is not available.</summary>
		public T TryGetService<T>() where T : class {
			lock (resolved) {
				if (resolved.TryGetValue(typeof(T), out var cached))
					return (T)cached;
			}
			T service;
			try {
				service = locator.TryResolve<T>();
			}
			catch (Exception ex) {
				Log("Service " + typeof(T).Name + " is not available: " + ex.Message);
				service = null;
			}
			lock (resolved)
				resolved[typeof(T)] = service;
			return service;
		}

		public T GetService<T>() where T : class =>
			TryGetService<T>() ?? throw new ToolException("This dnSpy does not provide " + typeof(T).Name + " (is the corresponding dnSpy extension installed?).");

		/// <summary>The stdio bridge executable that ships next to this extension, the one MCP clients launch; null if it is not there.</summary>
		public string BridgeExePath {
			get {
				try {
					var dir = System.IO.Path.GetDirectoryName(typeof(Services).Assembly.Location);
					var exe = System.IO.Path.Combine(dir ?? string.Empty, ProductInfo.ServerName + ".exe");
					return System.IO.File.Exists(exe) ? exe : null;
				}
				catch (Exception) {
					return null;
				}
			}
		}

		Core.DebugSession debugSession;
		readonly object debugLock = new object();

		/// <summary>The debugger bridge, created the first time the debugger extension is reachable; null if there is no debugger.</summary>
		public Core.DebugSession Debug {
			get {
				lock (debugLock) {
					if (debugSession == null) {
						var manager = TryGetService<dnSpy.Contracts.Debugger.DbgManager>();
						if (manager != null)
							debugSession = new Core.DebugSession(manager);
					}
					return debugSession;
				}
			}
		}

		// ---- logging ------------------------------------------------------------------------

		public void Log(string message) {
			LogToFile(message);
			var pane = outputPane;
			var dispatcher = Dispatcher;
			if (pane == null || dispatcher == null || dispatcher.HasShutdownStarted)
				return;
			var line = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + message;
			try {
				dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => {
					try {
						pane.WriteLine(BoxedTextColor.Text, line);
					}
					catch (Exception) {
					}
				}));
			}
			catch (Exception) {
			}
		}

		void LogToFile(string message) {
			try {
				lock (logLock) {
					var file = McpPaths.LogFile;
					Directory.CreateDirectory(Path.GetDirectoryName(file));
					var info = new FileInfo(file);
					if (info.Exists && info.Length > 2 * 1024 * 1024) {
						var old = file + ".old";
						File.Delete(old);
						File.Move(file, old);
					}
					File.AppendAllText(file, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " [" + Process.GetCurrentProcess().Id + "] " + message + Environment.NewLine, new UTF8Encoding(false));
				}
			}
			catch (Exception) {
			}
		}

		public void ShowLog() {
			try {
				outputService.Select(OutputPaneGuid);
			}
			catch (Exception) {
			}
		}
	}
}
