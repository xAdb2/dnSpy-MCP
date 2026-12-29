// Test target for editing in C#: one of each kind of member. Compiled with the C# 5 compiler that ships with Windows.
// Prints one line per feature, so that a copy with rewritten methods can be compared with the original.
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

[assembly: AssemblyTitle("Gallery")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace Gallery {
	interface IVisitor<T> {
		int Visit(T item);
	}

	interface IShape {
		string Name { get; }
		double Area();
	}

	[AttributeUsage(AttributeTargets.All)]
	sealed class NoteAttribute : Attribute {
		public string Text { get; set; }
		public NoteAttribute(string text) { Text = text; }
	}

	struct Vector : IEquatable<Vector> {
		public readonly int X, Y;

		public Vector(int x, int y) {
			X = x;
			Y = y;
		}

		public static Vector operator +(Vector a, Vector b) {
			return new Vector(a.X + b.X, a.Y + b.Y);
		}

		public static bool operator ==(Vector a, Vector b) {
			return a.Equals(b);
		}

		public static bool operator !=(Vector a, Vector b) {
			return !a.Equals(b);
		}

		public static implicit operator Vector(int value) {
			return new Vector(value, value);
		}

		public static explicit operator int(Vector value) {
			return value.X * value.Y;
		}

		public bool Equals(Vector other) {
			return X == other.X && Y == other.Y;
		}

		public override bool Equals(object obj) {
			return obj is Vector && Equals((Vector)obj);
		}

		public override int GetHashCode() {
			return X * 397 ^ Y;
		}

		public override string ToString() {
			return string.Format("({0}, {1})", X, Y);
		}
	}

	abstract class Shape : IShape, IDisposable {
		static readonly List<string> created = new List<string>();
		protected readonly double scale = 1.5;
		int disposed;

		static Shape() {
			created.Add("static");
		}

		protected Shape(string name) {
			Name = name;
			created.Add(name);
		}

		public string Name { get; private set; }

		public static string Created {
			get { return string.Join("+", created); }
		}

		public abstract double Area();

		void IDisposable.Dispose() {
			disposed++;
		}

		public int Disposed {
			get { return disposed; }
			set { disposed = value < 0 ? 0 : value; }
		}

		EventHandler<EventArgs> resized;
		public event EventHandler<EventArgs> Resized {
			add { resized += value; }
			remove { resized -= value; }
		}

		protected void OnResized() {
			var handler = resized;
			if (handler != null)
				handler(this, EventArgs.Empty);
		}
	}

	[Note("box")]
	sealed class Box : Shape, IVisitor<Box>, IVisitor<Vector> {
		readonly double width, height;

		public Box(double width, double height) : base("box") {
			this.width = width;
			this.height = height;
		}

		public Box(double size) : this(size, size) {
		}

		int IVisitor<Box>.Visit(Box item) {
			return 1;
		}

		int IVisitor<Vector>.Visit(Vector item) {
			return item.X;
		}

		~Box() {
			GC.KeepAlive(this);
		}

		public override double Area() {
			return width * height * scale;
		}

		[Obsolete("use the other one"), Note("resize")]
		public void Resize([Note("by")] int by = 3, string why = "none") {
			if (by > 0 && why != null)
				OnResized();
		}
	}

	class Table<TKey, TValue> : IEnumerable<KeyValuePair<TKey, TValue>> where TKey : IComparable<TKey> where TValue : class, new() {
		readonly SortedDictionary<TKey, TValue> items = new SortedDictionary<TKey, TValue>();

		internal class Cursor {
			internal TKey Current;
			internal bool MoveTo<TOther>(TOther key, Func<TOther, TKey> convert) where TOther : struct {
				Current = convert(key);
				return Current.CompareTo(default(TKey)) != 0;
			}
		}

		public TValue this[TKey key] {
			get {
				TValue value;
				if (!items.TryGetValue(key, out value))
					items[key] = value = new TValue();
				return value;
			}
			set { items[key] = value; }
		}

		public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() {
			foreach (var pair in items)
				yield return pair;
		}

		IEnumerator IEnumerable.GetEnumerator() {
			return GetEnumerator();
		}

		public TResult[] Select<TResult>(Func<TKey, TValue, TResult> selector) {
			return items.Select(p => selector(p.Key, p.Value)).ToArray();
		}
	}

	static class Extensions {
		internal static string Repeat(this string text, int count) {
			var sb = new StringBuilder();
			for (int i = 0; i < count; i++)
				sb.Append(text);
			return sb.ToString();
		}
	}

	static class Program {
		[DllImport("kernel32.dll")]
		static extern int GetCurrentProcessId();

		static bool TrySplit(string text, out string left, ref int calls, params char[] separators) {
			calls++;
			int index = text.IndexOfAny(separators);
			left = index < 0 ? null : text.Substring(0, index);
			return index >= 0;
		}

		static async Task<string> LoadAsync(int id, int delay) {
			await Task.Delay(delay);
			var parts = new List<string>();
			for (int i = 0; i < id; i++) {
				await Task.Yield();
				parts.Add(i.ToString());
			}
			return string.Join(",", parts);
		}

		static IEnumerable<int> Primes(int max) {
			for (int n = 2; n <= max; n++) {
				bool prime = true;
				for (int d = 2; d * d <= n; d++) {
					if (n % d == 0) {
						prime = false;
						break;
					}
				}
				if (prime)
					yield return n;
			}
		}

		static unsafe int SumBytes(byte[] data) {
			int sum = 0;
			fixed (byte* p = data) {
				for (int i = 0; i < data.Length; i++)
					sum += p[i];
			}
			return sum;
		}

		static string Classify(object value) {
			try {
				switch (Convert.ToString(value)) {
				case "one": return "1";
				case "two": return "2";
				case "three": return "3";
				case "four": return "4";
				case "five": return "5";
				case "six": return "6";
				case "seven": return "7";
				}
				return checked((int)Convert.ToInt64(value)).ToString("X");
			}
			catch (FormatException ex) {
				return ex.GetType().Name;
			}
			catch (OverflowException) {
				return "overflow";
			}
			finally {
				finals++;
			}
		}

		static int finals;
		static volatile int spins;
		[DefaultValue(5)]
		static int? maybe = 5;

		static Func<int, int> MakeCounter(int start) {
			int total = start;
			return step => {
				total += step;
				spins++;
				return total;
			};
		}

		static string UseDynamicData() {
			var data = new { Name = "anon", Values = new[] { 3, 1, 2 } };
			var sorted = from v in data.Values where v > 1 orderby v descending select v * 2;
			return data.Name + ":" + string.Join("/", sorted) + ":" + (maybe ?? -1);
		}

		static void Main(string[] args) {
			var box = new Box(2, 3);
			int events = 0;
			EventHandler<EventArgs> handler = (s, e) => events++;
			box.Resized += handler;
#pragma warning disable 612, 618
			box.Resize();
			box.Resized -= handler;
			box.Resize(1, "again");
			((IDisposable)box).Dispose();
			Console.WriteLine("shape {0} {1} {2} {3} {4}", box.Name, box.Area(), box.Disposed, events, Shape.Created);
			box.Disposed = -4;
			Console.WriteLine("square {0} {1}", new Box(4).Area(), box.Disposed);

			Vector v = 3;
			v += new Vector(1, 2);
			Console.WriteLine("vector {0} {1} {2} {3}", v, (int)v, v == new Vector(4, 5), v.GetHashCode());

			var table = new Table<string, List<int>>();
			table["b"].Add(1);
			table["a"].AddRange(new[] { 1, 2 });
			table["c"] = new List<int> { 9 };
			Console.WriteLine("table {0} {1}", string.Join(" ", table.Select((k, l) => k + l.Count)), table.Sum(p => p.Value.Sum()));
			var cursor = new Table<int, object>.Cursor();
			Console.WriteLine("cursor {0} {1}", cursor.MoveTo(2.5, d => (int)(d * 2)), cursor.Current);

			string left;
			int calls = 0;
			bool split = TrySplit("key=value", out left, ref calls, '=', ':');
			Console.WriteLine("split {0} {1} {2}", split, left, calls);
			Console.WriteLine("async {0}", LoadAsync(4, 1).Result);
			Console.WriteLine("primes {0}", string.Join(" ", Primes(30)));
			Console.WriteLine("bytes {0}", SumBytes(new byte[] { 1, 2, 250 }));
			Console.WriteLine("classify {0} {1} {2} {3} {4}", Classify("five"), Classify(255), Classify("nothing"), Classify(long.MaxValue), finals);
			var counter = MakeCounter(10);
			counter(1);
			Console.WriteLine("counter {0} {1}", counter(5), spins);
			Console.WriteLine("query {0}", UseDynamicData());
			Console.WriteLine("text {0} {1}", "ab".Repeat(3), GetCurrentProcessId() != 0);
			var note = (NoteAttribute)typeof(Box).GetMethod("Resize").GetCustomAttributes(typeof(NoteAttribute), false)[0];
			Console.WriteLine("note {0} {1}", note.Text, typeof(Box).GetMethod("Resize").GetParameters()[0].DefaultValue);
		}
	}
}
