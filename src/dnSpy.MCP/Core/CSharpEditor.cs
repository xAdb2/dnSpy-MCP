using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using dnlib.DotNet;
using dnlib.DotNet.Writer;
using dnSpy.AsmEditor.Compiler;
using dnSpy.Contracts.AsmEditor.Compiler;
using dnSpy.Contracts.Decompiler;
using DnSpyMcp.Mcp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using MethodDef = dnlib.DotNet.MethodDef;

namespace DnSpyMcp.Core {
	/// <summary>Compiled code, ready to be put into the module.</summary>
	sealed class CompiledCode {
		public ModuleImporter Importer;
		/// <summary>What is added and changed, one line each.</summary>
		public List<string> Changes;
	}

	/// <summary>
	/// Compiles C# as a part of a loaded module: the engine behind dnSpy's "Edit Method (C#)", "Add Class Members (C#)"
	/// and "Add Class (C#)", without their windows.
	/// </summary>
	sealed class CSharpEditor {
		/// <summary>The file name under which the compiler knows the code of the caller.</summary>
		const string CodeName = "code";
		const int MaxErrors = 20;

		static readonly CSharpParseOptions parseOptions = new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.None);

		readonly Services s;
		readonly IDecompiler decompiler;

		public CSharpEditor(Services s) {
			this.s = s;
			decompiler = s.Workspace.GetDecompiler("csharp");
			if (!decompiler.CanDecompile(DecompilationType.TypeMethods))
				throw new ToolException("The C# decompiler of this dnSpy cannot prepare code for editing.");
		}

		/// <summary>Replaces a method. <paramref name="code"/> is its new declaration or only the new statements.</summary>
		public CompiledCode EditMethod(MethodDef method, string code, string[] references, CancellationToken token) {
			var type = Outermost(method.DeclaringType);
			var caller = new CallerCode(code);
			var main = InsertMethod(Decompile(type, false, o => o.Methods.Add(method), token), method, caller, GetFieldInitializers(method, token));
			var hidden = RemoveFields(Decompile(type, true, o => o.Methods.Add(method), token), Parse(main));
			var documents = new[] { new Document("method", main), new Document("type", hidden) };
			return Compile(type.Module, type, documents, caller, references, (importer, image, symbols) => importer.Import(image, symbols, method), token);
		}

		/// <summary>Adds members to a class, struct or interface.</summary>
		public CompiledCode AddMembers(TypeDef type, string code, string[] references, CancellationToken token) {
			var outermost = Outermost(type);
			void SelectTypes(DecompileTypeMethods o) {
				o.Types.Add(outermost);
				foreach (var nested in outermost.GetTypes())
					o.Types.Add(nested);
			}
			var caller = new CallerCode(code);
			var main = InsertMembers(Decompile(outermost, false, SelectTypes, token), type, caller);
			var documents = new[] { new Document("members", main), new Document("type", Decompile(outermost, true, SelectTypes, token)) };
			return Compile(type.Module, outermost, documents, caller, references, (importer, image, symbols) => importer.ImportNewMembers(image, symbols, outermost), token);
		}

		/// <summary>Adds complete types.</summary>
		public CompiledCode AddTypes(ModuleDef module, string code, string[] references, CancellationToken token) {
			var caller = new CallerCode(code);
			var documents = new[] { new Document("types", caller.Usings + caller.Marked) };
			return Compile(module, null, documents, caller, references, (importer, image, symbols) => importer.Import(image, symbols, ModuleImporterOptions.None), token);
		}

		static TypeDef Outermost(TypeDef type) {
			while (type.DeclaringType != null)
				type = type.DeclaringType;
			return type;
		}

		// ---- source code --------------------------------------------------------------------

		struct Document {
			public readonly string Name, Text;
			public Document(string name, string text) {
				Name = name;
				Text = text;
			}
		}

		/// <summary>The code as the caller wrote it, with the using directives set apart.</summary>
		sealed class CallerCode {
			readonly string code;
			readonly int bodyStart;

			public readonly string Usings;
			public string[] Lines => code.Split('\n');
			public string Body => code.Substring(bodyStart);
			/// <summary>The body with directives that make the compiler count lines the way the caller does.</summary>
			public string Marked => Mark(bodyStart, code.Length);

			public CallerCode(string text) {
				code = text.Replace("\r\n", "\n");
				bodyStart = FindBody(code);
				Usings = bodyStart == 0 ? string.Empty : Mark(0, bodyStart);
				if (string.IsNullOrWhiteSpace(Body))
					throw new ToolException("'code' is empty.");
			}

