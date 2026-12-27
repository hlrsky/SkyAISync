using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace SkyAISync;

internal enum ClientKind { T3, Codex, Antigravity, Dsh }

internal sealed record ClientRow(
    ClientKind Kind, string Name, string Version, string Root, int? Count, string Status, string Evidence, string Detail)
{
    public string CountLabel => Count is int count ? $"{count:N0} {Status}" : Status;
}

// 只统计本机索引、文件和会话头，不解析对话正文，也不调用客户端发送消息。
internal static class LocalScan
{
    internal static string CodexHome =>
        Environment.GetEnvironmentVariable("CODEX_HOME") is { } path && Path.IsPathFullyQualified(path)
            ? path : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Packages = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    public static ClientRow[] Run(string? project = null)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Root(string variable, string fallback) =>
            Environment.GetEnvironmentVariable(variable) is { } value && Path.IsPathFullyQualified(value)
                ? value : Path.Combine(home, fallback);

        return
        [
            Inspect(ClientKind.T3, Root("T3CODE_HOME", ".t3"), InstalledVersion(ClientKind.T3), project),
            Inspect(ClientKind.Codex, CodexHome, InstalledVersion(ClientKind.Codex), project),
            Inspect(ClientKind.Antigravity, Path.Combine(home, ".gemini", "antigravity"), InstalledVersion(ClientKind.Antigravity), project),
            Inspect(ClientKind.Dsh, Root("DSH_HOME", ".dsh"), InstalledVersion(ClientKind.Dsh), project)
        ];
    }

    internal static ClientRow Inspect(ClientKind kind, string root, string? version, string? project = null)
    {
        var (name, unit, evidence, detail) = kind switch
        {
            ClientKind.T3 => ("T3 Code", UiText.Get("Threads"), UiText.Get("T3Evidence"), UiText.Get("T3Detail")),
            ClientKind.Codex => ("Codex", UiText.Get("Files"), UiText.Get("CodexEvidence"), UiText.Get("CodexDetail")),
            ClientKind.Antigravity => ("Antigravity", UiText.Get("Databases"), UiText.Get("AgyEvidence"), UiText.Get("AgyDetail")),
            ClientKind.Dsh => ("DeepSeek Harness", UiText.Get("Folders"), UiText.Get("DshEvidence"), UiText.Get("DshDetail")),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        int? count = null;
        string status = project is null ? unit : UiText.Get("Related");
        try
        {
            count = project is not null ? ProjectIndex.Count(kind, root, project) : kind switch
            {
                ClientKind.T3 => ProjectIndex.Count(kind, root, null),
                ClientKind.Codex => Files(root, "sessions", "rollout-*.jsonl", 3).Count(),
                ClientKind.Antigravity => Files(root, "conversations", "*.db", 0).Count(),
                // 同一会话可能同时保留旧版和新版日志，只统计一次。
                ClientKind.Dsh => DshLogs(root).Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            status = UiText.Get("Missing");
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or
            ZstdSharp.ZstdException or InvalidOperationException or FormatException or InvalidCastException)
        {
            status = UiText.Get("BadFormat");
        }
        catch (SqliteException ex)
        {
            status = ex.SqliteErrorCode is 5 or 6 ? UiText.Get("Locked") : UiText.Get("Unreadable");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            status = UiText.Get("ReadError");
        }

        return new(kind, name, version ?? UiText.Get("Unknown"), root, count, status, evidence, detail);
    }

    internal static IEnumerable<string> Files(string root, string folder, string pattern, int depth) =>
        Directory.EnumerateFiles(Path.Combine(root, folder), pattern, new EnumerationOptions
        {
            RecurseSubdirectories = depth > 0,
            MaxRecursionDepth = depth,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        });

    internal static IEnumerable<string> DshLogs(string root) =>
        Files(root, "sessions", "session*.jsonl*", 2).Where(file =>
            System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(file), @"^session(?:\.v\d+)?\.jsonl(?:\.zstd)?$"));

    internal static string? InstalledVersion(ClientKind kind)
    {
        try
        {
            // Codex 桌面版使用应用包注册信息，避免将 CLI 版本误报为桌面版本。
            if (kind == ClientKind.Codex)
            {
                using var packages = Registry.CurrentUser.OpenSubKey(Packages);
                return packages?.GetSubKeyNames()
                    .Where(name => name.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase))
                    .Select(name => Version.TryParse(name.Split('_')[1], out var v) ? v : null)
                    .Max()?.ToString();
            }

            // Windows 安装包登记的产品标识，避免依赖固定盘符或安装路径。
            string id = kind switch
            {
                ClientKind.T3 => "e9197887-efb3-55e0-985e-d6d3b5dd594a",
                ClientKind.Antigravity => "121a0be4-63bd-531e-acf8-fc3924c7e984",
                ClientKind.Dsh => "1bf39983-50d0-5fe0-9ef4-cece76f67c5e",
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using var app = hive.OpenSubKey($@"{Uninstall}\{id}");
                if (app?.GetValue("DisplayVersion") is string version) return version;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // 注册表不可访问时，仍允许独立检查本机数据目录。
        }
        return null;
    }
}
