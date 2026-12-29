// Test target (library half). Compiled with the C# 5 compiler that ships with Windows, so keep it C# 5.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

[assembly: AssemblyTitle("CrackMe.Lib")]
[assembly: AssemblyVersion("1.2.3.4")]

namespace CrackMe.Lib {
	public interface IChecker {
		bool Check(string key);
		string Name { get; }
	}

	public enum LicenseKind {
		None = 0,
		Trial = 1,
		Full = 2,
	}

	public struct LicenseInfo {
		public LicenseKind Kind;
		public int DaysLeft;
		public string Owner;
	}

	public abstract class CheckerBase : IChecker {
		public abstract bool Check(string key);

		public virtual string Name {
			get { return "base"; }
		}

		public virtual string Describe(int verbosity) {
			return Name + ":" + verbosity;
		}

		public event EventHandler Checked;

		protected void OnChecked() {
			var handler = Checked;
			if (handler != null)
				handler(this, EventArgs.Empty);
		}
	}

	public static class Crypto {
		public const string Salt = "s4lt-and-pepper";
		static readonly byte[] table = { 0x13, 0x37, 0xC0, 0xDE, 0xBA, 0xAD, 0xF0, 0x0D };

		public static string Xor(string text, byte key) {
			var sb = new StringBuilder(text.Length);
			foreach (char c in text)
				sb.Append((char)(c ^ key));
			return sb.ToString();
		}

		public static int Checksum(string text) {
			int sum = 0;
			for (int i = 0; i < text.Length; i++)
				sum = unchecked(sum * 31 + text[i] + table[i % table.Length]);
			return sum;
		}
	}

	public class Registry<T> where T : class {
		readonly Dictionary<string, T> items = new Dictionary<string, T>();

		public void Add(string name, T item) {
			items[name] = item;
		}

		public T Find(string name) {
			T value;
			return items.TryGetValue(name, out value) ? value : null;
		}

		public int Count {
			get { return items.Count; }
		}
	}
}
