using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WordGitSetup
{
    internal sealed class PackageFile
    {
        public string Path { get; set; }
        public string Sha256 { get; set; }
        public string Resource { get; set; }
    }

    internal sealed class PackageManifest
    {
        public string Version { get; set; }
        public List<PackageFile> Files { get; set; }
    }

    internal sealed class ScriptResult
    {
        public int Code;
        public string Output;
    }

    internal sealed class Payload : IDisposable
    {
        public string Root;
        public PackageManifest Manifest;

        public static string Hash(string path)
        {
            using (var algorithm = SHA256.Create())
            using (var input = File.OpenRead(path))
                return BitConverter.ToString(algorithm.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }

        public static Payload Extract()
        {
            var result = new Payload { Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WordGit-Setup-" + Guid.NewGuid().ToString("N")) };
            Directory.CreateDirectory(result.Root);
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                string json;
                using (var stream = assembly.GetManifestResourceStream("WordGit.Manifest"))
                using (var reader = new StreamReader(stream, Encoding.UTF8)) json = reader.ReadToEnd();
                result.Manifest = new JavaScriptSerializer().Deserialize<PackageManifest>(json);
                var prefix = System.IO.Path.GetFullPath(result.Root) + System.IO.Path.DirectorySeparatorChar;
                if (result.Manifest.Files == null || result.Manifest.Files.Count == 0) throw new InvalidDataException("安装清单为空。");
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in result.Manifest.Files)
                {
                    if (String.IsNullOrWhiteSpace(file.Path) || System.IO.Path.IsPathRooted(file.Path) || !names.Add(file.Path))
                        throw new InvalidDataException("安装清单包含无效或重复路径。");
                    var target = System.IO.Path.GetFullPath(System.IO.Path.Combine(result.Root, file.Path));
                    if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("安装文件路径超出临时目录。");
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target));
                    using (var input = assembly.GetManifestResourceStream(file.Resource))
                    {
                        if (input == null) throw new InvalidDataException("安装文件缺失：" + file.Path);
                        using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write)) input.CopyTo(output);
                    }
                    if (!String.Equals(Hash(target), file.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("文件校验失败：" + file.Path);
                }
                if (!names.Contains(InstallDisclaimer.DocumentPath)) throw new InvalidDataException("安装免责声明缺失。");
                File.WriteAllText(System.IO.Path.Combine(result.Root, "manifest.json"), json, new UTF8Encoding(true));
                var identity = AssemblyName.GetAssemblyName(System.IO.Path.Combine(result.Root, "bin", "WordGit.dll"));
                if (identity.Name != "WordGit" || identity.Version.ToString() != result.Manifest.Version) throw new InvalidDataException("安装包版本不一致。");
                var script = File.ReadAllBytes(System.IO.Path.Combine(result.Root, "install.ps1"));
                if (script.Length < 3 || script[0] != 239 || script[1] != 187 || script[2] != 191)
                    throw new InvalidDataException("安装脚本编码不兼容 Windows PowerShell。");
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        public ScriptResult Run(string mode, string dataDirectory = null)
        {
            var executable = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var script = System.IO.Path.Combine(Root, "install.ps1");
            var arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File " + Quote(script);
            if (!String.IsNullOrEmpty(mode)) arguments += " " + mode;
            if (!String.IsNullOrEmpty(dataDirectory)) arguments += " -DataDirectory " + Quote(dataDirectory);
            arguments += " -SetupExecutable " + Quote(Assembly.GetExecutingAssembly().Location);
            var start = new ProcessStartInfo(executable, arguments) {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Root
            };
            // Started from a PowerShell 7 terminal, Setup inherits a module path whose 7.x modules
            // Windows PowerShell 5.1 cannot load; without it, 5.1 uses its own defaults.
            start.EnvironmentVariables.Remove("PSModulePath");
            using (var process = Process.Start(start))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                Task.WaitAll(output, error);
                return new ScriptResult { Code = process.ExitCode, Output = output.Result + error.Result };
            }
        }

        internal static string Quote(string value)
        {
            var output = new StringBuilder("\"");
            var slashes = 0;
            foreach (var character in value)
            {
                if (character == '\\') { slashes++; continue; }
                if (character == '"') { output.Append('\\', slashes * 2 + 1); output.Append(character); slashes = 0; continue; }
                output.Append('\\', slashes); slashes = 0; output.Append(character);
            }
            output.Append('\\', slashes * 2);
            return output.Append('"').ToString();
        }

        public void Dispose()
        {
            if (String.IsNullOrEmpty(Root)) return;
            var target = System.IO.Path.GetFullPath(Root);
            var parent = System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()).TrimEnd('\\') + "\\";
            if (target.StartsWith(parent, StringComparison.OrdinalIgnoreCase) && System.IO.Path.GetFileName(target).StartsWith("WordGit-Setup-", StringComparison.Ordinal))
                try { Directory.Delete(target, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal sealed class SetupForm : Form
    {
        private readonly Payload payload;
        private readonly TextBox log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill };
        private readonly TableLayoutPanel failure = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Visible = false };
        private readonly Label failureTitle = new Label { Dock = DockStyle.Fill, AutoSize = true, AccessibleName = "失败标题" };
        private readonly TextBox failureDetails = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill, AccessibleName = "失败原因与解决方法" };
        private readonly Button install = new Button { Text = "安装 / 更新", AutoSize = true };
        private readonly Button uninstall = new Button { Text = "卸载", AutoSize = true };
        private readonly Button check = new Button { Text = "检查环境", AutoSize = true };
        private readonly Button close = new Button { Text = "关闭", AutoSize = true };
        private readonly Button browse = new Button { Text = "浏览…", AutoSize = true };
        private readonly TextBox dataDirectory = new TextBox { Dock = DockStyle.Fill, AccessibleName = "数据目录" };
        private readonly ProgressBar progress = new ProgressBar { Dock = DockStyle.Fill, Height = 14, Visible = false, Style = ProgressBarStyle.Marquee };
        private readonly FlowLayoutPanel links = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 10) };
        private bool busy, removed, installationCompleted;

        public SetupForm(Payload payload, bool uninstallMode, bool checkEnvironment = true)
        {
            this.payload = payload;
            Text = "WordGit 安装与维护";
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(610, 420);
            MinimumSize = new Size(560, 400);
            StartPosition = FormStartPosition.CenterScreen;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(18) };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(layout);
            layout.Controls.Add(new Label { Text = "WordGit " + new Version(payload.Manifest.Version).ToString(3), Font = new Font(Font.FontFamily, 20, FontStyle.Bold), AutoSize = true }, 0, 0);
            layout.Controls.Add(new Label { Text = "适用于 Microsoft Word 和 WPS 文字。\r\n安装、更新或卸载前，请保存并关闭编辑器。", AutoSize = true, Margin = new Padding(0, 10, 0, 10) }, 0, 1);
            AddLink(links, "下载 Git for Windows", "https://git-scm.com/install/windows");
            AddLink(links, "下载 .NET Framework 4.8", "https://dotnet.microsoft.com/download/dotnet-framework/net48");
            layout.Controls.Add(links, 0, 2);
            var current = CurrentDataDirectory();
            dataDirectory.Text = current;
            var location = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3,
                Margin = new Padding(0, 0, 0, 10), Visible = !uninstallMode };
            location.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            location.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var locationLabel = new Label { Text = "数据目录", AutoSize = true };
            var locationHint = new Label { Text = "当前没有历史时，可沿用已有数据目录。", AutoSize = true };
            location.Controls.Add(locationLabel, 0, 0);
            location.Controls.Add(dataDirectory, 0, 1);
            location.Controls.Add(browse, 1, 1);
            location.Controls.Add(locationHint, 0, 2);
            location.SetColumnSpan(locationHint, 2);
            layout.Controls.Add(location, 0, 3);
            log.Text = uninstallMode ? "点击“卸载”移除插件，版本历史和审阅稿会保留。" : "正在检查运行环境和安装文件……";
            var resultArea = new Panel { Dock = DockStyle.Fill };
            failure.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            failure.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            failure.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            failureTitle.Font = new Font(Font, FontStyle.Bold);
            failureTitle.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Color.DarkRed;
            failureTitle.Margin = new Padding(0, 0, 0, 6);
            failure.Controls.Add(failureTitle, 0, 0);
            failure.Controls.Add(failureDetails, 0, 1);
            resultArea.Controls.Add(log);
            resultArea.Controls.Add(failure);
            layout.Controls.Add(resultArea, 0, 4);
            layout.Controls.Add(progress, 0, 5);
            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0), WrapContents = true };
            foreach (var button in new[] { install, uninstall, check, close }) { button.Padding = new Padding(8, 3, 8, 3); buttons.Controls.Add(button); }
            layout.Controls.Add(buttons, 0, 6);
            install.Click += async (sender, args) =>
            {
                var selected = dataDirectory.Text.Trim();
                if (!uninstallMode && selected.Length == 0) { dataDirectory.Focus(); return; }
                using (var disclaimer = new InstallDisclaimer(payload.Root))
                {
                    if (disclaimer.ShowDialog(this) != DialogResult.OK)
                    {
                        Close();
                        return;
                    }
                }
                await Run("", uninstallMode || String.Equals(CurrentDataDirectory(), selected, StringComparison.OrdinalIgnoreCase) ? null : selected);
            };
            browse.Click += (sender, args) => BrowseDataDirectory();
            uninstall.Click += async (sender, args) => await Run("-Uninstall");
            check.Click += async (sender, args) => await Run("-CheckOnly");
            close.Click += (sender, args) => Close();
            FormClosing += (sender, args) => { if (busy) args.Cancel = true; };
            FormClosed += (sender, args) => { if (removed) Program.ScheduleCleanup(); };
            if (!uninstallMode && checkEnvironment) Shown += async (sender, args) => await Run("-CheckOnly");
        }

        private static string CurrentDataDirectory()
        {
            var root = Environment.GetEnvironmentVariable("WORDGIT_HOME");
            if (String.IsNullOrEmpty(root))
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WordGit");
            try
            {
                var config = Path.Combine(root, "data-directory.json");
                if (File.Exists(config))
                {
                    var values = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(config));
                    string directory;
                    if (values != null && values.TryGetValue("directory", out directory) && !String.IsNullOrEmpty(directory))
                        return directory;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return root;
        }

        private void BrowseDataDirectory()
        {
            using (var picker = new FolderBrowserDialog { Description = "选择 WordGit 数据目录", SelectedPath = dataDirectory.Text })
                if (picker.ShowDialog(this) == DialogResult.OK) dataDirectory.Text = picker.SelectedPath;
        }

        private static void AddLink(FlowLayoutPanel parent, string title, string url)
        {
            var link = new LinkLabel { Text = title, AutoSize = true, Margin = new Padding(0, 0, 16, 0) };
            link.LinkClicked += (sender, args) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            parent.Controls.Add(link);
        }

        private void ShowFailure(string mode, string output, int? exitCode = null)
        {
            failureTitle.Text = mode == "-CheckOnly" ? "环境检查失败" : mode == "-Uninstall" ? "卸载失败" : "安装 / 更新失败";
            var details = (output ?? "").Trim();
            string reason;
            var advice = FailureAdvice(details, out reason);
            failureDetails.Text = "失败原因：" + reason + "\r\n\r\n解决方法：" + advice +
                (exitCode.HasValue ? "\r\n\r\n退出代码：" + exitCode.Value : "") +
                (String.IsNullOrEmpty(details) || reason == details ? "" : "\r\n\r\n详细输出：\r\n" + details);
            failureDetails.Select(0, 0);
            log.Visible = false;
            failure.Visible = true;
            failure.BringToFront();
        }

        private static string FailureAdvice(string details, out string reason)
        {
            var rules = new[]
            {
                new { Match = "关闭所有 Word 窗口", Advice = "保存文档并退出所有 Word 窗口，再重试。" },
                new { Match = "关闭所有 WPS 文字窗口", Advice = "保存文档并退出所有 WPS 文字窗口，再重试。" },
                new { Match = "未找到 Windows 桌面版 Microsoft Word", Advice = "先安装桌面版 Word。仅使用 WPS 时，请按 WPS 独立安装说明操作。" },
                new { Match = "需要 .NET Framework", Advice = "使用安装窗口中的下载链接安装 .NET Framework 4.8 或更新版本，再检查环境。" },
                new { Match = "Git for Windows", Advice = "使用安装窗口中的下载链接安装或修复 Git for Windows 2.51 或更新版本，再检查环境。" },
                new { Match = "需要 2.51 或更新版本", Advice = "升级 Git for Windows 至 2.51 或更新版本，再检查环境。" },
                new { Match = "WORDGIT_GIT", Advice = "检查自定义 Git 路径是否指向有效的 git.exe，或移除该设置后重试。" },
                new { Match = "当前目录和目标目录都有历史", Advice = "保留当前数据目录，或选择空目录迁移。不要删除任何仓库来绕过检查。" },
                new { Match = "数据目录不可用", Advice = "重新连接存放历史的磁盘，确认当前数据目录可以访问后再重试。" },
                new { Match = "数据目录迁移未完成", Advice = "查看详细输出，确认数据目录可访问且可写，并遵循其中的目录限制。" },
                new { Match = "校验失败", Advice = "重新下载安装包；如果使用 ZIP，请完整解压后再运行安装程序。" },
                new { Match = "缺少 bin", Advice = "重新下载安装包；如果使用 ZIP，请完整解压后再运行安装程序。" },
                new { Match = "Access is denied", Advice = "确认当前账户能写入所选数据目录和本机应用数据目录，请勿删除已有历史。" },
                new { Match = "拒绝访问", Advice = "确认当前账户能写入所选数据目录和本机应用数据目录，请勿删除已有历史。" }
            };
            var lines = details.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var rule in rules)
                foreach (var line in lines)
                    if (line.IndexOf(rule.Match, StringComparison.OrdinalIgnoreCase) >= 0 && !line.TrimStart().StartsWith("+"))
                    {
                        reason = line.Trim();
                        return rule.Advice;
                    }
            reason = String.IsNullOrEmpty(details) ? "安装程序没有返回错误详情。" : "未能识别具体原因，请查看下方详细输出。";
            return "先保存文档并关闭 Word 和 WPS，再试一次。如果仍失败，请复制详细输出和退出代码反馈。";
        }

        internal async Task Run(string mode, string selectedDirectory = null)
        {
            if (busy || installationCompleted) return;
            busy = true;
            foreach (var button in new[] { install, uninstall, check, close }) button.Enabled = false;
            browse.Enabled = dataDirectory.Enabled = false;
            progress.Visible = true;
            failure.Visible = false;
            log.Visible = true;
            log.Text = mode == "-Uninstall" ? "正在卸载插件，保留版本历史……" : mode == "-CheckOnly" ? "正在检查运行环境……" : "正在安装 WordGit……";
            try
            {
                var result = await Task.Run(() => payload.Run(mode, selectedDirectory));
                removed = result.Code == 0 && mode == "-Uninstall" || removed && mode == "-CheckOnly";
                if (result.Code == 0)
                {
                    var title = mode == "-CheckOnly" ? "环境检查通过" : mode == "-Uninstall" ? "卸载完成" : "安装 / 更新完成";
                    log.Text = title + "\r\n\r\n" + result.Output.Trim();
                    installationCompleted = String.IsNullOrEmpty(mode);
                }
                else ShowFailure(mode, result.Output, result.Code);
            }
            catch (Exception error) { ShowFailure(mode, error.Message); }
            finally
            {
                busy = false;
                progress.Visible = false;
                install.Enabled = uninstall.Enabled = check.Enabled = browse.Enabled = dataDirectory.Enabled = !installationCompleted;
                foreach (Control link in links.Controls) link.Enabled = !installationCompleted;
                close.Enabled = true;
                if (installationCompleted)
                {
                    AcceptButton = close;
                    close.Focus();
                }
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "/cleanup") return CleanupInstalledCopy(Int32.Parse(args[1]));
            try
            {
                using (var payload = Payload.Extract())
                {
                    if (args.Length == 1 && args[0] == "/verify") { Console.WriteLine("PASS: embedded payload, SHA-256, version and script encoding."); return 0; }
                    if (args.Length == 1 && (args[0] == "/check" || args[0] == "/plan"))
                    {
                        var result = payload.Run(args[0] == "/plan" ? "-Plan" : "-CheckOnly");
                        Console.Write(result.Output);
                        return result.Code;
                    }
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new SetupForm(payload, args.Length == 1 && args[0] == "/uninstall"));
                }
                return 0;
            }
            catch (Exception error)
            {
                if (args.Length > 0) Console.Error.WriteLine(error.Message);
                else MessageBox.Show(error.Message, "WordGit 安装未完成", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        internal static void ScheduleCleanup()
        {
            try
            {
                var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WordGit-Setup-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                var copy = System.IO.Path.Combine(folder, "cleanup.exe");
                File.Copy(Assembly.GetExecutingAssembly().Location, copy);
                Process.Start(new ProcessStartInfo(copy, "/cleanup " + Process.GetCurrentProcess().Id) {
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static int CleanupInstalledCopy(int parentId)
        {
            try
            {
                try { using (var parent = Process.GetProcessById(parentId)) if (!parent.WaitForExit(30000)) return 1; }
                catch (ArgumentException) { }
                using (var registered = Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\WordGit"))
                    if (registered != null) return 0;
                var parentFolder = System.IO.Path.GetFullPath(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WordGit"));
                var folder = System.IO.Path.GetFullPath(System.IO.Path.Combine(parentFolder, "app"));
                if (!folder.StartsWith(parentFolder + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return 1;
                var executable = System.IO.Path.Combine(folder, "WordGit.Setup.exe");
                if (File.Exists(executable) && Payload.Hash(executable) == Payload.Hash(Assembly.GetExecutingAssembly().Location)) File.Delete(executable);
                if (Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length == 0) Directory.Delete(folder, false);
                return 0;
            }
            catch (IOException) { return 1; } catch (UnauthorizedAccessException) { return 1; }
        }
    }
}