			/// <summary>The end of the using directives. Looks at the tokens, because for the parser no statements can follow there.</summary>
			static int FindBody(string code) {
				var tokens = SyntaxFactory.ParseTokens(code, options: parseOptions).ToList();
				SyntaxKind Kind(int index) => index < tokens.Count ? tokens[index].Kind() : SyntaxKind.None;
				int body = 0, i = 0;
				while (Kind(i) == SyntaxKind.UsingKeyword) {
					bool isDirective = Kind(i + 1) == SyntaxKind.StaticKeyword || Kind(i + 1) == SyntaxKind.IdentifierToken &&
						(Kind(i + 2) == SyntaxKind.SemicolonToken || Kind(i + 2) == SyntaxKind.DotToken || Kind(i + 2) == SyntaxKind.EqualsToken || Kind(i + 2) == SyntaxKind.ColonColonToken);
					int end = isDirective ? tokens.FindIndex(i, t => t.IsKind(SyntaxKind.SemicolonToken)) : -1;
					if (end < 0)
						break;
					body = tokens[end].FullSpan.End;
					i = end + 1;
				}
				return body;
			}

			string Mark(int start, int end) =>
				"\n#line " + (code.Take(start).Count(c => c == '\n') + 1) + " \"" + CodeName + "\"\n" + code.Substring(start, end - start) + "\n#line default\n";

			/// <summary>What the body declares if it is taken for a part of a type.</summary>
			public List<Member> ParseMembers(string typeName) {
				var prefix = "class " + typeName + "\n{\n";
				var type = Parse(prefix + Body + "\n}").Members.FirstOrDefault() as TypeDeclarationSyntax;
				return (type?.Members ?? default).Select(m => new Member(this, m, prefix.Length)).ToList();
			}

			public sealed class Member {
				readonly CallerCode owner;
				readonly int offset;
				public readonly MemberDeclarationSyntax Syntax;

				public Member(CallerCode owner, MemberDeclarationSyntax syntax, int prefix) {
					this.owner = owner;
					Syntax = syntax;
					offset = owner.bodyStart - prefix;
				}

				/// <summary>For a method: its body, with the braces.</summary>
				public string MarkedBody {
					get {
						var method = (MethodDeclarationSyntax)Syntax;
						return method.Body != null ? "{" + owner.Mark(method.Body.OpenBraceToken.Span.End + offset, method.Body.CloseBraceToken.SpanStart + offset) + "}"
							: owner.Mark(method.ExpressionBody.SpanStart + offset, method.Span.End + offset);
					}
				}

				/// <summary>Everything else that the caller wrote.</summary>
				public string MarkedRest => owner.Mark(owner.bodyStart, Syntax.FullSpan.Start + offset) + owner.Mark(Math.Min(Syntax.FullSpan.End + offset, owner.code.Length), owner.code.Length);
			}
		}

		string Decompile(TypeDef type, bool hidden, Action<DecompileTypeMethods> select, CancellationToken token) {
			var output = new StringBuilderDecompilerOutput();
			var context = new DecompilationContext { CancellationToken = token, AsyncMethodBodyDecompilation = false, IsBodyModified = s.Edits.IsBodyModified };
			var options = new DecompileTypeMethods(output, context, type) { DecompileHidden = hidden };
			select(options);
			decompiler.Decompile(DecompilationType.TypeMethods, options);
			var text = output.GetText();
			// "void global::A.IB.C()" would be compiled to a method with exactly this name. That is not the name it has in the
			// module, so it would be taken for a new method and added a second time.
			foreach (var specifier in Parse(text).DescendantNodes().OfType<ExplicitInterfaceSpecifierSyntax>().Reverse()) {
				if (specifier.ToString().StartsWith(GlobalAlias, StringComparison.Ordinal))
					text = text.Remove(specifier.SpanStart, GlobalAlias.Length);
			}
			return text;
		}

		const string GlobalAlias = "global::";

		static CompilationUnitSyntax Parse(string text) => CSharpSyntaxTree.ParseText(text, parseOptions).GetCompilationUnitRoot();

		static string Replace(string text, Microsoft.CodeAnalysis.Text.TextSpan span, string replacement) => text.Substring(0, span.Start) + replacement + text.Substring(span.End);

