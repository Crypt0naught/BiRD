using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

public static class Desktop
{
    // Mouse hook forwarding can round-trip ExtraInfo through a signed Win32
    // value. Use a positive, nonzero marker that survives either extension.
    internal static readonly nuint InjectionTag =
        (BitConverter.ToUInt32(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)) & 0x7fff_ffffU) | 1U;
    private static readonly object Gate = new();
    private static readonly object ReleaseGate = new();
    private static readonly InputReleases<Input> Releases = new(Inject);
    private static long sequence;
    private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().Single(c => c.MimeType == "image/jpeg");
    public static Rectangle Bounds => Screen.PrimaryScreen?.Bounds ?? throw new InvalidOperationException("No interactive display.");
    public static Frame Capture(int quality, int maxWidth, bool synthetic, bool focusedWindow = false)
    {
        if (quality is < 20 or > 90 || maxWidth is < 320 or > 3840) throw new ArgumentException("Quality must be 20..90; width 320..3840.");
        lock (Gate)
        {
            var watch = Stopwatch.StartNew();
            if (focusedWindow && synthetic) throw new InvalidOperationException("A synthetic host has no focused window.");
            var (bitmap, bounds) = focusedWindow
                ? ClipboardCapture.GrabImage(new Request(ClipboardWire.Window))
                : GrabPrimary(synthetic);
            using var source = bitmap;
            int width = Math.Min(maxWidth, bounds.Width);
            int height = Math.Max(1, (int)((long)bounds.Height * width / bounds.Width));
            using var resized = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(resized))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                graphics.DrawImage(source, 0, 0, width, height);
            }
            using var output = new MemoryStream();
            WriteJpeg(resized, output, quality);
            return new Frame(Convert.ToBase64String(output.ToArray()), width, height, bounds.Width, bounds.Height,
                bounds.X, bounds.Y, watch.Elapsed.TotalMilliseconds, Interlocked.Increment(ref sequence));
        }
    }

    internal static void WriteJpeg(Image image, Stream output, int quality)
    {
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
        image.Save(output, Jpeg, parameters);
    }

    private static (Bitmap Image, Rectangle Bounds) GrabPrimary(bool synthetic)
    {
        var bounds = synthetic ? new Rectangle(0, 0, 1280, 720) : Bounds;
        if ((long)bounds.Width * bounds.Height > DisplayLayout.MaxPixels)
            throw new InvalidOperationException("Display exceeds capture limit.");
        var image = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        try
        {
            using var graphics = Graphics.FromImage(image);
            PaintCapture(graphics, bounds, synthetic, sequence);
            return (image, bounds);
        }
        catch { image.Dispose(); throw; }
    }

    internal static void PaintCapture(Graphics graphics, Rectangle bounds, bool synthetic, long frame)
    {
        if (!synthetic)
        {
            graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
            return;
        }
        using var background = new SolidBrush(Color.FromArgb(18, 26, 38));
        graphics.FillRectangle(background, new Rectangle(Point.Empty, bounds.Size));
        using var font = new Font("Segoe UI", 28);
        graphics.DrawString("BetterRemoteDesktop protocol test\nSynthetic pixels — no desktop capture", font, Brushes.White, 32, 40);
        graphics.FillRectangle(Brushes.CornflowerBlue, (frame * 17) % 1000, 250, 160, 160);
    }

    [StructLayout(LayoutKind.Sequential)] struct Input { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)] struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)] struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] struct KeyboardInput { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [ThreadStatic] private static ILocalInputBlock? inputBlock;

    internal static InputRoute RouteInput(ILocalInputBlock? block)
    {
        var route = new InputRoute(inputBlock);
        inputBlock = block;
        return route;
    }

    internal readonly struct InputRoute(ILocalInputBlock? previous) : IDisposable
    {
        public void Dispose() => inputBlock = previous;
    }

    private static int Inject(Input[] inputs) => Inject(inputs, null);

    private static int Inject(Input[] inputs, Point? pointer)
    {
        ConsoleDesktop.VerifyInputDesktop();
        int SendNative() => (int)SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        if (inputBlock is not { } block) return SendNative();
        var (sent, error) = block.Invoke(() => {
            int count = SendNative(), failure = Marshal.GetLastPInvokeError();
            block.RecordInjection(inputs.Length, count);
            return (count, failure);
        }, pointer);
        Marshal.SetLastPInvokeError(error);
        return sent;
    }
    private static InvalidOperationException InputFailure(int error) =>
        new("Input injection failed; verify desktop session, lock state, and process integrity. Win32=" + error);
    static void Send(params Input[] inputs)
    {
        if (Inject(inputs) != inputs.Length) throw InputFailure(Marshal.GetLastWin32Error());
    }
    internal static void RetryInputReleases()
    {
        lock (ReleaseGate)
        {
            if (!Releases.HasPending) return;
            CheckInteractive();
            if (!Releases.Retry()) throw InputFailure(Marshal.GetLastWin32Error());
        }
    }
    private static void Tap(Input[] downs, Input[] ups)
    {
        lock (ReleaseGate)
        {
            RetryInputReleases();
            if (Releases.Tap(downs, ups)) return;
            int error = Marshal.GetLastWin32Error();
            try { RetryInputReleases(); } catch (InvalidOperationException) { /* The host retries pending releases. */ }
            throw InputFailure(error);
        }
    }
    private static readonly int CurrentSessionId = Process.GetCurrentProcess().SessionId;

    public static void CheckInteractive()
    {
        if (!Environment.UserInteractive || CurrentSessionId == 0)
            throw new InvalidOperationException("Run the host in the logged-in desktop session, not as a service.");
        var desktop = OpenInputDesktop(0, false, 0x0100);
        if (desktop == IntPtr.Zero) throw new InvalidOperationException("Interactive input desktop is unavailable or locked.");
        CloseDesktop(desktop);
    }
    static Input Mouse(uint flags, int x = 0, int y = 0, uint data = 0) => new() { Type = 0, Data = new InputUnion { Mouse = new MouseInput { Flags = flags, X = x, Y = y, Data = data, Extra = InjectionTag } } };
    static Input Key(ushort key, bool up, ushort scan = 0, bool unicode = false) => new() { Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { Key = key, Scan = scan, Flags = (up ? 2u : 0u) | (unicode ? 4u : 0u) | (!unicode && IsExtended(key) ? 1u : 0u) } } };
    static bool IsExtended(ushort key) => key is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x5B or 0x5C;
    internal static void CheckPoint(Point point)
    {
        if (!DisplayLayout.Contains(DisplayLayout.ReadCached(), point))
            throw new ArgumentException("Coordinates must be inside a remote monitor's source-pixel bounds.");
    }
    public static void Move(int x, int y)
    {
        CheckPoint(new Point(x, y));
        var desktop = SystemInformation.VirtualScreen;
        var move = Mouse(0x0001 | 0x8000 | 0x4000,
            (int)Math.Round((x - desktop.Left) * 65535.0 / Math.Max(1, desktop.Width - 1)),
            (int)Math.Round((y - desktop.Top) * 65535.0 / Math.Max(1, desktop.Height - 1)));
        if (Inject([move], new Point(x, y)) != 1) throw InputFailure(Marshal.GetLastWin32Error());
    }
    public static void Click(int x, int y, string button, string[]? modifiers = null)
    {
        uint down = button switch { "left" => 2u, "right" => 8u, "middle" => 32u, _ => throw new ArgumentException("Button must be left, right, or middle.") };
        ushort[] keys = modifiers is null ? [] : ModifiedClick.Keys(modifiers);
        Move(x, y);
        var (downs, ups) = ClickInputs(down, keys);
        Tap(downs, ups);
    }

    private static (Input[] Downs, Input[] Ups) ClickInputs(uint down, ushort[] keys) =>
        ([..keys.Select(key => Key(key, false)), Mouse(down)],
         [Mouse(down * 2), ..keys.Reverse().Select(key => Key(key, true))]);

    internal static void TestModifiedClickReleases()
    {
        var (downs, ups) = ClickInputs(2, ModifiedClick.Keys(["ctrl", "shift"]));
        if (downs.Length != 3 || downs[0].Data.Keyboard.Key != 0x11 || downs[1].Data.Keyboard.Key != 0x10 ||
            downs[2].Data.Mouse.Flags != 2 || ups[0].Data.Mouse.Flags != 4 ||
            ups[1].Data.Keyboard.Key != 0x10 || ups[2].Data.Keyboard.Key != 0x11 ||
            ups.Skip(1).Any(input => input.Data.Keyboard.Flags != 2))
            throw new InvalidOperationException("Modifier-click event order is incorrect.");
        for (int prefix = 0; prefix < downs.Length + ups.Length; prefix++)
        {
            var restored = new List<Input>();
            bool first = true;
            var releases = new InputReleases<Input>(events =>
            {
                if (first) { first = false; return prefix; }
                restored.AddRange(events);
                return events.Length;
            });
            if (releases.Tap(downs, ups) || !releases.Retry() || releases.HasPending)
                throw new InvalidOperationException("Modifier-click releases were not recovered.");
            int pressed = Math.Min(prefix, downs.Length), released = Math.Max(0, prefix - downs.Length);
            if (!restored.SequenceEqual(ups[(ups.Length - pressed + released)..]))
                throw new InvalidOperationException("Modifier-click released the wrong inputs.");
        }
    }
    internal static void BeginDrag(int x, int y)
    {
        Move(x, y);
        Send(Mouse(2));
    }
    internal static void ReleaseDrag()
    {
        lock (ReleaseGate)
        {
            Releases.Remember(Mouse(4));
            RetryInputReleases();
        }
    }
    internal static void ClickVisual(int x, int y, TargetAppearance target)
    {
        if (target.Width is < 48 or > VideoFormat.DetailWidth || target.Height is < 48 or > VideoFormat.DetailHeight || target.Width % 16 != 0 || target.Height % 16 != 0 ||
            target.Luma is not { Length: VisualTarget.SampleCount })
            throw new ArgumentException("Invalid visual target.");
        var requested = new Point(x, y);
        using var capture = new VideoCapture(synthetic: false, maxWidth: target.Width, monitor: target.Monitor,
            encodedSize: new Size(target.Width, target.Height));
        var pixels = capture.Grab(1, heartbeat: true)!;
        if (VisualTarget.Resolve(pixels, capture.Format, requested, target) is not { } point)
            throw new InvalidOperationException("The visual target is missing or ambiguous.");
        if (point != requested)
        {
            const uint rootWindow = 2;
            var window = GetAncestor(WindowFromPoint(requested), rootWindow);
            if (window == IntPtr.Zero || window != GetAncestor(WindowFromPoint(point), rootWindow))
                throw new InvalidOperationException("The visual target is in another window.");
        }
        Click(point.X, point.Y, "left");
    }
    public static void Scroll(int delta)
    {
        if (delta is < -1200 or > 1200) throw new ArgumentException("Scroll delta must be -1200..1200.");
        Send(Mouse(0x0800, data: unchecked((uint)delta)));
    }
    public static void Type(string text)
    {
        if (text.Length > 4096) throw new ArgumentException("Text exceeds 4096 characters.");
        foreach (char ch in text) Tap([Key(0, false, ch, true)], [Key(0, true, ch, true)]);
    }
    public static ushort[] ParseChord(string chord)
    {
        var parts = chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 5) throw new ArgumentException("Use a key or chord such as Ctrl+Shift+S.");
        return parts.Select(p =>
        {
            var name = p.ToLowerInvariant() switch { "ctrl" or "control" => "ControlKey", "alt" => "Menu", "shift" => "ShiftKey", "win" => "LWin", "esc" => "Escape", "pageup" => "Prior", "pagedown" => "Next", _ => p };
            if (name.Length == 1 && char.IsAsciiDigit(name[0])) name = "D" + name;
            if (!Enum.TryParse<Keys>(name, true, out var key) || !Enum.IsDefined(key) || (int)key is < 1 or > 254)
                throw new ArgumentException("Unknown key: " + p);
            return (ushort)key;
        }).ToArray();
    }
    public static void Chord(string chord)
    {
        var keys = ParseChord(chord);
        Tap(keys.Select(key => Key(key, false)).ToArray(), keys.Reverse().Select(key => Key(key, true)).ToArray());
    }
    public static void KeepAwake(CancellationToken ct, bool jiggle)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                SetThreadExecutionState(0x80000003);
                if (jiggle) { try { CheckInteractive(); Send(Mouse(1, 1), Mouse(1, -1)); } catch { /* Locked desktop: don't claim input succeeded. */ } }
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            }
        }
        finally { SetThreadExecutionState(0x80000000); }
    }
}
