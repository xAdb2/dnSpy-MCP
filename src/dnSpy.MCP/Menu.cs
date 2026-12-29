using System;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using dnSpy.Contracts.Menus;

namespace DnSpyMcp {
	// A top-level "MCP" menu in dnSpy's menu bar (just before Help), with items to control the server and connect clients.
	[ExportMenu(OwnerGuid = MenuConstants.APP_MENU_GUID, Guid = McpMenu.MenuGuid, Order = 1000500, Header = "_MCP")]
	sealed class McpMenu : IMenu {
		public const string MenuGuid = "B9E3F7A2-0C41-4E8E-9D2B-7F2A1C3D5E60";
		public const string GroupServer = "0,1B4D2A6E-3C51-4A9D-8E2F-5C1A7B9D0E31";
		public const string GroupConnect = "1000,2C5E3B7F-4D62-4BAE-9F30-6D2B8C0E1F42";
		public const string GroupToggles = "2000,3D6F4C80-5E73-4CBF-A041-7E3C9D1F2053";
		public const string GroupMisc = "3000,4E705D91-6F84-4DC0-B152-8F4D0E203164";
	}

	abstract class McpMenuItem : MenuItemBase {
		protected readonly Services S;
		protected McpMenuItem(Services s) => S = s;

		/// <summary>Copies text to the clipboard and tells the user, from the UI thread the menu click runs on.</summary>
		protected void Clipboard(string text, string message) {
			try {
				System.Windows.Clipboard.SetText(text);
				System.Windows.MessageBox.Show(S.AppWindow.MainWindow, message, ProductInfo.DisplayName,
					System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
			}
			catch (Exception ex) {
				S.Log("Clipboard copy failed: " + ex.Message);
				S.ShowLog();
			}
		}
	}

	[ExportMenuItem(OwnerGuid = McpMenu.MenuGuid, Group = McpMenu.GroupServer, Order = 0)]
	sealed class ServerStatusMenuItem : McpMenuItem {
		[ImportingConstructor] public ServerStatusMenuItem(Services s) : base(s) { }
		public override bool IsEnabled(IMenuItemContext context) => false;
		public override string GetHeader(IMenuItemContext context) =>
			S.IsServerRunning ? "Server running at " + S.ServerUrl : S.LastStartError != null ? "Server stopped (" + S.LastStartError + ")" : "Server stopped";
		public override void Execute(IMenuItemContext context) { }
	}

	[ExportMenuItem(OwnerGuid = McpMenu.MenuGuid, Group = McpMenu.GroupServer, Order = 10)]
	sealed class ToggleServerMenuItem : McpMenuItem {
		[ImportingConstructor] public ToggleServerMenuItem(Services s) : base(s) { }
		public override string GetHeader(IMenuItemContext context) => S.IsServerRunning ? "Stop Server" : "Start Server";
		public override void Execute(IMenuItemContext context) => S.SetEnabled(!S.IsServerRunning);
	}

	[ExportMenuItem(OwnerGuid = McpMenu.MenuGuid, Group = McpMenu.GroupConnect, Order = 0, Header = "Copy Claude Code command")]
	sealed class CopyClaudeMenuItem : McpMenuItem {
		[ImportingConstructor] public CopyClaudeMenuItem(Services s) : base(s) { }
		public override bool IsEnabled(IMenuItemContext context) => S.BridgeExePath != null;
		public override void Execute(IMenuItemContext context) {
			var exe = S.BridgeExePath;
			if (exe == null) {
				S.ShowLog();
				return;
			}
			Clipboard(ProductInfo.GetClaudeCommand(exe),
				"A Claude Code command was copied to the clipboard. Paste it into a terminal to connect Claude Code to dnSpy.");
		}
	}

	[ExportMenuItem(OwnerGuid = McpMenu.MenuGuid, Group = McpMenu.GroupConnect, Order = 10, Header = "Copy Codex config (TOML)")]
	sealed class CopyCodexMenuItem : McpMenuItem {
		[ImportingConstructor] public CopyCodexMenuItem(Services s) : base(s) { }
		public override bool IsEnabled(IMenuItemContext context) => S.BridgeExePath != null;
		public override void Execute(IMenuItemContext context) {
			var exe = S.BridgeExePath;
			if (exe == null) {
				S.ShowLog();
				return;
			}
			Clipboard(ProductInfo.GetCodexTable(exe), "A Codex MCP server entry was copied to the clipboard. Add it to ~/.codex/config.toml to connect Codex to dnSpy.");
		}
	}

	[ExportMenuItem(OwnerGuid = McpMenu.MenuGuid, Group = McpMenu.GroupConnect, Order = 20, Header = "Show Log")]
	sealed class ShowLogMenuItem : McpMenuItem {
		[ImportingConstructor] public ShowLogMenuItem(Services s) : base(s) { }
		public override void Execute(IMenuItemContext context) => S.ShowLog();
	}

	[ExportMenuItem(OwnerGuid = McpMenu.MenuGuid, Group = McpMenu.GroupToggles, Order = 0, Header = "Allow Editing Tools")]
	sealed class AllowEditMenuItem : McpMenuItem {
		[ImportingConstructor] public AllowEditMenuItem(Services s) : base(s) { }
		public override bool IsChecked(IMenuItemContext context) => S.Config.AllowEdit;
		public override void Execute(IMenuItemContext context) {
			S.Config.AllowEdit = !S.Config.AllowEdit;
			S.SaveConfig();
		}
	}

	[ExportMenuItem(OwnerGuid = McpMenu.MenuGuid, Group = McpMenu.GroupToggles, Order = 10, Header = "Allow Debugger Tools")]
	sealed class AllowDebugMenuItem : McpMenuItem {
		[ImportingConstructor] public AllowDebugMenuItem(Services s) : base(s) { }
		public override bool IsChecked(IMenuItemContext context) => S.Config.AllowDebug;
		public override void Execute(IMenuItemContext context) {
			S.Config.AllowDebug = !S.Config.AllowDebug;
			S.SaveConfig();
		}
	}

	[ExportMenuItem(OwnerGuid = McpMenu.MenuGuid, Group = McpMenu.GroupMisc, Order = 0, Header = "Open Config Folder")]
	sealed class OpenConfigFolderMenuItem : McpMenuItem {
		[ImportingConstructor] public OpenConfigFolderMenuItem(Services s) : base(s) { }
		public override void Execute(IMenuItemContext context) {
			try {
				var dir = McpPaths.HomeDir;
				Directory.CreateDirectory(dir);
				Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
			}
			catch (Exception ex) {
				S.Log("Open config folder failed: " + ex.Message);
				S.ShowLog();
			}
		}
	}
}