		/// <param name="initializers">Fields that the constructor to edit initializes.</param>
		static string InsertMethod(string document, MethodDef method, CallerCode caller, List<VariableDeclaratorSyntax> initializers) {
			// Apart from the types around it the document contains only the member to edit.
			var member = Parse(document).DescendantNodes().OfType<MemberDeclarationSyntax>().FirstOrDefault(m => NameOf(m) != null && HasBody(m, method)) ??
				throw new ToolException("dnSpy cannot show this method as an editable C# declaration" +
					(method.Name.String.IndexOf('<') >= 0 || method.DeclaringType.Name.String.IndexOf('<') >= 0 ? ": it was generated by the compiler. Edit the method it was generated for instead, or use patch_il." : ". Use patch_il."));

			// Does the caller's code declare that member, or is it only the new body?
			var members = caller.ParseMembers((member.Parent as TypeDeclarationSyntax)?.Identifier.Text ?? "Type");
			var declared = members.Where(m => m.Syntax.GetType() == member.GetType() && NameOf(m.Syntax) == NameOf(member)).ToList();
			// decompile_method shows accessors as if they were methods.
			var simpleName = method.Name.String.Substring(method.Name.String.LastIndexOf('.') + 1);
			var accessor = member is BasePropertyDeclarationSyntax ? members.FirstOrDefault(m => m.Syntax is MethodDeclarationSyntax d && d.Identifier.ValueText == simpleName && (d.Body != null || d.ExpressionBody != null)) : null;

			string fields = string.Empty;
			if (declared.Count > 0 || accessor != null)
				CheckInitializers(members, method.DeclaringType, method);
			foreach (var field in initializers) {
				// Without them the constructor would silently stop initializing these fields.
				if (declared.Count == 0 || !members.SelectMany(m => VariablesOf(m.Syntax)).Any(v => v.Identifier.ValueText == field.Identifier.ValueText))
					fields += ((BaseFieldDeclarationSyntax)field.Parent.Parent).Modifiers + " " + ((VariableDeclarationSyntax)field.Parent).Type + " " + field + ";\n";
			}

			if (declared.Count > 0) {
				int parameters = ParameterCount(member);
				if (declared.All(m => ParameterCount(m.Syntax) != parameters))
					throw new ToolException("The signature of a method cannot be changed: 'code' has to declare it with the same " + parameters + " parameter(s), as decompile_method shows it. To add an overload use add_code.");
				// Attributes are easily forgotten, so they stay unless the new declaration has its own.
				var attributes = AttributesOf(member);
				bool keep = attributes.Count > 0 && declared.All(m => AttributesOf(m.Syntax).Count == 0);
				document = Replace(document, member.Span, (keep ? string.Join("\n", attributes.Select(a => a.ToString())) : string.Empty) + caller.Marked + fields);
			}
			else {
				document = document.Insert(member.Span.End, "\n" + fields + accessor?.MarkedRest);
				document = ReplaceBody(document, member, method, accessor?.MarkedBody ?? (caller.Body.TrimStart().StartsWith("=>", StringComparison.Ordinal) ? caller.Marked : "{" + caller.Marked + "}"));
			}
			return AddUsings(document, caller);
		}

		/// <summary>The initializers of the fields that are compiled into this constructor.</summary>
		List<VariableDeclaratorSyntax> GetFieldInitializers(MethodDef method, CancellationToken token) {
			if (!method.IsInstanceConstructor || method.DeclaringType.IsValueType)
				return new List<VariableDeclaratorSyntax>();
			var output = new StringBuilderDecompilerOutput();
			decompiler.Decompile(method, output, new DecompilationContext { CancellationToken = token, AsyncMethodBodyDecompilation = false, IsBodyModified = s.Edits.IsBodyModified });
			return Parse("class Type\n{\n" + output.GetText() + "\n}").DescendantNodes().OfType<FieldDeclarationSyntax>().Where(f => f.Parent?.Parent is CompilationUnitSyntax)
				.SelectMany(f => f.Declaration.Variables).Where(v => v.Initializer != null).ToList();
		}

