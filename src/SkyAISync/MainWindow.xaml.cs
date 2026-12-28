using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace SkyAISync;

public partial class MainWindow : Window
{
    private readonly SettingsStore store;
    private readonly Forms.NotifyIcon tray;
    private bool exiting;
    private readonly StartupRegistration startup = new(Environment.ProcessPath!);
    private StorageSettings? settings;
    private string? selectedFolder;
    private ProjectBinding[] Bindings => settings?.Projects ?? [];

    public MainWindow() : this(SettingsStore.ForCurrentUser()) { }

    // 从本机设置创建主窗口，旧配置未绑定或已选 CLI 配置缺失时先要求修正，禁止启动自动传输。
    internal MainWindow(SettingsStore store)
    {
        this.store = store;
        UiText.Initialize(store.LanguageFile);
        InitializeComponent();
        VersionLabel.Text = $"v{UpdateCheck.Current}";
        Loaded += OnFirstShow;
        tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "SkyAISync",
            ContextMenuStrip = new Forms.ContextMenuStrip()
        };
        tray.ContextMenuStrip.Items.Add(UiText.Get("Open"), null, (_, _) => Restore());
        tray.ContextMenuStrip.Items.Add(UiText.Get("Exit"), null, (_, _) => ExitFromTray());
        tray.DoubleClick += (_, _) => Restore();
        // 主窗口是否可见与通知图标无关，用户始终可以从托盘找到退出入口。
        tray.Visible = true;
        Application.Current.SessionEnding += OnSessionEnding;
        settings = store.Load();
        string? error = settings?.Validate();
        if (settings is null) EditStorage();
        else if (error is not null || settings.CliProfile?.IsAvailable() == false)
        {
            EditStorage();
            if (error is not null) StorageMessage.Text = error;
            CancelSettings.Visibility = Visibility.Collapsed;
        }
        else ShowDashboard();
    }

    private void OnFirstShow(object sender, RoutedEventArgs e)
    {
        Loaded -= OnFirstShow;
        if (Dashboard.Visibility == Visibility.Visible)
        {
            _ = ScanAsync();
            if (settings?.Pair?.Enabled != true) _ = StartCycle();
        }
    }

    private void ReadStartup(bool failed = false)
    {
        var state = startup.Read();
        AutoStart.IsEnabled = state.HasValue;
        AutoStart.IsChecked = state == true;
        StartupMessage.Text = failed || !state.HasValue ? UiText.Get("StartupError") : "";
        StartupMessage.Visibility = StartupMessage.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnAutoStart(object sender, RoutedEventArgs e)
    {
        // 此开关与存储设置相互独立，写入后重新读取，避免把失败显示为成功。
        ReadStartup(failed: !startup.Set(AutoStart.IsChecked == true));
    }

    // 按用户的语言切换请求更新界面，重新生成配置来源说明时保留当前尚未保存的选择。
    private void OnLanguage(object sender, RoutedEventArgs e)
    {
        bool saved = UiText.Toggle(store.LanguageFile);
        tray.ContextMenuStrip!.Items[0].Text = UiText.Get("Open");
        tray.ContextMenuStrip.Items[1].Text = UiText.Get("Exit");
        UpdatePanel.Visibility = Visibility.Collapsed;
        StorageMessage.Text = "";
        if (Setup.IsVisible && UseCli.IsChecked == true) ReloadCliProfiles(CliChoice.SelectedItem as AliyunProfile);
        ReadStartup();
        if (Dashboard.Visibility == Visibility.Visible)
        {
            Projects.ItemsSource = null;
            ShowDashboard();
        }
        if (!saved) MessageBox.Show(this, UiText.Get("LanguageError"), "SkyAISync");
    }

    // 进入设置时重建授权列表，取消过的临时选择不得覆盖已经保存的配置来源。
    private void EditStorage()
    {
        ReadStartup();
        Setup.Visibility = Visibility.Visible;
        Dashboard.Visibility = Visibility.Collapsed;
        CancelSettings.Visibility = settings is null ? Visibility.Collapsed : Visibility.Visible;
        if (settings?.Kind == StorageKind.Oss) Oss.IsChecked = true;
        else Https.IsChecked = true;
        Endpoint.Text = settings?.Endpoint ?? "";
        Bucket.Text = settings?.Bucket ?? "";
        Prefix.Text = settings?.Prefix ?? "";
        CliChoice.ItemsSource = null;
        // 首次设置允许直接输入，升级后沿用原有授权方式。
        if (settings?.UseAliyunCli == true) UseCli.IsChecked = true;
        else if (settings is { Kind: StorageKind.Oss, ProtectedOssAccess: null }) UseEnvironment.IsChecked = true;
        else UseAccess.IsChecked = true;
        RefreshAuth();
        StorageMessage.Text = "";
        Scroll.ScrollToTop();
    }

    private void OnProviderChanged(object sender, RoutedEventArgs e)
    {
        // 切换后端时不沿用另一种服务的地址，防止误配。
        bool oss = Oss.IsChecked == true;
        EndpointTitle.SetResourceReference(TextBlock.TextProperty, oss ? "Ui.OssEndpoint" : "Ui.HttpsRoot");
        OssFields.Visibility = oss ? Visibility.Visible : Visibility.Collapsed;
        Endpoint.Clear();
        ClearAccess();
        StorageMessage.Text = "";
    }

    private void ClearAccess()
    {
        AccessId.Clear();
        AccessSecret.Clear();
        AccessToken.Clear();
    }

    private void OnAuthChanged(object sender, RoutedEventArgs e)
    {
        ClearAccess();
        RefreshAuth();
        StorageMessage.Text = "";
    }

    // 根据当前授权方式显示相应字段，只在选择 CLI 时枚举本机 OAuth 配置。
    private void RefreshAuth()
    {
        AccessFields.Visibility = UseAccess.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CliFields.Visibility = UseCli.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (UseCli.IsChecked == true && CliChoice.ItemsSource is null) ReloadCliProfiles(settings?.CliProfile);
        string key = UseCli.IsChecked == true ? "CliHint" : UseEnvironment.IsChecked == true ? "EnvironmentHint" :
            settings?.ProtectedOssAccess is null ? "AccessHint" : "KeepAccessHint";
        AuthHint.SetResourceReference(TextBlock.TextProperty, "Ui." + key);
    }

    // 按配置名和来源恢复原选择。文件丢失或无可选项时保留空选，并给出恢复提示。
    private void ReloadCliProfiles(AliyunProfile? preferred)
    {
        var profiles = AliyunProfile.List();
        CliChoice.ItemsSource = profiles;
        CliChoice.IsEnabled = profiles.Length > 0;
        CliChoice.SelectedItem = profiles.FirstOrDefault(p => p == preferred);
        CliNotice.Text = CliChoice.SelectedItem is not null ? "" :
            preferred is not null || settings?.CliProfile is not null ? UiText.Get("CliMissing") :
            profiles.Length == 0 ? UiText.Get("CliEmpty") : "";
    }

    // 响应手动刷新，优先保留未保存的选择，重新登录后可以找回原来绑定的配置。
    private void OnRefreshCli(object sender, RoutedEventArgs e)
    {
        StorageMessage.Text = "";
        ReloadCliProfiles(CliChoice.SelectedItem as AliyunProfile ?? settings?.CliProfile);
    }

    // 根据下拉框的实际选择显示占位提示，明确选中后移除旧配置的错误信息。
    private void OnCliSelected(object sender, SelectionChangedEventArgs e)
    {
        CliPlaceholder.Visibility = CliChoice.SelectedItem is null ? Visibility.Visible : Visibility.Collapsed;
        if (CliChoice.SelectedItem is not null) CliNotice.Text = StorageMessage.Text = "";
    }

    // 合并用户填写的地址和授权，验证所选来源仍然可用，再等待旧传输结束并原子保存。
    private async void OnSaveStorage(object sender, RoutedEventArgs e)
    {
        string address = Endpoint.Text.Trim();
        var next = Oss.IsChecked == true
            ? new StorageSettings(StorageKind.Oss, address, Bucket.Text.Trim(), Prefix.Text.Trim().TrimEnd('/'))
            : new StorageSettings(StorageKind.Https, address);
        bool same = next.SameLocation(settings);
        bool cli = next.Kind == StorageKind.Oss && UseCli.IsChecked == true;
        // 切换存储不能把自动授权带入另一个桶或服务。
        next = next with
        {
            Projects = Bindings,
            UseAliyunCli = cli,
            CliProfile = cli ? CliChoice.SelectedItem as AliyunProfile : null,
            Pair = same ? settings?.Pair : null,
            Excluded = settings?.Excluded ?? []
        };
        if (next.Validate() is string error)
        {
            StorageMessage.Text = error;
            return;
        }
        if (next.CliProfile?.IsAvailable() == false)
        {
            ReloadCliProfiles(next.CliProfile);
            return;
        }
        if (next.Kind == StorageKind.Oss && UseAccess.IsChecked == true)
        {
            try { next = next.WithOssAccess(AccessId.Password, AccessSecret.Password, AccessToken.Password, settings); }
            catch (ArgumentException) { StorageMessage.Text = UiText.Get("AccessRequired"); return; }
            catch (Exception ex) when (ex is CryptographicException or InvalidDataException)
            {
                StorageMessage.Text = UiText.Get("AccessInvalid");
                return;
            }
        }
        if (!same && settings?.Pair is not null && MessageBox.Show(this, UiText.Get("ChangeStorage"),
            UiText.Get("AutoSync"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        // 等待原凭据的传输结束，避免保存后仍有旧任务向另一位置写入。
        Setup.IsEnabled = false;
        try
        {
            await SuspendSyncAsync();
            if (exiting || !TrySave(next)) return;
        }
        finally
        {
            Setup.IsEnabled = true;
            ResumeSync();
        }
        ShowDashboard();
    }

    private bool TrySave(StorageSettings next)
    {
        try
        {
            store.Save(next);
            cycleStop?.Cancel();
            automatic = null;
            settings = next;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, UiText.Get("SaveError"), UiText.Get("NotSaved"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void ShowDashboard()
    {
        if (settings is null) return;
        ClearAccess();
        StorageLabel.Text = UiText.Get("StorageSaved", settings.Label);
        Setup.Visibility = Visibility.Collapsed;
        Dashboard.Visibility = Visibility.Visible;
        ShowSync();
        ShowProjects();
        Scroll.ScrollToTop();
        if (IsLoaded) _ = ScanAsync();
    }

    private async void OnBind(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = UiText.Get("SelectFolder") };
        if (settings is null || picker.ShowDialog(this) != true) return;
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picker.FolderName));
        if (Bindings.Any(project => StringComparer.OrdinalIgnoreCase.Equals(project.Folder, folder)))
        {
            MessageBox.Show(this, UiText.Get("AlreadyBound"), UiText.Get("Bind"));
            return;
        }

        // 在识别完成前不能切换存储或修改映射，避免结果写入其他配置。
        Dashboard.IsEnabled = false;
        Guid? key;
        try { key = await ProjectBinding.DetectAsync(folder); }
        finally { Dashboard.IsEnabled = true; }
        if (!IsLoaded) return;
        var dialog = new BindWindow(folder, key, Bindings) { Owner = this };
        if (dialog.ShowDialog() == true && TrySave(settings with { Projects = [.. Bindings, dialog.BindingResult!] }))
            ShowProjects();
    }

    private async void OnUnbind(object sender, RoutedEventArgs e)
    {
        if (settings is null || ((Button)sender).DataContext is not ProjectRow { Project: var project }) return;
        var confirm = MessageBox.Show(this, $"{UiText.Get("UnbindConfirm")}\n\n{project.Folder}",
            UiText.Get("Unbind"), MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm == MessageBoxResult.OK && TrySave(settings with
        {
            Projects = Bindings.Except([project]).ToArray(),
            Excluded = settings.Excluded.Append(project.Key).Distinct().ToArray()
        }))
        {
            ShowProjects();
            if (selectedFolder == project.Folder)
            {
                selectedFolder = null;
                await ScanAsync();
            }
        }
    }

    private void OnCopyKey(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not ProjectRow { Project: var project }) return;
        try
        {
            Clipboard.SetText(project.Key.ToString());
            ProjectTitle.Text = UiText.Get("CodeCopied");
        }
        catch (ExternalException)
        {
            ProjectTitle.Text = UiText.Get("ClipboardBusy");
        }
    }

    private async void OnNative(object sender, RoutedEventArgs e)
    {
        if (settings is null || ((Button)sender).DataContext is not ProjectRow { Project: var project }) return;
        // 手动导入和后台写入不能同时操作同一个客户端。
        await SuspendSyncAsync();
        try
        {
            if (exiting) return;
            var window = new NativeWindow(settings, project) { Owner = this };
            window.ShowDialog();
        }
        finally { ResumeSync(); }
        await ScanAsync();
    }

    private async void OnProjectScan(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not ProjectRow { Project: var project }) return;
        selectedFolder = project.Folder;
        await ScanAsync();
        Scroll.ScrollToBottom();
    }

    private async void OnAllRecords(object sender, RoutedEventArgs e)
    {
        selectedFolder = null;
        await ScanAsync();
    }

    private async Task ScanAsync()
    {
        if (settings is null || !Refresh.IsEnabled) return;
        LanguageButton.IsEnabled = Refresh.IsEnabled = Projects.IsEnabled = AllRecords.IsEnabled = false;
        AllRecords.Visibility = selectedFolder is null ? Visibility.Collapsed : Visibility.Visible;
        ScopeLabel.Text = selectedFolder is null ? UiText.Get("AllLocal") : UiText.Get("ProjectOnly", selectedFolder);
        Clients.ItemsSource = null;
        LastScan.Text = UiText.Get("Scanning");
        try
        {
            Clients.ItemsSource = await Task.Run(() => LocalScan.Run(selectedFolder));
            LastScan.Text = UiText.Get("LastScan", DateTime.Now);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or DllNotFoundException)
        {
            LastScan.Text = UiText.Get("ScanFailed");
        }
        finally
        {
            LanguageButton.IsEnabled = Refresh.IsEnabled = Projects.IsEnabled = AllRecords.IsEnabled = true;
        }
    }

    private async void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        // 检查期间允许关闭面板。迟到的结果只更新文字，不重新打开面板。
        UpdatePanel.Visibility = Visibility.Visible;
        if (!RetryUpdate.IsEnabled) return;
        Workspace.IsEnabled = false;
        CloseUpdate.Focus();
        UpdateButton.IsEnabled = RetryUpdate.IsEnabled = false;
        UpdateMessage.SetResourceReference(TextBlock.TextProperty, "Ui.Checking");
        try
        {
            var result = await UpdateCheck.CheckAsync();
            UpdateMessage.Text = result.Message;
        }
        finally
        {
            UpdateButton.IsEnabled = RetryUpdate.IsEnabled = true;
        }
    }

    private void OnReleasePage(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(UpdateCheck.Releases) { UseShellExecute = true }); }
        catch (Win32Exception) { UpdateMessage.Text = UiText.Get("OpenBrowser", UpdateCheck.Releases); }
    }

    private void OnSettings(object sender, RoutedEventArgs e) => EditStorage();
    private void OnCancelSettings(object sender, RoutedEventArgs e) => ShowDashboard();
    private async void OnScan(object sender, RoutedEventArgs e) => await Task.WhenAll(ScanAsync(), StartCycle());
    private void OnDismissUpdate(object sender, RoutedEventArgs e)
    {
        UpdatePanel.Visibility = Visibility.Collapsed;
        Workspace.IsEnabled = true;
        if (!UpdateButton.Focus()) LanguageButton.Focus();
    }

    private void OnUpdateKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        OnDismissUpdate(sender, e);
    }

    private void OnHide(object sender, RoutedEventArgs e) => HideToTray();

    // 登录自启时窗口尚未显示，不主动创建可见窗口。
    internal void HideToTray()
    {
        if (IsVisible) Hide();
    }

    internal void Restore()
    {
        if (exiting) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        OwnedWindows.OfType<Window>().LastOrDefault(w => w.IsVisible)?.Activate();
    }

    private async void ExitFromTray()
    {
        if (exiting) return;
        // 模态窗口可能正在替换本地会话，不能绕过其关闭保护强行退出。
        if (OwnedWindows.OfType<Window>().Any(w => w.IsVisible))
        {
            Restore();
            tray.ShowBalloonTip(3500, "SkyAISync", UiText.Get("CloseDialogFirst"), Forms.ToolTipIcon.Info);
            return;
        }
        exiting = true;
        await SuspendSyncAsync();
        Application.Current.Shutdown();
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e) => exiting = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (exiting || e.Cancel) return;
        e.Cancel = true;
        HideToTray();
    }

    protected override void OnClosed(EventArgs e)
    {
        timer.Stop();
        cycleStop?.Cancel();
        Application.Current.SessionEnding -= OnSessionEnding;
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Icon?.Dispose();
        tray.Dispose();
        base.OnClosed(e);
    }
}
