using System;
using System.Windows.Forms;

namespace WordGit
{
    internal sealed class CommitGraphGrid : DataGridView
    {
        private const int WheelNotch = 120;
        private int wheelRemainder;

        internal CommitGraphGrid()
        {
            // The graph draws several cells per commit; paint them together when scrolling.
            DoubleBuffered = true;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            var lines = SystemInformation.MouseWheelScrollLines;
            if (lines == -1 || (ModifierKeys & (Keys.Control | Keys.Shift)) != Keys.None)
            {
                wheelRemainder = 0;
                base.OnMouseWheel(e);
                return;
            }

            // A graph row is a whole commit card, not a line of text. Move one card per
            // detent and accumulate the smaller deltas from high-resolution wheels.
            if (lines == 0 || RowCount == 0) return;
            var delta = wheelRemainder + e.Delta;
            var notches = delta / WheelNotch;
            wheelRemainder = delta % WheelNotch;
            if (notches == 0) return;

            var first = FirstDisplayedScrollingRowIndex;
            if (first < 0) return;
            var target = Math.Max(0, Math.Min(RowCount - 1, first - notches));
            if (target != first) FirstDisplayedScrollingRowIndex = target;
        }
    }
}
