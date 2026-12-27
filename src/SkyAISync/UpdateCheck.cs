using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace SkyAISync;

internal enum UpdateState { Available, Current, Unavailable, Invalid, Offline }

internal sealed record UpdateResult(UpdateState State, string Message)
{
    public bool HasUpdate => State == UpdateState.Available;
}

internal static class UpdateCheck
{
    // 更新源与用户的存储服务完全分开。只打开固定仓库，忽略响应中的外部下载链接。
    public const string Releases = "https://github.com/hlrsky/SkyAISync/releases";
    private const string Latest = "https://api.github.com/repos/hlrsky/SkyAISync/releases/latest";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 1024 * 1024
    };

    private sealed record Release([property: JsonPropertyName("tag_name")] string? Tag, bool Draft, bool Prerelease);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public static Version Current { get; } = Version.Parse(typeof(UpdateCheck).Assembly.GetName().Version!.ToString(3));

    public static Task<UpdateResult> CheckAsync() =>
        CheckAsync(Client, Current, Environment.GetEnvironmentVariable("SKYAISYNC_GITHUB_TOKEN"));

    internal static async Task<UpdateResult> CheckAsync(HttpClient client, Version current, string? token = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
        request.Headers.UserAgent.ParseAdd($"SkyAISync/{current}");
        if (!string.IsNullOrWhiteSpace(token))
        {
            if (!AuthenticationHeaderValue.TryParse($"Bearer {token}", out var auth))
                return new(UpdateState.Unavailable, UiText.Get("InvalidAuth"));
            request.Headers.Authorization = auth;
        }

        try
        {
            using var response = await client.SendAsync(request);
            // 私有仓库未授权与尚未发布均可能返回 404，不能推断本机已是最新版。
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                return new(UpdateState.Unavailable, UiText.Get("NoRelease"));
            response.EnsureSuccessStatusCode();

            var release = JsonSerializer.Deserialize<Release>(await response.Content.ReadAsByteArrayAsync(), JsonOptions);
            if (release is { Draft: false, Prerelease: false, Tag: { } tag } &&
                Version.TryParse(tag.StartsWith('v') ? tag[1..] : tag, out var latest) &&
                latest.Build >= 0 && latest.Revision < 0)
            {
                return latest > current
                    ? new(UpdateState.Available, UiText.Get("NewVersion", latest))
                    : new(UpdateState.Current, UiText.Get("Latest"));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new(UpdateState.Offline, UiText.Get("Offline"));
        }
        catch (JsonException)
        {
            // 格式错误与无法识别的版本号统一处理，不展示未经验证的服务端文本。
        }
        return new(UpdateState.Invalid, UiText.Get("InvalidRelease"));
    }
}
