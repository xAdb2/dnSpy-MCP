using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace DnSpyMcp.Mcp {
	/// <summary>Implements the MCP JSON-RPC methods. Transport independent: one JSON message in, zero or one out.</summary>
	sealed class McpDispatcher {
		const int ParseError = -32700;
		const int InvalidRequest = -32600;
		const int MethodNotFound = -32601;
		const int InvalidParams = -32602;

		/// <summary>Upper bound for one tool call. Scans report partial results when they hit it.</summary>
		public static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(170);

		readonly ToolRegistry registry;
		readonly Func<ToolDescriptor, string> checkAllowed;
		readonly Action<string> log;
		readonly ReaderWriterLockSlim modelLock = new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion);
		readonly ConcurrentDictionary<string, CancellationTokenSource> inFlight = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);

		public long ToolCalls;
		public long ToolErrors;

		public McpDispatcher(ToolRegistry registry, Func<ToolDescriptor, string> checkAllowed, Action<string> log) {
			this.registry = registry;
			this.checkAllowed = checkAllowed;
			this.log = log;
		}

		/// <summary>Handles one HTTP body / stdio line. Returns null when there is nothing to send back (notifications).</summary>
		/// <param name="client">Identifies the caller, if known: request ids are only unique per client.</param>
		public string Handle(byte[] utf8Json, string client = null) {
			JsonDocument doc;
			try {
				doc = JsonDocument.Parse(utf8Json);
			}
			catch (JsonException ex) {
				return ErrorResponse(default, ParseError, "Parse error: " + ex.Message);
			}
			using (doc) {
				var root = doc.RootElement;
				if (root.ValueKind == JsonValueKind.Array) {
					if (root.GetArrayLength() == 0)
						return ErrorResponse(default, InvalidRequest, "Empty batch");
					var responses = new List<string>();
					foreach (var item in root.EnumerateArray()) {
						var r = HandleOne(item, client);
						if (r != null)
							responses.Add(r);
					}
					return responses.Count == 0 ? null : "[" + string.Join(",", responses) + "]";
				}
				return HandleOne(root, client);
			}
		}

		string HandleOne(JsonElement msg, string client) {
			if (msg.ValueKind != JsonValueKind.Object)
				return ErrorResponse(default, InvalidRequest, "Invalid request");
			bool hasId = msg.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null;
			if (!msg.TryGetProperty("method", out var methodEl) || methodEl.ValueKind != JsonValueKind.String) {
				// A response to a server-initiated request (we never send any) or garbage.
				if (msg.TryGetProperty("result", out _) || msg.TryGetProperty("error", out _))
					return null;
				return ErrorResponse(hasId ? id : default, InvalidRequest, "Invalid request: missing method");
			}
			var method = methodEl.GetString();
			msg.TryGetProperty("params", out var prms);

			if (!hasId) {
				HandleNotification(method, prms, client);
				return null;
			}

			try {
				switch (method) {
				case "initialize":
					return Result(id, w => WriteInitializeResult(w, prms));
				case "ping":
					return Result(id, w => { w.WriteStartObject(); w.WriteEndObject(); });
				case "tools/list":
					return Result(id, w => {
						w.WriteStartObject();
						w.WritePropertyName("tools");
						ToolRegistry.WriteToolsArray(w, registry.Tools);
						w.WriteEndObject();
					});
				case "tools/call":
					return HandleToolCall(id, prms, client);
				// Not advertised, but some clients probe them anyway: answer with empty lists instead of an error.
				case "resources/list":
					return Result(id, w => WriteEmptyList(w, "resources"));
				case "resources/templates/list":
					return Result(id, w => WriteEmptyList(w, "resourceTemplates"));
				case "prompts/list":
					return Result(id, w => WriteEmptyList(w, "prompts"));
				default:
					return ErrorResponse(id, MethodNotFound, "Method not found: " + method);
				}
			}
			catch (Exception ex) {
				log("Request '" + method + "' failed: " + ex);
				return ErrorResponse(id, -32603, "Internal error: " + ex.Message);
			}
		}

		static string CallKey(string client, JsonElement requestId) => client + "/" + requestId.GetRawText();

		void HandleNotification(string method, JsonElement prms, string client) {
			if (method == "notifications/cancelled" && prms.ValueKind == JsonValueKind.Object && prms.TryGetProperty("requestId", out var requestId)) {
				if (inFlight.TryGetValue(CallKey(client, requestId), out var cts)) {
					try { cts.Cancel(); } catch (ObjectDisposedException) { }
				}
			}
		}

		static void WriteEmptyList(Utf8JsonWriter w, string name) {
			w.WriteStartObject();
			w.WriteStartArray(name);
			w.WriteEndArray();
			w.WriteEndObject();
		}

		static void WriteInitializeResult(Utf8JsonWriter w, JsonElement prms) {
			string requested = null;
			if (prms.ValueKind == JsonValueKind.Object && prms.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String)
				requested = pv.GetString();
			w.WriteStartObject();
			w.WriteString("protocolVersion", ProductInfo.NegotiateProtocolVersion(requested));
			w.WriteStartObject("capabilities");
			w.WriteStartObject("tools");
			w.WriteBoolean("listChanged", false);
			w.WriteEndObject();
			w.WriteEndObject();
			w.WriteStartObject("serverInfo");
			w.WriteString("name", ProductInfo.ServerName);
			w.WriteString("title", ProductInfo.DisplayName);
			w.WriteString("version", ProductInfo.Version);
			w.WriteEndObject();
			w.WriteString("instructions", ProductInfo.Instructions);
			w.WriteEndObject();
		}

		string HandleToolCall(JsonElement id, JsonElement prms, string client) {
			if (prms.ValueKind != JsonValueKind.Object || !prms.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
				return ErrorResponse(id, InvalidParams, "tools/call requires params.name");
			var name = nameEl.GetString();
			if (!registry.TryGet(name, out var tool))
				return ErrorResponse(id, InvalidParams, "Unknown tool: " + name);
			prms.TryGetProperty("arguments", out var arguments);

			var sw = Stopwatch.StartNew();
			ToolResult result;
			var key = CallKey(client, id);
			using (var cts = new CancellationTokenSource(ToolTimeout)) {
				inFlight[key] = cts;
				try {
					result = Execute(tool, arguments, cts.Token);
				}
				finally {
					inFlight.TryRemove(key, out _);
				}
			}
			sw.Stop();
			// One newline convention keeps results compact and predictable for the model.
			result.Text = (result.Text ?? string.Empty).Replace("\r\n", "\n");

			Interlocked.Increment(ref ToolCalls);
			if (result.IsError)
				Interlocked.Increment(ref ToolErrors);
			log((result.IsError ? "FAIL " : "ok   ") + name + " " + Summarize(arguments) + "  [" + sw.ElapsedMilliseconds + " ms, " + result.Text.Length + " chars]" +
				(result.IsError ? "  " + FirstLine(result.Text) : string.Empty));

			return Result(id, w => {
				w.WriteStartObject();
				w.WriteStartArray("content");
				w.WriteStartObject();
				w.WriteString("type", "text");
				w.WriteString("text", result.Text ?? string.Empty);
				w.WriteEndObject();
				w.WriteEndArray();
				w.WriteBoolean("isError", result.IsError);
				w.WriteEndObject();
			});
		}

		ToolResult Execute(ToolDescriptor tool, JsonElement arguments, CancellationToken token) {
			var denied = checkAllowed(tool);
			if (denied != null)
				return ToolResult.Error(denied);

			// Lock order rule: the lock is only ever taken here, on a worker thread, never on dnSpy's UI thread.
			// Tools marshal to the UI thread while holding it, so taking it there could deadlock.
			bool exclusive = tool.Kind == ToolKind.Edit || tool.Exclusive;
			bool shared = !exclusive && tool.Kind != ToolKind.Debug;
			bool locked = false;
			void Release() {
				if (!locked)
					return;
				locked = false;
				if (exclusive)
					modelLock.ExitWriteLock();
				else
					modelLock.ExitReadLock();
			}
			try {
				if (exclusive)
					locked = modelLock.TryEnterWriteLock(TimeSpan.FromSeconds(60));
				else if (shared)
					locked = modelLock.TryEnterReadLock(TimeSpan.FromSeconds(60));
				if ((exclusive || shared) && !locked)
					return ToolResult.Error("dnSpy is busy with another MCP request that " + (exclusive ? "is still running" : "modifies the session") + ". Try again in a moment.");

				var context = new ToolContext { Cancellation = token, ToolName = tool.Name, ReleaseModel = Release };
				return registry.Invoke(tool, arguments, context);
			}
			catch (ToolException ex) {
				return ToolResult.Error(ex.Message);
			}
			catch (OperationCanceledException) {
				return ToolResult.Error("The operation was cancelled or exceeded the " + (int)ToolTimeout.TotalSeconds + " s limit. Narrow the request (smaller scope, a specific assembly or member, fewer results).");
			}
			catch (Exception ex) {
				log("Tool '" + tool.Name + "' crashed: " + ex);
				return ToolResult.Error("Internal error in " + tool.Name + ": " + ex.GetType().Name + ": " + ex.Message);
			}
			finally {
				Release();
			}
		}

		static string FirstLine(string text) {
			if (string.IsNullOrEmpty(text))
				return string.Empty;
			int i = text.IndexOf('\n');
			var line = i < 0 ? text : text.Substring(0, i);
			return line.Length > 200 ? line.Substring(0, 200) + "…" : line;
		}

		static string Summarize(JsonElement arguments) {
			if (arguments.ValueKind != JsonValueKind.Object)
				return "{}";
			var raw = arguments.GetRawText();
			raw = raw.Replace("\r", " ").Replace("\n", " ");
			return raw.Length > 240 ? raw.Substring(0, 240) + "…" : raw;
		}

		// ---- JSON-RPC envelopes --------------------------------------------------------------

		static string Result(JsonElement id, Action<Utf8JsonWriter> writeResult) {
			using (var ms = new MemoryStream()) {
				using (var w = new Utf8JsonWriter(ms, ToolRegistry.WriterOptions)) {
					w.WriteStartObject();
					w.WriteString("jsonrpc", "2.0");
					w.WritePropertyName("id");
					id.WriteTo(w);
					w.WritePropertyName("result");
					writeResult(w);
					w.WriteEndObject();
				}
				return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
			}
		}

		static string ErrorResponse(JsonElement id, int code, string message) {
			using (var ms = new MemoryStream()) {
				using (var w = new Utf8JsonWriter(ms, ToolRegistry.WriterOptions)) {
					w.WriteStartObject();
					w.WriteString("jsonrpc", "2.0");
					w.WritePropertyName("id");
					if (id.ValueKind == JsonValueKind.Undefined)
						w.WriteNullValue();
					else
						id.WriteTo(w);
					w.WriteStartObject("error");
					w.WriteNumber("code", code);
					w.WriteString("message", message);
					w.WriteEndObject();
					w.WriteEndObject();
				}
				return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
			}
		}
	}
}
