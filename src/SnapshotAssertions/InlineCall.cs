using System.Runtime.InteropServices;

namespace SnapshotAssertions;

/// <summary>A call of an inline snapshot method found in C# source.</summary>
/// <param name="Line">The 1-based line of the call's opening parenthesis, which the compiler records as the caller's line:
/// the method name's line, unless the call is split between the name and the parenthesis.</param>
/// <param name="NameStart">The index of the method name's first character.</param>
/// <param name="Kind">What the expected argument is.</param>
/// <param name="ArgumentStart">The index of the argument's first character; for an absent argument, the index right after
/// the opening parenthesis, where a literal is inserted.</param>
/// <param name="ArgumentLength">The argument's length; 0 for an absent argument.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct InlineCall(int Line, int NameStart, InlineArgumentKind Kind, int ArgumentStart, int ArgumentLength);
