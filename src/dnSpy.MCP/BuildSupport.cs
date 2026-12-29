using System;
using System.IO;
using System.Text;
using DnSpyMcp.Mcp;

namespace DnSpyMcp {
	/// <summary>
	/// Entry points used by build.ps1 (through mcpbuild's -invoke). They only need reflection over this
	/// assembly, not a running dnSpy.
	/// </summary>
	public static class BuildSupport {
		/// <summary>Writes the tools/list payload to args[0]; the stdio bridge embeds it so it can list tools while dnSpy is closed.</summary>
		public static int ExportManifest(string[] args) {
			if (args.Length < 1) {
				Console.Error.WriteLine("usage: ExportManifest <output.json>");
				return 2;
			}
			var tools = ToolRegistry.Discover(typeof(BuildSupport).Assembly);
			var json = ToolRegistry.ExportManifest(tools);
			File.WriteAllText(args[0], json, new UTF8Encoding(false));
			Console.WriteLine("manifest: " + tools.Count + " tools, " + json.Length + " chars -> " + args[0]);
			return 0;
		}
	}
}
