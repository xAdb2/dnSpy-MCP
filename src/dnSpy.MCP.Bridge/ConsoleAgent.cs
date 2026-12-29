// Hidden helper mode of dnspy-mcp.exe:  dnspy-mcp.exe --console-agent <pid>
//
// A program that runs under dnSpy's debugger has its own console window. The extension starts this helper to read
// that window and to type into it. It is a separate process because a process can be attached to only one console and
// closing the console window ends every attached process: that must never be dnSpy itself.
//
// Protocol, one line per message over the redirected stdin/stdout:
//   (start)          -> "ok"  or  "err <message>" (then the helper exits)
//   read             -> "ok <base64 of the UTF-8 text>"
//   write <base64>   -> "ok"
//   end of input     -> the helper exits, which also lets the console window of a finished program close
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DnSpyMcp.Bridge {
	static class ConsoleAgent {
		const int MaxRows = 3000;

		public static int Run(int pid) {
			// Taken before the console is switched: they are pipes to dnSpy and stay valid afterwards.
			var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
			var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

			var error = Attach(pid);
			if (error != null) {
				output.WriteLine("err " + error);
				return 1;
			}
			output.WriteLine("ok");

			string line;
			while ((line = input.ReadLine()) != null) {
				string reply;
				try {
					if (line == "read")
						reply = "ok " + Convert.ToBase64String(Encoding.UTF8.GetBytes(ReadScreen()));
					else if (line.StartsWith("write ", StringComparison.Ordinal)) {
						Type(Encoding.UTF8.GetString(Convert.FromBase64String(line.Substring(6))));
						reply = "ok";
					}
					else
						reply = "err unknown command";
				}
				catch (Exception ex) {
					reply = "err " + ex.Message.Replace('\r', ' ').Replace('\n', ' ');
				}
				output.WriteLine(reply);
			}
			return 0;
		}

		static string Attach(int pid) {
			// Ctrl+C pressed in that window is meant for the program, not for this helper.
			SetConsoleCtrlHandler(IntPtr.Zero, true);
			FreeConsole();
			// The console is created while the program initializes, so it may not be there in the first moment.
			for (int attempt = 0; ; attempt++) {
				if (AttachConsole((uint)pid)) {
					KeepScrollback();
					return null;
				}
				int code = Marshal.GetLastWin32Error();
				if (attempt >= 60 || code == ERROR_ACCESS_DENIED || code == ERROR_INVALID_PARAMETER) {
					if (code == ERROR_INVALID_HANDLE)
						return "the program has no console window";
					if (code == ERROR_INVALID_PARAMETER)
						return "the program is not running";
					return new Win32Exception(code).Message;
				}
				Thread.Sleep(50);
			}
		}

		/// <summary>Windows Terminal gives a program a buffer that is only as tall as the window, so whatever scrolls away could not be read any more.</summary>
		static void KeepScrollback() {
			try {
				var handle = Open("CONOUT$");
				try {
					if (GetConsoleScreenBufferInfo(handle, out var info) && info.Size.Y < 1000)
						SetConsoleScreenBufferSize(handle, new COORD { X = info.Size.X, Y = MaxRows });
				}
				finally {
					CloseHandle(handle);
				}
			}
			catch (Win32Exception) {
				// only the last screenful will be available
			}
		}

		// ---- output -------------------------------------------------------------------------

		static IntPtr Open(string name) {
			var handle = CreateFile(name, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
			if (handle == INVALID_HANDLE_VALUE)
				throw new Win32Exception(Marshal.GetLastWin32Error());
			return handle;
		}

		static string ReadScreen() {
			var handle = Open("CONOUT$");
			try {
				if (!GetConsoleScreenBufferInfo(handle, out var info))
					throw new Win32Exception(Marshal.GetLastWin32Error());
				int width = info.Size.X;
				// Everything up to the cursor, plus whatever a full-screen program drew below it.
				int last = Math.Max(info.CursorPosition.Y, info.Window.Bottom);
				int first = Math.Max(0, last + 1 - MaxRows);

				var text = new StringBuilder();
				var row = new StringBuilder(width);
				// One ReadConsoleOutput call must stay well below 64 KB.
				int rowsPerCall = Math.Max(1, 32 * 1024 / (width * 4));
				for (int y = first; y <= last; y += rowsPerCall) {
					int rows = Math.Min(rowsPerCall, last - y + 1);
					var cells = new CHAR_INFO[width * rows];
					var region = new SMALL_RECT { Left = 0, Top = (short)y, Right = (short)(width - 1), Bottom = (short)(y + rows - 1) };
					if (!ReadConsoleOutput(handle, cells, new COORD { X = (short)width, Y = (short)rows }, new COORD(), ref region))
						throw new Win32Exception(Marshal.GetLastWin32Error());
					for (int r = 0; r < rows; r++) {
						row.Clear();
						for (int x = 0; x < width; x++) {
							var cell = cells[r * width + x];
							// A double-width character (CJK) occupies two cells that both carry it.
							if ((cell.Attributes & COMMON_LVB_TRAILING_BYTE) != 0)
								continue;
							row.Append(cell.UnicodeChar == '\0' ? ' ' : cell.UnicodeChar);
						}
						text.Append(row.ToString().TrimEnd()).Append('\n');
					}
				}
				return text.ToString().TrimEnd('\n', ' ');
			}
			finally {
				CloseHandle(handle);
			}
		}

		// ---- input --------------------------------------------------------------------------

		static void Type(string text) {
			text = text.Replace("\r\n", "\r").Replace('\n', '\r');
			var records = new INPUT_RECORD[text.Length * 2];
			for (int i = 0; i < text.Length; i++) {
				char c = text[i];
				var key = new INPUT_RECORD { EventType = KEY_EVENT, KeyDown = 1, RepeatCount = 1, UnicodeChar = c };
				short scan = VkKeyScan(c);
				if (scan != -1) {
					key.VirtualKeyCode = (ushort)(scan & 0xFF);
					key.VirtualScanCode = (ushort)MapVirtualKey(key.VirtualKeyCode, 0);
					int shift = scan >> 8;
					if ((shift & 1) != 0) key.ControlKeyState |= SHIFT_PRESSED;
					if ((shift & 2) != 0) key.ControlKeyState |= LEFT_CTRL_PRESSED;
					if ((shift & 4) != 0) key.ControlKeyState |= LEFT_ALT_PRESSED;
				}
				records[i * 2] = key;
				key.KeyDown = 0;
				records[i * 2 + 1] = key;
			}
			var handle = Open("CONIN$");
			try {
				int offset = 0;
				while (offset < records.Length) {
					var chunk = new INPUT_RECORD[Math.Min(256, records.Length - offset)];
					Array.Copy(records, offset, chunk, 0, chunk.Length);
					if (!WriteConsoleInput(handle, chunk, (uint)chunk.Length, out uint written) || written == 0)
						throw new Win32Exception(Marshal.GetLastWin32Error());
					offset += (int)written;
				}
			}
			finally {
				CloseHandle(handle);
			}
		}

		// ---- native -------------------------------------------------------------------------

		const int ERROR_ACCESS_DENIED = 5, ERROR_INVALID_HANDLE = 6, ERROR_INVALID_PARAMETER = 87;
		const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
		const ushort COMMON_LVB_TRAILING_BYTE = 0x0200, KEY_EVENT = 1;
		const uint LEFT_ALT_PRESSED = 0x0002, LEFT_CTRL_PRESSED = 0x0008, SHIFT_PRESSED = 0x0010;
		static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

		[StructLayout(LayoutKind.Sequential)]
		struct COORD {
			public short X, Y;
		}

		[StructLayout(LayoutKind.Sequential)]
		struct SMALL_RECT {
			public short Left, Top, Right, Bottom;
		}

		[StructLayout(LayoutKind.Sequential)]
		struct CONSOLE_SCREEN_BUFFER_INFO {
			public COORD Size;
			public COORD CursorPosition;
			public ushort Attributes;
			public SMALL_RECT Window;
			public COORD MaximumWindowSize;
		}

		[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
		struct CHAR_INFO {
			public char UnicodeChar;
			public ushort Attributes;
		}

		[StructLayout(LayoutKind.Explicit, Size = 20, CharSet = CharSet.Unicode)]
		struct INPUT_RECORD {
			[FieldOffset(0)] public ushort EventType;
			[FieldOffset(4)] public int KeyDown;
			[FieldOffset(8)] public ushort RepeatCount;
			[FieldOffset(10)] public ushort VirtualKeyCode;
			[FieldOffset(12)] public ushort VirtualScanCode;
			[FieldOffset(14)] public char UnicodeChar;
			[FieldOffset(16)] public uint ControlKeyState;
		}

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool AttachConsole(uint processId);
		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool FreeConsole();
		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
		static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool CloseHandle(IntPtr handle);
		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool GetConsoleScreenBufferInfo(IntPtr handle, out CONSOLE_SCREEN_BUFFER_INFO info);
		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool SetConsoleScreenBufferSize(IntPtr handle, COORD size);
		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "ReadConsoleOutputW", SetLastError = true)]
		static extern bool ReadConsoleOutput(IntPtr handle, [Out] CHAR_INFO[] buffer, COORD bufferSize, COORD bufferCoord, ref SMALL_RECT region);
		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "WriteConsoleInputW", SetLastError = true)]
		static extern bool WriteConsoleInput(IntPtr handle, INPUT_RECORD[] buffer, uint length, out uint written);
		[DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "VkKeyScanW")]
		static extern short VkKeyScan(char c);
		[DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
		static extern uint MapVirtualKey(uint code, uint mapType);
	}
}
