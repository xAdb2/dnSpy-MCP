// Minimal JSON reader/writer shared by the dnSpy extension (.NET 5) and the stdio bridge (.NET Framework 4.x).
// Objects -> Dictionary<string, object>, arrays -> List<object>, numbers -> long or double, plus string/bool/null.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DnSpyMcp {
	static class MiniJson {
		public static object Parse(string json) {
			if (json == null)
				throw new ArgumentNullException(nameof(json));
			var p = new Parser(json);
			var value = p.ParseValue();
			p.SkipWhitespace();
			if (!p.AtEnd)
				throw p.Error("unexpected trailing characters");
			return value;
		}

		public static bool TryParse(string json, out object value) {
			try {
				value = Parse(json);
				return true;
			}
			catch (FormatException) {
				value = null;
				return false;
			}
		}

		public static Dictionary<string, object> ParseObject(string json) => Parse(json) as Dictionary<string, object>;

		public static string Serialize(object value, bool indented = false) {
			var sb = new StringBuilder();
			Write(sb, value, indented, 0);
			return sb.ToString();
		}

		public static string Quote(string s) {
			var sb = new StringBuilder(s == null ? 4 : s.Length + 2);
			WriteString(sb, s);
			return sb.ToString();
		}

		// ---- typed accessors -------------------------------------------------------------

		public static object Get(Dictionary<string, object> obj, string key) {
			if (obj != null && obj.TryGetValue(key, out var v))
				return v;
			return null;
		}

		public static string GetString(Dictionary<string, object> obj, string key, string defaultValue = null) {
			var v = Get(obj, key);
			if (v is string s)
				return s;
			if (v == null)
				return defaultValue;
			if (v is bool b)
				return b ? "true" : "false";
			return Convert.ToString(v, CultureInfo.InvariantCulture);
		}

		public static long GetLong(Dictionary<string, object> obj, string key, long defaultValue = 0) {
			var v = Get(obj, key);
			if (v is long l)
				return l;
			if (v is double d)
				return (long)d;
			if (v is string s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
				return parsed;
			return defaultValue;
		}

		public static int GetInt(Dictionary<string, object> obj, string key, int defaultValue = 0) => (int)GetLong(obj, key, defaultValue);

		public static bool GetBool(Dictionary<string, object> obj, string key, bool defaultValue = false) {
			var v = Get(obj, key);
			if (v is bool b)
				return b;
			if (v is string s) {
				if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1")
					return true;
				if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) || s == "0")
					return false;
			}
			if (v is long l)
				return l != 0;
			return defaultValue;
		}

		// ---- writer ----------------------------------------------------------------------

		static void Write(StringBuilder sb, object value, bool indented, int depth) {
			switch (value) {
			case null:
				sb.Append("null");
				return;
			case string s:
				WriteString(sb, s);
				return;
			case bool b:
				sb.Append(b ? "true" : "false");
				return;
			case double d:
				if (double.IsNaN(d) || double.IsInfinity(d))
					sb.Append("null");
				else
					sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
				return;
			case float f:
				sb.Append(((double)f).ToString("R", CultureInfo.InvariantCulture));
				return;
			case IDictionary dict:
				WriteObject(sb, dict, indented, depth);
				return;
			case IEnumerable list:
				WriteArray(sb, list, indented, depth);
				return;
			case IFormattable fmt:
				sb.Append(fmt.ToString(null, CultureInfo.InvariantCulture));
				return;
			default:
				WriteString(sb, value.ToString());
				return;
			}
		}

		static void NewLine(StringBuilder sb, bool indented, int depth) {
			if (!indented)
				return;
			sb.Append('\n');
			sb.Append(' ', depth * 2);
		}

		static void WriteObject(StringBuilder sb, IDictionary dict, bool indented, int depth) {
			sb.Append('{');
			bool first = true;
			foreach (DictionaryEntry e in dict) {
				if (!first)
					sb.Append(',');
				first = false;
				NewLine(sb, indented, depth + 1);
				WriteString(sb, Convert.ToString(e.Key, CultureInfo.InvariantCulture));
				sb.Append(indented ? ": " : ":");
				Write(sb, e.Value, indented, depth + 1);
			}
			if (!first)
				NewLine(sb, indented, depth);
			sb.Append('}');
		}

		static void WriteArray(StringBuilder sb, IEnumerable list, bool indented, int depth) {
			sb.Append('[');
			bool first = true;
			foreach (var item in list) {
				if (!first)
					sb.Append(',');
				first = false;
				NewLine(sb, indented, depth + 1);
				Write(sb, item, indented, depth + 1);
			}
			if (!first)
				NewLine(sb, indented, depth);
			sb.Append(']');
		}

		static void WriteString(StringBuilder sb, string s) {
			if (s == null) {
				sb.Append("null");
				return;
			}
			sb.Append('"');
			foreach (char c in s) {
				switch (c) {
				case '"': sb.Append("\\\""); break;
				case '\\': sb.Append("\\\\"); break;
				case '\n': sb.Append("\\n"); break;
				case '\r': sb.Append("\\r"); break;
				case '\t': sb.Append("\\t"); break;
				case '\b': sb.Append("\\b"); break;
				case '\f': sb.Append("\\f"); break;
				default:
					// Escape control chars and every character some line reader treats as a line break, so the
					// output is always safe for newline-delimited framing (stdio transport).
					if (c < 0x20 || (c >= 0x7F && c <= 0x9F) || c == '\u2028' || c == '\u2029')
						sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
					else
						sb.Append(c);
					break;
				}
			}
			sb.Append('"');
		}

		// ---- parser ----------------------------------------------------------------------

		sealed class Parser {
			readonly string s;
			int pos;
			int depth;

			public Parser(string s) => this.s = s;

			public bool AtEnd => pos >= s.Length;

			public FormatException Error(string message) => new FormatException("Invalid JSON at offset " + pos + ": " + message);

			public void SkipWhitespace() {
				while (pos < s.Length) {
					char c = s[pos];
					if (c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\uFEFF')
						pos++;
					else
						break;
				}
			}

			public object ParseValue() {
				SkipWhitespace();
				if (pos >= s.Length)
					throw Error("unexpected end of input");
				char c = s[pos];
				switch (c) {
				case '{': return ParseObject();
				case '[': return ParseArray();
				case '"': return ParseString();
				case 't': Expect("true"); return true;
				case 'f': Expect("false"); return false;
				case 'n': Expect("null"); return null;
				default:
					if (c == '-' || (c >= '0' && c <= '9'))
						return ParseNumber();
					throw Error("unexpected character '" + c + "'");
				}
			}

			void Expect(string literal) {
				if (string.CompareOrdinal(s, pos, literal, 0, literal.Length) != 0)
					throw Error("expected '" + literal + "'");
				pos += literal.Length;
			}

			Dictionary<string, object> ParseObject() {
				if (++depth > 256)
					throw Error("nesting too deep");
				var result = new Dictionary<string, object>(StringComparer.Ordinal);
				pos++;
				SkipWhitespace();
				if (pos < s.Length && s[pos] == '}') {
					pos++;
					depth--;
					return result;
				}
				for (;;) {
					SkipWhitespace();
					if (pos >= s.Length || s[pos] != '"')
						throw Error("expected property name");
					var key = ParseString();
					SkipWhitespace();
					if (pos >= s.Length || s[pos] != ':')
						throw Error("expected ':'");
					pos++;
					result[key] = ParseValue();
					SkipWhitespace();
					if (pos >= s.Length)
						throw Error("unterminated object");
					if (s[pos] == ',') {
						pos++;
						continue;
					}
					if (s[pos] == '}') {
						pos++;
						depth--;
						return result;
					}
					throw Error("expected ',' or '}'");
				}
			}

			List<object> ParseArray() {
				if (++depth > 256)
					throw Error("nesting too deep");
				var result = new List<object>();
				pos++;
				SkipWhitespace();
				if (pos < s.Length && s[pos] == ']') {
					pos++;
					depth--;
					return result;
				}
				for (;;) {
					result.Add(ParseValue());
					SkipWhitespace();
					if (pos >= s.Length)
						throw Error("unterminated array");
					if (s[pos] == ',') {
						pos++;
						continue;
					}
					if (s[pos] == ']') {
						pos++;
						depth--;
						return result;
					}
					throw Error("expected ',' or ']'");
				}
			}

			string ParseString() {
				pos++;
				StringBuilder sb = null;
				int start = pos;
				for (;;) {
					if (pos >= s.Length)
						throw Error("unterminated string");
					char c = s[pos];
					if (c == '"') {
						string result = sb == null ? s.Substring(start, pos - start) : sb.Append(s, start, pos - start).ToString();
						pos++;
						return result;
					}
					if (c != '\\') {
						pos++;
						continue;
					}
					if (sb == null)
						sb = new StringBuilder();
					sb.Append(s, start, pos - start);
					pos++;
					if (pos >= s.Length)
						throw Error("unterminated escape");
					char e = s[pos++];
					switch (e) {
					case '"': sb.Append('"'); break;
					case '\\': sb.Append('\\'); break;
					case '/': sb.Append('/'); break;
					case 'b': sb.Append('\b'); break;
					case 'f': sb.Append('\f'); break;
					case 'n': sb.Append('\n'); break;
					case 'r': sb.Append('\r'); break;
					case 't': sb.Append('\t'); break;
					case 'u':
						if (pos + 4 > s.Length)
							throw Error("bad \\u escape");
						if (!ushort.TryParse(s.Substring(pos, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
							throw Error("bad \\u escape");
						sb.Append((char)code);
						pos += 4;
						break;
					default:
						throw Error("bad escape '\\" + e + "'");
					}
					start = pos;
				}
			}

			object ParseNumber() {
				int start = pos;
				bool isFloat = false;
				if (s[pos] == '-')
					pos++;
				while (pos < s.Length) {
					char c = s[pos];
					if (c >= '0' && c <= '9')
						pos++;
					else if (c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-') {
						isFloat = true;
						pos++;
					}
					else
						break;
				}
				var text = s.Substring(start, pos - start);
				if (!isFloat && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
					return l;
				if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
					return d;
				throw Error("bad number '" + text + "'");
			}
		}
	}
}
