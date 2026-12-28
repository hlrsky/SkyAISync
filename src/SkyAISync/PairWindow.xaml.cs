using System;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Windows;

namespace SkyAISync;

public partial class PairWindow : Window
{
    // 打开对话框时的存储快照，新密码登记期间不得更换目录或授权。
    private readonly StorageSettings settings;
    // 使用本机设置目录中的持久设备标识，关闭重试时仍能找回已登记的索引。
    private readonly SettingsStore store;
    // 非空表示正在校验密码或登记设备，关闭时先取消网络请求再恢复原有同步。
    private CancellationTokenSource? pending;
    // 用户主动关闭时不展示超时错误，也不提交尚未保存的变更。
    private bool closing;
    // 对话框确认后由主窗口统一保存；确认为空表示断开本机同步。
    internal SyncPair? Result { get; private set; }

    // 展示本次同步目标并区分首次输入、已启用密码和旧版配对。原有连接不自动迁移。
    internal PairWindow(StorageSettings settings, SettingsStore store)
    {
        InitializeComponent();
        this.settings = settings;
        this.store = store;
        MaxHeight = SystemParameters.WorkArea.Height;
        string root = settings.Kind == StorageKind.Oss
            ? $"oss://{settings.Bucket}/{settings.Prefix}".TrimEnd('/') : settings.Endpoint.TrimEnd('/');
        Destination.Text = UiText.Get("SyncDestination", root + "/skyaisync/v1/");
        if (settings.Pair is not { } pair)
        {
            SavePair.Visibility = Visibility.Collapsed;
            Loaded += (_, _) => Password.Focus();
            return;
        }
        Connect.Visibility = Visibility.Collapsed;
        ManagePair.Visibility = Visibility.Visible;
        NewPair.Visibility = Visibility.Collapsed;
        Active.IsChecked = pair.Enabled;
        IncludePast.IsChecked = pair.Since == DateTimeOffset.MinValue;
        ModeHint.Text = UiText.Get(pair.UsesPassword ? "PasswordActive" : "LegacyPair");
        Upgrade.Visibility = pair.UsesPassword ? Visibility.Collapsed : Visibility.Visible;
    }

    // 原设备配对只在用户明确选择切换且新密码验证通过后替换，取消时仍可使用旧配对。
    private void OnUpgrade(object sender, RoutedEventArgs e)
    {
        ManagePair.Visibility = SavePair.Visibility = Visibility.Collapsed;
        NewPair.Visibility = Connect.Visibility = Visibility.Visible;
        Notice.Text = UiText.Get("UpgradeHint");
        Password.Focus();
    }

    // 先尝试加入现有目录，只有明确不存在才要求第二次输入。网络或密码错误均保留原设置。
    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        if (pending is not null) return;
        string password = Password.Password;
        bool create = ConfirmFields.Visibility == Visibility.Visible;
        if (create && password != Confirmation.Password)
        {
            Notice.Text = UiText.Get("PasswordMismatch");
            Confirmation.Clear();
            Confirmation.Focus();
            return;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        pending = timeout;
        Form.IsEnabled = IncludePast.IsEnabled = Connect.IsEnabled = false;
        Notice.Text = UiText.Get("CheckingPassword");
        bool confirm = false;
        try
        {
            Result = await PasswordSync.ConnectAsync(settings, new Transfer(settings), store.GetDeviceId(),
                password, IncludePast.IsChecked == true, create, timeout.Token);
            confirm = Result is null;
        }
        catch (Exception ex)
        {
            // 只显示应用内的错误说明，避免泄露 OSS 签名地址、令牌或第三方响应。
            Notice.Text = ex switch
            {
                ArgumentException when ex.Message == UiText.Get("PasswordLength") => ex.Message,
                InvalidDataException when ex.Message == UiText.Get("PairUsed") || ex.Message == UiText.Get("DeviceIdError")
                    || ex.Message == UiText.Get("CliMissing") || ex.Message == UiText.Get("CliError")
                    || ex.Message == UiText.Get("PasswordInvalid") => ex.Message,
                CryptographicException => UiText.Get("PasswordInvalid"),
                _ => UiText.Get("PasswordStorageError")
            };
        }
        finally
        {
            pending = null;
            Form.IsEnabled = IncludePast.IsEnabled = Connect.IsEnabled = true;
            Confirmation.Clear();
            if (!confirm) Password.Clear();
        }
        if (closing) { DialogResult = false; return; }
        if (Result is not null) { DialogResult = true; return; }
        if (confirm)
        {
            ConfirmFields.Visibility = Visibility.Visible;
            Connect.Content = UiText.Get("CreatePassword");
            Notice.Text = "";
            Confirmation.Focus();
        }
        else Password.Focus();
    }

    // 取消、Esc 或关闭窗口都先终止未完成的登记；等异步操作退出后再关闭模态窗口。
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (pending is not null)
        {
            e.Cancel = true;
            closing = true;
            pending.Cancel();
        }
        Password.Clear();
        Confirmation.Clear();
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var pair = settings.Pair!;
        // 暂停后恢复沿用原有时间界限，不丢失离线期间新增的会话。
        var since = IncludePast.IsChecked == true ? DateTimeOffset.MinValue :
            pair.Since == DateTimeOffset.MinValue ? DateTimeOffset.UtcNow : pair.Since;
        Result = pair with { Enabled = Active.IsChecked == true, Since = since };
        DialogResult = true;
    }

    // 经确认后仅移除当前 Windows 用户的本地连接，保留云端密文与原有设备标识。
    private void OnDisconnect(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, UiText.Get("DisconnectHint"), UiText.Get("Disconnect"),
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK)
            DialogResult = true;
    }
}
