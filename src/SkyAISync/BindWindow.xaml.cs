using System;
using System.Linq;
using System.Windows;

namespace SkyAISync;

public partial class BindWindow : Window
{
    private readonly Guid? gitKey;
    private readonly ProjectBinding[] existing;
    internal ProjectBinding? BindingResult { get; private set; }

    internal BindWindow(string folder, Guid? gitKey, ProjectBinding[] existing)
    {
        InitializeComponent();
        this.gitKey = gitKey;
        this.existing = existing;
        Folder.Text = folder;
        PairCode.Text = (gitKey ?? Guid.NewGuid()).ToString();
        Guidance.Text = gitKey.HasValue
            ? UiText.Get("GitGuidance")
            : UiText.Get("ManualGuidance");
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (!Guid.TryParse(PairCode.Text.Trim(), out var key) || key == Guid.Empty)
        {
            Error.Text = UiText.Get("InvalidCode");
            return;
        }

        // 同机同一项目只指向一个根目录，避免静默替换另一份工作区。
        if (existing.Any(project => project.Key == key))
        {
            Error.Text = UiText.Get("DuplicateCode");
            return;
        }
        BindingResult = new ProjectBinding(key, Folder.Text, gitKey == key);
        DialogResult = true;
    }
}
