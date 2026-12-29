using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using DnSpyMcp.Core;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Tools {
	/// <summary>Finding things by name, by string literal or by decompiled text.</summary>
	[ToolOrder(40)]
	sealed class SearchTools : ToolSet {
		/// <summary>A user supplied pattern: plain text (substring), wildcard (* ?) or regular expression.</summary>
		sealed class Matcher {
			readonly Regex regex;
			readonly string text;
			readonly StringComparison comparison;
			public readonly bool MatchesEverything;

			/// <param name="fullName">The values are 'Ns.Type::Member' names: a wildcard may then start at any name boundary.</param>
			public Matcher(string query, bool isRegex, bool caseSensitive, bool fullName = false) {
				query = query ?? string.Empty;
				comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
				var options = RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
				if (isRegex) {
					try {
						regex = new Regex(query, options, TimeSpan.FromSeconds(2));
					}
					catch (ArgumentException ex) {
						throw new ToolException("Invalid regular expression: " + ex.Message);
					}
				}
				else if (query.Length == 0 || query == "*")
					MatchesEverything = true;
				else if (query.IndexOfAny(new[] { '*', '?' }) >= 0) {
					var pattern = Regex.Escape(query).Replace("\\*", ".*").Replace("\\?", ".");
					regex = new Regex((fullName ? "(?:^|[.+:])" : "^") + pattern + "$", options | RegexOptions.Singleline, TimeSpan.FromSeconds(2));
				}
				else
					text = query;
			}

			public bool IsMatch(string value) {
				if (MatchesEverything)
					return true;
				if (value == null)
					return false;
				if (text != null)
					return value.IndexOf(text, comparison) >= 0;
				try {
					return regex.IsMatch(value);
				}
				catch (RegexMatchTimeoutException) {
					return false;
				}
			}
		}

		[McpTool("search_names", "Finds types, methods, fields, properties and events by name across the loaded assemblies. The query is a case-insensitive substring by default; '*' and '?' make it a wildcard over the whole name; regex=true makes it a regular expression. A query containing '.' or '::' is matched against the full name ('Ns.Type::Member').",
			Title = "Search names", Kind = ToolKind.Read)]
		string SearchNames(
			[Desc("Text to look for, e.g. 'license', 'Decrypt*', 'Crypto::'.")] string query,
			[Desc("Restrict to one kind of symbol.", OneOf = new[] { "any", "type", "method", "field", "property", "event" })] string kind = "any",
			[Desc("Only this assembly. Default: the opened assemblies and the application's own dependencies.")] string assembly = null,
			[Desc("Treat the query as a .NET regular expression.")] bool regex = false,
			[Desc("Case-sensitive matching. Default false.")] bool caseSensitive = false,
			[Desc("Also search framework libraries (mscorlib, System.*, …). Default false.")] bool includeReferences = false,
			[Desc("0-based index of the first result.")] int offset = 0,
			[Desc("Maximum number of results.")] int limit = 100,
			ToolContext context = null) {
			if (string.IsNullOrEmpty(query))
				throw new ToolException("'query' is required.");
			// 'Crypto::Decrypt', 'My.Namespace.' and 'Outer+Inner' are about full names; a regex decides for itself with '::'.
			bool fullName = query.IndexOf("::", StringComparison.Ordinal) >= 0 || (!regex && (query.IndexOf('.') >= 0 || query.IndexOf('+') >= 0 || query.IndexOf('/') >= 0));
			if (fullName && !regex)
				query = query.Replace('/', '+');
			var matcher = new Matcher(query, regex, caseSensitive, fullName);
			var scope = S.Workspace.Scope(assembly, includeReferences);
			bool multi = scope.Count > 1;
			const int cap = 5000;

			var exact = new List<string>();
			var others = new List<string>();
			bool truncated = false;
			void Consider(IMemberDef member, LoadedModule lm) {
				string name = member.Name;
				string target = name;
				if (fullName)
					target = member is TypeDef td ? Workspace.TypeName(td) : Workspace.TypeName(member.DeclaringType) + "::" + name;
				if (!matcher.IsMatch(target))
					return;
				var row = Fmt.Describe(S, member) + (multi ? "  [" + lm.FileName + "]" : string.Empty);
				if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase))
					exact.Add(row);
				else
					others.Add(row);
			}

			foreach (var lm in scope) {
				foreach (var type in lm.Module.GetTypes()) {
					context.Cancellation.ThrowIfCancellationRequested();
					if (kind == "any" || kind == "type")
						Consider(type, lm);
					if (kind == "any" || kind == "method") {
						foreach (var m in type.Methods)
							Consider(m, lm);
					}
					if (kind == "any" || kind == "field") {
						foreach (var f in type.Fields)
							Consider(f, lm);
					}
					if (kind == "any" || kind == "property") {
						foreach (var p in type.Properties)
							Consider(p, lm);
					}
					if (kind == "any" || kind == "event") {
						foreach (var e in type.Events)
							Consider(e, lm);
					}
					if (exact.Count + others.Count >= cap) {
						truncated = true;
						break;
					}
				}
				if (truncated)
					break;
			}
			exact.AddRange(others);
			var header = "'" + query + "' in " + (scope.Count == 1 ? scope[0].FileName : scope.Count + " modules") + ":";
			return Pager.Items(exact, offset, limit, "matches", header, complete: !truncated);
		}

		[McpTool("search_strings", "Finds string literals (ldstr operands and string constants) and shows which methods use them. Strings are how you find the interesting code: error messages, URLs, registry keys, format strings. With no query it lists every string. Same matching rules as search_names.",
			Title = "Search string literals", Kind = ToolKind.Read)]
		string SearchStrings(
			[Desc("Text to look for inside string literals. Empty or '*' lists all strings.")] string query = null,
			[Desc("Only this assembly. Default: the opened assemblies and the application's own dependencies.")] string assembly = null,
			[Desc("Treat the query as a .NET regular expression.")] bool regex = false,
			[Desc("Case-sensitive matching. Default false.")] bool caseSensitive = false,
			[Desc("Ignore strings shorter than this many characters.")] int minLength = 0,
			[Desc("Also search framework libraries (mscorlib, System.*, …). Default false.")] bool includeReferences = false,
			[Desc("0-based index of the first result.")] int offset = 0,
			[Desc("Maximum number of distinct strings.")] int limit = 100,
			ToolContext context = null) {
			var matcher = new Matcher(query, regex, caseSensitive);
			var scope = S.Workspace.Scope(assembly, includeReferences);
			bool multi = scope.Count > 1;

			// literal -> where it is used; insertion order = metadata order, which keeps related strings together
			var uses = new Dictionary<string, List<string>>(StringComparer.Ordinal);
			var order = new List<string>();
			int occurrences = 0;
			void Add(string value, string where) {
				if (value == null || value.Length < minLength || !matcher.IsMatch(value))
					return;
				occurrences++;
				if (!uses.TryGetValue(value, out var list)) {
					uses[value] = list = new List<string>();
					order.Add(value);
				}
				if (list.Count < 4)
					list.Add(where);
				else if (list.Count == 4)
					list.Add(null);
			}

			foreach (var lm in scope) {
				var suffix = multi ? "  [" + lm.FileName + "]" : string.Empty;
				foreach (var type in lm.Module.GetTypes()) {
					context.Cancellation.ThrowIfCancellationRequested();
					foreach (var field in type.Fields) {
						if (field.HasConstant && field.Constant.Value is string constant)
							Add(constant, Fmt.Token(field) + " const " + Fmt.FullSignature(S, field) + suffix);
					}
					foreach (var method in type.Methods) {
						string who = null;
						foreach (var instr in Analysis.Instructions(method)) {
							if (instr.OpCode.Code != Code.Ldstr || !(instr.Operand is string str))
								continue;
							if (who == null)
								who = Fmt.Token(method) + " " + Workspace.TypeName(type) + "::" + method.Name;
							Add(str, who + " " + Fmt.IL(instr.Offset) + suffix);
						}
					}
				}
			}

			var rows = new List<string>(order.Count);
			foreach (var value in order) {
				var list = uses[value];
				var sb = new StringBuilder();
				sb.Append(Fmt.Literal(value, 300));
				bool more = list.Count > 0 && list[list.Count - 1] == null;
				var shown = list.Where(a => a != null).ToList();
				if (shown.Count == 1 && !more)
					sb.Append("   ← ").Append(shown[0]);
				else {
					foreach (var where in shown)
						sb.Append("\n     ← ").Append(where);
					if (more)
						sb.Append("\n     ← … more uses (find them with a narrower query)");
				}
				rows.Add(sb.ToString());
			}
			var header = (matcher.MatchesEverything ? "All string literals" : "String literals matching '" + query + "'") + " in " +
				(scope.Count == 1 ? scope[0].FileName : scope.Count + " modules") + ": " + rows.Count + " distinct, " + occurrences + " uses";
			return Pager.Items(rows, offset, limit, "strings", header);
		}

		[McpTool("search_code", "Greps the decompiled C#: decompiles each type in scope and returns the matching lines. Slow on big assemblies, so narrow it with 'namespace' or 'type' whenever you can; when the time is up it returns what it has and says how to continue. Prefer search_strings, search_names and find_references when they can answer the question.",
			Title = "Search decompiled code", Kind = ToolKind.Read)]
		string SearchCode(
			[Desc("Text to look for in the decompiled source (substring, or regex with regex=true).")] string query,
			[Desc("Assembly to search. Default: the opened files and their own dependencies.")] string assembly = null,
			[Desc("Only types in this namespace (and its sub-namespaces).")] string @namespace = null,
			[Desc("Only this type (full name or token).")] string type = null,
			[Desc("Treat the query as a .NET regular expression.")] bool regex = false,
			[Desc("Case-sensitive matching. Default false.")] bool caseSensitive = false,
			[Desc("Lines of context to show around each match (0-3).")] int contextLines = 0,
			[Desc("Stop after this many matching lines.")] int maxResults = 60,
			[Desc("Number of types to skip: continues a search that ran out of time or results.")] int skipTypes = 0,
			[Desc("Seconds to search before returning partial results (max 140). Default 45.")] double timeoutSeconds = 0,
			ToolContext context = null) {
			if (string.IsNullOrEmpty(query))
				throw new ToolException("'query' is required.");
			var matcher = new Matcher(query, regex, caseSensitive);
			contextLines = Math.Max(0, Math.Min(3, contextLines));
			if (maxResults < 1)
				maxResults = 60;

			List<TypeDef> types;
			string scopeName;
			bool severalModules = false;
			if (!string.IsNullOrWhiteSpace(type)) {
				var t = S.Workspace.GetType(assembly, type);
				while (t.DeclaringType != null)
					t = t.DeclaringType;
				types = new List<TypeDef> { t };
				scopeName = Workspace.TypeName(t);
			}
			else {
				var modules = S.Workspace.Scope(assembly, includeFramework: false);
				severalModules = modules.Count > 1;
				types = modules.SelectMany(m => m.Module.Types).Where(t => !t.IsGlobalModuleType || t.Methods.Count > 0).ToList();
				scopeName = modules.Count <= 6 ? string.Join(", ", modules.Select(m => m.FileName)) : modules.Count + " modules";
				if (!string.IsNullOrWhiteSpace(@namespace)) {
					var ns = @namespace.Trim().TrimEnd('*').TrimEnd('.');
					types = types.Where(t => t.Namespace == ns || t.Namespace.String.StartsWith(ns + ".", StringComparison.Ordinal)).ToList();
					scopeName += ", namespace " + ns;
					if (types.Count == 0)
						throw new ToolException("No types in namespace '" + ns + "'. See list_namespaces.");
				}
			}
			skipTypes = Math.Max(0, Math.Min(types.Count, skipTypes));

			var decompiler = S.Workspace.CSharp;
			var sb = new StringBuilder();
			int matches = 0, done = 0, failed = 0;
			bool timedOut = false;
			var seconds = timeoutSeconds <= 0 || double.IsNaN(timeoutSeconds) ? 45 : Math.Min(timeoutSeconds, 140);
			using (var limit = CancellationTokenSource.CreateLinkedTokenSource(context.Cancellation)) {
				limit.CancelAfter(TimeSpan.FromSeconds(seconds));
				// Several types at a time, but the results come in order, so that the search can be continued later.
				var code = types.Skip(skipTypes).AsParallel().AsOrdered().WithDegreeOfParallelism(Math.Max(1, Math.Min(16, Environment.ProcessorCount)))
					.WithMergeOptions(ParallelMergeOptions.NotBuffered).WithCancellation(limit.Token)
					.Select(t => {
						try {
							return new { Type = t, Lines = Pager.SplitLines(S.Decompilation.Decompile(t, decompiler, limit.Token).Text) };
						}
						catch (Exception) when (!limit.IsCancellationRequested) {
							return new { Type = t, Lines = (List<string>)null };
						}
					});
				try {
					foreach (var item in code) {
						done++;
						if (item.Lines == null) {
							failed++;
							continue;
						}
						matches += AppendMatches(sb, item.Type, item.Lines, matcher, contextLines, maxResults - matches, severalModules);
						if (matches >= maxResults)
							break;
					}
				}
				catch (OperationCanceledException) {
					timedOut = true;
				}
				catch (AggregateException) when (limit.IsCancellationRequested) {
					timedOut = true;
				}
			}

			int next = skipTypes + done;
			var summary = new StringBuilder();
			summary.Append(matches).Append(" matching line(s) for '").Append(query).Append("' in ").Append(scopeName).Append(" (");
			if (skipTypes > 0)
				summary.Append("types ").Append(skipTypes + 1).Append('-').Append(next);
			else
				summary.Append(done);
			summary.Append(" of ").Append(types.Count).Append(" types decompiled");
			if (failed > 0)
				summary.Append(", ").Append(failed).Append(" failed to decompile");
			summary.Append(")");
			if (matches >= maxResults)
				summary.Append("; stopped at max_results=").Append(maxResults);
			else if (timedOut)
				summary.Append("; TIME LIMIT reached, results are partial");
			if (next < types.Count && (timedOut || matches >= maxResults))
				summary.Append(". Continue with skip_types=").Append(next).Append(", or narrow the search with 'namespace' or 'type'");
			summary.AppendLine();
			if (matches > 0)
				summary.AppendLine("Line numbers refer to decompile_type output of the type (start_line).");
			return Pager.Truncate(summary.ToString() + sb.ToString().TrimEnd());
		}

		/// <summary>Writes the matching lines of one type, with context, and returns how many there were.</summary>
		static int AppendMatches(StringBuilder sb, TypeDef type, List<string> lines, Matcher matcher, int contextLines, int max, bool showModule) {
			int matches = 0;
			int lastPrinted = -1;
			for (int i = 0; i < lines.Count && matches < max; i++) {
				if (!matcher.IsMatch(lines[i]))
					continue;
				if (matches++ == 0) {
					sb.Append(Fmt.Token(type)).Append("  ").Append(Workspace.TypeName(type));
					if (showModule)
						sb.Append("  [").Append(Workspace.Label(type.Module)).Append(']');
					sb.AppendLine();
				}
				int from = Math.Max(lastPrinted + 1, i - contextLines);
				int to = Math.Min(lines.Count - 1, i + contextLines);
				if (contextLines > 0 && lastPrinted >= 0 && from > lastPrinted + 1)
					sb.AppendLine("    --");
				for (int j = from; j <= to; j++) {
					var line = lines[j].Trim();
					if (line.Length > 300)
						line = line.Substring(0, 300) + "…";
					sb.Append(j == i ? "  > " : "    ").Append((j + 1).ToString().PadLeft(5)).Append(": ").AppendLine(line);
				}
				lastPrinted = to;
			}
			return matches;
		}
	}
}
