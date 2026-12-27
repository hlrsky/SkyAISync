# SkyAISync

**简体中文** · [English](README.en.md) · [设计与验证](DESIGN.md) · [Design and validation](DESIGN.en.md)

Standalone Windows app for moving selected AI conversations between your own PCs. Bring your own storage. Project files stay outside SkyAISync.

SkyAISync 是一款独立的 .NET 11 Windows 桌面软件。换电脑时，可以把指定项目的 AI 会话交给另一台电脑上的同款客户端，沿用原会话 ID。**无需安装插件，必须自备存储。** 项目文件、Git 对象和未提交的改动仍由你自己管理。

**0.3.1 实验版**已在两台 Windows 电脑上通过自备 OSS 往返测试。T3 Code、Codex、Antigravity CLI 和 DeepSeek Harness 均能沿用原会话 ID，真实模型在两个方向都答对了上一台电脑留下的随机校验词。测试使用独立目录和原生服务或命令行，桌面侧栏尚未逐一验收。建议先试一条可丢弃的对话。

## 安装

[下载 Windows x64 安装包 v0.3.1](https://github.com/hlrsky/SkyAISync/releases/download/v0.3.1/SkyAISync-0.3.1-win-x64-Setup.exe) · [所有版本与 SHA-256 校验文件](https://github.com/hlrsky/SkyAISync/releases)

私有仓库需要先登录有访问权的 GitHub 账号。安装包自带 .NET 运行时，仅安装到当前 Windows 用户，支持开始菜单启动和系统卸载。升级前请退出托盘程序。安装和卸载均保留本机配置及备份。本版安装包未进行代码签名。

## 深色界面与自启动

主界面列出项目和本机客户端。点击“兼容详情”可查看各客户端的验证范围。存储旁的“已保存”只表示本地配置已保存，实际读写权限在传输时验证。

安装时默认勾选开机自动启动。登录 Windows 后客户端静默进入托盘，打开主窗口时才扫描本机索引。点击窗口右上角的 × 只收起窗口。图标常驻任务栏通知区域，可能位于 **∧ 显示隐藏的图标** 中。双击图标或再次启动可打开原窗口。要完全退出，请右键图标，选择 **退出 SkyAISync**。可在“设置”中随时关闭自启，开关立即生效。升级保留你的选择。启动时不会自动上传、导入会话或检查更新。

## 换电脑继续工作

1. 在两台电脑分别准备项目。启动 `SkyAISync.exe`，填写自己的存储位置，两端使用相同的地址、桶和前缀。保存时仅校验配置格式。右上角可切换简体中文和英文。
2. 选择**绑定项目**。同一个 Git `origin` 可匹配不同本机路径。无远端或非 Git 项目可从甲复制**项目配对码**，在乙绑定时粘贴。只匹配项目根目录。请先在目标客户端初始化本地数据，T3 需登记该目录，Antigravity 需已有唯一的项目记录。
3. 在甲完成第 12 轮后，选择项目旁的**原生续聊**，选客户端和会话。核对预览，确认上传。看到已上传并读回核对后，安全保存 **64 位会话传输码**，此时甲可以关机。它是解密密钥，切换客户端或关闭窗口会清空。项目配对码无法解密。
4. 在乙的同一项目和客户端下粘贴传输码，点**下载并验证**。这一步只保存在内存中。完全退出对应客户端，选择**离线导入**并确认。遇到占用、版本不符或历史分歧时会停止。不要手动删除数据库日志文件。
5. 导入后点**打开原客户端**。T3 Code、Codex 和 Antigravity CLI 按原 ID 请求打开。反重力桌面版和命令行版各有独立索引，双端请选同一入口。反重力桌面版和 DSH 需手动在侧栏选择。确认上下文后自己发送第 13 轮。再从乙上传，甲用新传输码导入，继续第 14 轮。软件不会自动发送或执行历史消息。

## 存储和安全

- **自建 HTTPS** 需要在 API 根地址下支持对 `skyaisync/v1/<密钥摘要>.sky` 的 PUT 和 GET，原样保存和返回二进制内容。授权可通过进程环境变量 `SKYAISYNC_RELAY_TOKEN` 提供 Bearer 令牌。请限制读写权限。
- **阿里云 OSS** 需要地域 HTTPS Endpoint、私有 Bucket 和可选前缀。为进程提供 `OSS_ACCESS_KEY_ID`、`OSS_ACCESS_KEY_SECRET`，使用临时凭据时另提供 `OSS_SESSION_TOKEN`。仅授权专用前缀的读写。请勿将密钥填入网址。
- **可选的 OAuth 授权**。把[阿里云 CLI](https://help.aliyun.com/zh/cli/install-update-alibaba-cloud-cli) 的 `aliyun.exe` 放在 `%LOCALAPPDATA%\SkyAISync\Tools`，使用该工具[登录 OAuth](https://help.aliyun.com/zh/cli/oauth-credentials) 并选中对应配置。在 OSS 设置勾选“使用本机阿里云 CLI 的 OAuth 登录”。程序通过 CLI 获取短期凭据，续期失败时请重新登录。CLI 和账号配置均不随安装包分发。
- 每次上传一个完整加密包，最大 64 MiB。接收时只追加缺少的记录。断网后手动重试。未成功上传就关机，另一台只能取得此前已上传的内容。分歧时保留本机记录及远端包，请保管对应传输码。请自行清理远端包、旧版本和剪贴板。
- 文本会话可能含敏感信息。Antigravity 的二进制步骤还可能包含工具结果、代码片段和路径，无法预览正文，请先在来源客户端核对。只导入自己创建的可信包。
- 配置保存在 `%LOCALAPPDATA%\SkyAISync\storage.json`。同目录的 `Backups` 会保存受影响文件的本地明文备份，可能包含其他会话的索引或正文，**不上传备份**。当前续聊窗口可撤销最后一次成功导入，要求客户端退出且相关文件未改变。确认无需回滚后自行清理备份。
- 回传至已有运行记录的 T3 线程仅支持能明确关联本机 Codex 的情况。会同时备份并追加该线程对应的 Codex 日志，需要退出两款客户端。

详见[四端验证结果、版本限制与验收条件](DESIGN.md)。

## 构建和更新

在 Windows 上安装 .NET 11 SDK，在仓库根目录运行下列命令。便携包输出到 `artifacts\win-x64`，已包含运行时。

```powershell
dotnet build SkyAISync.slnx -c Release
dotnet test --solution SkyAISync.slnx -c Release
dotnet publish src/SkyAISync/SkyAISync.csproj -c Release -r win-x64 --self-contained true -p:PublishProfile=Portable -o artifacts/win-x64
```

要生成安装包，请使用 Inno Setup 7 编译 `packaging\SkyAISync.iss`，输出在 `artifacts\release`。安装脚本只打包上述单文件程序。

“检查更新”只在点击后查询本仓库的 GitHub Releases，按 `v主版本.次版本.修订号` 比较正式版。更新面板展示当前版本和检查结果，支持重新检查，按 Esc 关闭。私有仓库可在登录 GitHub 后查看发布页，或自行向进程提供只对此仓库有 Contents 读取权限的 `SKYAISYNC_GITHUB_TOKEN`。不将令牌保存到配置中。发现新版后由用户下载，退出旧版并运行新安装包。更新检查不使用存储地址、项目路径或聊天内容。

单文件发布采用解压兼容模式，首次启动会在本机解压运行库。该配置会触发 [NETSDK1244 提示](https://github.com/dotnet/sdk/issues/57465)，用于解决当前 .NET 11 WPF 混合模式组件从内存加载时的启动错误。
