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

    private async void OnPair(object sender, RoutedEventArgs e)
    {
        if (settings is null) return;
        await SuspendSyncAsync();
        try
        {
            if (exiting) return;
            var dialog = new PairWindow(settings) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            bool created = settings.Pair is null && dialog.Result is { Secondary: false };
            if (TrySave(settings with { Pair = dialog.Result }))
            {
                ShowSync();
                if (created) MessageBox.Show(this, UiText.Get("InviteCopied"), UiText.Get("AutoSync"));
            }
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
            var engine = automatic ??= new AutoSync(new Transfer(snapshot));
            var result = await Task.Run(async () =>
            {
                var verified = projects.ToList();
                foreach (var project in snapshot.Projects)
                    if (Directory.Exists(project.Folder) && (!project.FromGit ||
                        await ProjectBinding.DetectAsync(project.Folder) == project.Key)) verified.Add(project);
                return await engine.RunAsync(snapshot, verified.ToArray(), sources, stop);
            }, stop);
            if (settings != snapshot || exiting) return;
            SyncStatus.Text = !result.Paired ? UiText.Get("AwaitPeer") : result.Shared == 0 ? UiText.Get("NoCommon") :
                UiText.Get("SyncCounts", DateTime.Now, result.Shared, result.Uploaded, result.Imported);
            if (result.Skipped > 0) SyncStatus.Text += UiText.Get("SkippedHistory", result.Skipped);
            if (result.Pending + result.Conflicts + result.Failed > 0)
                SyncStatus.Text += Environment.NewLine + UiText.Get("SyncProblems", result.Pending,
                    result.Conflicts, result.Failed, result.ProblemProject ?? "");
        }
        catch (OperationCanceledException) when (exiting || suspended || settings != snapshot) { }
        catch (Exception ex)
        {
            // 不向界面泄露云服务异常中的凭据、请求地址或会话内容。
            SyncStatus.Text = ex switch
            {
                CryptographicException => UiText.Get("PairLocked"),
                InvalidDataException when ex.Message == UiText.Get("PairUsed") => ex.Message,
                _ => UiText.Get(enabled ? "SyncRetry" : "ScanFailed")
            };
        }
        finally
        {
            cycleStop = null;
            RunNow.IsEnabled = true;
        }
    }
}
