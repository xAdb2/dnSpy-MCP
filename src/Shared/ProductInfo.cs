// Identity and protocol constants shared by the dnSpy extension and the stdio bridge.
namespace DnSpyMcp {
	static class ProductInfo {
		public const string ServerName = "dnspy-mcp";
		public const string DisplayName = "dnSpy MCP";
		public const string Version = "1.0.0";
		public const int DefaultPort = 13777;
		/// <summary>HTTP header in which the stdio bridge identifies itself, so that equal request ids of two clients are not mixed up.</summary>
		public const string ClientIdHeader = "X-DnSpy-Mcp-Client";

		/// <summary>MCP protocol revisions this server speaks, newest first.</summary>
		public static readonly string[] SupportedProtocolVersions = {
			"2025-11-25",
			"2025-06-18",
			"2025-03-26",
			"2024-11-05",
		};

		public static string NegotiateProtocolVersion(string requested) {
			if (requested != null) {
				foreach (var v in SupportedProtocolVersions) {
					if (v == requested)
						return v;
				}
			}
			return SupportedProtocolVersions[0];
		}

		/// <summary>The command that connects Claude Code.</summary>
		public static string GetClaudeCommand(string bridge) => "claude mcp add --scope user dnspy -- \"" + bridge + "\"";

		/// <summary>The table for Codex's config.toml. install.ps1 writes the same one.</summary>
		public static string GetCodexTable(string bridge) {
			// A TOML literal string needs no escaping, unless the path contains a single quote.
			var command = bridge.IndexOf('\'') >= 0 ? "\"" + bridge.Replace("\\", "\\\\") + "\"" : "'" + bridge + "'";
			return "[mcp_servers.dnspy]\n" +
				"command = " + command + "\n" +
				"# dnSpy has to start first, and a debugged program may take a while until it reaches a breakpoint\n" +
				"startup_timeout_sec = 30\n" +
				"tool_timeout_sec = 180\n";
		}

		/// <summary>
		/// Sent to the model once, in the initialize result. Clients cut long texts (Claude Code after 2 KB), so this has to stay
		/// below that, with the most important things first.
		/// </summary>
		public const string Instructions =
			"Use these tools to read, search, change or debug compiled .NET code (exe, dll). They drive a live dnSpy (decompiler, assembly editor, debugger), and the user sees everything in its window.\n" +
			"\n" +
			"Explore: open_assembly -> get_assembly_info -> list_types, search_names, search_strings, search_code -> get_type (outline) -> decompile_method; get_method_il for exact IL; list_resources, get_resource. For a lot of code: export_project writes all of it as source files.\n" +
			"Relations: find_references (who uses it), get_method_calls (what it uses), get_type_hierarchy, find_implementations.\n" +
			"Edit: edit_method and add_code (C#), patch_il, set_method_return (stub), rename_members change the module in memory only; undo_edit takes it back; save_assembly writes a NEW file.\n" +
			"Debug: breakpoint_set, debug_start (or debug_attach), then debug_continue, debug_step, debug_break, debug_set_next; inspect with debug_locals, debug_evaluate (C#), debug_stack; debug_console answers console input; debug_stop. breakpoint_set with log=\"...\" records every call without stopping. debug_modules and debug_dump_module save code that exists only in memory.\n" +
			"\n" +
			"Naming things:\n" +
			"- assembly: file name, assembly name or full path (a path is opened automatically). Optional while unambiguous. Searches skip framework libraries unless include_references=true.\n" +
			"- type: 'Ns.Outer+Inner', a unique simple name, or a token such as '0x02000005'.\n" +
			"- member: 'Ns.Type::Member' or a token such as '0x06000012'. Every tool prints tokens; they are the most reliable handle. When a name is ambiguous, the error lists the candidates.\n" +
			"\n" +
			"Long results are paged: continue with the offset or start_line that the result names. For large types prefer get_type and decompile_method to decompile_type.\n" +
			"debug_start runs the program on this machine: only do it when the user wants it run, and run untrusted samples only in an isolated VM.";
	}
}
