using System;
using System.IO;
using System.Runtime.InteropServices;

namespace DnSpyMcp.Bridge {
	/// <summary>
	/// MCP clients may start servers with a reduced environment: Codex, for example, passes on only a fixed list of
	/// variables. dnSpy inherits the environment of this process, and WPF does not even start without 'windir'.
	/// So the variables that are missing (never the ones that are set) are filled in from the user's normal environment.
	/// </summary>
	static class EnvironmentRepair {
		public static void Run() {
			// These first: the definitions of the others refer to them ("%SystemDrive%\ProgramData"), and Windows expands that with
			// the environment of this process. Unexpanded, the shell would create a folder named %SystemDrive% where we are.
			var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
			SetIfMissing("SystemRoot", windows);
			SetIfMissing("windir", windows);
			SetIfMissing("SystemDrive", Path.GetPathRoot(windows)?.TrimEnd('\\'));
			try {
				FillIn();
			}
			catch (Exception) {
				// the essentials are there
			}
		}

		static void SetIfMissing(string name, string value) {
			if (!string.IsNullOrEmpty(value) && Environment.GetEnvironmentVariable(name) == null)
				Environment.SetEnvironmentVariable(name, value);
		}

		static void FillIn() {
			if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY | TOKEN_DUPLICATE, out var token))
				return;
			var block = IntPtr.Zero;
			try {
				if (!CreateEnvironmentBlock(out block, token, false))
					return;
				// "NAME=value\0NAME=value\0\0"; names of hidden per-drive variables start with '='
				var position = block;
				while (true) {
					var entry = Marshal.PtrToStringUni(position);
					if (string.IsNullOrEmpty(entry))
						break;
					position += (entry.Length + 1) * 2;
					int equals = entry.IndexOf('=');
					if (equals > 0)
						SetIfMissing(entry.Substring(0, equals), entry.Substring(equals + 1));
				}
			}
			finally {
				if (block != IntPtr.Zero)
					DestroyEnvironmentBlock(block);
				CloseHandle(token);
			}
		}

		const uint TOKEN_DUPLICATE = 0x0002, TOKEN_QUERY = 0x0008;

		[DllImport("kernel32.dll")]
		static extern IntPtr GetCurrentProcess();
		[DllImport("kernel32.dll")]
		static extern bool CloseHandle(IntPtr handle);
		[DllImport("advapi32.dll", SetLastError = true)]
		static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
		[DllImport("userenv.dll", SetLastError = true)]
		static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, bool inherit);
		[DllImport("userenv.dll", SetLastError = true)]
		static extern bool DestroyEnvironmentBlock(IntPtr environment);
	}
}
