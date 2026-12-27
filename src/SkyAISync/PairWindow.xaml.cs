using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;

namespace SkyAISync;

public partial class PairWindow : Window
{
    private readonly StorageSettings settings;
    internal SyncPair? Result { get; private set; }

    internal PairWindow(StorageSettings settings)
    {
        InitializeComponent();
        this.settings = settings;
        string root = settings.Kind == StorageKind.Oss
            ? $"oss://{settings.Bucket}/{settings.Prefix}".TrimEnd('/') : settings.Endpoint.TrimEnd('/');
        Destination.Text = UiText.Get("SyncDestination", root + "/skyaisync/v1/");
        if (settings.Pair is not { } pair)
        {
            SavePair.Visibility = Visibility.Collapsed;
            return;
        }
        ManagePair.Visibility = Visibility.Visible;
        NewPair.Visibility = Visibility.Collapsed;
        Active.IsChecked = pair.Enabled;
        IncludePast.IsChecked = pair.Since == DateTimeOffset.MinValue;
        CopyInvite.Visibility = pair.Secondary ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool Copy(SyncPair pair)
    {
        try
        {
            Clipboard.SetText(pair.Invitation(settings));
            Notice.Text = UiText.Get("InviteCopied");
            return true;
        }
        catch (ExternalException) { Notice.Text = UiText.Get("ClipboardBusy"); }
        catch (CryptographicException) { Notice.Text = UiText.Get("PairLocked"); }
        return false;
    }

    private void OnCopy(object sender, RoutedEventArgs e) => Copy(settings.Pair!);
    private void OnCreate(object sender, RoutedEventArgs e) => Start(null);
    private void OnJoin(object sender, RoutedEventArgs e) => Start(Code.Password);

    private void Start(string? invitation)
    {
        try
        {
            var pair = SyncPair.Create(settings, invitation, IncludePast.IsChecked == true);
            if (invitation is null && !Copy(pair)) return;
            Result = pair;
            DialogResult = true;
        }
        catch (FormatException) { Notice.Text = UiText.Get("InvalidInvite"); }
        catch (CryptographicException) { Notice.Text = UiText.Get("PairLocked"); }
        finally { Code.Clear(); }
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

    private void OnDisconnect(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, UiText.Get("DisconnectHint"), UiText.Get("Disconnect"),
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK)
            DialogResult = true;
    }
}
