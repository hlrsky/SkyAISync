using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SkyAISync;

// Name 是 CLI 配置名，Isolated 区分应用独立目录与 Windows 用户目录。同名配置不能跨目录替换。
internal sealed record AliyunProfile(string Name, bool Isolated)
{
    // 只允许两个本机固定位置，不接受存储设置传入的任意文件路径。
    internal static string Home(bool isolated) => isolated
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyAISync", "Cli")
        : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // 枚举、取凭据和续期共用官方 CLI 的配置路径，持久化时只保存配置名和来源。
    private static string FileFor(bool isolated) => Path.Combine(Home(isolated), ".aliyun", "config.json");

    // 已选配置对应的本地文件，传给 CLI 时不依赖当前工作目录。
    internal string ConfigFile => FileFor(Isolated);

    // 下拉框始终标出来源，避免同名配置混淆，不展示账号、密钥或完整路径。
    [JsonIgnore]
    public string DisplayName => UiText.Get(Isolated ? "CliIsolatedProfile" : "CliUserProfile", Name);

    // 配置名是一个完整参数，允许中间有空格，拒绝空名、控制字符和选项形式的名称。
    internal static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name) &&
        name == name.Trim() && !name.StartsWith('-') && !name.Any(char.IsControl);

    // 保存前和每次重新取凭据前都核对原文件，防止配置被删除、改名或换成其他登录方式。
    internal bool IsAvailable() => Read(ConfigFile, Isolated).Contains(this);

    // 分别列出用户目录与独立目录中的 OAuth 配置，不读取 current 作为默认选择。
    internal static AliyunProfile[] List() =>
        [.. Read(FileFor(false), false), .. Read(FileFor(true), true)];

    // 仅提取指定文件中的名称和授权类型。同一文件中重名会产生歧义，整组排除。
    internal static AliyunProfile[] Read(string path, bool isolated)
    {
        if (!Path.IsPathFullyQualified(path)) return [];
        try
        {
            using var file = File.OpenRead(path);
            using var document = JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("profiles", out var profiles) ||
                profiles.ValueKind != JsonValueKind.Array) return [];

            var names = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var item in profiles.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var field) ||
                    field.ValueKind != JsonValueKind.String || field.GetString() is not string name ||
                    !ValidName(name)) continue;
                bool oauth = item.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String &&
                    mode.ValueEquals("OAuth");
                if (!names.TryAdd(name, oauth)) names[name] = false;
            }
            return names.Where(p => p.Value).Select(p => new AliyunProfile(p.Key, isolated)).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            // 配置尚未创建、被占用或损坏时，不阻塞另一个目录，也不输出可能含密钥的解析错误。
            return [];
        }
    }
}
