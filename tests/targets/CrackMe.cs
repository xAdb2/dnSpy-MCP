// Test target (executable half). Compiled with the C# 5 compiler that ships with Windows, so keep it C# 5.
//
//   CrackMe.exe <key>           prints "ACCESS GRANTED" (exit 0) or "ACCESS DENIED" (exit 1)
//   CrackMe.exe --loop <key>    same check once per 200 ms, 300 times (a debuggee that stays alive)
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CrackMe.Lib;

[assembly: AssemblyTitle("CrackMe")]
[assembly: AssemblyCompany("dnSpy MCP tests")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace CrackMe {
	public sealed class LicenseChecker : CheckerBase {
		const int ExpectedChecksum = 0x5EED;
		readonly string secret;
		int attempts;

		public LicenseChecker() {
			// "OPEN-SESAME" xor 0x2A, so the secret is not a plain string in the binary
			secret = Crypto.Xor("ezod\u0007yoykgo", 0x2A);
		}

		public override string Name {
			get { return "license"; }
		}

		public int Attempts {
			get { return attempts; }
		}

		public override bool Check(string key) {
			attempts++;
			try {
				if (string.IsNullOrEmpty(key))
					return false;
				if (key.Length != secret.Length)
					return false;
				bool ok = string.Equals(key, secret, StringComparison.Ordinal);
				if (ok)
					OnChecked();
				return ok;
			}
			finally {
				Program.Log("check #" + attempts);
			}
		}

		public LicenseInfo GetInfo(string key) {
			var info = new LicenseInfo();
			info.Owner = "nobody";
			switch (Crypto.Checksum(key ?? "") & 3) {
			case 0: info.Kind = LicenseKind.None; break;
			case 1: info.Kind = LicenseKind.Trial; info.DaysLeft = 30; break;
			default: info.Kind = LicenseKind.Full; info.DaysLeft = int.MaxValue; break;
			}
			return info;
		}
	}

	// Deliberately meaningless names: rename tests clean these up.
	internal class a : CheckerBase {
		internal int b;
		internal static string c = "obfuscated-constant";

		public override bool Check(string key) {
			return d(key, 3) > 0;
		}

		internal int d(string e, int f) {
			b += f;
			return e == null ? -1 : e.Length + b;
		}

		internal class g {
			internal string h() {
				return c + "!";
			}
		}
	}

	internal static class NativeMethods {
		[DllImport("kernel32.dll")]
		internal static extern uint GetTickCount();

		[DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
		internal static extern int ShowMessage(IntPtr owner, string text, string caption, uint type);
	}

	public static class Program {
		static readonly List<string> log = new List<string>();
		static int counter;

		internal static void Log(string message) {
			lock (log)
				log.Add(message);
		}

		static bool IsDebuggerAttached() {
			return System.Diagnostics.Debugger.IsAttached;
		}

		static async Task<int> CountAsync(int n) {
			int total = 0;
			for (int i = 0; i < n; i++) {
				await Task.Delay(1);
				total += i;
			}
			return total;
		}

		static int Tick(LicenseChecker checker, string key) {
			counter++;
			bool ok = checker.Check(key);
			int value = counter * 2 + (ok ? 1 : 0);
			return value;
		}

		public static int Main(string[] args) {
			var checker = new LicenseChecker();
			var registry = new Registry<IChecker>();
			registry.Add(checker.Name, checker);
			registry.Add("junk", new a());
			checker.Checked += (s, e) => Log("granted");

			bool loop = args.Length > 0 && args[0] == "--loop";
			string key = args.Skip(loop ? 1 : 0).FirstOrDefault() ?? "";

			if (loop) {
				Console.WriteLine("looping, pid " + System.Diagnostics.Process.GetCurrentProcess().Id);
				for (int i = 0; i < 300; i++) {
					Tick(checker, key);
					Thread.Sleep(200);
				}
				return 2;
			}

			var info = checker.GetInfo(key);
			Console.WriteLine("kind=" + info.Kind + " ticks>0=" + (NativeMethods.GetTickCount() > 0) + " async=" + CountAsync(3).Result);
			if (registry.Find("license").Check(key)) {
				Console.WriteLine("ACCESS GRANTED");
				return 0;
			}
			Console.WriteLine("ACCESS DENIED");
			return 1;
		}
	}
}
