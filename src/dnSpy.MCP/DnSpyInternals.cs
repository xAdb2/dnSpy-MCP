using System;
using System.Runtime.CompilerServices;
#pragma warning disable CS0436 // some of dnSpy's assemblies have their own copy of the attribute

// dnSpy's undo history, C# compiler integration and project exporter are internal. The .NET runtime lets an assembly that
// carries this attribute use the internals of the named assemblies (for the compiler, see -internals in build.ps1).
[assembly: IgnoresAccessChecksTo("dnSpy.AsmEditor.x")]
[assembly: IgnoresAccessChecksTo("dnSpy.Contracts.DnSpy")]
[assembly: IgnoresAccessChecksTo("dnSpy.Decompiler")]

namespace System.Runtime.CompilerServices {
	/// <summary>Known to the runtime by name; the framework does not define it.</summary>
	[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
	sealed class IgnoresAccessChecksToAttribute : Attribute {
		public string AssemblyName { get; }
		public IgnoresAccessChecksToAttribute(string assemblyName) => AssemblyName = assemblyName;
	}
}
