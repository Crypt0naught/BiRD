using System.Runtime.InteropServices;
using System.Text.Json;

namespace BetterRemoteDesktop;

// Send a bounded standard cursor identifier, never a host-process handle.
internal sealed record RemoteCursor(int Shape, int X, int Y)
{
    internal const string PresentationPointer = "presentation-pointer-v1";
    internal static readonly int[] Shapes = [32512, 32513, 32514, 32515, 32516,
        32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651];

    internal static RemoteCursor Capture()
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info)) return new(32512, int.MinValue, int.MinValue);
        int shape = 32512;
        if ((info.Flags & 1) != 0)
            foreach (int id in Shapes)
                if (info.Handle == LoadCursor(IntPtr.Zero, (IntPtr)id)) { shape = id; break; }
        return new(shape, info.Position.X, info.Position.Y);
    }

    internal static Point? VisiblePosition()
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        return GetCursorInfo(ref info) && (info.Flags & 1) != 0 ? info.Position : null;
    }

    [System.Text.Json.Serialization.JsonIgnore]
    internal Cursor Local => Shape switch
    {
        32513 => Cursors.IBeam, 32514 => Cursors.WaitCursor, 32515 => Cursors.Cross,
        32516 => Cursors.UpArrow, 32642 => Cursors.SizeNWSE, 32643 => Cursors.SizeNESW,
        32644 => Cursors.SizeWE, 32645 => Cursors.SizeNS, 32646 => Cursors.SizeAll,
        32648 => Cursors.No, 32649 => Cursors.Hand, 32650 => Cursors.AppStarting,
        32651 => Cursors.Help, _ => Cursors.Default
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo { internal int Size, Flags; internal IntPtr Handle; internal Point Position; }
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll", EntryPoint = "LoadCursorW")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr id);
}

public sealed partial class Viewer
{
    private bool cursorOverPicture;
    private RemoteCursor? remoteCursor;
    private bool TrackingCursor => media.Visible && Visible && FindForm()?.ContainsFocus == true && cursorOverPicture && CanSendInput() &&
        MapRemotePoint(picture.PointToClient(MousePosition), clamp: press is not null) is not null;

    private void ReadRemoteCursor(JsonElement reply)
    {
        if (!TrackingCursor) return;
        if (reply.TryGetProperty("cursor", out var value) && value.ValueKind == JsonValueKind.Object)
            remoteCursor = value.Deserialize<RemoteCursor>(Wire.Json);
        ApplyRemoteCursor();
    }

    private void ApplyRemoteCursor()
    {
        if (!media.Visible || !Visible || FindForm()?.ContainsFocus != true) return;
        var point = TrackingCursor ? MapRemotePoint(picture.PointToClient(MousePosition), clamp: press is not null) : null;
        picture.Cursor = point is { } p && remoteCursor is { } cursor && p.X == cursor.X && p.Y == cursor.Y
            ? cursor.Local : Cursors.Default;
    }

    private void ResetCursorTracking()
    {
        cursorOverPicture = false;
        remoteCursor = null;
        if (media.Visible && Visible && FindForm()?.ContainsFocus == true) picture.Cursor = Cursors.Default;
    }
}
