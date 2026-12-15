using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WordGit
{
    internal sealed class RelinkRepositoryDialog : Form
    {
        private readonly string document, repository;
        private readonly TextBox details = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, AccessibleName = "历史仓库预览" };
        private readonly Button confirm = DialogLayout.Button("确认关联");
        private bool loading;
        internal Dictionary<string, object> ConfirmedRequest { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) details.Dispose();
            base.Dispose(disposing);
        }

        internal RelinkRepositoryDialog(string document, string repository)
        {
            this.document = document;
            this.repository = repository;
            Text = "WordGit · 关联已有历史";
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Font;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(560, 300);
            MinimumSize = new Size(480, 240);
            ShowInTaskbar = false;
            var layout = DialogLayout.Stack(3);
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(DialogLayout.Label("已选择历史仓库：" + repository), 0, 0);
            layout.Controls.Add(details, 0, 1);
            var buttons = DialogLayout.Buttons(true);
            var cancel = DialogLayout.Button("取消");
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            confirm.Enabled = false;
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(confirm);
            layout.Controls.Add(buttons, 0, 2);
            Controls.Add(layout);
            confirm.Click += (sender, args) => { if (ConfirmedRequest != null) DialogResult = DialogResult.OK; };
            Shown += async (sender, args) => await Preview();
        }

        private async Task Preview()
        {
            if (loading) return;
            loading = true;
            details.Text = "正在读取仓库历史…";
            try
            {
                var result = await Task.Run(() => ServiceClient.Connect().Call("history/relink-repository/preview",
                    ServiceClient.Args("document", document, "repository", repository)));
                if (IsDisposed || Disposing) return;
                var head = Json.String(result, "head");
                var branch = Json.String(result, "branch");
                if (String.IsNullOrEmpty(head) || String.IsNullOrEmpty(branch)) throw new InvalidOperationException("所选仓库没有可关联的提交。");
                details.Text = "当前分支：" + branch + "\r\n分支：" + String.Join("、", Json.Strings(result, "branches")) +
                    (Json.Bool(result, "hasRemote") ? "\r\n包含远程仓库关联。" : "") +
                    "\r\n\r\n最近提交：\r\n" + String.Join("\r\n", Revision.List(result, "history").Select(r =>
                        r.Id.Substring(0, Math.Min(8, r.Id.Length)) + "  " + r.Subject)) +
                    "\r\n\r\n确认后会复制历史，保留所选仓库。";
                ConfirmedRequest = ServiceClient.Args("document", document, "repository", repository,
                    "expectedHead", head, "expectedBranch", Json.String(result, "expectedBranch") ?? branch);
                confirm.Enabled = true;
            }
            catch (Exception error) { if (!IsDisposed && !Disposing) details.Text = error.Message; }
            finally { loading = false; }
        }
    }
}
