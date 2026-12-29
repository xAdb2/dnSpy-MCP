using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using dnlib.DotNet;
using dnSpy.AsmEditor.Compiler;
using DnSpyMcp.Core;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Tools {
	/// <summary>Tools that compile C# into a loaded module.</summary>
	[ToolOrder(62)]
	sealed class CodeTools : ToolSet {
		/// <summary>Puts the compiled code into the module, as one undoable change.</summary>
		void Apply(CompiledCode compiled, ModuleDef module, string description) {
			S.UI(() => {
				var node = S.TreeView.FindNode(module) ?? throw new ToolException(Workspace.Label(module) + " is no longer open in dnSpy.");
				var updater = S.GetService<IAddUpdatedNodesHelperProvider>().Create(node, compiled.Importer);
				updater.Execute();
				S.Edits.Commit(description, new ChangeList { { module, description } }, updater.Undo, updater.Execute);
			});
		}

		static string Summarize(IEnumerable<string> lines) {
			var list = lines.ToList();
			return string.Join("\n", list.Take(40)) + (list.Count > 40 ? "\n… " + (list.Count - 40) + " more" : string.Empty);
		}

		[McpTool("edit_method", "Rewrites a method in C#, in memory: the easiest way to change what a program does. 'code' is the complete new declaration, as decompile_method shows it, or only the statements of the new body. It can use everything the type can, including private members, and can declare further members (helper methods, fields) next to the method. The signature stays the same. Decompiled code is not always exact (a cast can be missing), so compare the changed member uses that the result lists with what you meant to change. Nothing is written to disk until save_assembly; undo_edit takes it back.",
			Title = "Edit method in C#", Kind = ToolKind.Edit)]
		string EditMethod(
			[Desc("Method: 'Ns.Type::Method' or a MethodDef token ('0x06000012'). For a property its accessor, e.g. 'Ns.Type::get_Name'.")] string method,
			[Desc("C# up to version 7.3: the new declaration or the new statements. using directives may come first. Example:\npublic bool Check(string key)\n{\n    Log(key);\n    return true;\n}")] string code,
			[Desc("Assembly that contains it. Optional when unambiguous.")] string assembly = null,
			[Desc("Assemblies the code needs in addition to those the module references and the common framework ones: names ('System.Windows.Forms') or full paths.")] string[] references = null,
			ToolContext context = null) {
			DebugTools.ThrowIfDebugging(S, "edit assemblies");
			var m = S.Workspace.GetMethod(assembly, method);
			EditTools.EnsureEditable(S, m.Module);
			if (m.Body == null)
				throw new ToolException(Fmt.FullSignature(S, m) + " has no IL body (abstract, P/Invoke or native), so there is nothing to edit.");
			if (string.IsNullOrWhiteSpace(code))
				throw new ToolException("'code' is required.");
			var compiled = new CSharpEditor(S).EditMethod(m, code, references, context.Cancellation);
			Apply(compiled, m.Module, "edit_method " + Fmt.Token(m) + " " + Fmt.FullSignature(S, m));
			return "Compiled and replaced in memory:\n" + Summarize(compiled.Changes) + "\nsave_assembly writes a changed copy to disk; undo_edit takes it back.";
		}

		[McpTool("add_code", "Compiles C# and adds it to a loaded assembly, in memory. With 'type' the code is new members for that class, struct or interface (methods, fields, properties, nested types); without it, complete new types like in a normal C# file with its namespace. The code can use the internals of the assembly. Call it from existing code with edit_method or patch_il. To change what exists use edit_method.",
			Title = "Add C# code", Kind = ToolKind.Edit)]
		string AddCode(
			[Desc("C# up to version 7.3. using directives may come first.")] string code,
			[Desc("The type that gets the new members (full name, unique simple name or token). Omit to add complete types.")] string type = null,
			[Desc("Assembly to extend. Optional when unambiguous.")] string assembly = null,
			[Desc("Assemblies the code needs in addition to those the module references and the common framework ones: names ('System.Windows.Forms') or full paths.")] string[] references = null,
			ToolContext context = null) {
			DebugTools.ThrowIfDebugging(S, "edit assemblies");
			if (string.IsNullOrWhiteSpace(code))
				throw new ToolException("'code' is required.");
			var target = string.IsNullOrWhiteSpace(type) ? null : S.Workspace.GetType(assembly, type);
			var module = target?.Module ?? S.Workspace.GetModule(assembly);
			EditTools.EnsureEditable(S, module);
			if (target != null && (target.IsEnum || target.IsDelegate))
				throw new ToolException(Workspace.TypeName(target) + " is " + (target.IsEnum ? "an enum" : "a delegate") + "; members can only be added to classes, structs and interfaces.");
			var editor = new CSharpEditor(S);
			var compiled = target == null ? editor.AddTypes(module, code, references, context.Cancellation) : editor.AddMembers(target, code, references, context.Cancellation);
			var changes = compiled.Changes;
			if (changes.Count == 0)
				throw new ToolException("The code compiles, but it declares nothing that could be added.");
			Apply(compiled, module, "add_code " + (target == null ? Workspace.Label(module) : Workspace.TypeName(target)) + ": " + string.Join(", ", changes.Take(5).Select(c => c.Substring(2))) + (changes.Count > 5 ? ", …" : string.Empty));
			return "Compiled and added to " + Workspace.Label(module) + " in memory:\n" + Summarize(changes) + "\nsave_assembly writes a changed copy to disk; undo_edit takes it back.";
		}
	}
}
