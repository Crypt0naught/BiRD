using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal static unsafe partial class TypingCaretReader
{
    private static readonly Guid AccessibleId = new("618736e0-3c3d-11cf-810c-00aa00389b71");
    private static readonly Guid Accessible2Id = new("e89f726e-c4f4-4c19-bb19-b647d7fa8478");
    private static readonly Guid AccessibleTextId = new("24fd2ffb-3aad-4a08-8335-a3ad89c0fb4b");
    private static readonly Guid ServiceProviderId = new("6d5140c1-7436-11ce-8034-00aa006009fa");

    private static bool VerifyAutomationEditability(nint element, nint range, nint foreground, Rectangle field, bool? textReadOnly,
        bool needsCaret, out Rectangle? fallbackCaret, out string source)
    {
        fallbackCaret = null;
        source = "uia";
        GetWindowThreadProcessId(foreground, out uint foregroundProcess);
        if (!ReadInteger(element, 20, out int process) || process == 0 || process != foregroundProcess ||
            !ReadInteger(element, 21, out int controlType) ||
            !ReadInteger(element, 28, out int enabled) || enabled == 0 ||
            !ReadInteger(element, 38, out int offscreen) || offscreen != 0) return false;

        string? framework = ReadString(element, 40);
        if (framework == "XAML" && controlType == 50004 && ReadString(element, 30) == "TextBox")
        {
            // XAML's own TextBox reports its actual IsReadOnly state. A generic
            // accessibility Edit role alone can be assigned to non-editable content.
            if (textReadOnly != false || ReadValueReadOnly(element) != false) return false;
            if (needsCaret) fallbackCaret = PreviousCharacterCaretBounds(element, range);
            return true;
        }
        if (framework == "Chrome" && controlType is 50003 or 50004 or 50030)
        {
            // Chromium can report the same writable claim on both UIA patterns
            // for a noneditable ARIA textbox. Its IA2 state is independently
            // derived from the editor's underlying accessibility state.
            bool editable = ReadValueReadOnly(element) != true && HasFocusedAccessibleEditState(foreground, field, needsCaret, out fallbackCaret);
            if (fallbackCaret is not null) source = "ia2";
            return editable;
        }
        return false;
    }

    private static bool? ReadValueReadOnly(nint element)
    {
        nint pattern = Pattern(element, 10002, new("a94cd8b1-0844-4cd6-9d2d-640537ab39e9"));
        if (pattern == 0) return null;
        try { return ReadInteger(pattern, 5, out int readOnly) ? readOnly != 0 : null; }
        finally { Marshal.Release(pattern); }
    }

    private static bool ReadInteger(nint obj, int slot, out int value)
    {
        int result = 0;
        int status = ((delegate* unmanaged[Stdcall]<nint, int*, int>)(*(nint**)obj)[slot])(obj, &result);
        value = result;
        return status == 0;
    }

    private static string? ReadString(nint obj, int slot)
    {
        nint value = 0;
        try
        {
            int status = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)obj)[slot])(obj, &value);
            return status == 0 && value != 0 ? Marshal.PtrToStringBSTR(value) : null;
        }
        finally { if (value != 0) Marshal.FreeBSTR(value); }
    }

    private static bool HasFocusedAccessibleEditState(nint foreground, Rectangle field, bool needsCaret, out Rectangle? caret)
    {
        caret = null;
        nint accessible = 0;
        try
        {
            Guid iid = AccessibleId;
            const uint objIdClient = unchecked((uint)-4);
            if (AccessibleObjectFromWindow(foreground, objIdClient, ref iid, out accessible) != 0 || accessible == 0) return false;
            for (int depth = 0; depth < 6; depth++)
            {
                if (AccessibleEditStateMatches(accessible, field, needsCaret, out caret)) return true;
                nint next = FocusedAccessibleChild(accessible);
                if (next == 0) return false;
                if (next == accessible) { Marshal.Release(next); return false; }
                Marshal.Release(accessible);
                accessible = next;
            }
            return false;
        }
        finally { if (accessible != 0) Marshal.Release(accessible); }
    }

    private static nint FocusedAccessibleChild(nint accessible)
    {
        AccessibilityVariant focus = default;
        nint child = 0;
        try
        {
            // IAccessible::get_accFocus returns a dispatch pointer, a child ID,
            // or CHILDID_SELF. Only a concrete child can supply its own IA2 state.
            if (((delegate* unmanaged[Stdcall]<nint, AccessibilityVariant*, int>)(*(nint**)accessible)[18])(accessible, &focus) != 0) return 0;
            if (focus.Type == 9 && focus.Value != 0) // VT_DISPATCH
                return QueryAccessible(focus.Value, AccessibleId);
            if (focus.Type != 3 || (int)focus.Value == 0) return 0; // VT_I4, CHILDID_SELF
            if (((delegate* unmanaged[Stdcall]<nint, AccessibilityVariant, nint*, int>)(*(nint**)accessible)[9])(accessible, focus, &child) != 0 ||
                child == 0) return 0;
            return QueryAccessible(child, AccessibleId);
        }
        finally
        {
            if (child != 0) Marshal.Release(child);
            VariantClear((nint)(&focus));
        }
    }

    private static bool AccessibleEditStateMatches(nint accessible, Rectangle field, bool needsCaret, out Rectangle? caret)
    {
        caret = null;
        var self = new AccessibilityVariant { Type = 3 }; // VT_I4, CHILDID_SELF
        AccessibilityVariant state = default;
        try
        {
            if (((delegate* unmanaged[Stdcall]<nint, AccessibilityVariant, AccessibilityVariant*, int>)(*(nint**)accessible)[14])(accessible, self, &state) != 0 ||
                state.Type != 3 || !UsableAccessibleState((int)state.Value)) return false;
        }
        finally { VariantClear((nint)(&state)); }

        int x = 0, y = 0, width = 0, height = 0;
        if (((delegate* unmanaged[Stdcall]<nint, int*, int*, int*, int*, AccessibilityVariant, int>)(*(nint**)accessible)[22])
            (accessible, &x, &y, &width, &height, self) != 0 ||
            width <= 0 || height <= 0 || Math.Abs((long)x - field.X) > 2 || Math.Abs((long)y - field.Y) > 2 ||
            Math.Abs((long)width - field.Width) > 2 || Math.Abs((long)height - field.Height) > 2) return false;

        nint service = QueryAccessible(accessible, ServiceProviderId), ia2 = 0;
        if (service == 0) return false;
        try
        {
            Guid serviceId = AccessibleId, iid = Accessible2Id;
            // IServiceProvider::QueryService, followed by IAccessible2::get_states.
            if (((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, nint*, int>)(*(nint**)service)[3])(service, &serviceId, &iid, &ia2) != 0 ||
                ia2 == 0 || !ReadInteger(ia2, 35, out int extended)) return false;
            if ((extended & 0xC) != 0x8) return false; // IA2_STATE_EDITABLE without IA2_STATE_DEFUNCT.
            if (needsCaret) caret = ReadAccessibleCaret(service);
            return true;
        }
        finally
        {
            if (ia2 != 0) Marshal.Release(ia2);
            Marshal.Release(service);
        }
    }

    private static Rectangle? ReadAccessibleCaret(nint service)
    {
        nint text = 0;
        try
        {
            Guid serviceId = AccessibleId, iid = AccessibleTextId;
            if (((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, nint*, int>)(*(nint**)service)[3])(service, &serviceId, &iid, &text) != 0 ||
                text == 0 || !ReadInteger(text, 7, out int selections) || selections != 0 ||
                !ReadInteger(text, 5, out int offset) || offset < 0) return null;
            int x = 0, y = 0, width = 0, height = 0;
            // IAccessibleText::characterExtents uses physical screen coordinates
            // for coordinate type 0. A wide extent describes a glyph or a field,
            // so it cannot by itself promise the insertion caret's position.
            if (((delegate* unmanaged[Stdcall]<nint, int, int, int*, int*, int*, int*, int>)(*(nint**)text)[6])
                (text, offset, 0, &x, &y, &width, &height) != 0 || width is < 0 or > 4 || height is < 2 or > 256 ||
                x == int.MaxValue || (long)y + height > int.MaxValue ||
                !ReadInteger(text, 5, out int confirmedOffset) || confirmedOffset != offset) return null;
            return new(x, y, 1, height);
        }
        finally { if (text != 0) Marshal.Release(text); }
    }

    private static bool UsableAccessibleState(int state)
    {
        const int focused = 0x00000004;
        const int excluded = 0x20018041; // Protected, offscreen, invisible, read-only, unavailable.
        return (state & (focused | excluded)) == focused;
    }

    private static nint QueryAccessible(nint obj, Guid iid)
    {
        if (Marshal.QueryInterface(obj, in iid, out nint result) == 0) return result;
        if (result != 0) Marshal.Release(result);
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccessibilityVariant
    {
        internal ushort Type, Reserved1, Reserved2, Reserved3;
        internal nint Value, RecordInfo;
    }

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(nint window, uint objectId, ref Guid iid, out nint value);
}
