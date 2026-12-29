using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DnSpyMcp.Mcp {
	sealed class HttpRequest {
		public string Method;
		public string Path;
		public string Query;
		public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		public byte[] Body = Array.Empty<byte>();
		public IPEndPoint RemoteEndPoint;

		public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
	}

	sealed class HttpResponse {
		public int Status = 200;
		public string ContentType;
		public byte[] Body = Array.Empty<byte>();
		public List<KeyValuePair<string, string>> Headers = new List<KeyValuePair<string, string>>();

		public static HttpResponse Json(int status, string json) =>
			new HttpResponse { Status = status, ContentType = "application/json", Body = Encoding.UTF8.GetBytes(json) };

		public static HttpResponse Text(int status, string text) =>
			new HttpResponse { Status = status, ContentType = "text/plain; charset=utf-8", Body = Encoding.UTF8.GetBytes(text) };

		public static HttpResponse Empty(int status) => new HttpResponse { Status = status };

		public HttpResponse With(string name, string value) {
			Headers.Add(new KeyValuePair<string, string>(name, value));
			return this;
		}
	}

	/// <summary>
	/// A deliberately small HTTP/1.1 server (keep-alive, Content-Length and chunked request bodies).
	/// HttpListener is avoided on purpose: it needs http.sys URL ACLs for anything but localhost and is
	/// not something a decompiler should register on a machine. A plain loopback socket has no such footprint.
	/// </summary>
	sealed class HttpServer : IDisposable {
		const int MaxHeaderBytes = 64 * 1024;
		const int MaxBodyBytes = 64 * 1024 * 1024;
		const int MaxConnections = 64;
		const int IdleTimeoutMs = 120 * 1000;

		readonly TcpListener listener;
		readonly Func<HttpRequest, HttpResponse> handler;
		readonly Action<string> log;
		readonly object lockObj = new object();
		readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
		volatile bool stopped;

		public HttpServer(IPAddress address, int port, Func<HttpRequest, HttpResponse> handler, Action<string> log) {
			this.handler = handler;
			this.log = log;
			listener = new TcpListener(address, port);
			// Never share the port: a second listener on it would be able to steal requests.
			listener.ExclusiveAddressUse = true;
		}

		public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

		public void Start() {
			listener.Start(16);
			var thread = new Thread(AcceptLoop) { IsBackground = true, Name = "dnSpy.MCP accept" };
			thread.Start();
		}

		void AcceptLoop() {
			while (!stopped) {
				TcpClient client;
				try {
					client = listener.AcceptTcpClient();
				}
				catch (Exception) {
					if (stopped)
						return;
					Thread.Sleep(50);
					continue;
				}
				bool accepted;
				lock (lockObj) {
					accepted = clients.Count < MaxConnections;
					if (accepted)
						clients.Add(client);
				}
				if (!accepted) {
					try { client.Close(); } catch (Exception) { }
					continue;
				}
				Task.Factory.StartNew(() => HandleClient(client), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
			}
		}

		void HandleClient(TcpClient client) {
			try {
				client.NoDelay = true;
				var stream = client.GetStream();
				stream.ReadTimeout = IdleTimeoutMs;
				stream.WriteTimeout = 60 * 1000;
				var reader = new BufferedReader(stream);
				var remote = client.Client.RemoteEndPoint as IPEndPoint;
				while (!stopped) {
					if (!TryReadRequest(reader, stream, out var request, out var error, out bool keepAlive)) {
						if (error != null)
							WriteResponse(stream, error, false);
						return;
					}
					request.RemoteEndPoint = remote;
					HttpResponse response;
					try {
						response = handler(request);
					}
					catch (Exception ex) {
						log("HTTP handler failed: " + ex);
						response = HttpResponse.Text(500, "Internal server error");
					}
					WriteResponse(stream, response, keepAlive);
					if (!keepAlive)
						return;
				}
			}
			catch (IOException) {
				// client went away or idle timeout
			}
			catch (SocketException) {
			}
			catch (ObjectDisposedException) {
			}
			catch (Exception ex) {
				log("HTTP connection failed: " + ex);
			}
			finally {
				lock (lockObj)
					clients.Remove(client);
				try { client.Close(); } catch (Exception) { }
			}
		}

		static bool TryReadRequest(BufferedReader reader, Stream stream, out HttpRequest request, out HttpResponse error, out bool keepAlive) {
			request = null;
			error = null;
			keepAlive = false;

			string requestLine;
			do {
				requestLine = reader.ReadLine(MaxHeaderBytes);
				if (requestLine == null)
					return false;
			} while (requestLine.Length == 0); // tolerate stray CRLF between requests

			var parts = requestLine.Split(' ');
			if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) {
				error = HttpResponse.Text(400, "Bad request line");
				return false;
			}
			request = new HttpRequest { Method = parts[0].ToUpperInvariant() };
			var target = parts[1];
			int q = target.IndexOf('?');
			request.Path = q < 0 ? target : target.Substring(0, q);
			request.Query = q < 0 ? string.Empty : target.Substring(q + 1);

			int headerBytes = requestLine.Length;
			for (;;) {
				var line = reader.ReadLine(MaxHeaderBytes);
				if (line == null)
					return false;
				if (line.Length == 0)
					break;
				headerBytes += line.Length + 2;
				if (headerBytes > MaxHeaderBytes) {
					error = HttpResponse.Text(431, "Request header fields too large");
					return false;
				}
				int colon = line.IndexOf(':');
				if (colon <= 0) {
					error = HttpResponse.Text(400, "Bad header");
					return false;
				}
				var name = line.Substring(0, colon).Trim();
				var value = line.Substring(colon + 1).Trim();
				if (request.Headers.TryGetValue(name, out var existing))
					request.Headers[name] = existing + ", " + value;
				else
					request.Headers[name] = value;
			}

			bool http10 = parts[2] == "HTTP/1.0";
			var connection = request.Header("Connection") ?? string.Empty;
			keepAlive = http10
				? connection.IndexOf("keep-alive", StringComparison.OrdinalIgnoreCase) >= 0
				: connection.IndexOf("close", StringComparison.OrdinalIgnoreCase) < 0;

			var expect = request.Header("Expect");
			if (expect != null && expect.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0) {
				var cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
				stream.Write(cont, 0, cont.Length);
				stream.Flush();
			}

			var transferEncoding = request.Header("Transfer-Encoding");
			if (transferEncoding != null && transferEncoding.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0) {
				if (request.Headers.ContainsKey("Content-Length")) {
					// Ambiguous framing (request smuggling vector): refuse.
					error = HttpResponse.Text(400, "Both Transfer-Encoding and Content-Length present");
					return false;
				}
				var body = new MemoryStream();
				for (;;) {
					var sizeLine = reader.ReadLine(1024);
					if (sizeLine == null)
						return false;
					int semi = sizeLine.IndexOf(';');
					if (semi >= 0)
						sizeLine = sizeLine.Substring(0, semi);
					if (!int.TryParse(sizeLine.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int size) || size < 0) {
						error = HttpResponse.Text(400, "Bad chunk size");
						return false;
					}
					if (size == 0) {
						// trailers
						for (;;) {
							var trailer = reader.ReadLine(MaxHeaderBytes);
							if (trailer == null)
								return false;
							if (trailer.Length == 0)
								break;
						}
						break;
					}
					if (body.Length + size > MaxBodyBytes) {
						error = HttpResponse.Text(413, "Request body too large");
						return false;
					}
					var chunk = reader.ReadBytes(size);
					if (chunk == null)
						return false;
					body.Write(chunk, 0, chunk.Length);
					if (reader.ReadLine(16) == null)
						return false;
				}
				request.Body = body.ToArray();
			}
			else if (transferEncoding != null) {
				error = HttpResponse.Text(501, "Unsupported Transfer-Encoding");
				return false;
			}
			else {
				var lengthText = request.Header("Content-Length");
				if (lengthText != null) {
					if (!long.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out long length)) {
						error = HttpResponse.Text(400, "Bad Content-Length");
						return false;
					}
					if (length > MaxBodyBytes) {
						error = HttpResponse.Text(413, "Request body too large");
						return false;
					}
					var body = reader.ReadBytes((int)length);
					if (body == null)
						return false;
					request.Body = body;
				}
			}
			return true;
		}

		static void WriteResponse(Stream stream, HttpResponse response, bool keepAlive) {
			var sb = new StringBuilder(256);
			sb.Append("HTTP/1.1 ").Append(response.Status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(ReasonPhrase(response.Status)).Append("\r\n");
			if (response.ContentType != null && response.Body.Length > 0)
				sb.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
			sb.Append("Content-Length: ").Append(response.Body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
			sb.Append("Connection: ").Append(keepAlive ? "keep-alive" : "close").Append("\r\n");
			sb.Append("Cache-Control: no-store\r\n");
			sb.Append("X-Content-Type-Options: nosniff\r\n");
			foreach (var h in response.Headers)
				sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
			sb.Append("\r\n");
			var head = Encoding.ASCII.GetBytes(sb.ToString());
			var all = new byte[head.Length + response.Body.Length];
			Buffer.BlockCopy(head, 0, all, 0, head.Length);
			Buffer.BlockCopy(response.Body, 0, all, head.Length, response.Body.Length);
			stream.Write(all, 0, all.Length);
			stream.Flush();
		}

		static string ReasonPhrase(int status) {
			switch (status) {
			case 200: return "OK";
			case 202: return "Accepted";
			case 204: return "No Content";
			case 400: return "Bad Request";
			case 401: return "Unauthorized";
			case 403: return "Forbidden";
			case 404: return "Not Found";
			case 405: return "Method Not Allowed";
			case 406: return "Not Acceptable";
			case 413: return "Payload Too Large";
			case 415: return "Unsupported Media Type";
			case 431: return "Request Header Fields Too Large";
			case 500: return "Internal Server Error";
			case 501: return "Not Implemented";
			case 503: return "Service Unavailable";
			default: return "Status";
			}
		}

		public void Dispose() {
			stopped = true;
			try { listener.Stop(); } catch (Exception) { }
			TcpClient[] open;
			lock (lockObj) {
				open = new TcpClient[clients.Count];
				clients.CopyTo(open);
				clients.Clear();
			}
			foreach (var c in open) {
				try { c.Close(); } catch (Exception) { }
			}
		}

		/// <summary>Byte-oriented reader so header lines and binary bodies can be read from the same stream.</summary>
		sealed class BufferedReader {
			readonly Stream stream;
			readonly byte[] buffer = new byte[16 * 1024];
			int pos, len;

			public BufferedReader(Stream stream) => this.stream = stream;

			bool Fill() {
				pos = 0;
				len = stream.Read(buffer, 0, buffer.Length);
				return len > 0;
			}

			/// <summary>Reads a CRLF (or LF) terminated line. Returns null at end of stream or when the line is too long.</summary>
			public string ReadLine(int maxBytes) {
				var sb = new StringBuilder();
				for (;;) {
					if (pos >= len && !Fill())
						return null;
					while (pos < len) {
						byte b = buffer[pos++];
						if (b == (byte)'\n') {
							if (sb.Length > 0 && sb[sb.Length - 1] == '\r')
								sb.Length--;
							return sb.ToString();
						}
						sb.Append((char)b);
						if (sb.Length > maxBytes)
							return null;
					}
				}
			}

			public byte[] ReadBytes(int count) {
				var result = new byte[count];
				int offset = 0;
				while (offset < count) {
					if (pos >= len && !Fill())
						return null;
					int n = Math.Min(count - offset, len - pos);
					Buffer.BlockCopy(buffer, pos, result, offset, n);
					pos += n;
					offset += n;
				}
				return result;
			}
		}
	}
}