		/// <summary>New fields are only initialized if the constructor that has to do it is compiled, too.</summary>
		static void CheckInitializers(IEnumerable<CallerCode.Member> members, TypeDef type, MethodDef editedMethod) {
			foreach (var member in members.Select(m => m.Syntax)) {
				var property = member as PropertyDeclarationSyntax;
				var name = property != null ? property.Initializer == null ? null : property.Identifier.ValueText : VariablesOf(member).FirstOrDefault(v => v.Initializer != null)?.Identifier.ValueText;
				var modifiers = property?.Modifiers ?? (member as BaseFieldDeclarationSyntax)?.Modifiers ?? default;
				if (name == null || modifiers.Any(SyntaxKind.ConstKeyword))
					continue;
				bool isStatic = modifiers.Any(SyntaxKind.StaticKeyword);
				bool hasStaticConstructor = type.FindStaticConstructor() != null;
				if (editedMethod == null ? isStatic && !hasStaticConstructor : isStatic ? editedMethod.IsStaticConstructor : editedMethod.IsInstanceConstructor)
					continue;
				throw new ToolException("The initializer of '" + name + "' would never run, because it belongs into " + (isStatic ? "the static constructor" : "the constructors") + " of " + Workspace.TypeName(type) +
					". Declare '" + name + "' without an initializer" + (!isStatic ? " and set it with edit_method in '.ctor'."
					: !hasStaticConstructor ? " or add it with add_code first (there the initializer works, too), then edit the method."
					: " and set it with edit_method in '.cctor'."));
			}
		}

