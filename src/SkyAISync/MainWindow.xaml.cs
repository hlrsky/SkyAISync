using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace SkyAISync;

public partial class MainWindow : Window
{
    private readonly SettingsStore store;
    private readonly Forms.NotifyIcon tray;
    private StorageSettings? settings;
    private string? selectedFolder;
    private ProjectBinding[] Bindings => settings?.Projects ?? [];

    public MainWindow() : this(SettingsStore.ForCurrentUser()) { }

    internal MainWindow(SettingsStore store)
    {
        this.store = store;
        UiText.Initialize(store.LanguageFile);
        InitializeComponent();
        VersionLabel.Text = $"v{UpdateCheck.Current}";
        tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "SkyAISync",
            ContextMenuStrip = new Forms.ContextMenuStrip()
        };
        tray.ContextMenuStrip.Items.Add(UiText.Get("Open"), null, (_, _) => Restore());
        tray.ContextMenuStrip.Items.Add(UiText.Get("Exit"), null, (_, _) => Close());
        tray.DoubleClick += (_, _) => Restore();
        settings = store.Load();
        if (settings is null) EditStorage();
        else if (settings.Validate() is string error)
        {
            // 配置升级保留既有项目绑定，只要求用户修正不能用于传输的地址。
            EditStorage();
            StorageMessage.Text = error;
            CancelSettings.Visibility = Visibility.Collapsed;
        }
        else ShowDashboard();
    }

    private void OnLanguage(object sender, RoutedEventArgs e)
    {
        bool saved = UiText.Toggle(store.LanguageFile);
        tray.ContextMenuStrip!.Items[0].Text = UiText.Get("Open");
        tray.ContextMenuStrip.Items[1].Text = UiText.Get("Exit");
        UpdatePanel.Visibility = Visibility.Collapsed;
        StorageMessage.Text = "";
        if (Dashboard.Visibility == Visibility.Visible)
        {
            Projects.ItemsSource = null;
            ShowDashboard();
        }
        if (!saved) MessageBox.Show(this, UiText.Get("LanguageError"), "SkyAISync");
    }

    private void EditStorage()
    {
        Setup.Visibility = Visibility.Visible;
        Dashboard.Visibility = Visibility.Collapsed;
        CancelSettings.Visibility = settings is null ? Visibility.Collapsed : Visibility.Visible;
        if (settings?.Kind == StorageKind.Oss) Oss.IsChecked = true;
        else Https.IsChecked = true;
        Endpoint.Text = settings?.Endpoint ?? "";
        Bucket.Text = settings?.Bucket ?? "";
        Prefix.Text = settings?.Prefix ?? "";
        UseCli.IsChecked = settings?.UseAliyunCli == true;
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
        StorageMessage.Text = "";
    }

    private void OnSaveStorage(object sender, RoutedEventArgs e)
    {
        string address = Endpoint.Text.Trim();
        var next = Oss.IsChecked == true
            ? new StorageSettings(StorageKind.Oss, address, Bucket.Text.Trim(), Prefix.Text.Trim().TrimEnd('/'))
            : new StorageSettings(StorageKind.Https, address);
        next = next with { Projects = Bindings, UseAliyunCli = next.Kind == StorageKind.Oss && UseCli.IsChecked == true };
        if (next.Validate() is string error)
        {
            StorageMessage.Text = error;
            return;
        }
        if (TrySave(next)) ShowDashboard();
    }

    private bool TrySave(StorageSettings next)
    {
        try
        {
            store.Save(next);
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
        StorageLabel.Text = UiText.Get("StorageSaved", settings.Label);
        Setup.Visibility = Visibility.Collapsed;
        Dashboard.Visibility = Visibility.Visible;
        ShowProjects();
        Scroll.ScrollToTop();
        _ = ScanAsync();
    }

    private void ShowProjects()
    {
        Projects.ItemsSource = Bindings;
        ProjectTitle.Text = Bindings.Length == 0 ? UiText.Get("NoProjects") : UiText.Get("ProjectCount", Bindings.Length);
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
        if (settings is null || ((Button)sender).DataContext is not ProjectBinding project) return;
        var confirm = MessageBox.Show(this, $"{UiText.Get("UnbindConfirm")}\n\n{project.Folder}",
            UiText.Get("Unbind"), MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm == MessageBoxResult.OK && TrySave(settings with { Projects = Bindings.Except([project]).ToArray() }))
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
        if (((Button)sender).DataContext is not ProjectBinding project) return;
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
        if (settings is null || ((Button)sender).DataContext is not ProjectBinding project) return;
        var window = new NativeWindow(settings, project) { Owner = this };
        window.ShowDialog();
        await ScanAsync();
    }

    private async void OnProjectScan(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not ProjectBinding project) return;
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
        UpdateButton.IsEnabled = false;
        UpdateButton.SetResourceReference(ContentControl.ContentProperty, "Ui.Checking");
        UpdatePanel.Visibility = Visibility.Collapsed;
        try
        {
            var result = await UpdateCheck.CheckAsync();
            UpdateMessage.Text = result.Message;
            UpdatePanel.Visibility = Visibility.Visible;
        }
        finally
        {
            UpdateButton.IsEnabled = true;
            UpdateButton.SetResourceReference(ContentControl.ContentProperty, "Ui.CheckUpdates");
        }
    }

    private void OnReleasePage(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(UpdateCheck.Releases) { UseShellExecute = true }); }
        catch (Win32Exception) { UpdateMessage.Text = UiText.Get("OpenBrowser", UpdateCheck.Releases); }
    }

    private void OnSettings(object sender, RoutedEventArgs e) => EditStorage();
    private void OnCancelSettings(object sender, RoutedEventArgs e) => ShowDashboard();
    private async void OnScan(object sender, RoutedEventArgs e) => await ScanAsync();
    private void OnDismissUpdate(object sender, RoutedEventArgs e) => UpdatePanel.Visibility = Visibility.Collapsed;

    // 只有主动收至托盘时才隐藏窗口，点击系统关闭按钮会退出程序。
    private void OnHide(object sender, RoutedEventArgs e)
    {
        tray.Visible = true;
        Hide();
    }

    internal void Restore()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        tray.Visible = false;
    }

    protected override void OnClosed(EventArgs e)
    {
        tray.ContextMenuStrip?.Dispose();
        tray.Icon?.Dispose();
        tray.Dispose();
        base.OnClosed(e);
    }
}
