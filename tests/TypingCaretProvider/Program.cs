global using System.Drawing;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

// This executable exercises the production COM consumer against bounded fake
// providers. It cannot read the desktop and never starts video or sends input.
internal static class NativeClipboard
{
    internal static void RequireNormalDesktop() => throw new InvalidOperationException("No desktop access in this fixture.");
}
internal sealed class ConsoleDesktop
{
    internal T Invoke<T>(Func<T> action) => throw new InvalidOperationException("No desktop access in this COM fixture.");
    internal string Attach() => throw new InvalidOperationException("No desktop access in this COM fixture.");
}

internal static unsafe class Program
{
    private const int Fail = unchecked((int)0x80004005);
    private static readonly MethodInfo ReadRange = typeof(TypingCaretReader).GetMethod("CaretRange", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo ReadExpanded = typeof(TypingCaretReader).GetMethod("ExpandedCaretBounds", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo ReadPrevious = typeof(TypingCaretReader).GetMethod("PreviousCharacterCaretBounds", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo ReadOnly = typeof(TypingCaretReader).GetMethod("AutomationReadOnly", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo ReadAccessibleCaret = typeof(TypingCaretReader).GetMethod("ReadAccessibleCaret", BindingFlags.Static | BindingFlags.NonPublic)!;
    static void Main()
    {
        int checks = 0;
        void Check(string name, Action<Scenario> setup, bool expected, int? calls = null)
        {
            using var scenario = new Scenario();setup(scenario);
            nint result = (nint)ReadRange.Invoke(null, [scenario.Element.Pointer])!;
            if ((result != 0) != expected) throw new InvalidOperationException(name);
            if (result != 0) Marshal.Release(result);
            if (calls is { } count && scenario.SelectionCalls != count) throw new InvalidOperationException(name + " fallback calls");
            scenario.AssertReleased();checks++;Console.WriteLine("PASS " + name);
        }
        Check("TextPattern-only provider returns its collapsed caret", _ => { }, true, 1);
        Check("Noncollapsed selection does not invent an active endpoint", s => s.Distance = 4, false);
        Check("No selected range is unavailable", s => s.Count = 0, false);
        Check("Disjoint selections are unavailable", s => s.Count = 2, false);
        Check("Active TextPattern2 caret takes precedence", s => s.Text2 = true, true, 0);
        Check("Inactive TextPattern2 caret falls back and releases its range", s => { s.Text2 = true;s.Active = false; }, true, 1);
        Check("Missing TextPattern is unavailable", s => s.Text1 = false, false);
        Check("Selection failure releases even a nonnull out pointer", s => s.SelectionFails = true, false);
        Check("Range comparison failure is unavailable", s => s.CompareFails = true, false);
        foreach (bool atStart in new[] { true, false })
        {
            using var scenario = new Scenario { AtStart = atStart };
            var result = (Rectangle?)ReadExpanded.Invoke(null, [scenario.Range.Pointer]);
            if (result != new Rectangle(atStart ? 100 : 120, 200, 1, 24)) throw new InvalidOperationException("Expanded caret endpoint");
            if (scenario.ExpandCalls != 1) throw new InvalidOperationException("Private clone expansion");
            scenario.AssertReleased();checks++;Console.WriteLine("PASS private character clone resolves " + (atStart ? "leading" : "trailing") + " caret without changing selection");
        }
        foreach (var item in new (string Class, long Style, bool? Editable)[] {
            ("Edit",0,true),("EDIT",0x800,false),("Edit",0x20,false),("WindowsForms10.EDIT.app.0.fixture",0x800,false),
            ("RICHEDIT50W",0,true),("WindowsForms10.RichEdit20W.app.fixture",0x800,false),("Chrome_WidgetWin_1",0x800,null) })
        {
            if (TypingCaretReader.NativeEditability(item.Class,item.Style)!=item.Editable)throw new InvalidOperationException("Native editability classification");
            checks++;Console.WriteLine("PASS native class/style editability for "+item.Class);
        }
        foreach (var item in new (int Mode, bool? ReadOnly, string Name)[] {
            (0,false,"UIA writable attribute is distinct from verified editability"),(1,true,"UIA read-only attribute"),(2,null,"UIA unsupported or mixed attribute"),
            (3,null,"UIA failed attribute with owned out value"),(4,null,"UIA non-Boolean attribute") })
        {
            using var scenario=new Scenario { AttributeMode=item.Mode };
            if ((bool?)ReadOnly.Invoke(null,[scenario.Range.Pointer])!=item.ReadOnly)throw new InvalidOperationException(item.Name);
            scenario.AssertReleased();checks++;Console.WriteLine("PASS "+item.Name+" with correct VARIANT ownership");
        }
        using (var scenario = new Scenario { EmptyExpansion = true })
        {
            if (ReadExpanded.Invoke(null, [scenario.Range.Pointer]) is not null) throw new InvalidOperationException("Empty range cannot supply a character edge");
            scenario.AssertReleased();checks++;Console.WriteLine("PASS empty expansion cannot turn a placeholder rectangle into a caret");
        }
        foreach (var item in new (string Name, Action<Scenario> Setup, Rectangle? Expected)[]
        {
            ("XAML trailing edge confirmed by the right hit", _ => { }, new Rectangle(120, 200, 1, 24)),
            ("XAML trailing edge confirmed by the left hit in right-to-left text", s => { s.HitLeft = true; s.HitRight = false; }, new Rectangle(100, 200, 1, 24)),
            ("Both XAML edges mapping to the same caret remain ambiguous", s => s.HitLeft = true, null),
            ("Missing XAML preceding character keeps manual zoom", s => s.PreviousMove = 0, null),
            ("A stale XAML range endpoint keeps manual zoom", s => s.PreviousEndChanged = true, null),
            ("A noncollapsed XAML range cannot use a preceding character", s => s.Distance = 1, null),
            ("A failed XAML hit test releases its range and keeps manual zoom", s => s.HitFails = true, null)
        })
        {
            using var scenario = new Scenario();
            item.Setup(scenario);
            if ((Rectangle?)ReadPrevious.Invoke(null, [scenario.Element.Pointer, scenario.Range.Pointer]) != item.Expected)
                throw new InvalidOperationException(item.Name);
            scenario.AssertReleased();checks++;Console.WriteLine("PASS " + item.Name);
        }
        foreach (var item in new (string Name, Action<Scenario> Setup, Rectangle? Expected)[]
        {
            ("IA2 supplies a narrow caret in an empty editable field", _ => { }, new Rectangle(100, 200, 1, 24)),
            ("IA2 whole-field bounds cannot promise caret precision", s => s.AccessibleWidth = 613, null),
            ("IA2 noncollapsed selection remains manual", s => s.AccessibleSelectionCount = 1, null),
            ("IA2 moved caret discards stale bounds", s => s.AccessibleMoved = true, null)
        })
        {
            using var scenario = new Scenario();
            item.Setup(scenario);
            if ((Rectangle?)ReadAccessibleCaret.Invoke(null, [scenario.Service.Pointer]) != item.Expected) throw new InvalidOperationException(item.Name);
            scenario.AssertReleased();checks++;Console.WriteLine("PASS " + item.Name);
        }
        Console.WriteLine($"Caret provider checks passed: {checks}. Fake COM and class/style data only; no desktop text, input or video.");
    }
    [StructLayout(LayoutKind.Sequential)] private struct ComObject { internal nint Table, Cookie; }
    [StructLayout(LayoutKind.Sequential)] private struct ProviderPoint { internal int X, Y; }
    private sealed class Node : IDisposable
    {
        internal readonly Scenario Owner;internal readonly nint Pointer, Table;private readonly GCHandle handle;
        internal int References = 1;internal readonly bool Expanded;
        internal Node(Scenario owner, bool expanded = false)
        {
            Owner = owner;Expanded = expanded;Table = (nint)NativeMemory.AllocZeroed(16, (nuint)sizeof(nint));Pointer = (nint)NativeMemory.AllocZeroed((nuint)sizeof(ComObject));
            handle = GCHandle.Alloc(this);((ComObject*)Pointer)->Table = Table;((ComObject*)Pointer)->Cookie = GCHandle.ToIntPtr(handle);
            Set(2, (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Release);
        }
        internal void Set(int slot, nint method) => ((nint*)Table)[slot] = method;
        internal nint Keep() { References++;return Pointer; }
        public void Dispose() { handle.Free();NativeMemory.Free((void*)Pointer);NativeMemory.Free((void*)Table); }
    }
    private sealed class Scenario : IDisposable
    {
        internal bool Text1 = true, Text2, Active = true, SelectionFails, CompareFails, AtStart = true, EmptyExpansion;
        internal int Distance, Count = 1, SelectionCalls, ExpandCalls, AttributeMode, AccessibleWidth = 1, AccessibleSelectionCount, AccessibleOffsetReads;
        internal bool AccessibleMoved;
        internal int PreviousMove = -1;
        internal bool MovedPrevious, PreviousEndChanged, HitLeft, HitRight = true, HitFails;
        internal readonly Node Element, Pattern1, Pattern2, Array, Range, Expanded, OtherHit, Service, AccessibleText;
        private readonly Node[] nodes;
        internal Scenario()
        {
            Element = new(this);Pattern1 = new(this);Pattern2 = new(this);Array = new(this);Range = new(this);Expanded = new(this, true);
            OtherHit = new(this); Service = new(this); AccessibleText = new(this);
            nodes = [Element, Pattern1, Pattern2, Array, Range, Expanded, OtherHit, Service, AccessibleText];
            Service.Set(3, (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, nint*, int>)&QueryService);
            AccessibleText.Set(5, (nint)(delegate* unmanaged[Stdcall]<nint, int*, int>)&AccessibleOffset);
            AccessibleText.Set(6, (nint)(delegate* unmanaged[Stdcall]<nint, int, int, int*, int*, int*, int*, int>)&AccessibleExtents);
            AccessibleText.Set(7, (nint)(delegate* unmanaged[Stdcall]<nint, int*, int>)&AccessibleSelections);
            Element.Set(14, (nint)(delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)&Pattern);
            Pattern1.Set(3, (nint)(delegate* unmanaged[Stdcall]<nint, ProviderPoint, nint*, int>)&Hit);
            Pattern1.Set(5, (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&Selection);
            Pattern2.Set(10, (nint)(delegate* unmanaged[Stdcall]<nint, int*, nint*, int>)&Caret);
            Array.Set(3, (nint)(delegate* unmanaged[Stdcall]<nint, int*, int>)&Length);
            Array.Set(4, (nint)(delegate* unmanaged[Stdcall]<nint, int, nint*, int>)&ElementAt);
            foreach (var range in new[] { Range, Expanded, OtherHit })
            {
                range.Set(3, (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&Clone);
                range.Set(5, (nint)(delegate* unmanaged[Stdcall]<nint, int, nint, int, int*, int>)&Compare);
                range.Set(6, (nint)(delegate* unmanaged[Stdcall]<nint, int, int>)&Expand);
                range.Set(9, (nint)(delegate* unmanaged[Stdcall]<nint, int, void*, int>)&Attribute);
                range.Set(10, (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&Bounds);
                range.Set(14, (nint)(delegate* unmanaged[Stdcall]<nint, int, int, int, int*, int>)&MoveEndpoint);
            }
        }
        internal void AssertReleased() { if (nodes.Any(n => n.References != 1)) throw new InvalidOperationException("Unbalanced COM reference ownership"); }
        public void Dispose() { foreach (var node in nodes) node.Dispose(); }
    }
    private static Node Get(nint self) => (Node)GCHandle.FromIntPtr(((ComObject*)self)->Cookie).Target!;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Release(nint self) => (uint)--Get(self).References;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int QueryService(nint self, Guid* service, Guid* iid, nint* result)
    {
        if (*service != new Guid("618736e0-3c3d-11cf-810c-00aa00389b71") ||
            *iid != new Guid("24fd2ffb-3aad-4a08-8335-a3ad89c0fb4b")) return Fail;
        *result = Get(self).Owner.AccessibleText.Keep();
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int AccessibleOffset(nint self, int* result)
    {
        var scenario = Get(self).Owner;
        *result = scenario.AccessibleOffsetReads++ > 0 && scenario.AccessibleMoved ? 1 : 0;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int AccessibleExtents(nint self, int offset, int coordinates, int* x, int* y, int* width, int* height)
    {
        if (offset != 0 || coordinates != 0) return Fail;
        *x = 100;
        *y = 200;
        *width = Get(self).Owner.AccessibleWidth;
        *height = 24;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int AccessibleSelections(nint self, int* result)
    {
        *result = Get(self).Owner.AccessibleSelectionCount;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Pattern(nint self, int id, Guid* iid, nint* result)
    {
        var s = Get(self).Owner;*result = 0;
        if (id == 10024 && *iid == new Guid("506a921a-fcc9-409f-b23b-37eb74106872") && s.Text2) { *result = s.Pattern2.Keep();return 0; }
        if (id == 10014 && *iid == new Guid("32eba289-3583-42c9-9c59-3b6d9a1e9b6a") && s.Text1) { *result = s.Pattern1.Keep();return 0; }
        return Fail;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Caret(nint self, int* active, nint* range) { var s = Get(self).Owner;*active = s.Active ? 1 : 0;*range = s.Range.Keep();return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Selection(nint self, nint* array) { var s = Get(self).Owner;s.SelectionCalls++;*array = s.Array.Keep();return s.SelectionFails ? Fail : 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Length(nint self, int* count) { *count = Get(self).Owner.Count;return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ElementAt(nint self, int index, nint* range) { *range = Get(self).Owner.Range.Keep();return index == 0 ? 0 : Fail; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Compare(nint self, int endpoint, nint other, int target, int* distance)
    {
        var node = Get(self);var s = node.Owner;
        if (s.CompareFails) return Fail;
        if (self == s.OtherHit.Pointer)
        {
            *distance = self == other ? 0 : -1;
            return 0;
        }
        if (target == 0 && endpoint == 0 && self == s.Range.Pointer && other == self)
        { *distance = 0; return 0; }
        if (node.Expanded && s.MovedPrevious && other == s.Range.Pointer && target == 0)
        { *distance = endpoint == 0 || s.PreviousEndChanged ? -1 : 0; return 0; }
        if (node.Expanded && other == self && endpoint == 0 && target == 1)
        { *distance = s.EmptyExpansion ? 0 : -1;return 0; }
        *distance = node.Expanded ? (endpoint == (s.AtStart ? 0 : 1) ? 0 : 1) : s.Distance;
        return target == (node.Expanded ? 0 : 1) && other == s.Range.Pointer ? 0 : Fail;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Clone(nint self, nint* result) { *result = Get(self).Owner.Expanded.Keep();return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Expand(nint self, int unit) { Get(self).Owner.ExpandCalls++;return Get(self).Expanded && unit == 0 ? 0 : Fail; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int MoveEndpoint(nint self, int endpoint, int unit, int count, int* moved)
    {
        var node = Get(self);
        if (!node.Expanded || endpoint != 0 || unit != 0 || count != -1) return Fail;
        *moved = node.Owner.PreviousMove;
        node.Owner.MovedPrevious = *moved == -1;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Hit(nint self, ProviderPoint point, nint* result)
    {
        var scenario = Get(self).Owner;
        if (point.Y != 212 || point.X is not (100 or 119)) return Fail;
        bool matches = point.X == 100 ? scenario.HitLeft : scenario.HitRight;
        *result = (matches ? scenario.Range : scenario.OtherHit).Keep();
        return scenario.HitFails ? Fail : 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Attribute(nint self,int id,void* value)
    {
        if(id!=40015)return Fail;var scenario=Get(self).Owner;byte* bytes=(byte*)value;
        if(scenario.AttributeMode is 2 or 3){*(ushort*)bytes=13;*(nint*)(bytes+8)=scenario.Range.Keep();return scenario.AttributeMode==3?Fail:0;}
        if(scenario.AttributeMode==4){*(ushort*)bytes=3;*(int*)(bytes+8)=0;return 0;}
        *(ushort*)bytes=11;*(short*)(bytes+8)=scenario.AttributeMode==1?(short)-1:(short)0;return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Bounds(nint self, nint* array)
    {
        *array = SafeArrayCreateVector(5, 0, 4);if (*array == 0) return Fail;
        if (SafeArrayAccessData(*array, out nint data) < 0) return Fail;
        double* values = (double*)data;values[0] = 100;values[1] = 200;values[2] = 20;values[3] = 24;SafeArrayUnaccessData(*array);return 0;
    }
    [DllImport("oleaut32.dll")] private static extern nint SafeArrayCreateVector(ushort type, int lower, uint count);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayAccessData(nint array, out nint data);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayUnaccessData(nint array);
}
