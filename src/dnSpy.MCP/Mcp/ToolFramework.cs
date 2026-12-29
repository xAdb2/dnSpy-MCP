using System;
using System.Threading;

namespace DnSpyMcp.Mcp {
	/// <summary>What a tool does to the outside world. Drives permission gating and MCP annotations.</summary>
	enum ToolKind {
		/// <summary>Only reads loaded metadata / debugger state.</summary>
		Read,
		/// <summary>Changes the dnSpy session (open/close documents, navigate) but never the analyzed files.</summary>
		Session,
		/// <summary>Modifies loaded modules or writes files. Requires <see cref="McpConfig.AllowEdit"/>.</summary>
		Edit,
		/// <summary>Controls the debugger, i.e. can execute the target. Requires <see cref="McpConfig.AllowDebug"/>.</summary>
		Debug,
	}

	[AttributeUsage(AttributeTargets.Method)]
	sealed class McpToolAttribute : Attribute {
		public McpToolAttribute(string name, string description) {
			Name = name;
			Description = description;
		}

		public string Name { get; }
		public string Description { get; }
		/// <summary>Human readable title shown by clients.</summary>
		public string Title { get; set; }
		public ToolKind Kind { get; set; }
		/// <summary>True when the tool can destroy data (overwrite a file, terminate a process, discard edits).</summary>
		public bool Destructive { get; set; }
		/// <summary>True when calling it again with the same arguments changes nothing more.</summary>
		public bool Idempotent { get; set; }
		/// <summary>Whether the tool only reads debugger state (a Debug-kind tool that does not resume/execute anything).</summary>
		public bool ReadOnly { get; set; }
		/// <summary>Run alone, with no other tool in flight (implied by <see cref="ToolKind.Edit"/>).</summary>
		public bool Exclusive { get; set; }
	}

	/// <summary>Describes a tool parameter (or a property of an object parameter).</summary>
	[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Property)]
	sealed class DescAttribute : Attribute {
		public DescAttribute(string text) => Text = text;
		public string Text { get; }
		/// <summary>Allowed values (strings only).</summary>
		public string[] OneOf { get; set; }
		/// <summary>For properties of object parameters: the property must be present.</summary>
		public bool Required { get; set; }
	}

	/// <summary>An expected, user-facing tool failure. Its message is returned to the model as an error result.</summary>
	sealed class ToolException : Exception {
		public ToolException(string message) : base(message) { }
		public ToolException(string message, Exception inner) : base(message, inner) { }
	}

	sealed class ToolResult {
		public string Text;
		public bool IsError;

		public static ToolResult Error(string text) => new ToolResult { Text = text, IsError = true };
		public static implicit operator ToolResult(string text) => new ToolResult { Text = text };
	}

	/// <summary>Per-call context. Add a parameter of this type to a tool method to receive it.</summary>
	sealed class ToolContext {
		public CancellationToken Cancellation;
		public string ToolName;
		/// <summary>Lets other tools use the assemblies from now on, for a tool that only waits for something. To be called on the tool's thread.</summary>
		public Action ReleaseModel = () => { };
	}

	/// <summary>Position of a tool class in tools/list (tools of one class keep their declaration order).</summary>
	[AttributeUsage(AttributeTargets.Class)]
	sealed class ToolOrderAttribute : Attribute {
		public ToolOrderAttribute(int order) => Order = order;
		public int Order { get; }
	}

	/// <summary>Base class of every class that declares tools.</summary>
	abstract class ToolSet {
		protected internal Services S { get; internal set; }
	}
}
