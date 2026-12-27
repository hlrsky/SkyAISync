using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;

namespace SkyAISync;

public partial class NativeWindow : Window
{
    private readonly ProjectBinding project;
    private readonly StorageSettings settings;
    private readonly Transfer transfer;
    private NativeClient? client;
    private Conversation? incoming;
    private OfflineImport? lastImport;
    private bool busy;

    internal NativeWindow(StorageSettings settings, ProjectBinding project)
    {
        InitializeComponent();
        this.project = project;
        this.settings = settings;
        transfer = new Transfer(settings);
        ProjectLabel.Text = $"{project.Folder}   ·   {settings.Label}   ·   {Destination}";
        Loaded += OnLoaded;
    }

    private string Destination => settings.Kind == StorageKind.Oss
        ? $"{settings.Endpoint.TrimEnd('/')}/{settings.Bucket}/{settings.Prefix}" : settings.Endpoint;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () => ClientChoice.ItemsSource = await Task.Run(() =>
        {
            var rows = LocalScan.Run().ToList();
            var desktop = rows.Single(row => row.Kind == ClientKind.Antigravity);
            // 只有本机存在独立 CLI 索引时才增加选项，防止把命令行记录写入桌面索引。
            var cli = desktop.Root + "-cli";
            if (File.Exists(Path.Combine(cli, "conversation_summaries.db")))
                rows.Add(desktop with { Name = "Antigravity CLI", Root = cli });
            return rows;
        }));
        if (!IsLoaded || ClientChoice.Items.Count == 0) return;
        ClientChoice.SelectedIndex = 0;
    }

    private async void OnClientChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClientChoice.SelectedItem is not ClientRow row) return;
        client = new NativeClient(row.Kind, row.Root, project);
        Code.Clear();
        incoming = null;
        bool sidebar = row.Kind == ClientKind.Dsh || row.Kind == ClientKind.Antigravity && !client.IsGravityCli;
        OpenHint.Text = UiText.Get(sidebar ? "ManualSidebar" : "DirectLink");
        await RunAsync(RefreshAsync);
    }

    private async Task RefreshAsync()
    {
        Sessions.ItemsSource = null;
        if (client is null) return;
        var list = await Task.Run(client.Sessions);
        Sessions.ItemsSource = list;
        Status.Text = UiText.Get("SessionCount", list.Count);
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await RunAsync(RefreshAsync);

    private void OnSelection(object sender, SelectionChangedEventArgs e) =>
        Preview.IsEnabled = OpenChat.IsEnabled = Send.IsEnabled = Sessions.SelectedItem is SessionEntry;

    private async void OnPreview(object sender, RoutedEventArgs e)
    {
        if (client is null || Sessions.SelectedItem is not SessionEntry session) return;
        await RunAsync(async () =>
        {
            var chat = await Task.Run(() => client.Read(session.Id));
            Review(chat, null);
            Status.Text = UiText.Get("LocalPreview");
        });
    }

    private void OnCodeChanged(object sender, TextChangedEventArgs e)
    {
        incoming = null;
        Restore.IsEnabled = false;
        Copy.IsEnabled = Receive.IsEnabled = Code.Text.Trim().Length == 64;
    }

    private async void OnOpen(object sender, RoutedEventArgs e)
    {
        if (client is null || Sessions.SelectedItem is not SessionEntry session) return;
        await RunAsync(async () =>
        {
            await Task.Run(() => client.Open(session.Id));
            Status.Text = OpenHint.Text;
        });
    }

    private async void OnSend(object sender, RoutedEventArgs e)
    {
        if (client is null || Sessions.SelectedItem is not SessionEntry session) return;
        await RunAsync(async () =>
        {
            var chat = await Task.Run(() => client.Read(session.Id));
            if (!Review(chat, "ConfirmSend")) { Status.Text = ""; return; }
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            Code.Text = await transfer.SendAsync(chat, timeout.Token);
            Code.SelectAll();
            Status.Text = UiText.Get("Uploaded");
        });
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(Code.Text.Trim());
            Status.Text = UiText.Get("TransferCopied");
        }
        catch (System.Runtime.InteropServices.ExternalException) { Status.Text = UiText.Get("ClipboardBusy"); }
    }

    private async void OnReceive(object sender, RoutedEventArgs e)
    {
        if (client is null) return;
        Restore.IsEnabled = false;
        incoming = null;
        await RunAsync(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var chat = await transfer.ReceiveAsync(Code.Text, client, timeout.Token);
            // 重复下载直接定位原会话，无需再次确认写入。真正导入时仍会复核原文件。
            if (Sessions.Items.OfType<SessionEntry>().FirstOrDefault(x => x.Id == chat.Id) is { } existing &&
                await Task.Run(() => chat.MissingFrom(client.Read(chat.Id))) < 0)
            {
                Sessions.SelectedItem = existing;
                Status.Text = UiText.Get("AlreadyHere");
                return;
            }
            incoming = chat;
            Restore.IsEnabled = true;
            Status.Text = UiText.Get("ReadyToImport", incoming.Title, incoming.Id);
        });
    }

    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        if (client is null || incoming is not { } chat || !Review(chat, "ConfirmRestore")) return;
        await RunAsync(async () =>
        {
            var edit = await Task.Run(() => OfflineImport.Create(client));
            bool applied = await Task.Run(() => edit.Apply(chat));
            if (applied) lastImport = edit;
            Restore.IsEnabled = false;
            incoming = null;
            await RefreshAfterWriteAsync(applied ? UiText.Get("Imported", edit.Backup) : UiText.Get("AlreadyHere"), chat.Id);
        });
    }

    private async void OnUndo(object sender, RoutedEventArgs e)
    {
        if (lastImport is null || MessageBox.Show(this, UiText.Get("ConfirmUndo", lastImport.Backup),
            UiText.Get("Undo"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        await RunAsync(async () =>
        {
            await Task.Run(lastImport.Undo);
            lastImport = null;
            await RefreshAfterWriteAsync(UiText.Get("Undone"));
        });
    }

    private async Task RefreshAfterWriteAsync(string result, string? id = null)
    {
        // 文件替换已完成，列表刷新失败不能让用户误以为需要重新写入。
        try
        {
            await RefreshAsync();
            Sessions.SelectedItem = Sessions.Items.OfType<SessionEntry>().FirstOrDefault(s => s.Id == id);
            Status.Text = result;
        }
        catch (Exception) { Status.Text = result + " " + UiText.Get("ScanFailed"); }
    }

    private bool Review(Conversation chat, string? key)
    {
        var dialog = new ReviewWindow(chat, ClientChoice.Text, project.Folder, Destination, key) { Owner = this };
        return dialog.ShowDialog() == true;
    }

    // 不把第三方 SDK 异常原文显示在界面上，以免暴露签名请求或聊天内容。
    private async Task RunAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        Form.IsEnabled = Undo.IsEnabled = false;
        Status.Text = UiText.Get("Working");
        try { await action(); }
        catch (InvalidDataException ex) { Status.Text = ex.Message; }
        catch (CryptographicException) { Status.Text = UiText.Get("WrongKey"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            Status.Text = UiText.Get("BusyOrMissing");
        }
        catch (Exception ex) when (ex is InvalidOperationException && ex.Message == UiText.Get("RegisterProject"))
        {
            Status.Text = ex.Message;
        }
        catch (Exception) { Status.Text = UiText.Get("TransferFailed"); }
        finally
        {
            Form.IsEnabled = true;
            // 两个反重力入口共用同一客户端类型，撤销必须绑定到实际写入的索引。
            Undo.IsEnabled = lastImport is not null && lastImport.Target == client;
            busy = false;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 发布文件期间不允许关闭窗口中止替换。
        if (busy) e.Cancel = true;
        base.OnClosing(e);
    }
}
