using System.Linq;
using System.Windows;

namespace SkyAISync;

public partial class ReviewWindow : Window
{
    internal ReviewWindow(Conversation chat, string client, string folder, string destination, string? action)
    {
        InitializeComponent();
        Heading.Text = $"{client}  ·  {chat.Title.ReplaceLineEndings(" ")}";
        Target.Text = $"{chat.Id}  ·  {folder}";
        Target.ToolTip = Target.Text;
        if (chat.Gravity is null)
        {
            History.ItemsSource = chat.Lines.Select(line => new
            {
                Label = UiText.Get(line.Role == "user" ? "UserRole" : "AssistantRole"),
                line.Text
            }).ToArray();
            Warning.Text = UiText.Get("VisibleOnly", chat.Lines.Length);
        }
        else
        {
            // 反重力的二进制步骤无法可靠转换为文字，明确提示用户去原客户端核对。
            History.ItemsSource = new[] { new { Label = UiText.Get("GravitySteps", chat.Gravity.Tables[1].Length),
                Text = UiText.Get("GravityReview") } };
            Warning.Text = UiText.Get("GravityWarning");
        }
        if (action is null)
        {
            Cancel.Content = UiText.Get("Dismiss");
            Accept.Visibility = Visibility.Collapsed;
            return;
        }
        if (chat.Kind == ClientKind.T3 && action == "ConfirmRestore") Warning.Text += "\n\n" + UiText.Get("T3Provider");
        Warning.Text += "\n\n" + UiText.Get(action, destination);
        Accept.Content = UiText.Get(action == "ConfirmSend" ? "NativeSend" : "Restore");
    }

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;
}
