using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;

namespace WordGit
{
    // Word's StatusBar property is obsolete. Attach only to the native status strip,
    // so the label is clipped, moved and hidden along with Word's own controls.
    internal sealed class BranchStatusBar : IDisposable
    {
        private sealed class Badge : Label
        {
            internal IntPtr Host;
            protected override CreateParams CreateParams
            {
                get { var cp = base.CreateParams; cp.Parent = Host; return cp; }
            }
        }

        private IntPtr window;
        private string branch;
        private Badge badge;
        private bool measuring;
        private AutomationElement strip;
        private IntPtr stripWindow;

        // UI Automation must run off the Office UI thread, including for in-process providers.
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hwnd, out Rectangle bounds);

        private Rectangle Measure(IntPtr owner, IntPtr existing)
        {
            if (strip == null || stripWindow != owner)
            {
                stripWindow = owner;
                strip = AutomationElement.FromHandle(owner).FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.StatusBar));
            }
            if (strip == null || strip.Current.IsOffscreen) return Rectangle.Empty;
            var bar = strip.Current.BoundingRectangle;
            if (bar.IsEmpty || bar.Height < 12 || bar.Height > 100) return Rectangle.Empty;
            var host = TreeWalker.ControlViewWalker.GetParent(strip);
            if (host == null || host.Current.NativeWindowHandle == 0 || host.Current.BoundingRectangle != bar)
                return Rectangle.Empty;
            var left = bar.Left;
            var right = bar.Right;
            foreach (AutomationElement item in strip.FindAll(TreeScope.Children, Condition.TrueCondition))
            {
                if (existing != IntPtr.Zero && item.Current.NativeWindowHandle == existing.ToInt64()) continue;
                var box = item.Current.BoundingRectangle;
                if (box.IsEmpty || box.Width <= 0 || item.Current.IsOffscreen) continue;
                if (box.Left - left > bar.Height) { right = box.Left; break; }
                left = Math.Max(left, box.Right);
            }
            var gap = (int)bar.Height / 3;
            if (right - left < bar.Height * 4) return Rectangle.Empty;
            hostHandle = new IntPtr(host.Current.NativeWindowHandle);
            Rectangle client;
            if (!GetClientRect(hostHandle, out client) || client.Height < 12) return Rectangle.Empty;
            var scale = client.Width / bar.Width;
            return new Rectangle((int)((left - bar.Left + gap) * scale), 1,
                (int)((right - left - gap * 2) * scale), client.Height - 2);
        }

        private IntPtr hostHandle;
        internal async void Update(IntPtr owner, string name)
        {
            if (window != owner || branch != name) Dispose();
            window = owner;
            branch = name;
            if (measuring || owner == IntPtr.Zero || String.IsNullOrEmpty(name)) return;
            measuring = true;
            try
            {
                var existing = badge != null && badge.IsHandleCreated ? badge.Handle : IntPtr.Zero;
                var space = await Task.Run(() => Measure(owner, existing));
                if (window != owner || branch != name) return;
                if (space.IsEmpty) { Remove(); return; }
                if (badge == null || badge.Host != hostHandle || !badge.IsHandleCreated)
                {
                    Remove();
                    badge = new Badge { Host = hostHandle, Text = name, UseMnemonic = false,
                        TextAlign = ContentAlignment.MiddleCenter, AutoEllipsis = true,
                        Font = new Font("DengXian", SystemFonts.StatusFont.Size, SystemFonts.StatusFont.Style),
                        BackColor = SystemColors.Control, ForeColor = SystemColors.ControlText };
                }
                space.Width = Math.Min(space.Width, badge.PreferredWidth + space.Height / 2);
                badge.Bounds = space;
                badge.CreateControl();
            }
            catch (Exception) { strip = null; Remove(); } // Word may rebuild the status strip.
            finally { measuring = false; }
        }

        private void Remove()
        {
            if (badge != null) badge.Dispose();
            badge = null;
        }

        public void Dispose()
        {
            window = IntPtr.Zero;
            branch = null;
            Remove();
        }
    }
}
