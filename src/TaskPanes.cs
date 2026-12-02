using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace WordGit
{
    [ComImport, Guid("000C033D-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    public interface ICTPFactory
    {
        [DispId(1)]
        [return: MarshalAs(UnmanagedType.Interface)]
        object CreateCTP([MarshalAs(UnmanagedType.BStr)] string controlId, [MarshalAs(UnmanagedType.BStr)] string title,
            [MarshalAs(UnmanagedType.Struct)] object window);
    }

    [ComImport, Guid("000C033E-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    public interface ICustomTaskPaneConsumer
    {
        [DispId(1)] void CTPFactoryAvailable([MarshalAs(UnmanagedType.Interface)] ICTPFactory factory);
    }

    internal sealed class TaskPanes : IDisposable
    {
        private const int DockRight = 2;
        private const int DockPositionNoChange = 1; // msoCTPDockPositionRestrictNoChange
        private readonly ICTPFactory factory;
        private readonly Dictionary<Tuple<int, PaneKind>, Pane> panes = new Dictionary<Tuple<int, PaneKind>, Pane>();

        private sealed class Pane
        {
            public dynamic Native;
            public HistoryPane Control;
            public bool NeedsRefresh;
        }

        public TaskPanes(ICTPFactory factory) { this.factory = factory; }

        public void Show(object window, string documentPath, Func<Task<HistoryPaneData>> load, Action<string, HistoryAction, string, string> openVersion, PaneKind kind = PaneKind.History)
        {
            Prune();
            var handle = (int)((dynamic)window).Hwnd;
            var key = Tuple.Create(handle, kind);
            Pane pane;
            if (!panes.TryGetValue(key, out pane))
            {
                dynamic native = factory.CreateCTP(HistoryPane.ProgId, kind == PaneKind.Review ? "WordGit · 批注与修订" : "WordGit · Git树", window);
                try
                {
                    // Keep the host from exposing an unpainted pane while the control is built.
                    try { native.Visible = false; }
                    catch (COMException) { }
                    var control = (HistoryPane)native.ContentControl;
                    native.DockPosition = DockRight;
                    if (kind == PaneKind.Review)
                    {
                        // Locking the dock is optional; some hosts reject the restriction.
                        try { native.DockPositionRestrict = DockPositionNoChange; }
                        catch (COMException error) { AppPaths.LogError("review pane dock restriction: " + error); }
                    }
                    native.Width = 420;
                    pane = new Pane { Native = native, Control = control };
                    control.SetKind(kind);
                    control.BindAsync(load, openVersion);
                    panes.Add(key, pane);
                }
                catch
                {
                    Delete(native);
                    throw;
                }
            }
            Pane other;
            if (panes.TryGetValue(Tuple.Create(handle, kind == PaneKind.History ? PaneKind.Review : PaneKind.History), out other) &&
                (bool)other.Native.Visible)
                other.Native.Visible = false;
            if (!pane.NeedsRefresh && pane.Control.CanReuse(documentPath))
            {
                if (!(bool)pane.Native.Visible) pane.Native.Visible = true;
                return;
            }
            pane.NeedsRefresh = false;
            pane.Control.PrepareForShow(documentPath);
            if (!(bool)pane.Native.Visible) pane.Native.Visible = true;
            // Paint the single loading surface before posting the background-load callback.
            pane.Control.Refresh();
            pane.Control.Update();
            // Return to Word's message loop so the docked pane can paint before loading.
            pane.Control.QueueReload();
        }

        public string VisiblePath(object window)
        {
            var handle = (int)((dynamic)window).Hwnd;
            var pane = panes.Where(entry => entry.Key.Item1 == handle).Select(entry => entry.Value)
                .FirstOrDefault(candidate => (bool)candidate.Native.Visible);
            return pane == null ? null : pane.Control.DocumentPath;
        }

        public bool Refresh(object window)
        {
            Prune();
            var handle = (int)((dynamic)window).Hwnd;
            var refreshed = false;
            foreach (var entry in panes)
                if (entry.Key.Item1 == handle) refreshed |= Refresh(entry.Value);
            return refreshed;
        }

        internal void RefreshDocument(string documentPath)
        {
            Prune();
            foreach (var pane in panes.Values)
                if (String.Equals(pane.Control.DocumentPath, documentPath, StringComparison.OrdinalIgnoreCase))
                    Refresh(pane);
        }

        private static bool Refresh(Pane pane)
        {
            if (!(bool)pane.Native.Visible)
            {
                pane.NeedsRefresh = true;
                return false;
            }
            pane.Control.Reload();
            return true;
        }

        public void Dispose()
        {
            foreach (var pane in panes.Values) Delete(pane.Native);
            panes.Clear();
        }

        private void Prune()
        {
            foreach (var handle in panes.Where(entry => entry.Value.Control.IsDisposed || !IsWindow(new IntPtr(entry.Key.Item1))).Select(entry => entry.Key).ToArray())
            {
                var pane = panes[handle];
                panes.Remove(handle);
                // Stop the pane's timers and drop its document references before the host goes.
                if (!pane.Control.IsDisposed) pane.Control.Detach();
                Delete(pane.Native);
                WordDocuments.Release((object)pane.Native);
            }
        }

        private static void Delete(object pane)
        {
            if (pane == null) return;
            try { ((dynamic)pane).Delete(); }
            catch (COMException) { }
            catch (InvalidComObjectException) { }
        }

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr handle);
    }
}
