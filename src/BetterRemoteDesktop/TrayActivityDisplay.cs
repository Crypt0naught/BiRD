using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace BetterRemoteDesktop
{
    // Also compiled by Windows PowerShell for the Host Only tray.
    public sealed class TrayActivityDisplay : IDisposable
    {
        internal const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\BetterRemoteDesktop";
        internal const string ServiceValue = "RemoteTrayActivity";
        internal static readonly TimeSpan ServiceLifetime = TimeSpan.FromSeconds(4);
        private static readonly TimeSpan BannerAutoHide = TimeSpan.FromSeconds(5);

        private readonly NotifyIcon tray;
        private readonly Icon idleIcon;
        private readonly Icon activeIcon;
        private readonly string idleText;
        private readonly ActivityLabel indicator;
        private readonly System.Windows.Forms.Timer blink = new System.Windows.Forms.Timer { Interval = 500 };
        private readonly Mutex indicatorLease = new Mutex(false, @"Local\BetterRemoteDesktop.ActivityLabel");
        private readonly uint session;
        private string shown = "";
        private DateTime bannerUntilUtc = DateTime.MinValue;
        private int lastViewerCount;
        private bool ownsIndicator;
        private bool bright;

        public TrayActivityDisplay(NotifyIcon tray)
        {
            this.tray = tray;
            idleIcon = tray.Icon ?? SystemIcons.Application;
            idleText = tray.Text;
            activeIcon = MarkActive(idleIcon);
            indicator = new ActivityLabel(idleIcon, activeIcon);
            blink.Tick += delegate
            {
                bright = !bright;
                RefreshPulse();
                if (shown.Length != 0 && DateTime.UtcNow >= bannerUntilUtc) HideBannerWindow();
            };
            using (var process = Process.GetCurrentProcess()) session = (uint)process.SessionId;
        }

        internal static string EncodeServiceActivity(string description, DateTime now)
        {
            return (now + ServiceLifetime).Ticks.ToString(CultureInfo.InvariantCulture) + "|" + description;
        }

        internal static string DecodeServiceActivity(string value, DateTime now)
        {
            int separator = value.IndexOf('|');
            long expires;
            if (separator <= 0 || value.Length > 160 ||
                !long.TryParse(value.Substring(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out expires) ||
                expires <= now.Ticks || expires - now.Ticks > ServiceLifetime.Ticks) return "";
            return value.Substring(separator + 1);
        }

        public static string ReadServiceActivity()
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(ServiceKey))
                    return DecodeServiceActivity(key == null ? "" : key.GetValue(ServiceValue) as string ?? "", DateTime.UtcNow);
            }
            catch (System.IO.IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
            catch (System.Security.SecurityException) { return ""; }
        }

        private static bool IsControlDescription(string description)
        {
            return description.StartsWith("Remote control", StringComparison.Ordinal) ||
                description.StartsWith("Agentic has control", StringComparison.Ordinal) ||
                description.StartsWith("Codex has control", StringComparison.Ordinal);
        }

        private static int ExtractViewerCount(string description)
        {
            if (string.IsNullOrEmpty(description)) return 0;
            // Pure ASCII escapes so Windows PowerShell 5.1 Add-Type (ANSI codepage) matches identically.
            const string prefix = "BiRD \u00b7 ";
            const string suffix = " remote viewers";
            if (description.Length > prefix.Length + suffix.Length &&
                description.StartsWith(prefix, StringComparison.Ordinal) && description.EndsWith(suffix, StringComparison.Ordinal))
            {
                string number = description.Substring(prefix.Length, description.Length - prefix.Length - suffix.Length);
                int parsed;
                if (int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) && parsed > 0)
                    return parsed;
            }
            const string controlSuffix = " viewers)";
            int openParen = description.LastIndexOf(" (", StringComparison.Ordinal);
            if (openParen > 0 && description.EndsWith(controlSuffix, StringComparison.Ordinal))
            {
                int start = openParen + 2;
                int length = description.Length - controlSuffix.Length - start;
                if (length > 0)
                {
                    int parsed;
                    if (int.TryParse(description.Substring(start, length), NumberStyles.None, CultureInfo.InvariantCulture, out parsed) && parsed > 0)
                        return parsed;
                }
            }
            return 1;
        }

        public void Update(string description, bool showLocally)
        {
            DateTime nowUtc = DateTime.UtcNow;
            if (shown != description)
            {
                bool wasActive = shown.Length != 0;
                bool isControl = IsControlDescription(description);
                int extracted = ExtractViewerCount(description);
                int nextCount = isControl && extracted <= 1 ? Math.Max(1, lastViewerCount) : extracted;
                bool showBanner = description.Length != 0 &&
                    (!wasActive || nextCount > lastViewerCount || (isControl && !IsControlDescription(shown)));
                shown = description;
                lastViewerCount = description.Length == 0 ? 0 : nextCount;
                if (description.Length == 0) bannerUntilUtc = DateTime.MinValue;
                else if (showBanner) bannerUntilUtc = nowUtc + BannerAutoHide;

                bool active = shown.Length != 0;
                if (active != wasActive)
                {
                    bright = active;
                    blink.Enabled = active;
                    RefreshPulse();
                }
                // Windows PowerShell runs on .NET Framework, where the tooltip limit is 63.
                tray.Text = shown.Length == 0 ? idleText : shown.Length <= 63 ? shown :
                    shown.Substring(0, char.IsHighSurrogate(shown[61]) ? 61 : 62) + "\u2026";
            }

            if (!showLocally || shown.Length == 0 || session != WTSGetActiveConsoleSessionId())
            {
                HideIndicator();
                return;
            }
            if (!ownsIndicator)
            {
                try { ownsIndicator = indicatorLease.WaitOne(0); }
                catch (AbandonedMutexException) { ownsIndicator = true; }
            }
            // Keep indicatorLease held while active so an older tray instance cannot steal it and show a stuck banner.
            if (nowUtc >= bannerUntilUtc)
            {
                HideBannerWindow();
                return;
            }
            if (ownsIndicator) indicator.ShowActivity(shown);
        }

        private void RefreshPulse()
        {
            tray.Icon = bright ? activeIcon : idleIcon;
            indicator.SetPulse(bright);
        }

        private void HideBannerWindow()
        {
            try { if (indicator.Visible) indicator.Hide(); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private void HideIndicator()
        {
            HideBannerWindow();
            if (!ownsIndicator) return;
            try
            {
                try { indicatorLease.ReleaseMutex(); }
                catch (ApplicationException) { }
                catch (ObjectDisposedException) { }
            }
            finally { ownsIndicator = false; }
        }

        public void Dispose()
        {
            try { blink.Stop(); } catch (ObjectDisposedException) { }
            blink.Dispose();
            HideIndicator();
            try
            {
                if (tray.Visible)
                {
                    tray.Icon = idleIcon;
                    tray.Text = idleText;
                }
            }
            catch (NullReferenceException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            try { indicator.Dispose(); } catch (ObjectDisposedException) { }
            try { activeIcon.Dispose(); } catch (ObjectDisposedException) { }
            try { indicatorLease.Dispose(); } catch (ObjectDisposedException) { }
        }

        private static Icon MarkActive(Icon source)
        {
            using (var bitmap = source.ToBitmap())
            {
                using (var graphics = Graphics.FromImage(bitmap))
                using (var fill = new SolidBrush(Color.FromArgb(60, 224, 120)))
                {
                    graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    int size = Math.Max(6, bitmap.Width / 2);
                    int x = bitmap.Width - size, y = bitmap.Height - size;
                    graphics.FillEllipse(Brushes.Black, x, y, size, size);
                    graphics.FillEllipse(fill, x + 1, y + 1, size - 2, size - 2);
                }
                IntPtr handle = bitmap.GetHicon();
                try
                {
                    using (var icon = Icon.FromHandle(handle)) return (Icon)icon.Clone();
                }
                finally { DestroyIcon(handle); }
            }
        }

        private sealed class ActivityLabel : Form
        {
            private static readonly IntPtr TopmostWindow = new IntPtr(-1);
            private const uint KeepPositionAndFocus = 0x0001 | 0x0002 | 0x0010; // No size, move, or activation.
            private readonly Bitmap image;
            private readonly Bitmap idleImage;
            private readonly Label label;
            private readonly PictureBox picture;

            internal ActivityLabel(Icon idle, Icon active)
            {
                image = active.ToBitmap();
                idleImage = idle.ToBitmap();
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                ShowInTaskbar = false;
                TopMost = true;
                Opacity = .96;
                BackColor = Color.FromArgb(27, 32, 40);
                ForeColor = Color.White;
                AccessibleName = "BiRD remote activity";
                label = new Label { TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
                picture = new PictureBox { Image = image, SizeMode = PictureBoxSizeMode.Zoom };
                Controls.Add(picture);
                Controls.Add(label);
            }

            internal void SetPulse(bool bright)
            {
                picture.Image = bright ? image : idleImage;
            }

            protected override bool ShowWithoutActivation { get { return true; } }

            protected override CreateParams CreateParams
            {
                get
                {
                    var parameters = base.CreateParams;
                    parameters.ExStyle |= 0x08000000 | 0x00000080 | 0x00000020; // No activate, tool window, click-through.
                    return parameters;
                }
            }

            internal void ShowActivity(string description)
            {
                var screen = Screen.PrimaryScreen ?? Screen.FromPoint(Point.Empty);
                var area = screen.WorkingArea;
                int icon = SystemInformation.SmallIconSize.Width;
                int padding = Math.Max(6, icon / 2);
                var text = TextRenderer.MeasureText(description, label.Font);
                int height = Math.Max(icon, text.Height) + padding * 2;
                int width = Math.Min(text.Width + icon + padding * 3, Math.Max(1, area.Width - padding * 2));
                int x = area.Left > screen.Bounds.Left ? area.Left + padding : area.Right - width - padding;
                int y = area.Top > screen.Bounds.Top ? area.Top + padding : area.Bottom - height - padding;
                label.Text = description;
                picture.Bounds = new Rectangle(padding, (height - icon) / 2, icon, icon);
                label.Bounds = new Rectangle(icon + padding * 2, 0, Math.Max(1, width - icon - padding * 3), height);
                Bounds = new Rectangle(x, y, width, height);
                if (!Visible) Show();
                // A full-screen or always-on-top window can be raised after the label was shown.
                SetWindowPos(Handle, TopmostWindow, 0, 0, 0, 0, KeepPositionAndFocus);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { picture.Image = null; image.Dispose(); idleImage.Dispose(); }
                base.Dispose(disposing);
            }
        }

        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    }
}
