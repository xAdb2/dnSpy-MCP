using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DnSpyMcp.Mcp {
	sealed class ToolParam {
		public string JsonName;
		public ParameterInfo Parameter;
		public DescAttribute Desc;
		public bool IsContext;
		public bool Required;
	}

	sealed class ToolDescriptor {
		public string Name;
		public string Title;
		public string Description;
		public ToolKind Kind;
		public bool Destructive;
		public bool Idempotent;
		public bool ReadOnly;
		public bool Exclusive;
		public MethodInfo Method;
		public ToolParam[] Params;

		public bool IsReadOnly => Kind == ToolKind.Read || ReadOnly;
	}

	/// <summary>
	/// Finds [McpTool] methods by reflection, derives their JSON schema from the C# signature and binds
	/// JSON arguments to parameters. Describing tools needs no dnSpy services, so the same code produces
	/// the static manifest embedded in the stdio bridge at build time.
	/// </summary>
	sealed class ToolRegistry {
		public static readonly JsonWriterOptions WriterOptions = new JsonWriterOptions {
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
			Indented = false,
		};

		readonly Dictionary<string, ToolDescriptor> byName = new Dictionary<string, ToolDescriptor>(StringComparer.Ordinal);
		readonly Dictionary<Type, ToolSet> instances = new Dictionary<Type, ToolSet>();
		readonly List<ToolDescriptor> tools;

		public ToolRegistry(List<ToolDescriptor> tools, Func<Type, ToolSet> factory) {
			this.tools = tools;
			foreach (var tool in tools) {
				byName.Add(tool.Name, tool);
				var type = tool.Method.DeclaringType;
				if (!instances.ContainsKey(type))
					instances.Add(type, factory(type));
			}
		}

		public IReadOnlyList<ToolDescriptor> Tools => tools;

		public bool TryGet(string name, out ToolDescriptor tool) => byName.TryGetValue(name ?? string.Empty, out tool);

		// ---- discovery ---------------------------------------------------------------------

		public static List<ToolDescriptor> Discover(Assembly assembly) {
			var result = new List<ToolDescriptor>();
			foreach (var type in assembly.GetTypes()) {
				if (type.IsAbstract || !typeof(ToolSet).IsAssignableFrom(type))
					continue;
				foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) {
					var attr = method.GetCustomAttribute<McpToolAttribute>();
					if (attr == null)
						continue;
					var parameters = new List<ToolParam>();
					foreach (var p in method.GetParameters()) {
						var tp = new ToolParam {
							Parameter = p,
							JsonName = ToSnakeCase(p.Name),
							Desc = p.GetCustomAttribute<DescAttribute>(),
							IsContext = p.ParameterType == typeof(ToolContext),
						};
						tp.Required = !tp.IsContext && !p.HasDefaultValue;
						parameters.Add(tp);
					}
					result.Add(new ToolDescriptor {
						Name = attr.Name,
						Title = attr.Title ?? attr.Name,
						Description = attr.Description,
						Kind = attr.Kind,
						Destructive = attr.Destructive,
						Idempotent = attr.Idempotent,
						ReadOnly = attr.ReadOnly,
						Exclusive = attr.Exclusive,
						Method = method,
						Params = parameters.ToArray(),
					});
				}
			}
			var dup = result.GroupBy(a => a.Name).FirstOrDefault(g => g.Count() > 1);
			if (dup != null)
				throw new InvalidOperationException("Duplicate MCP tool name: " + dup.Key);
			// Stable, deliberate order: tool class order first, then declaration order inside the class.
			return result
				.OrderBy(a => a.Method.DeclaringType.GetCustomAttribute<ToolOrderAttribute>()?.Order ?? int.MaxValue)
				.ThenBy(a => a.Method.DeclaringType.FullName, StringComparer.Ordinal)
				.ThenBy(a => a.Method.MetadataToken)
				.ToList();
		}

		internal static string ToSnakeCase(string name) {
			var sb = new StringBuilder(name.Length + 4);
			for (int i = 0; i < name.Length; i++) {
				char c = name[i];
				if (char.IsUpper(c)) {
					bool prevLower = i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1]));
					bool nextLower = i + 1 < name.Length && char.IsLower(name[i + 1]);
					if (i > 0 && (prevLower || (nextLower && char.IsUpper(name[i - 1]))))
						sb.Append('_');
					sb.Append(char.ToLowerInvariant(c));
				}
				else
					sb.Append(c);
			}
			return sb.ToString();
		}

		// ---- schema ------------------------------------------------------------------------

		/// <summary>Writes the "tools" array of a tools/list result.</summary>
		public static void WriteToolsArray(Utf8JsonWriter w, IEnumerable<ToolDescriptor> tools) {
			w.WriteStartArray();
			foreach (var tool in tools) {
				w.WriteStartObject();
				w.WriteString("name", tool.Name);
				w.WriteString("title", tool.Title);
				w.WriteString("description", tool.Description);
				w.WritePropertyName("inputSchema");
				WriteInputSchema(w, tool);
				w.WriteStartObject("annotations");
				w.WriteString("title", tool.Title);
				w.WriteBoolean("readOnlyHint", tool.IsReadOnly);
				w.WriteBoolean("destructiveHint", !tool.IsReadOnly && tool.Destructive);
				w.WriteBoolean("idempotentHint", tool.IsReadOnly || tool.Idempotent);
				w.WriteBoolean("openWorldHint", false);
				w.WriteEndObject();
				w.WriteEndObject();
			}
			w.WriteEndArray();
		}

		public static string ExportManifest(IEnumerable<ToolDescriptor> tools) {
			using (var ms = new MemoryStream()) {
				using (var w = new Utf8JsonWriter(ms, WriterOptions))
					WriteToolsArray(w, tools);
				return Encoding.UTF8.GetString(ms.ToArray());
			}
		}

		static void WriteInputSchema(Utf8JsonWriter w, ToolDescriptor tool) {
			w.WriteStartObject();
			w.WriteString("type", "object");
			w.WriteStartObject("properties");
			foreach (var p in tool.Params) {
				if (p.IsContext)
					continue;
				w.WritePropertyName(p.JsonName);
				WriteTypeSchema(w, p.Parameter.ParameterType, p.Desc, p.Parameter.HasDefaultValue ? p.Parameter.DefaultValue : null);
			}
			w.WriteEndObject();
			var required = tool.Params.Where(a => a.Required).Select(a => a.JsonName).ToArray();
			if (required.Length > 0) {
				w.WriteStartArray("required");
				foreach (var r in required)
					w.WriteStringValue(r);
				w.WriteEndArray();
			}
			w.WriteBoolean("additionalProperties", false);
			w.WriteEndObject();
		}

		static void WriteTypeSchema(Utf8JsonWriter w, Type type, DescAttribute desc, object defaultValue) {
			type = Nullable.GetUnderlyingType(type) ?? type;
			w.WriteStartObject();
			if (type == typeof(string)) {
				w.WriteString("type", "string");
				if (desc?.OneOf != null) {
					w.WriteStartArray("enum");
					foreach (var v in desc.OneOf)
						w.WriteStringValue(v);
					w.WriteEndArray();
				}
			}
			else if (type == typeof(bool))
				w.WriteString("type", "boolean");
			else if (type == typeof(int) || type == typeof(long) || type == typeof(uint) || type == typeof(ulong))
				w.WriteString("type", "integer");
			else if (type == typeof(double) || type == typeof(float))
				w.WriteString("type", "number");
			else if (type == typeof(JsonElement)) {
				// any JSON value
			}
			else if (type.IsArray) {
				w.WriteString("type", "array");
				w.WritePropertyName("items");
				WriteTypeSchema(w, type.GetElementType(), null, null);
			}
			else if (type.IsClass) {
				w.WriteString("type", "object");
				w.WriteStartObject("properties");
				var required = new List<string>();
				foreach (var prop in GetBindableProperties(type)) {
					var pd = prop.GetCustomAttribute<DescAttribute>();
					var name = ToSnakeCase(prop.Name);
					w.WritePropertyName(name);
					WriteTypeSchema(w, prop.PropertyType, pd, null);
					if (pd != null && pd.Required)
						required.Add(name);
				}
				w.WriteEndObject();
				if (required.Count > 0) {
					w.WriteStartArray("required");
					foreach (var r in required)
						w.WriteStringValue(r);
					w.WriteEndArray();
				}
				w.WriteBoolean("additionalProperties", false);
			}
			else
				throw new NotSupportedException("Unsupported tool parameter type: " + type);

			if (desc != null && !string.IsNullOrEmpty(desc.Text))
				w.WriteString("description", desc.Text);
			if (defaultValue != null) {
				switch (defaultValue) {
				case string s: w.WriteString("default", s); break;
				case bool b: w.WriteBoolean("default", b); break;
				case int i: w.WriteNumber("default", i); break;
				case long l: w.WriteNumber("default", l); break;
				case double d: w.WriteNumber("default", d); break;
				}
			}
			w.WriteEndObject();
		}

		static IEnumerable<PropertyInfo> GetBindableProperties(Type type) =>
			type.GetProperties(BindingFlags.Instance | BindingFlags.Public).Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0);

		// ---- invocation --------------------------------------------------------------------

		public ToolResult Invoke(ToolDescriptor tool, JsonElement arguments, ToolContext context) {
			var args = BindArguments(tool, arguments, context);
			object result;
			try {
				result = tool.Method.Invoke(instances[tool.Method.DeclaringType], args);
			}
			catch (TargetInvocationException ex) when (ex.InnerException != null) {
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
				throw;
			}
			switch (result) {
			case null: return new ToolResult { Text = "OK" };
			case ToolResult tr: return tr;
			default: return new ToolResult { Text = result.ToString() };
			}
		}

		static object[] BindArguments(ToolDescriptor tool, JsonElement arguments, ToolContext context) {
			if (arguments.ValueKind != JsonValueKind.Object && arguments.ValueKind != JsonValueKind.Undefined && arguments.ValueKind != JsonValueKind.Null)
				throw new ToolException("Tool arguments must be a JSON object.");
			bool hasArgs = arguments.ValueKind == JsonValueKind.Object;

			if (hasArgs) {
				foreach (var prop in arguments.EnumerateObject()) {
					if (!tool.Params.Any(p => !p.IsContext && p.JsonName == prop.Name)) {
						var valid = string.Join(", ", tool.Params.Where(p => !p.IsContext).Select(p => p.JsonName + (p.Required ? " (required)" : "")));
						throw new ToolException("Unknown argument '" + prop.Name + "' for tool '" + tool.Name + "'. Valid arguments: " + (valid.Length == 0 ? "(none)" : valid) + ".");
					}
				}
			}

			var result = new object[tool.Params.Length];
			for (int i = 0; i < tool.Params.Length; i++) {
				var p = tool.Params[i];
				if (p.IsContext) {
					result[i] = context;
					continue;
				}
				if (hasArgs && arguments.TryGetProperty(p.JsonName, out var value) && value.ValueKind != JsonValueKind.Null) {
					result[i] = ConvertValue(value, p.Parameter.ParameterType, p.JsonName);
					if (p.Desc?.OneOf != null && result[i] is string s && !p.Desc.OneOf.Contains(s, StringComparer.OrdinalIgnoreCase))
						throw new ToolException("Invalid value '" + s + "' for argument '" + p.JsonName + "'. Allowed: " + string.Join(", ", p.Desc.OneOf) + ".");
				}
				else if (p.Required)
					throw new ToolException("Missing required argument '" + p.JsonName + "' for tool '" + tool.Name + "'.");
				else
					result[i] = p.Parameter.DefaultValue;
			}
			return result;
		}

		static object ConvertValue(JsonElement e, Type type, string name) {
			var underlying = Nullable.GetUnderlyingType(type);
			if (underlying != null) {
				if (e.ValueKind == JsonValueKind.Null)
					return null;
				type = underlying;
			}
			if (type == typeof(JsonElement))
				return e.Clone();
			if (type == typeof(string)) {
				switch (e.ValueKind) {
				case JsonValueKind.String: return e.GetString();
				case JsonValueKind.Number: return e.GetRawText();
				case JsonValueKind.True: return "true";
				case JsonValueKind.False: return "false";
				case JsonValueKind.Null: return null;
				}
				throw Bad(name, "a string");
			}
			if (type == typeof(bool)) {
				switch (e.ValueKind) {
				case JsonValueKind.True: return true;
				case JsonValueKind.False: return false;
				case JsonValueKind.Number: return e.GetDouble() != 0;
				case JsonValueKind.String:
					var s = e.GetString().Trim();
					if (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1" || s.Equals("yes", StringComparison.OrdinalIgnoreCase))
						return true;
					if (s.Equals("false", StringComparison.OrdinalIgnoreCase) || s == "0" || s.Equals("no", StringComparison.OrdinalIgnoreCase))
						return false;
					break;
				}
				throw Bad(name, "a boolean");
			}
			if (type == typeof(int) || type == typeof(long) || type == typeof(uint) || type == typeof(ulong)) {
				decimal number;
				if (e.ValueKind == JsonValueKind.Number) {
					if (!e.TryGetDecimal(out number))
						throw Bad(name, "an integer");
				}
				else if (e.ValueKind == JsonValueKind.String) {
					if (!TryParseInteger(e.GetString(), out number))
						throw Bad(name, "an integer (decimal or 0x-prefixed hex)");
				}
				else
					throw Bad(name, "an integer");
				if (number != decimal.Truncate(number))
					throw Bad(name, "an integer");
				try {
					if (type == typeof(int)) return decimal.ToInt32(number);
					if (type == typeof(long)) return decimal.ToInt64(number);
					if (type == typeof(uint)) return decimal.ToUInt32(number);
					return decimal.ToUInt64(number);
				}
				catch (OverflowException) {
					throw new ToolException("Argument '" + name + "' is out of range.");
				}
			}
			if (type == typeof(double) || type == typeof(float)) {
				double d;
				if (e.ValueKind == JsonValueKind.Number)
					d = e.GetDouble();
				else if (e.ValueKind != JsonValueKind.String || !double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
					throw Bad(name, "a number");
				return type == typeof(float) ? (object)(float)d : d;
			}
			if (type.IsArray) {
				var elemType = type.GetElementType();
				if (e.ValueKind != JsonValueKind.Array) {
					// Be forgiving: a single value where a list is expected.
					var single = Array.CreateInstance(elemType, 1);
					single.SetValue(ConvertValue(e, elemType, name), 0);
					return single;
				}
				var array = Array.CreateInstance(elemType, e.GetArrayLength());
				int i = 0;
				foreach (var item in e.EnumerateArray()) {
					array.SetValue(ConvertValue(item, elemType, name + "[" + i + "]"), i);
					i++;
				}
				return array;
			}
			if (type.IsClass) {
				if (e.ValueKind != JsonValueKind.Object)
					throw Bad(name, "an object");
				var obj = Activator.CreateInstance(type);
				var props = GetBindableProperties(type).ToDictionary(p => ToSnakeCase(p.Name), StringComparer.OrdinalIgnoreCase);
				var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				foreach (var jp in e.EnumerateObject()) {
					if (!props.TryGetValue(jp.Name, out var prop))
						throw new ToolException("Unknown property '" + jp.Name + "' in argument '" + name + "'. Valid properties: " + string.Join(", ", props.Keys) + ".");
					seen.Add(jp.Name);
					if (jp.Value.ValueKind == JsonValueKind.Null)
						continue;
					var value = ConvertValue(jp.Value, prop.PropertyType, name + "." + jp.Name);
					var pd = prop.GetCustomAttribute<DescAttribute>();
					if (pd?.OneOf != null && value is string sv && !pd.OneOf.Contains(sv, StringComparer.OrdinalIgnoreCase))
						throw new ToolException("Invalid value '" + sv + "' for '" + name + "." + jp.Name + "'. Allowed: " + string.Join(", ", pd.OneOf) + ".");
					prop.SetValue(obj, value);
				}
				foreach (var kv in props) {
					var pd = kv.Value.GetCustomAttribute<DescAttribute>();
					if (pd != null && pd.Required && !seen.Contains(kv.Key))
						throw new ToolException("Missing required property '" + kv.Key + "' in argument '" + name + "'.");
				}
				return obj;
			}
			throw new NotSupportedException("Unsupported tool parameter type: " + type);
		}

		internal static bool TryParseInteger(string text, out decimal value) {
			value = 0;
			if (text == null)
				return false;
			var s = text.Trim().Replace("_", "");
			bool negative = false;
			if (s.StartsWith("-")) {
				negative = true;
				s = s.Substring(1);
			}
			if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
				if (!ulong.TryParse(s.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex))
					return false;
				value = hex;
			}
			else if (!decimal.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value))
				return false;
			if (negative)
				value = -value;
			return true;
		}

		static ToolException Bad(string name, string expected) => new ToolException("Argument '" + name + "' must be " + expected + ".");
	}
}