		/// <summary>Drops the fields that the other document declares, too.</summary>
		static string RemoveFields(string document, CompilationUnitSyntax other) {
			string PathOf(VariableDeclaratorSyntax v) => string.Join("+", v.Ancestors().OfType<TypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.ValueText + "`" + (t.TypeParameterList?.Parameters.Count ?? 0))) + "::" + v.Identifier.ValueText;
			var declared = new HashSet<string>(other.DescendantNodes().OfType<BaseFieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables).Select(PathOf));
			if (declared.Count == 0)
				return document;
			// dnSpy declares each field on its own. The last one goes first, so that the positions stay valid.
			foreach (var field in Parse(document).DescendantNodes().OfType<BaseFieldDeclarationSyntax>().Where(f => f.Declaration.Variables.All(v => declared.Contains(PathOf(v)))).Reverse())
				document = Replace(document, field.Span, string.Empty);
			return document;
		}

		static IEnumerable<VariableDeclaratorSyntax> VariablesOf(MemberDeclarationSyntax member) => (member as BaseFieldDeclarationSyntax)?.Declaration.Variables ?? Enumerable.Empty<VariableDeclaratorSyntax>();

		static string InsertMembers(string document, TypeDef type, CallerCode caller) {
			CheckInitializers(caller.ParseMembers("Type"), type, null);
			var path = new Stack<TypeDef>();
			for (var t = type; t != null; t = t.DeclaringType)
				path.Push(t);
			SyntaxNode node = Parse(document);
			foreach (var t in path) {
				var name = t.Name.String;
				int arity = t.GenericParameters.Count - (t.DeclaringType?.GenericParameters.Count ?? 0);
				int tick = name.LastIndexOf('`');
				if (tick > 0)
					name = name.Substring(0, tick);
				node = node.DescendantNodes().OfType<TypeDeclarationSyntax>()
					.FirstOrDefault(d => d.Identifier.ValueText == name && (d.TypeParameterList?.Parameters.Count ?? 0) == arity) ??
					throw new ToolException("dnSpy cannot show " + Workspace.TypeName(type) + " as an editable C# type, so nothing can be added to it.");
			}
			int position = ((TypeDeclarationSyntax)node).OpenBraceToken.Span.End;
			return AddUsings(document.Insert(position, caller.Marked), caller);
		}

		static string AddUsings(string document, CallerCode caller) {
			// A directive that is there already would only cause a warning.
			return caller.Usings.Length == 0 ? document : caller.Usings + document;
		}

		static string NameOf(MemberDeclarationSyntax member) {
			switch (member) {
			case MethodDeclarationSyntax m: return m.ExplicitInterfaceSpecifier?.ToString() + m.Identifier.ValueText;
			case ConstructorDeclarationSyntax m: return (m.Modifiers.Any(SyntaxKind.StaticKeyword) ? "static " : string.Empty) + m.Identifier.ValueText;
			case DestructorDeclarationSyntax m: return "~" + m.Identifier.ValueText;
			case OperatorDeclarationSyntax m: return "operator " + m.OperatorToken.ValueText;
			case ConversionOperatorDeclarationSyntax m: return m.ImplicitOrExplicitKeyword.ValueText + " operator " + m.Type;
			case PropertyDeclarationSyntax m: return m.ExplicitInterfaceSpecifier?.ToString() + m.Identifier.ValueText;
			case EventDeclarationSyntax m: return m.ExplicitInterfaceSpecifier?.ToString() + m.Identifier.ValueText;
			case IndexerDeclarationSyntax m: return m.ExplicitInterfaceSpecifier + "this";
			default: return null;
			}
		}

		static SyntaxList<AttributeListSyntax> AttributesOf(MemberDeclarationSyntax member) =>
			member is BaseMethodDeclarationSyntax method ? method.AttributeLists : member is BasePropertyDeclarationSyntax property ? property.AttributeLists : default;

		static int ParameterCount(MemberDeclarationSyntax member) =>
			member is BaseMethodDeclarationSyntax method ? method.ParameterList?.Parameters.Count ?? 0 : member is IndexerDeclarationSyntax indexer ? indexer.ParameterList.Parameters.Count : 0;

		static SyntaxKind AccessorKind(MethodDef method) => method.IsSetter ? SyntaxKind.SetAccessorDeclaration : method.IsAddOn ? SyntaxKind.AddAccessorDeclaration :
			method.IsRemoveOn ? SyntaxKind.RemoveAccessorDeclaration : SyntaxKind.GetAccessorDeclaration;

		static bool HasBody(MemberDeclarationSyntax member, MethodDef method) => member is BaseMethodDeclarationSyntax m ? m.Body != null :
			member is BasePropertyDeclarationSyntax property && property.AccessorList != null && property.AccessorList.Accessors.Any(AccessorKind(method));

		/// <summary>Replaces the body of the method, or of the accessor that the method is.</summary>
		static string ReplaceBody(string document, MemberDeclarationSyntax member, MethodDef method, string body) {
			if (member is BaseMethodDeclarationSyntax m)
				return Replace(document, m.Body.Span, body);
			// The last one goes first, so that the positions stay valid.
			foreach (var accessor in ((BasePropertyDeclarationSyntax)member).AccessorList.Accessors.Reverse()) {
				if (accessor.IsKind(AccessorKind(method)))
					document = Replace(document, accessor.Body?.Span ?? accessor.SemicolonToken.Span, body);
				else if (accessor.Body == null)
					document = Replace(document, accessor.SemicolonToken.Span, "{ throw null; }"); // it was an automatic property; only the edited accessor gets into the module
			}
			return document;
		}

		// ---- references ---------------------------------------------------------------------

		/// <summary>What the compiler gets to see of the loaded assemblies. The images are native memory that has to be released.</summary>
		sealed class References : IDisposable {
			public readonly List<(RawModuleBytes rawData, CompilerMetadataReference mdRef)> Items = new List<(RawModuleBytes, CompilerMetadataReference)>();
			readonly List<Action> cleanup = new List<Action>();

			public ModuleDefMD Own(ModuleDefMD module) {
				cleanup.Add(module.Dispose);
				return module;
			}

			public RawModuleBytes Own(RawModuleBytes image) {
				cleanup.Add(image.Dispose);
				return image;
			}

			public unsafe void Add(RawModuleBytes image, ModuleDef module) {
				var name = module.Assembly.ToAssemblyRef();
				Items.Add((image, module.IsManifestModule ? CompilerMetadataReference.CreateAssemblyReference(image.Pointer, image.Size, name, module.Location)
					: CompilerMetadataReference.CreateModuleReference(image.Pointer, image.Size, name, module.Location)));
			}

			public unsafe IEnumerable<MetadataReference> ToRoslyn() {
				var result = new List<MetadataReference>();
				foreach (var item in Items) {
					var module = ModuleMetadata.CreateFromImage((IntPtr)item.mdRef.Data, item.mdRef.Size);
					result.Add(item.mdRef.IsAssemblyReference ? AssemblyMetadata.Create(module).GetReference(filePath: item.mdRef.Filename) : (MetadataReference)module.GetReference(filePath: item.mdRef.Filename));
				}
				return result;
			}

			public void Dispose() {
				for (int i = cleanup.Count - 1; i >= 0; i--)
					cleanup[i]();
			}
		}

		/// <summary>The module as it is in memory now, including all edits, and the image of a file with exactly this content.</summary>
		unsafe ModuleDef GetCurrent(ModuleDef module, References references, out RawModuleBytes image) {
			if (module is ModuleDefMD original && original.Metadata.PEImage.IsFileImageLayout && !s.Edits.IsEdited(module)) {
				var reader = original.Metadata.PEImage.CreateReader();
				image = references.Own(new NativeMemoryRawModuleBytes((int)reader.Length, true));
				reader.ReadBytes(image.Pointer, image.Size);
				return module;
			}
			var stream = new MemoryStream();
			var options = new ModuleWriterOptions(module) { WritePdb = false, Logger = DummyLogger.NoThrowInstance, MetadataLogger = DummyLogger.NoThrowInstance };
			options.MetadataOptions.Flags |= MetadataFlags.KeepOldMaxStack;
			module.Write(stream, options);
			var bytes = stream.ToArray();
			image = references.Own(new NativeMemoryRawModuleBytes(bytes.Length, true));
			Marshal.Copy(bytes, 0, (IntPtr)image.Pointer, bytes.Length);
			var current = references.Own(ModuleDefMD.Load(bytes, module.Context));
			current.Location = module.Location;
			return current;
		}

		References CreateReferences(ModuleDef module, TypeDef editedType, IAssembly tempAssembly, string[] additional, CancellationToken token) {
			var references = new References();
			try {
				var editedModule = GetCurrent(module, references, out var editedImage);
				if (editedType != null && editedModule != module)
					editedType = editedModule.Types.FirstOrDefault(t => t.Name == editedType.Name && t.Namespace == editedType.Namespace) ?? throw new InvalidOperationException("The type is not in the written module.");

				var modules = new HashSet<ModuleDef>(new MetadataReferenceFinder(editedModule, token).Find(Array.Empty<string>()));
				foreach (var assembly in FindAdditional(editedModule, additional, modules, references))
					modules.UnionWith(assembly.Modules);
				foreach (var m in modules) {
					token.ThrowIfCancellationRequested();
					var image = editedImage;
					var current = m == editedModule ? m : GetCurrent(m, references, out image);
					// Takes the edited type out of its module and lets the compiled code use internal members.
					if (!new ModulePatcher(image, true, tempAssembly, editedModule, editedType).Patch(current, out var patched))
						continue;
					if (patched != image)
						references.Own(patched);
					references.Add(patched, current);
				}
				return references;
			}
			catch (Exception) {
				references.Dispose();
				throw;
			}
		}

		// Assemblies that code commonly needs, but that a module only references when it uses them already.
		static readonly string[] commonFramework = { "System", "System.Core" };
		static readonly string[] commonCore = {
			"System.Runtime", "System.Runtime.Extensions", "System.Collections", "System.Collections.Concurrent", "System.Linq", "System.Console", "System.Diagnostics.Debug", "System.Diagnostics.Process",
			"System.IO.FileSystem", "System.Text.RegularExpressions", "System.Threading", "System.Memory", "System.Net.Http", "System.Net.Primitives",
		};
		static readonly string[] frameworkKeys = { "b77a5c561934e089", "b03f5f7f11d50a3a", "31bf3856ad364e35", "cc7b13ffcd2ddd51", "7cec85d7bea7798e" };

		IEnumerable<AssemblyDef> FindAdditional(ModuleDef module, string[] requested, HashSet<ModuleDef> present, References references) {
			var result = new List<AssemblyDef>();
			var names = new HashSet<string>(present.Select(m => m.Assembly?.Name.String).Where(n => n != null), StringComparer.OrdinalIgnoreCase);
			foreach (var request in (requested ?? Array.Empty<string>()).Select(r => r?.Trim().Trim('"')).Where(r => !string.IsNullOrEmpty(r))) {
				if (request.IndexOfAny(new[] { '\\', '/' }) >= 0) {
					if (!File.Exists(request))
						throw new ToolException("Reference not found: " + request);
					var loaded = references.Own(ModuleDefMD.Load(request, module.Context));
					if (loaded.Assembly != null && names.Add(loaded.Assembly.Name))
						result.Add(loaded.Assembly);
					continue;
				}
				var name = request.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? request.Substring(0, request.Length - 4) : request;
				if (names.Contains(name))
					continue;
				result.Add(Resolve(module, name) ?? throw new ToolException("The reference '" + request + "' was not found. Give the full path of the file."));
				names.Add(name);
			}
			foreach (var name in module.GetAssemblyRefs().Any(r => r.Name == "mscorlib") ? commonFramework : commonCore) {
				if (!names.Contains(name) && Resolve(module, name) is AssemblyDef assembly)
					result.Add(assembly);
			}
			return result;
		}

		AssemblyDef Resolve(ModuleDef module, string name) {
			var loaded = s.Workspace.AllModules().Select(m => m.Module.Assembly).FirstOrDefault(a => a != null && string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
			if (loaded != null)
				return loaded;
			var version = module.CorLibTypes.AssemblyRef.Version;
			foreach (var key in frameworkKeys) {
				var assembly = module.Context.AssemblyResolver.Resolve(new AssemblyNameInfo(name + ", Version=" + version + ", Culture=neutral, PublicKeyToken=" + key), module);
				if (assembly != null) {
					s.Workspace.AddLibrary(assembly);
					return assembly;
				}
			}
			return null;
		}

		// ---- compiling ----------------------------------------------------------------------

		static Platform GetPlatform(ModuleDef module) {
			switch (PlatformHelper.GetPlatform(module)) {
			case TargetPlatform.X86: return Platform.X86;
			case TargetPlatform.X64: return Platform.X64;
			case TargetPlatform.Itanium: return Platform.Itanium;
			case TargetPlatform.Arm: case TargetPlatform.Arm64: return Platform.Arm;
			default: return Platform.AnyCpu;
			}
		}

		CompiledCode Compile(ModuleDef module, TypeDef editedType, Document[] documents, CallerCode caller, string[] additional, Action<ModuleImporter, byte[], DebugFileResult> import, CancellationToken token) {
			if (module.Assembly == null)
				throw new ToolException(Workspace.Label(module) + " is a module without an assembly; C# cannot be compiled into it.");
			var tempAssembly = new AssemblyNameInfo { HashAlgId = AssemblyHashAlgorithm.SHA1, Version = new Version(0, 0, 0, 0), Name = Guid.NewGuid().ToString(), Culture = string.Empty };
			var options = new CSharpCompilationOptions(OutputKind.NetModule, optimizationLevel: OptimizationLevel.Release, allowUnsafe: true, platform: GetPlatform(module),
				assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default, metadataImportOptions: MetadataImportOptions.All);
			if (!PublicKeyBase.IsNullOrEmpty2(module.Assembly?.PublicKeyOrToken)) {
				// The internals of a signed assembly are only visible to signed ones. Any key does: it is gone after the import.
				var key = typeof(ModuleDef).Assembly.GetName().GetPublicKey();
				tempAssembly.PublicKeyOrToken = new PublicKey(key);
				tempAssembly.Attributes |= dnlib.DotNet.AssemblyAttributes.PublicKey;
				options = options.WithCryptoPublicKey(System.Collections.Immutable.ImmutableArray.Create(key)).WithDelaySign(true);
			}

			using (var references = CreateReferences(module, editedType, tempAssembly, additional, token)) {
				var trees = documents.Select(d => CSharpSyntaxTree.ParseText(d.Text, parseOptions, d.Name, Encoding.UTF8));
				var compilation = CSharpCompilation.Create(tempAssembly.Name, trees, references.ToRoslyn(), options);
				var image = Emit(compilation, out var symbols, out var diagnostics, token);
				if (image == null) // without the attributes for unsafe code, which not every framework has
					image = Emit(compilation.WithOptions(options.WithAllowUnsafe(false)), out symbols, out _, token);
				if (image == null)
					throw new ToolException(DescribeErrors(diagnostics, documents, caller));

				using (var resolver = new ModuleImporterAssemblyResolver(references.Items.ToArray())) {
					var importer = new ModuleImporter(module, resolver);
					try {
						s.UI(() => import(importer, image, new DebugFileResult(DebugFileFormat.PortablePdb, symbols)));
					}
					catch (ModuleImporterAbortedException) {
					}
					var problems = importer.Diagnostics.Where(d => d.Severity == CompilerDiagnosticSeverity.Error).Select(d => d.Description).ToList();
					if (problems.Count > 0)
						throw new ToolException("The code compiles, but dnSpy could not merge it into the module:\n  " + string.Join("\n  ", problems.Take(MaxErrors)));
					return new CompiledCode { Importer = importer, Changes = Describe(importer) };
				}
			}
		}

		static byte[] Emit(Compilation compilation, out byte[] symbols, out IEnumerable<Diagnostic> diagnostics, CancellationToken token) {
			using (var image = new MemoryStream())
			using (var pdb = new MemoryStream()) {
				var result = compilation.Emit(image, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb), cancellationToken: token);
				diagnostics = result.Diagnostics;
				symbols = result.Success ? pdb.ToArray() : null;
				return result.Success ? image.ToArray() : null;
			}
		}

		static string DescribeErrors(IEnumerable<Diagnostic> diagnostics, Document[] documents, CallerCode caller) {
			var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
			var own = errors.Where(d => d.Location.GetMappedLineSpan().Path == CodeName).ToList();
			var sb = new StringBuilder("The code does not compile; nothing was changed.\n");
			foreach (var error in (own.Count > 0 ? own : errors).Take(MaxErrors)) {
				var span = error.Location.GetMappedLineSpan();
				int line = span.StartLinePosition.Line;
				string text = null;
				if (span.Path == CodeName) {
					sb.Append("line ").Append(line + 1);
					text = line < caller.Lines.Length ? caller.Lines[line] : null;
				}
				else if (error.Location.IsInSource) {
					sb.Append("in dnSpy's outline of the ").Append(span.Path == "types" ? "code" : "type");
					text = error.Location.SourceTree.GetText().Lines[error.Location.GetLineSpan().StartLinePosition.Line].ToString();
				}
				else
					sb.Append("compiler");
				sb.Append(": ").Append(error.Id).Append(": ").Append(error.GetMessage(CultureInfo.InvariantCulture)).Append('\n');
				if (!string.IsNullOrWhiteSpace(text))
					sb.Append("    ").Append(text.Trim()).Append('\n');
			}
			if (own.Count > MaxErrors)
				sb.Append("… and ").Append(own.Count - MaxErrors).Append(" more error(s)\n");
			if (caller.Body.Contains("k__BackingField"))
				sb.Append("C# has no name for the field behind an automatic property: use patch_il for code that needs it.\n");
			if (own.Any(e => e.Id == "CS0234" || e.Id == "CS0246" || e.Id == "CS0012" || e.Id == "CS1069"))
				sb.Append("Types of an assembly that the module does not use yet need its name in 'references', e.g. [\"System.Text.Json\"].\n");
			if (own.Any(e => e.Id == "CS0122"))
				sb.Append("Private members can only be used by code of their own type: edit a method of that type, or give it an internal helper with add_code (type=...).\n");
			if (errors.Any(e => e.Id == "CS0111" || e.Id == "CS0102"))
				sb.Append("Your code declares something that exists already. edit_method replaces one method per call, add_code only adds.");
			else if (own.Count == 0)
				sb.Append("The errors are not in your code. Either it declares the method differently (another return type, modifiers or name), or other members of this type cannot be expressed in valid C#, " +
					"which is typical for obfuscated code; rename_members often helps. Alternatively put your code into a new type with add_code, without 'type', and call it from the method with patch_il.");
			return sb.ToString().TrimEnd();
		}

		// ---- result -------------------------------------------------------------------------

		List<string> Describe(ModuleImporter importer) {
			var lines = new List<string>();
			foreach (var type in importer.NewNonNestedTypes)
				lines.Add("+ type " + Workspace.TypeName(type.TargetType));
			foreach (var type in importer.MergedNonNestedTypes)
				Describe(type, lines);
			return lines;
		}

		/// <summary>The members and strings a body uses. A comparison shows, for example, when a missing cast selects another overload.</summary>
		List<string> GetOperands(dnlib.DotNet.Emit.MethodBody body) =>
			(body as dnlib.DotNet.Emit.CilBody)?.Instructions.Select(i => i.Operand is string text ? Fmt.Literal(text, 60) : i.Operand is IMemberRef member && !member.IsType ? Fmt.FullSignature(s, member, (member as IMethod)?.ResolveMethodDef()) : null)
				.Where(o => o != null).Distinct().ToList() ?? new List<string>();

		static void AddOperands(string title, IEnumerable<string> operands, List<string> lines) {
			var list = operands.ToList();
			if (list.Count > 0)
				lines.Add(title + string.Join(", ", list.Take(10)) + (list.Count > 10 ? ", … (" + (list.Count - 10) + " more)" : string.Empty));
		}

		void Describe(MergedImportedType type, List<string> lines) {
			var name = Workspace.TypeName(type.TargetType);
			foreach (var method in type.EditedMethods) {
				lines.Add("~ " + Fmt.FullSignature(s, method.OriginalMethod));
				var before = GetOperands(method.OriginalMethod.Body);
				var after = GetOperands(method.NewBody);
				AddOperands("  no longer uses: ", before.Except(after), lines);
				AddOperands("  now also uses: ", after.Except(before), lines);
			}
			foreach (var field in type.NewFields)
				lines.Add("+ field " + name + "::" + field.Name);
			foreach (var property in type.NewProperties)
				lines.Add("+ property " + name + "::" + property.Name);
			foreach (var ev in type.NewEvents)
				lines.Add("+ event " + name + "::" + ev.Name);
			foreach (var method in type.NewMethods.Where(m => !m.IsSpecialName || m.IsConstructor))
				lines.Add("+ method " + name + "::" + method.Name);
			foreach (var nested in type.NewOrExistingNestedTypes) {
				if (nested is MergedImportedType merged)
					Describe(merged, lines);
				else
					lines.Add("+ type " + name + "+" + nested.TargetType.Name);
			}
		}
	}
}
