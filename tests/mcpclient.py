"""Minimal MCP clients (Streamable HTTP and stdio) used by the end-to-end tests. Standard library only."""
import json
import subprocess
import threading
import urllib.error
import urllib.request

PROTOCOL_VERSION = "2025-06-18"


class ToolError(Exception):
    """A tool returned isError=true."""


class McpClient:
    """Shared JSON-RPC plumbing."""

    def __init__(self):
        self._id = 0
        self._lock = threading.Lock()

    def _next_id(self):
        with self._lock:
            self._id += 1
            return self._id

    def send(self, message):
        raise NotImplementedError

    def request(self, method, params=None):
        message = {"jsonrpc": "2.0", "id": self._next_id(), "method": method}
        if params is not None:
            message["params"] = params
        response = self.send(message)
        if response is None:
            raise RuntimeError(f"no response to {method}")
        if "error" in response:
            raise RuntimeError(f"{method} failed: {response['error']}")
        return response["result"]

    def notify(self, method, params=None):
        message = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            message["params"] = params
        self.send(message)

    def initialize(self):
        result = self.request("initialize", {
            "protocolVersion": PROTOCOL_VERSION,
            "capabilities": {},
            "clientInfo": {"name": "dnspy-mcp-tests", "version": "1.0"},
        })
        self.notify("notifications/initialized")
        return result

    def list_tools(self):
        return self.request("tools/list")["tools"]

    def call_raw(self, tool, /, **arguments):
        """Returns (text, is_error)."""
        result = self.request("tools/call", {"name": tool, "arguments": arguments})
        text = "\n".join(c.get("text", "") for c in result.get("content", []) if c.get("type") == "text")
        return text, bool(result.get("isError"))

    def call(self, tool, /, **arguments):
        """Returns the text of a successful call; raises ToolError otherwise."""
        text, is_error = self.call_raw(tool, **arguments)
        if is_error:
            raise ToolError(f"{tool}: {text}")
        return text


class HttpClient(McpClient):
    def __init__(self, url, token=None):
        super().__init__()
        self.url = url
        self.token = token
        # Never route loopback traffic through a system proxy.
        self._opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def post(self, body, headers=None, method="POST"):
        """Low level: returns (status, headers, body_bytes) without raising on HTTP errors."""
        all_headers = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}
        if self.token:
            all_headers["Authorization"] = "Bearer " + self.token
        if headers:
            for key, value in headers.items():
                if value is None:
                    all_headers.pop(key, None)
                else:
                    all_headers[key] = value
        data = body if isinstance(body, (bytes, type(None))) else body.encode("utf-8")
        request = urllib.request.Request(self.url, data=data, headers=all_headers, method=method)
        try:
            with self._opener.open(request, timeout=600) as response:
                return response.status, dict(response.headers), response.read()
        except urllib.error.HTTPError as error:
            return error.code, dict(error.headers), error.read()

    def send(self, message):
        status, _, body = self.post(json.dumps(message))
        if status == 202:
            return None
        if status != 200:
            raise RuntimeError(f"HTTP {status}: {body[:300]!r}")
        return json.loads(body.decode("utf-8"))


class StdioClient(McpClient):
    """Talks to dnspy-mcp.exe over its stdin/stdout, like Claude Code and Codex do."""

    def __init__(self, command, env=None, cwd=None):
        """env: the complete environment of the bridge (default: ours)."""
        super().__init__()
        self.process = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env, cwd=cwd)
        self.stderr_lines = []
        self.unmatched = []
        self._pending = {}
        self._cond = threading.Condition()
        threading.Thread(target=self._read_stdout, daemon=True).start()
        threading.Thread(target=self._read_stderr, daemon=True).start()

    def _read_stdout(self):
        for raw in self.process.stdout:
            line = raw.decode("utf-8").strip()
            if not line:
                continue
            message = json.loads(line)
            with self._cond:
                if message.get("id") is None:
                    self.unmatched.append(message)  # e.g. the answer to a line that is not JSON
                else:
                    self._pending[message["id"]] = message
                self._cond.notify_all()
        with self._cond:
            self._pending[None] = {"closed": True}
            self._cond.notify_all()

    def _read_stderr(self):
        for raw in self.process.stderr:
            self.stderr_lines.append(raw.decode("utf-8", "replace").rstrip())

    def write_line(self, text):
        self.process.stdin.write(text.encode("utf-8") + b"\n")
        self.process.stdin.flush()

    def send(self, message, timeout=600):
        self.write_line(json.dumps(message))
        if "id" not in message:
            return None
        with self._cond:
            ok = self._cond.wait_for(lambda: message["id"] in self._pending or None in self._pending, timeout)
            if not ok:
                raise TimeoutError(f"no response to {message.get('method')} within {timeout}s")
            if message["id"] not in self._pending:
                raise RuntimeError("bridge closed its output; stderr:\n" + "\n".join(self.stderr_lines[-20:]))
            return self._pending.pop(message["id"])

    def close(self):
        """Closes stdin (what a client does on shutdown) and returns the bridge's exit code."""
        try:
            self.process.stdin.close()
        except OSError:
            pass
        try:
            return self.process.wait(timeout=15)
        except subprocess.TimeoutExpired:
            self.process.kill()
            return None
