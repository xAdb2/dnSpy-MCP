// Per-user configuration and running-instance discovery, shared by the extension and the stdio bridge.
//
//   %LOCALAPPDATA%\dnSpy.MCP\            (override with the DNSPY_MCP_HOME environment variable)
//     config.json                        settings + the stable access token
//     instances\<pid>.json               one file per running dnSpy that hosts the MCP server
//     dnSpy.MCP.log                      extension log
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DnSpyMcp {
	static class McpPaths {
		public static string HomeDir {
			get {
				var env = Environment.GetEnvironmentVariable("DNSPY_MCP_HOME");
				if (!string.IsNullOrWhiteSpace(env))
					return Path.GetFullPath(env.Trim().Trim('"'));
				return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dnSpy.MCP");
			}
		}

		public static string ConfigFile => Path.Combine(HomeDir, "config.json");
		public static string InstancesDir => Path.Combine(HomeDir, "instances");
		public static string LogFile => Path.Combine(HomeDir, "dnSpy.MCP.log");

		public static void WriteAllTextAtomic(string path, string text) {
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			var tmp = path + "." + Process.GetCurrentProcess().Id + ".tmp";
			File.WriteAllText(tmp, text, new UTF8Encoding(false));
			try {
				if (File.Exists(path))
					File.Replace(tmp, path, null);
				else
					File.Move(tmp, path);
			}
			catch (IOException) {
				// Another process won the race or the target is briefly locked: fall back to a plain overwrite.
				File.Copy(tmp, path, true);
				try { File.Delete(tmp); } catch (IOException) { }
			}
		}
	}

	sealed class McpConfig {
		/// <summary>Preferred TCP port. If it is busy a free one is picked; the bridge discovers it through the instance file.</summary>
		public int Port = ProductInfo.DefaultPort;
		/// <summary>Listen address. Anything other than loopback exposes the server to the network: keep the token secret.</summary>
		public string Bind = "127.0.0.1";
		/// <summary>Bearer token required from HTTP clients (the stdio bridge reads it automatically).</summary>
		public string Token;
		public bool RequireAuth = true;
		/// <summary>Start the server together with dnSpy.</summary>
		public bool Enabled = true;
		/// <summary>Allow tools that modify loaded modules or write files.</summary>
		public bool AllowEdit = true;
		/// <summary>Allow tools that start/attach/control the debugger (this executes the target program).</summary>
		public bool AllowDebug = true;
		/// <summary>Last dnSpy.exe that hosted the server. Used by the bridge to auto-start dnSpy.</summary>
		public string DnSpyPath;

		public static string NewToken() {
			var bytes = new byte[24];
			using (var rng = RandomNumberGenerator.Create())
				rng.GetBytes(bytes);
			var sb = new StringBuilder(bytes.Length * 2);
			foreach (var b in bytes)
				sb.Append(b.ToString("x2"));
			return sb.ToString();
		}

		/// <summary>Loads the configuration. Never throws: a missing/corrupt file yields defaults.</summary>
		public static McpConfig Load(bool createIfMissing) {
			var cfg = new McpConfig();
			bool needsSave = false;
			try {
				var file = McpPaths.ConfigFile;
				if (File.Exists(file)) {
					var obj = MiniJson.ParseObject(File.ReadAllText(file, Encoding.UTF8));
					if (obj != null) {
						cfg.Port = MiniJson.GetInt(obj, "port", cfg.Port);
						cfg.Bind = MiniJson.GetString(obj, "bind", cfg.Bind);
						cfg.Token = MiniJson.GetString(obj, "token", null);
						cfg.RequireAuth = MiniJson.GetBool(obj, "requireAuth", cfg.RequireAuth);
						cfg.Enabled = MiniJson.GetBool(obj, "enabled", cfg.Enabled);
						cfg.AllowEdit = MiniJson.GetBool(obj, "allowEdit", cfg.AllowEdit);
						cfg.AllowDebug = MiniJson.GetBool(obj, "allowDebug", cfg.AllowDebug);
						cfg.DnSpyPath = MiniJson.GetString(obj, "dnSpyPath", null);
					}
				}
				else
					needsSave = true;
			}
			catch (Exception) {
				needsSave = true;
			}
			if (cfg.Port <= 0 || cfg.Port > 65535)
				cfg.Port = ProductInfo.DefaultPort;
			if (string.IsNullOrWhiteSpace(cfg.Bind))
				cfg.Bind = "127.0.0.1";
			if (string.IsNullOrWhiteSpace(cfg.Token)) {
				cfg.Token = NewToken();
				needsSave = true;
			}
			if (needsSave && createIfMissing) {
				try { cfg.Save(); } catch (Exception) { }
			}
			return cfg;
		}

		public void Save() {
			var obj = new Dictionary<string, object> {
				["port"] = (long)Port,
				["bind"] = Bind,
				["token"] = Token,
				["requireAuth"] = RequireAuth,
				["enabled"] = Enabled,
				["allowEdit"] = AllowEdit,
				["allowDebug"] = AllowDebug,
				["dnSpyPath"] = DnSpyPath,
			};
			McpPaths.WriteAllTextAtomic(McpPaths.ConfigFile, MiniJson.Serialize(obj, true) + "\n");
		}
	}

	sealed class InstanceInfo {
		public int Pid;
		public int Port;
		public string Host = "127.0.0.1";
		public string Token;
		public bool RequireAuth;
		public string Started;
		public string DnSpyPath;
		public string Version;

		public string BaseUrl => "http://" + (Host.IndexOf(':') >= 0 ? "[" + Host + "]" : Host) + ":" + Port;
		public string McpUrl => BaseUrl + "/mcp";

		static string FileFor(int pid) => Path.Combine(McpPaths.InstancesDir, pid + ".json");

		public void Write() {
			var obj = new Dictionary<string, object> {
				["pid"] = (long)Pid,
				["port"] = (long)Port,
				["host"] = Host,
				["url"] = McpUrl,
				["token"] = Token,
				["requireAuth"] = RequireAuth,
				["started"] = Started,
				["dnSpyPath"] = DnSpyPath,
				["version"] = Version,
			};
			McpPaths.WriteAllTextAtomic(FileFor(Pid), MiniJson.Serialize(obj, true) + "\n");
		}

		public static void Delete(int pid) {
			try { File.Delete(FileFor(pid)); } catch (Exception) { }
		}

		static InstanceInfo TryRead(string file) {
			try {
				var obj = MiniJson.ParseObject(File.ReadAllText(file, Encoding.UTF8));
				if (obj == null)
					return null;
				var info = new InstanceInfo {
					Pid = MiniJson.GetInt(obj, "pid"),
					Port = MiniJson.GetInt(obj, "port"),
					Host = MiniJson.GetString(obj, "host", "127.0.0.1"),
					Token = MiniJson.GetString(obj, "token"),
					RequireAuth = MiniJson.GetBool(obj, "requireAuth", true),
					Started = MiniJson.GetString(obj, "started"),
					DnSpyPath = MiniJson.GetString(obj, "dnSpyPath"),
					Version = MiniJson.GetString(obj, "version"),
				};
				return info.Pid > 0 && info.Port > 0 ? info : null;
			}
			catch (Exception) {
				return null;
			}
		}

		static bool IsDnSpyProcess(int pid) {
			try {
				// GetProcessById only finds running processes. HasExited is not asked: it is refused for a dnSpy that runs as administrator.
				using (var p = Process.GetProcessById(pid))
					return p.ProcessName.StartsWith("dnSpy", StringComparison.OrdinalIgnoreCase);
			}
			catch (Exception) {
				return false;
			}
		}

		/// <summary>Instances whose process is still alive, most recently started first. Stale files are removed.</summary>
		public static List<InstanceInfo> ListAlive() {
			var result = new List<InstanceInfo>();
			string[] files;
			try {
				if (!Directory.Exists(McpPaths.InstancesDir))
					return result;
				files = Directory.GetFiles(McpPaths.InstancesDir, "*.json");
			}
			catch (Exception) {
				return result;
			}
			foreach (var file in files) {
				var info = TryRead(file);
				if (info != null && IsDnSpyProcess(info.Pid))
					result.Add(info);
				else {
					try {
						// Only prune files that are clearly stale (not one that is being written right now).
						if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromSeconds(5))
							File.Delete(file);
					}
					catch (Exception) { }
				}
			}
			result.Sort((a, b) => string.CompareOrdinal(b.Started ?? "", a.Started ?? ""));
			return result;
		}
	}
}
