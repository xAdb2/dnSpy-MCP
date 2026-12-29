using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using dnlib.DotNet;
using dnlib.DotNet.Resources;
using dnlib.IO;
using dnSpy.Contracts.Decompiler;
using dnSpy.Decompiler;
using dnSpy.Decompiler.MSBuild;
using DnSpyMcp.Mcp;
using DnSpyMcp.Tools;

namespace DnSpyMcp.Core {
	/// <summary>
	/// Decompiles a module to a project folder, in the background because large ones take minutes. Uses the classes behind
	/// dnSpy's "Export to Project", but checks where the files go before any of them is written.
	/// </summary>
	sealed class ProjectExport : IMSBuildProjectWriterLogger {
		readonly CancellationTokenSource cancellation = new CancellationTokenSource();
		readonly List<string> problems = new List<string>();
		readonly Services s;
		int done, total;

		public ModuleDef Module { get; }
		public IDecompiler Decompiler { get; }
		public string Folder { get; }
		/// <summary>State of all edits when the export was started.</summary>
		public int EditVersion { get; }
		public Task Task { get; }
		public string ProjectFile { get; private set; }

		public bool IsRunning => !Task.IsCompleted;
		public int Done => Volatile.Read(ref done);
		public int Total => Volatile.Read(ref total);

		public string[] Problems {
			get {
				lock (problems)
					return problems.ToArray();
			}
		}

		public ProjectExport(Services s, ModuleDef module, IDecompiler decompiler, string folder) {
			this.s = s;
			Module = module;
			Decompiler = decompiler;
			Folder = folder;
			EditVersion = s.Edits.Version;
			Task = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
		}

		public void Cancel() => cancellation.Cancel();

		public void Error(string message) {
			lock (problems)
				problems.Add(message);
		}

		/// <summary>The name of the folder for a module: that of the assembly, made harmless.</summary>
		public static string GetFolderName(ModuleDef module) {
			var name = module.Assembly != null && module.IsManifestModule ? module.Assembly.Name.String : Path.GetFileNameWithoutExtension(module.Name);
			name = FilenameUtils.CleanName(name ?? string.Empty).Trim('.', ' ');
			return name.Length == 0 ? "assembly" : name.Length > 60 ? name.Substring(0, 60).TrimEnd('.', ' ') : name;
		}

		void Run() {
			var token = cancellation.Token;
			var context = new DecompilationContext {
				CancellationToken = token,
				AsyncMethodBodyDecompilation = false,
				GetDisableAssemblyLoad = () => s.Documents.DisableAssemblyLoad(),
				IsBodyModified = s.Edits.IsBodyModified,
			};
			// dnSpy has no .resx files here (CreateResX does nothing on .NET Core). That is good: writing them would create the objects
			// serialized in the resources of a possibly malicious file.
			var options = new ProjectModuleOptions(Module, Decompiler, context) { DontReferenceStdLib = Module.Assembly.IsCorLib(), UnpackResources = true, DecompileXaml = true };
			// The entries of a WPF resource file become files with the paths they have as names. A crafted name must not lead out of the folder.
			var suspicious = GetWpfResourceNames().FirstOrDefault(n => n.Split('/', '\\').Any(part => part.Trim().Trim('.').Length == 0 && part.Contains("..")));
			if (suspicious != null) {
				options.UnpackResources = false;
				Error("The name of the resource '" + suspicious + "' points out of the folder. The resource files were not unpacked because of that.");
			}
			var baml = s.TryGetService<IBamlDecompiler>();
			if (baml != null) {
				var bamlOptions = BamlDecompilerOptions.Create(Decompiler);
				options.DecompileBaml = (module, data, cancel, stream) => baml.Decompile(module, data, cancel, bamlOptions, stream, new XamlOutputOptions());
			}

			using (var satellites = new SatelliteAssemblyFinder()) {
				var project = new Project(options, Folder, satellites, writer => new TextWriterDecompilerOutput(writer));
				var job = new DecompileContext(token, this);
				project.CreateProjectFiles(job);
				var jobs = project.GetJobs().ToArray();
				var root = Path.GetFullPath(Folder) + Path.DirectorySeparatorChar;
				foreach (var file in jobs.OfType<IFileJob>()) {
					if (!Path.GetFullPath(file.Filename).StartsWith(root, StringComparison.OrdinalIgnoreCase))
						throw new ToolException("The file '" + file.Filename + "' would be outside of the folder. Nothing was exported.");
				}
				Volatile.Write(ref total, jobs.Length + 1);

				// One processor stays free for dnSpy's window and this server.
				Parallel.ForEach(jobs, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) }, j => {
					try {
						j.Create(job);
					}
					catch (Exception ex) when (!(ex is OperationCanceledException)) {
						Error(((j as IFileJob)?.Filename ?? j.Description) + ": " + ex.Message);
					}
					Interlocked.Increment(ref done);
				});
				foreach (var file in project.Files.OfType<RawEmbeddedResourceProjectFile>())
					WriteResourceText(file.Filename);
				new ProjectWriter(project, ProjectVersion.VS2019, new List<Project> { project }, new List<string>()).Write();
				ProjectFile = project.Filename;
				Interlocked.Increment(ref done);
			}
		}

		/// <summary>The project needs the binary form of string tables; a text file next to it makes them readable and searchable.</summary>
		void WriteResourceText(string file) {
			if (!file.EndsWith(".resources", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
				return;
			var set = MetadataTools.TryReadResourceSet(Module, ByteArrayDataReaderFactory.CreateReader(File.ReadAllBytes(file)));
			if (set != null)
				File.WriteAllLines(file + ".txt", set.ResourceElements.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Select(e => e.Name + ": " + MetadataTools.DescribeEntry(e, int.MaxValue)));
		}

		IEnumerable<string> GetWpfResourceNames() {
			foreach (var resource in Module.Resources.OfType<EmbeddedResource>().Where(r => r.Name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))) {
				ResourceElementSet set;
				try {
					set = ResourceReader.Read(Module, resource.CreateReader());
				}
				catch (Exception) {
					continue; // not a resource file; it is not unpacked either
				}
				foreach (var element in set.ResourceElements)
					yield return Uri.UnescapeDataString(element.Name);
			}
		}
	}

	/// <summary>All exports of this session.</summary>
	sealed class ProjectExports {
		readonly Dictionary<string, ProjectExport> exports = new Dictionary<string, ProjectExport>(StringComparer.OrdinalIgnoreCase);

		public ProjectExport Find(string folder) {
			lock (exports)
				return exports.TryGetValue(folder, out var export) ? export : null;
		}

		public ProjectExport Start(Services s, ModuleDef module, IDecompiler decompiler, string folder) {
			lock (exports)
				return exports[folder] = new ProjectExport(s, module, decompiler, folder);
		}

		/// <summary>Modules must not change while they are decompiled.</summary>
		/// <param name="module">null: any module</param>
		public void ThrowIfRunning(ModuleDef module) {
			ProjectExport running;
			lock (exports)
				running = exports.Values.FirstOrDefault(e => e.IsRunning && (module == null || e.Module == module));
			if (running != null)
				throw new ToolException(Workspace.Label(running.Module) + " is still being exported to " + running.Folder + " (" + running.Done + " of " + running.Total + " files). Wait for it with export_project, or stop it with cancel=true.");
		}
	}
}
