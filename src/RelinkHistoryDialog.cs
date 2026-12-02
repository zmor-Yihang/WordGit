using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WordGit
{
    internal sealed class RelinkHistoryDialog : Form
    {
        private readonly TextBox previous = new TextBox { Dock = DockStyle.Fill, AccessibleName = "稿件原来的完整路径" };
        private readonly TextBox details = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, AccessibleName = "历史预览" };
        private readonly Button confirm = DialogLayout.Button("确认关联");
        private readonly Button preview = DialogLayout.Button("预览历史");
        private bool loading;
        internal Dictionary<string, object> ConfirmedRequest { get; private set; }

        internal RelinkHistoryDialog(string document, Func<Dictionary<string, object>, Task<Dictionary<string, object>>> read = null)
        {
            if (read == null) read = request => Task.Run(() => ServiceClient.Connect().Call("history/relink/preview", request));
            Text = "WordGit · 关联已有历史";
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Font;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(580, 340);
            MinimumSize = new Size(500, 300);
            ShowInTaskbar = false;
            var layout = DialogLayout.Stack(4);
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(DialogLayout.Label("输入稿件改名或移动前的完整路径。旧文件不必存在。"), 0, 0);
            layout.Controls.Add(previous, 0, 1);
            layout.Controls.Add(details, 0, 2);
            var actions = DialogLayout.Buttons(true);
            var cancel = DialogLayout.Button("取消");
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            AcceptButton = preview;
            actions.Controls.Add(cancel);
            actions.Controls.Add(confirm);
            actions.Controls.Add(preview);
            layout.Controls.Add(actions, 0, 3);
            Controls.Add(layout);
            confirm.Enabled = preview.Enabled = false;
            previous.TextChanged += (sender, args) => {
                ConfirmedRequest = null;
                details.Clear();
                confirm.Enabled = false;
                preview.Enabled = !loading && !String.IsNullOrWhiteSpace(previous.Text);
            };
            confirm.Click += (sender, args) => { if (ConfirmedRequest != null) DialogResult = DialogResult.OK; };
            preview.Click += async (sender, args) => {
                var old = previous.Text.Trim().Trim('"');
                ConfirmedRequest = null;
                previous.Enabled = preview.Enabled = confirm.Enabled = false;
                loading = true;
                details.Text = "正在读取原仓库…";
                try
                {
                    var result = await read(ServiceClient.Args("document", document, "previousDocument", old));
                    if (IsDisposed || Disposing) return;
                    var head = Json.String(result, "head");
                    var branch = Json.String(result, "branch");
                    if (String.IsNullOrEmpty(head) || String.IsNullOrEmpty(branch)) throw new InvalidOperationException("未找到可关联的提交。");
                    details.Text = "当前分支：" + branch + "\r\n分支：" + String.Join("、", Json.Strings(result, "branches")) +
                        "\r\n当前稿件与该版本" + (Json.Bool(result, "matches") ? "一致。" : "不同；关联不会修改当前稿件。") +
                        (Json.Bool(result, "hasRemote") ? "\r\n原有的远程仓库关联也会复制。" : "") +
                        "\r\n\r\n最近提交：\r\n" + String.Join("\r\n", Revision.List(result, "history").Select(r =>
                            r.Id.Substring(0, Math.Min(8, r.Id.Length)) + "  " + r.Subject)) +
                        "\r\n\r\n确认后会复制历史，保留原仓库。";
                    ConfirmedRequest = ServiceClient.Args("document", document, "previousDocument", old,
                        "expectedHead", head, "expectedBranch", branch);
                    confirm.Enabled = true;
                }
                catch (Exception error) { if (!IsDisposed && !Disposing) details.Text = error.Message; }
                finally
                {
                    loading = false;
                    if (!IsDisposed && !Disposing) previous.Enabled = preview.Enabled = true;
                }
            };
        }
    }
}
