using System;
using System.IO;
using System.Linq;
using System.Text;
using DnSpyMcp.Core;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Tools {
	[ToolOrder(35)]
	sealed class ExportTools : ToolSet {
		/// <summary>Shorter than the time after which clients give up on a call (60 seconds in Codex).</summary>
		static readonly TimeSpan maxWait = TimeSpan.FromSeconds(45);

		[McpTool("export_project", "Decompiles a whole assembly into a folder: a source file per type, the resources (string tables also as .resources.txt) and a project file. The best way to read or search a lot of code, because your own file tools work on the result. Renames and edits made in dnSpy are included. Large assemblies take minutes: the export continues in the background, and calling the tool again with the same arguments waits for the rest.",
			Title = "Export to a project", Kind = ToolKind.Edit)]
		string ExportProject(
			[Desc("Absolute path of a folder. The files go into a new folder in it, with the name of the assembly.")] string outputDirectory,
			[Desc("Assembly to export. Optional when unambiguous.")] string assembly = null,
			[Desc("csharp (default) or vb.")] string language = null,
			[Desc("Stop the running export to this folder instead. Default false.")] bool cancel = false,
			ToolContext context = null) {
			var module = S.Workspace.GetModule(assembly);
			var decompiler = S.Workspace.GetDecompiler(language);
			if (decompiler.ProjectFileExtension == null)
				throw new ToolException("Projects can only be exported as csharp or vb.");
			string folder;
			try {
				if (string.IsNullOrWhiteSpace(outputDirectory))
					throw new ArgumentException("it is empty");
				folder = Path.Combine(Path.GetFullPath(Environment.ExpandEnvironmentVariables(outputDirectory.Trim().Trim('"'))), ProjectExport.GetFolderName(module));
			}
			catch (Exception ex) {
				throw new ToolException("Invalid output directory '" + outputDirectory + "': " + ex.Message);
			}

			var export = S.Exports.Find(folder);
			if (cancel) {
				if (export == null || !export.IsRunning)
					return "No export to " + folder + " is running.";
				export.Cancel();
				WaitFor(export, context);
				return "Stopped after " + export.Done + " of " + export.Total + " files. What was written is still in " + folder + ".";
			}
			if (export == null || !export.IsRunning) {
				bool used = File.Exists(folder) || Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any();
				if (used && (export == null || export.ProjectFile == null || export.Module != module || export.Decompiler != decompiler))
					throw new ToolException("'" + folder + "' exists already and nothing in it is replaced. Choose another output_directory.");
				if (!used)
					export = S.Exports.Start(S, module, decompiler, folder);
			}

			if (!WaitFor(export, context))
				return "Still exporting " + Workspace.Label(module) + ": " + export.Done + " of " + (export.Total == 0 ? "?" : export.Total.ToString()) + " files are done. Call export_project again with the same arguments to wait for the rest; the finished files in " + folder + " can be read already.";
			if (export.Task.IsCanceled || export.Task.Exception?.InnerException is OperationCanceledException)
				return "The export was stopped after " + export.Done + " of " + export.Total + " files.";
			if (export.Task.Exception != null)
				throw new ToolException("The export failed: " + export.Task.Exception.InnerException.Message);
			return Describe(export);
		}

		static bool WaitFor(ProjectExport export, ToolContext context) {
			// Meanwhile other tools can read everything; those that edit refuse to touch the exported module.
			context.ReleaseModel();
			try {
				return export.Task.Wait((int)maxWait.TotalMilliseconds, context.Cancellation);
			}
			catch (AggregateException) {
				return true;
			}
		}

		string Describe(ProjectExport export) {
			var files = new DirectoryInfo(export.Folder).GetFiles("*", SearchOption.AllDirectories);
			var extension = export.Decompiler.FileExtension;
			int source = files.Count(f => f.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase));
			var sb = new StringBuilder();
			sb.Append("Exported ").Append(Workspace.Label(export.Module)).Append(" to ").Append(export.Folder).Append('\n');
			sb.Append(source).Append(' ').Append(extension).Append(" files and ").Append(files.Length - source).Append(" other files, ").Append(Fmt.Size(files.Sum(f => f.Length)))
				.Append(" in total; project file: ").Append(Path.GetFileName(export.ProjectFile)).Append('\n');
			var problems = export.Problems;
			if (problems.Length > 0) {
				sb.Append(problems.Length).Append(" problem(s):\n");
				foreach (var problem in problems.Take(10))
					sb.Append("  - ").Append(problem).Append('\n');
			}
			if (export.EditVersion != S.Edits.Version)
				sb.Append("Something was edited in dnSpy since then. Export to another folder to get the current state.\n");
			sb.Append("Read and search the files with your own tools. Types and namespaces lead back to dnSpy; the files do not follow later edits.");
			return sb.ToString();
		}
	}
}
