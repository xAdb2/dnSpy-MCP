// Test target for the debugger tools. Compiled with the C# 5 compiler that ships with Windows, so keep it C# 5.
//
//   Playground.exe sum      adds 1..10 in Add(total, value), returns 55
//   Playground.exe data     builds all kinds of values, calls Inspect(...), returns 0
//   Playground.exe ask      asks for a name and a number on the console, returns that number
//   Playground.exe throw    throws and catches a few exceptions, then dies from an unhandled one
//   Playground.exe loop     counts for about 60 s (something to attach to), returns 3
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Playground {
	public struct Point {
		public int X, Y;
		public Point(int x, int y) { X = x; Y = y; }
		public override string ToString() { return "(" + X + ", " + Y + ")"; }
	}

	public class Node {
		public static int Created;
		public string Name;
		public Node Next;
		public Point Position;
		public Node(string name, Node next) { Name = name; Next = next; Position = new Point(name.Length, 7); Created++; }
		public int Length { get { return Next == null ? 1 : 1 + Next.Length; } }
	}

	public class PlaygroundException : Exception {
		public PlaygroundException(string message) : base(message) { }
	}

	public static class Program {
		static int counter;

		public static int Add(int total, int value) {
			int result = total + value;
			return result;
		}

		static int Sum() {
			int total = 0;
			for (int i = 1; i <= 10; i++)
				total = Add(total, i);
			Console.WriteLine("total " + total);
			return total;
		}

		public static int Inspect(Node list, int[] numbers, byte[] bytes, List<string> names, Dictionary<string, int> ages, Point point, object boxed, string text, DateTime? when) {
			bool ok = false;
			int local = numbers.Length;
			if (ok)
				return -1;
			return local - local;
		}

		static int Data() {
			var list = new Node("alpha", new Node("beta", new Node("gamma", null)));
			var numbers = new int[100];
			for (int i = 0; i < numbers.Length; i++)
				numbers[i] = i * i;
			var bytes = new byte[300];
			for (int i = 0; i < bytes.Length; i++)
				bytes[i] = (byte)i;
			var names = new List<string> { "one", "two", "three" };
			var ages = new Dictionary<string, int> { { "ann", 31 }, { "bob", 42 } };
			return Inspect(list, numbers, bytes, names, ages, new Point(3, 4), 12.5m, "tab\there \"quoted\" 中文", new DateTime(2024, 2, 29));
		}

		static int Ask() {
			Console.Write("name? ");
			string name = Console.ReadLine();
			Console.Write("number? ");
			int number = int.Parse(Console.ReadLine());
			Console.WriteLine("hello " + name + ", " + number * 2);
			return number;
		}

		static void Parse(string text) {
			try {
				int.Parse(text);
			}
			catch (FormatException) {
				Trace.WriteLine("not a number: " + text);
			}
		}

		static int Throw() {
			Parse("one");
			Parse("two");
			try {
				throw new PlaygroundException("handled");
			}
			catch (PlaygroundException ex) {
				Trace.WriteLine("caught " + ex.Message);
			}
			throw new InvalidOperationException("boom");
		}

		static void Work() {
			counter++;
			Thread.Sleep(50);
		}

		static int Loop() {
			Console.WriteLine("looping");
			for (int i = 0; i < 1200; i++)
				Work();
			return 3;
		}

		public static int Main(string[] args) {
			switch (args.Length == 0 ? "" : args[0]) {
			case "sum": return Sum();
			case "data": return Data();
			case "ask": return Ask();
			case "throw": return Throw();
			case "loop": return Loop();
			default:
				Console.WriteLine("usage: Playground sum|data|ask|throw|loop");
				return 2;
			}
		}
	}
}
