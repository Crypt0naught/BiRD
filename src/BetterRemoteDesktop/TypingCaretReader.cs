using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BetterRemoteDesktop;

// Win32 carets are immediate. UI Automation runs away from the host input/desktop
// dispatchers: a hung provider cannot block input or create an unbounded queue.
internal static unsafe partial class TypingCaretReader
{
    private static readonly TypingCaretCache cache = new();
    private static readonly Lazy<ConsoleDesktop> automationDesktop = new(() => new ConsoleDesktop());
    // The service worker starts on Winlogon. Its pool threads retain that
    // desktop even while the capture/input dispatcher is attached to Default.
    // UIA can create hidden windows, so give it one dedicated desktop thread
    // and attach before initializing COM; never rebind a shared pool thread.
    private static T OnAutomationDesktop<T>(Func<T> action) => automationDesktop.Value.Invoke(() =>
    {
        NativeClipboard.RequireNormalDesktop();
        automationDesktop.Value.Attach();
        NativeClipboard.RequireNormalDesktop();
        return action();
    });
    internal static TypingCaret? Read(long revision = 0)
    {
        NativeClipboard.RequireNormalDesktop();
        nint foreground = GetForegroundWindow();if (foreground == 0) { cache.Invalidate(); return null; }
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        bool hasInfo = GetGUIThreadInfo(0, ref info);
        TypingCaret? nativeCaret = null;
        if (hasInfo && info.Caret != 0 && info.Rect.Bottom > info.Rect.Top && info.Rect.Right >= info.Rect.Left)
        {
            var start = new NativePoint { X = info.Rect.Left, Y = info.Rect.Top };
            var end = new NativePoint { X = Math.Max(info.Rect.Left + 1, info.Rect.Right), Y = info.Rect.Bottom };
            if (ClientToScreen(info.Caret, ref start) && ClientToScreen(info.Caret, ref end) && GetForegroundWindow() == foreground)
            {
                Rectangle bounds = Rectangle.FromLTRB(start.X, start.Y, end.X, end.Y);
                var confirmed = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
                if (bounds.Height is >= 2 and <= 256 && GetWindowRect(info.Focus != 0 ? info.Focus : foreground, out var field) &&
                    GetGUIThreadInfo(0, ref confirmed) && confirmed.Focus == info.Focus && confirmed.Caret == info.Caret &&
                    GetForegroundWindow() == foreground)
                {
                    bool? editable = NativeEditable(info.Caret);
                    nativeCaret = new(bounds, field.Area, foreground, "win32", Stopwatch.GetTimestamp(), editable);
                    if (editable is not null) return nativeCaret;
                }
            }
        }
        var context = new TypingCaretCache.Context(foreground, hasInfo ? info.Focus : 0, revision);
        var automation = cache.Read(context, () => Task.Run(() => OnAutomationDesktop(() => ReadAutomation(foreground))));
        if (automation is { EditabilityVerified: true }) return automation;
        return nativeCaret is not null && automation is not null ? nativeCaret with
            { Editable = automation.Editable, ObservedAt = automation.ObservedAt, Source = "win32+uia" } : automation ?? nativeCaret;
    }
    internal static void Invalidate() => cache.Invalidate();
    private static TypingCaret? ReadAutomation(nint foreground)
    {
        int initialized = CoInitializeEx(0, 0);if (initialized < 0) return null;
        nint automation = 0, element = 0, range = 0, latest = 0;
        try
        {
            NativeClipboard.RequireNormalDesktop();if (GetForegroundWindow() != foreground) return null;
            Guid clsid = new("ff48dba4-60ef-4201-aa87-54103eef594e"), iid = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
            if (CoCreateInstance(ref clsid, 0, 1, ref iid, out automation) < 0) return null;
            // Slots follow Microsoft's UIAutomationClient.h. Chromium editors may
            // expose TextPattern without TextPattern2, so use their collapsed
            // selection as a read-only caret fallback.
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)automation)[8])(automation, &element) < 0 || element == 0) return null;
            int focused = 0, password = 0;
            if (((delegate* unmanaged[Stdcall]<nint, int*, int>)(*(nint**)element)[26])(element, &focused) < 0 || focused == 0 ||
                ((delegate* unmanaged[Stdcall]<nint, int*, int>)(*(nint**)element)[35])(element, &password) < 0 || password != 0) return null;
            range = CaretRange(element);if (range == 0) return null;
            Rectangle? direct = Bounds(range);
            Rectangle? precise = direct is { Width: <= 4 } ? direct : ExpandedCaretBounds(range);
            NativeRect field = default;
            bool elementBounds = ((delegate* unmanaged[Stdcall]<nint, NativeRect*, int>)(*(nint**)element)[43])(element, &field) >= 0 &&
                field.Right > field.Left && field.Bottom > field.Top;
            if (!elementBounds && !GetWindowRect(foreground, out field)) return null;
            NativeClipboard.RequireNormalDesktop();if (GetForegroundWindow() != foreground ||
                ((delegate* unmanaged[Stdcall]<nint, int*, int>)(*(nint**)element)[26])(element, &focused) < 0 || focused == 0) return null;
            bool? readOnly = AutomationReadOnly(range);
            Rectangle? fallbackCaret = null;
            string source = "uia";
            bool editableProvider = readOnly != true && elementBounds &&
                VerifyAutomationEditability(element, range, foreground, field.Area, readOnly, precise is null, out fallbackCaret, out source);
            Rectangle? preciseCaret = precise ?? fallbackCaret;
            if ((preciseCaret ?? direct) is not { } rect) return null;
            Rectangle insertion = new(rect.X, rect.Y, 1, rect.Height);
            bool verified = editableProvider && preciseCaret is not null && field.Area.Contains(insertion);
            NativeClipboard.RequireNormalDesktop();if (GetForegroundWindow() != foreground ||
                ((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)automation)[8])(automation, &latest) < 0 || latest == 0) return null;
            int same = 0;
            if (((delegate* unmanaged[Stdcall]<nint, nint, nint, int*, int>)(*(nint**)automation)[3])(automation, element, latest, &same) < 0 || same == 0 ||
                !ReadInteger(latest, 26, out focused) || focused == 0 ||
                !ReadInteger(latest, 35, out password) || password != 0 ||
                GetForegroundWindow() != foreground) return null;
            bool? editable = verified ? true : readOnly == true ? false : null;
            return new(insertion, field.Area, foreground, source, Editable: editable, EditabilityVerified: verified);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { return null; }
        finally
        {
            foreach (nint value in new[] { latest, range, element, automation }) if (value != 0) Marshal.Release(value);
            CoUninitialize();
        }
    }
    // Caret geometry alone does not establish that typing can modify a field.
    // Standard Edit/RichEdit styles are local and immediate. Custom controls
    // can still provide caret geometry through UIA.
    private static bool? NativeEditable(nint window)
    {
        if (!IsWindowEnabled(window)) return false;
        var name = new StringBuilder(256);if (GetClassName(window, name, name.Capacity) == 0) return null;
        nint style = IntPtr.Size == 8 ? GetWindowLongPtr(window, -16) : GetWindowLong(window, -16);
        if (style == 0 && Marshal.GetLastWin32Error() != 0) return null;
        return NativeEditability(name.ToString(), (long)style);
    }
    internal static bool? NativeEditability(string name, long style)
    {
        bool standard = name.Equals("Edit", StringComparison.OrdinalIgnoreCase) || name.Contains(".EDIT.", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase) || name.Contains(".RICHEDIT", StringComparison.OrdinalIgnoreCase);
        return standard ? (style & (0x0800 | 0x0020)) == 0 : null; // ES_READONLY and ES_PASSWORD for Edit/RichEdit.
    }
    private static bool? AutomationReadOnly(nint range)
    {
        // False describes this attribute only. The focused provider must also
        // supply independent evidence that the control can be edited.
        byte* value = stackalloc byte[24];new Span<byte>(value, 24).Clear();
        try
        {
            int result = ((delegate* unmanaged[Stdcall]<nint, int, void*, int>)(*(nint**)range)[9])(range, 40015, value);
            if (result < 0 || *(ushort*)value != 11) return null; // VT_BOOL
            return *(short*)(value + 8) switch { -1 => true, 0 => false, _ => null };
        }
        finally { VariantClear((nint)value); }
    }
    private static nint Pattern(nint element, int id, Guid iid)
    {
        nint pattern = 0;
        if (((delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)(*(nint**)element)[14])(element, id, &iid, &pattern) >= 0) return pattern;
        if (pattern != 0) Marshal.Release(pattern);return 0;
    }
    private static nint CaretRange(nint element)
    {
        nint pattern = 0, ranges = 0, range = 0;
        try
        {
            pattern = Pattern(element, 10024, new("506a921a-fcc9-409f-b23b-37eb74106872"));
            int active = 0;
            if (pattern != 0 && ((delegate* unmanaged[Stdcall]<nint, int*, nint*, int>)(*(nint**)pattern)[10])(pattern, &active, &range) >= 0 && active != 0 && range != 0)
            { nint result = range;range = 0;return result; }
            if (range != 0) { Marshal.Release(range);range = 0; }
            if (pattern != 0) { Marshal.Release(pattern);pattern = 0; }
            pattern = Pattern(element, 10014, new("32eba289-3583-42c9-9c59-3b6d9a1e9b6a"));
            if (pattern == 0 || ((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)pattern)[5])(pattern, &ranges) < 0 || ranges == 0) return 0;
            int count = 0;
            if (((delegate* unmanaged[Stdcall]<nint, int*, int>)(*(nint**)ranges)[3])(ranges, &count) < 0 || count != 1 ||
                ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)(*(nint**)ranges)[4])(ranges, 0, &range) < 0 || range == 0) return 0;
            int distance = 0;
            // A selection with a nonzero length has no unambiguous active end.
            if (((delegate* unmanaged[Stdcall]<nint, int, nint, int, int*, int>)(*(nint**)range)[5])(range, 0, range, 1, &distance) < 0 || distance != 0) return 0;
            nint caret = range;range = 0;return caret;
        }
        finally { foreach (nint value in new[] { range, ranges, pattern }) if (value != 0) Marshal.Release(value); }
    }
    private static Rectangle? ExpandedCaretBounds(nint original)
    {
        nint expanded = 0;
        try
        {
            // Expanding a private clone never selects text or moves the user's caret.
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)original)[3])(original, &expanded) < 0 || expanded == 0 ||
                ((delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)expanded)[6])(expanded, 0) < 0 ||
                Bounds(expanded) is not { Width: <= 128 } rect) return null;
            int distance = 0;
            if (((delegate* unmanaged[Stdcall]<nint, int, nint, int, int*, int>)(*(nint**)expanded)[5])(expanded, 0, expanded, 1, &distance) < 0 ||
                distance >= 0) return null;
            if (((delegate* unmanaged[Stdcall]<nint, int, nint, int, int*, int>)(*(nint**)expanded)[5])(expanded, 0, original, 0, &distance) >= 0 && distance == 0)
                return new(rect.X, rect.Y, 1, rect.Height);
            if (((delegate* unmanaged[Stdcall]<nint, int, nint, int, int*, int>)(*(nint**)expanded)[5])(expanded, 1, original, 0, &distance) >= 0 && distance == 0)
                return new(rect.Right, rect.Y, 1, rect.Height);
            return null;
        }
        finally { if (expanded != 0) Marshal.Release(expanded); }
    }
    private static Rectangle? PreviousCharacterCaretBounds(nint element, nint caret)
    {
        nint previous = 0, pattern = 0;
        try
        {
            // At the end of a XAML edit, expanding the caret forward can yield an
            // empty range. Extend only a detached copy toward the prior character.
            if (!CompareEndpoints(caret, 0, caret, 1, out int span) || span != 0 ||
                ((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)caret)[3])(caret, &previous) != 0 || previous == 0)
                return null;
            int moved = 0;
            // IUIAutomationTextRange::MoveEndpointByUnit follows Move in the SDK vtable.
            if (((delegate* unmanaged[Stdcall]<nint, int, int, int, int*, int>)(*(nint**)previous)[14])(previous, 0, 0, -1, &moved) != 0 ||
                moved != -1 || !CompareEndpoints(previous, 0, caret, 0, out int start) || start >= 0 ||
                !CompareEndpoints(previous, 1, caret, 0, out int end) || end != 0 ||
                Bounds(previous) is not { Width: >= 2 and <= 128 } glyph) return null;

            pattern = Pattern(element, 10014, new("32eba289-3583-42c9-9c59-3b6d9a1e9b6a"));
            if (pattern == 0) return null;
            int middle = glyph.Top + glyph.Height / 2;
            bool? left = PointMatchesCaret(pattern, glyph.Left, middle, caret);
            bool? right = PointMatchesCaret(pattern, glyph.Right - 1, middle, caret);
            // Hit-test both edges so right-to-left layout and ambiguous provider
            // replies cannot turn a character rectangle into a guessed caret.
            if (left is null || right is null || left == right) return null;
            int x = left == true ? glyph.Left : glyph.Right;
            return x < int.MaxValue ? new(x, glyph.Top, 1, glyph.Height) : null;
        }
        finally { foreach (nint value in new[] { previous, pattern }) if (value != 0) Marshal.Release(value); }
    }
    private static bool? PointMatchesCaret(nint pattern, int x, int y, nint caret)
    {
        nint hit = 0;
        try
        {
            var point = new NativePoint { X = x, Y = y };
            if (((delegate* unmanaged[Stdcall]<nint, NativePoint, nint*, int>)(*(nint**)pattern)[3])(pattern, point, &hit) != 0 || hit == 0 ||
                !CompareEndpoints(hit, 0, hit, 1, out int span) || span != 0 ||
                !CompareEndpoints(hit, 0, caret, 0, out int distance)) return null;
            return distance == 0;
        }
        finally { if (hit != 0) Marshal.Release(hit); }
    }
    private static bool CompareEndpoints(nint range, int endpoint, nint other, int target, out int distance)
    {
        int result = 0;
        int status = ((delegate* unmanaged[Stdcall]<nint, int, nint, int, int*, int>)(*(nint**)range)[5])
            (range, endpoint, other, target, &result);
        distance = result;
        return status == 0;
    }
    private static Rectangle? Bounds(nint range)
    {
        nint array = 0;
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)range)[10])(range, &array) < 0 || array == 0) return null;
        try
        {
            if (SafeArrayGetDim(array) != 1 || SafeArrayGetVartype(array, out ushort elementType) < 0 || elementType != 5 ||
                SafeArrayGetLBound(array, 1, out int lower) < 0 || SafeArrayGetUBound(array, 1, out int upper) < 0 ||
                (long)upper - lower + 1 != 4) return null;
            if (SafeArrayAccessData(array, out nint data) < 0) return null;
            try
            {
                double* values = (double*)data;
                double x = values[0], y = values[1], width = values[2], height = values[3];
                if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(width) || !double.IsFinite(height) ||
                    x < int.MinValue || y < int.MinValue || x + Math.Max(1, width) > int.MaxValue || y + height > int.MaxValue ||
                    height is < 2 or > 256 || width is < 0 or > 4096) return null;
                return new((int)Math.Floor(x), (int)Math.Floor(y), Math.Max(1, (int)Math.Ceiling(width)), (int)Math.Ceiling(height));
            }
            finally { SafeArrayUnaccessData(array); }
        }
        finally { SafeArrayDestroy(array); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { internal int Left, Top, Right, Bottom;internal readonly Rectangle Area => Rectangle.FromLTRB(Left, Top, Right, Bottom); }
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo { internal int Size, Flags;internal nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;internal NativeRect Rect; }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint id, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref NativePoint point);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder value, int length);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)] private static extern int GetWindowLong(nint window, int index);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, int mode);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid clsid, nint outer, uint context, ref Guid iid, out nint value);
    [DllImport("oleaut32.dll")] private static extern uint SafeArrayGetDim(nint array);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayGetVartype(nint array, out ushort value);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayGetLBound(nint array, uint dimension, out int value);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayGetUBound(nint array, uint dimension, out int value);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayAccessData(nint array, out nint value);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayUnaccessData(nint array);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayDestroy(nint array);
    [DllImport("oleaut32.dll")] private static extern int VariantClear(nint value);
}
