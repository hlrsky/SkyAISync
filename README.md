# SkyAISync

**简体中文** · [English](README.en.md) · [设计与验证](DESIGN.md) · [Design and validation](DESIGN.en.md)

SkyAISync 是一款独立的 Windows x64 应用，可在两台电脑之间同步 T3 Code、Codex、Antigravity 和 DeepSeek Harness 的 AI 会话。**无需插件，必须自备存储。** 只同步会话，项目文件和未提交的改动仍由你自己管理。

[下载安装包 v0.4.2](https://github.com/hlrsky/SkyAISync/releases/download/v0.4.2/SkyAISync-0.4.2-win-x64-Setup.exe) · [版本记录与 SHA-256 校验文件](https://github.com/hlrsky/SkyAISync/releases)

无需登录 GitHub。安装包包含 .NET 11 运行时，安装到当前 Windows 用户，暂未签名。升级前右键托盘图标选择 **退出 SkyAISync**。升级和卸载均保留本机设置及备份。

## 首次设置

1. 在两台电脑分别准备好项目，并在对应 AI 客户端中打开过本机项目目录。两台电脑配置相同的自建 HTTPS 地址，或相同的私有 OSS 桶和前缀。程序不提供公共存储。**已保存**只说明配置保存在本机。
2. 查看首页自动识别的 Git 项目。即使目录不同，只要 Git `origin` 一致，双方就可以匹配。默认勾选所有识别到的项目，包括此后新发现的项目。取消勾选可排除任意项目。只有双方都勾选的匹配项目才传输会话。
3. 在第一台点击 **配对电脑 → 第一台电脑 · 开启并复制设备配对码**。在第二台点击 **配对电脑**，通过私密渠道粘贴该码，点 **加入并开启**。每对电脑只需操作一次。此码能解密会话，请勿发到群聊、问题报告或仓库中。
4. **包括以前的全部可用会话** 默认开启。首次同步会上传每个匹配项目中可读取、已完成的历史会话。请预留存储空间和流量。取消此项时，本机只上传此后新增或更新的会话，包含此前的上下文。已上传的内容不会因此被删除。

**找不到项目时**，在客户端中打开项目后点 **重新检测**，或用 **手动添加** 选择根目录。无远端或非 Git 项目，可在第一台复制项目码，在另一台添加目录时填入。一个远端在本机有多份检出时请手动选定一份。项目码只负责匹配目录，不能解密会话。

## 换电脑时

假设你在甲机完成第 12 轮。托盘后台每分钟检查一次，也可点 **立即同步**。等上传读回验证完成、没有待处理错误后再关机。乙机启动后自动检查并接收更新，无需甲机在线。如果目标 AI 客户端已启动，请完全退出它，等下一轮自动备份并导入，再打开同一会话继续第 13 轮。换回甲机时流程相同。软件不会自动发送或执行历史消息。

- 同一会话沿用原 ID，重复同步不会新建副本。只为内容发生变化的会话上传完整新包。两边各自续写造成分歧时保留各自版本，暂停覆盖。删除和归档不向另一台传播。
- 自动模式使用同款客户端和相同入口。反重力桌面版与 CLI 使用独立索引。T3 Code、Codex、反重力 CLI 和 DSH 的原生服务或命令行已验证过真实模型双向续聊，桌面侧栏仍需逐项验收。请先查看[版本和限制](DESIGN.md)。
- 点 **管理同步** 可以暂停、恢复或解除配对。更换存储需重新配对。按 × 只收起主窗口。双击托盘图标可恢复，图标可能位于 **∧ 显示隐藏的图标** 内。登录自启默认开启，可在设置中关闭。
- 仍可用 **原生续聊** 手动传输单条会话。确认上传后，使用单独的 64 位会话传输码在另一台下载验证并确认离线导入。自动模式不需要逐条复制此码。

## 存储和安全

- **自建 HTTPS** 需要在 API 根地址下支持对 `skyaisync/v1/<密钥摘要>.sky` 的 PUT 和 GET，原样保存和返回二进制内容。授权可通过进程环境变量 `SKYAISYNC_RELAY_TOKEN` 提供 Bearer 令牌。请限制读写权限。自动同步还要求缺失对象返回 HTTP 404，首次建索引支持 `If-None-Match: *`。
- **阿里云 OSS** 需要你自己的地域 HTTPS Endpoint 和私有 Bucket。对象前缀留空时，程序使用桶内的 `skyaisync/v1/`。填写 `team` 则使用 `team/skyaisync/v1/`。配对前在两台电脑上核对完整目录。更换位置需要重新配对，旧桶里的数据和权限不会随之删除。只给同步目录授予必要的读写权限。
- **OSS 授权方式** 由每台电脑独立选择。程序不会在授权失败时切换到其他账号。安装包不含账号、桶名、密钥或 CLI。
  - **AccessKey**。新用户可直接填写 RAM 用户的 AccessKey ID 和 AccessKey Secret，无需安装 CLI。临时凭据还需要 STS 安全令牌，过期后请手动更新。凭据由 Windows DPAPI 按当前用户和存储位置加密后保存。再次打开设置时不会回显。原位置三栏全部留空可保留凭据，更新时须填写完整一套。
  - **环境变量**。向应用进程提供 `OSS_ACCESS_KEY_ID`、`OSS_ACCESS_KEY_SECRET` 和可选的 `OSS_SESSION_TOKEN`。修改后请从托盘退出并重新启动应用。
  - **CLI OAuth**。将[阿里云 CLI](https://help.aliyun.com/zh/cli/install-update-alibaba-cloud-cli) 的 `aliyun.exe` 放在 `%LOCALAPPDATA%\SkyAISync\Tools`，完成 [OAuth 登录](https://help.aliyun.com/zh/cli/oauth-credentials)后，在设置中刷新列表，选择配置并核对目标桶。列表区分用户目录 `%USERPROFILE%\.aliyun\config.json` 与独立目录 `%LOCALAPPDATA%\SkyAISync\Cli\.aliyun\config.json`。同步和续期固定使用所选目录与配置名，切换 CLI 默认账号不会改变选择。旧版仅启用 CLI 的用户需选择一次，配置丢失时请重新登录并刷新列表。
- 每次上传一个完整加密包，最大 64 MiB。接收时只追加缺少的记录。自动模式断网后会重试，手动传输需自行重试。未成功上传就关机，另一台只能取得此前已上传的内容。分歧时保留本机记录及远端包，请保管对应传输码。请自行清理远端包、旧版本和剪贴板。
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

“检查更新”只在点击后查询本仓库的 GitHub Releases，按 `v主版本.次版本.修订号` 比较正式版。更新面板展示当前版本和检查结果，支持重新检查，按 Esc 关闭。公开仓库支持匿名检查和下载。发现新版后由用户下载，退出旧版并运行新安装包。更新检查不使用存储地址、项目路径或聊天内容。

单文件发布采用解压兼容模式，首次启动会在本机解压运行库。该配置会触发 [NETSDK1244 提示](https://github.com/dotnet/sdk/issues/57465)，用于解决当前 .NET 11 WPF 混合模式组件从内存加载时的启动错误。
