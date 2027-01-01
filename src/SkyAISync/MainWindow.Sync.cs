using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SkyAISync;

public partial class MainWindow
{
    private sealed record ProjectRow(ProjectBinding Project, bool Included, bool Manual)
    {
        public string Name => Project.Name;
        public string Folder => Project.Folder;
        public string Summary => Project.Summary;
        public Visibility RemoveVisibility => Manual ? Visibility.Visible : Visibility.Collapsed;
    }

    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMinutes(1) };
    private CancellationTokenSource? cycleStop;
    private Task cycle = Task.CompletedTask;
    private bool suspended;
    private ProjectBinding[] detected = [];
    private AutoSync? automatic;
    private bool loginNoticeShown;

    private ProjectBinding[] AllProjects => Bindings.Concat(detected.Where(p => !Bindings.Any(b =>
        b.Key == p.Key || ProjectIndex.Matches(b.Folder, p.Folder)))).ToArray();

    private void ShowProjects()
    {
        var projects = AllProjects;
        string filter = ProjectFilter.Text.Trim();
        Projects.ItemsSource = projects.Where(p => p.Folder.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Select(p => new ProjectRow(p, settings?.Excluded.Contains(p.Key) != true, Bindings.Contains(p))).ToArray();
        ProjectTitle.Text = projects.Length == 0 ? UiText.Get("NoProjects") : UiText.Get("ProjectCount", projects.Length);
    }

    private void OnFilter(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) ShowProjects();
    }

    private void OnInclude(object sender, RoutedEventArgs e)
    {
        if (settings is null || sender is not CheckBox { DataContext: ProjectRow row } box) return;
        var key = row.Project.Key;
        var excluded = box.IsChecked == true ? settings.Excluded.Where(k => k != key) : settings.Excluded.Append(key);
        TrySave(settings with { Excluded = excluded.Distinct().ToArray() });
        ShowProjects();
        if (settings.Pair?.Enabled == true) SyncStatus.Text = UiText.Get("ScopeChanged");
    }

    // 在密码登记或管理同步期间暂停后台任务，仅在用户确认且本地保存成功后启用新配置。
    private async void OnPair(object sender, RoutedEventArgs e)
    {
        if (settings is null) return;
        await SuspendSyncAsync();
        try
        {
            if (exiting) return;
            var dialog = new PairWindow(settings, store) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            if (TrySave(settings with { Pair = dialog.Result })) ShowSync();
        }
        finally { ResumeSync(); }
        await StartCycle();
    }

    private void ShowSync()
    {
        var pair = settings?.Pair;
        SyncTitle.Text = UiText.Get(pair is null ? "AutoSync" : pair.Enabled ? "SyncOn" : "SyncOff");
        PairButton.Content = UiText.Get(pair is null ? "PairDevice" : "ManagePair");
        RunNow.Visibility = pair?.Enabled == true ? Visibility.Visible : Visibility.Collapsed;
        SyncStatus.Text = UiText.Get(pair is null ? "SyncIntro" : pair.Enabled ? "SyncReady" : "PausedHint");
        timer.Tick -= OnTick;
        timer.Tick += OnTick;
        if (pair?.Enabled == true && !suspended)
        {
            timer.Start();
            _ = StartCycle();
        }
        else timer.Stop();
    }

    private async void OnTick(object? sender, EventArgs e) => await StartCycle();
    private async void OnRunNow(object sender, RoutedEventArgs e) => await StartCycle();

    private async Task SuspendSyncAsync()
    {
        suspended = true;
        timer.Stop();
        Dashboard.IsEnabled = false;
        cycleStop?.Cancel();
        await cycle;
    }

    private void ResumeSync()
    {
        suspended = false;
        Dashboard.IsEnabled = true;
        if (settings?.Pair?.Enabled == true && !exiting) timer.Start();
    }

    // 登录后即使主窗口从未显示，也要进行首轮同步。后续定时器不叠加未结束的任务。
    private Task StartCycle()
    {
        if (suspended || exiting || settings is null || !cycle.IsCompleted) return cycle;
        cycle = CycleAsync(settings);
        return cycle;
    }

    // 按本轮存储快照识别项目并同步，旧配对未连接对端时提示迁移，避免与密码同步混用。
    private async Task CycleAsync(StorageSettings snapshot)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        cycleStop = timeout;
        var stop = timeout.Token;
        bool enabled = snapshot.Pair?.Enabled == true;
        RunNow.IsEnabled = false;
        SyncStatus.Text = UiText.Get(enabled ? "SyncRunning" : "Discovering");
        try
        {
            var (sources, projects) = await Task.Run(async () =>
            {
                var local = ClientSource.Local();
                return (local, await ProjectDiscovery.FindAsync(local, snapshot.Projects, stop));
            }, stop);
            if (settings != snapshot || exiting) return;
            detected = projects;
            ShowProjects();
            if (!enabled)
            {
                SyncStatus.Text = UiText.Get(snapshot.Pair is null ? "SyncIntro" : "PausedHint");
                return;
            }

            // 手动指定的 Git 目录也要重新核对远端，避免目录换仓后沿用旧身份。
            var engine = automatic ??= new AutoSync(new Transfer(snapshot), pending: PendingPackets.ForCurrentUser());
            var result = await Task.Run(async () =>
            {
                var verified = projects.ToList();
                foreach (var project in snapshot.Projects)
                    if (Directory.Exists(project.Folder) && (!project.FromGit ||
                        await ProjectBinding.DetectAsync(project.Folder) == project.Key)) verified.Add(project);
                return await engine.RunAsync(snapshot, verified.ToArray(), sources, stop);
            }, stop);
            if (settings != snapshot || exiting) return;
            loginNoticeShown = false;
            SyncStatus.Text = !result.Paired ? UiText.Get(snapshot.Pair!.UsesPassword ? "AwaitPeer" : "LegacyPair") :
                result.Shared == 0 ? UiText.Get("NoCommon") :
                UiText.Get("SyncCounts", DateTime.Now, result.Shared, result.Uploaded, result.Imported);
            if (result.Skipped > 0) SyncStatus.Text += UiText.Get("SkippedHistory", result.Skipped);
            if (result.Pending + result.Conflicts + result.Failed > 0)
                SyncStatus.Text += Environment.NewLine + UiText.Get("SyncProblems", result.Pending,
                    result.Conflicts, result.Failed, result.ProblemProject ?? "");
            if (result.Cached > 0) SyncStatus.Text += Environment.NewLine + UiText.Get("SyncCached", result.Cached);
            // 同号分页索引可能还有原生历史，单纯退出客户端无法恢复缺失的日志。
            if (result.MissingRollouts > 0)
                SyncStatus.Text += Environment.NewLine + UiText.Get("SyncMissingRollouts", result.MissingRollouts);
            AppendClients("SyncCloseClients", result.BusyClients);
            AppendClients("SyncUnsupportedClients", result.UnsupportedClients);
            AppendClients("SyncMissingClients", result.MissingClients);
        }
        catch (OperationCanceledException) when (exiting || suspended || settings != snapshot) { }
        catch (Exception ex)
        {
            if (settings != snapshot || exiting || suspended) return;
            // 不向界面泄露云服务异常中的凭据、请求地址或会话内容。
            SyncStatus.Text = ex switch
            {
                CryptographicException => UiText.Get("PairLocked"),
                _ when AliyunLogin.IsLoginError(ex) => ex.Message,
                InvalidDataException when ex.Message == UiText.Get("PairUsed") => ex.Message,
                _ => UiText.Get(enabled ? "SyncRetry" : "ScanFailed")
            };
            // 后台每分钟重试，同一次登录失效只通知一次。成功后再次失效可重新通知。
            if (!loginNoticeShown && AliyunLogin.IsLoginError(ex) && !IsVisible)
            {
                loginNoticeShown = true;
                tray.ShowBalloonTip(5000, "SkyAISync", SyncStatus.Text, System.Windows.Forms.ToolTipIcon.Warning);
            }
        }
        finally
        {
            cycleStop = null;
            RunNow.IsEnabled = true;
        }
    }

    // 等待原因按客户端列出，避免把版本不兼容或未登记项目误报为进程占用。
    private void AppendClients(string key, System.Collections.Generic.HashSet<ClientKind> clients)
    {
        if (clients.Count == 0) return;
        var names = clients.Order().Select(kind => kind switch
        {
            ClientKind.T3 => "T3 Code",
            ClientKind.Dsh => "DeepSeek Harness",
            ClientKind.Codex when key == "SyncCloseClients" => "Codex / ChatGPT",
            _ => kind.ToString()
        });
        SyncStatus.Text += Environment.NewLine + UiText.Get(key, string.Join(UiText.Chinese ? "、" : ", ", names));
    }
}
