# 小米云盘PC

[更新日志](CHANGELOG.md) · [安装与版本选择](#windows-安装版)

适用于 Windows 11 x64 的非官方小米云盘客户端，使用 WPF 开发，提供 .NET Framework 4.8 和 .NET 10 两种构建。

![小米云盘PC 主界面](docs/images/Introduce.png)

打开软件，扫码登录小米账号并选择同步文件夹后，即可在文件资源管理器左侧看到「小米云盘」。打开「小米云盘」文件夹，即可像使用本地文件夹一样浏览云端目录。首次连接只建立索引和占位文件，打开文件时才下载内容。应用使用 Windows Cloud Files API，无需安装小米云服务客户端，也不依赖 Electron 或 WebView。

> [!IMPORTANT]
> 此项目中的部分代码由AI完成，作者未对全部代码进行人工核查，如出现任何问题请提交Issue。

## 说明

这是独立开发的非官方客户端，与小米公司无任何关系。小米云服务接口可能随时变化。任何文件丢失均与本软件无关。

> [!IMPORTANT]
> **只想腾出磁盘空间，请选择「释放空间」。** 连接期间删除已同步文件会请求将云端文件移入回收站。将文件移出同步目录也可能触发删除。请先用非重要文件验证你的使用场景。

## Windows 安装版

从 [GitHub Releases](https://github.com/yyckn/mi-cloud-drive/releases) 选择一个安装包。两个版本使用相同的同步功能，均不包含 .NET 运行时。

| 安装包后缀 | 运行环境 | 界面 |
| --- | --- | --- |
| `net48-x64.msi` | Windows 自带的 .NET Framework 4.8 或 4.8.1 | ModernWpf 和自定义主题 |
| `net10-x64.msi` | [.NET 10 Windows Desktop Runtime x64](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0) | WPF 内置 Fluent 主题 |

两个版本共用安装目录 `%LOCALAPPDATA%\Programs\MiCloudDrive`、登录状态和同步设置。切换时先在托盘中选择「永久退出」，再运行另一份 MSI。安装新版会替换原版。安装程序创建桌面和开始菜单快捷方式。

安装版首次运行时默认开启「开机自启」。登录 Windows 后应用会在托盘运行，自动尝试恢复云盘。可在同步状态下方关闭，设置只影响当前 Windows 用户。卸载时会移除启动快捷方式。

### 长期登录

首次扫码后，请确认同步位置。应用用当前 Windows 用户的 DPAPI 加密保存云盘会话，以及小米在本应用登录过程中下发、允许持久保存且尚未到期的安全登录 Cookie。恢复的账号会话仅用于小米账号的云服务登录入口。应用不读取浏览器或官方客户端的登录记录。共享电脑上请使用「退出登录」清除本机记录。

- 扫码取得可持久化的登录数据后，首次同步会尝试申请新授权。授权变更或有效期延长，且原账号、加密状态和根目录均验证通过后，诊断日志会记录 `renew verified`。
- 服务端会话可能早于本地 Cookie 失效。申请通过后，客户端会在约 10 分钟后的云盘请求前再次尝试，并跨重启保留下次检查时间。已知到期时间时也会在到期前 5 分钟内检查。不会重发失败的写请求。
- 若账号服务返回登录表单、要求验证或拒绝续期并返回 70016，客户端会停止本次重复申请。当前授权仍有效时继续同步，失效后需要重新扫码。诊断日志区分登录表单、验证提示、账号错误码和新授权的核验结果。连续运行期间续期成功，仍可能在长时间关机后需要重新登录。
- 临时网络故障会自动重试。小米要求手机确认或无法再授权时仍需扫码，没有固定的免扫码期限。账号和目录未变更时，重启恢复成功后会自动连接。

遇到反复掉登录时，可以查看 `%LOCALAPPDATA%\MiSync\login-events.log`。它只在本机记录验证时间、会话来源、检查阶段、等待秒数、状态码和恢复结果，不记录账号、文件名或登录凭据。日志达到 32 KiB 后下次写入时清空。

构建安装包请在仓库根目录运行 `.\installer\build.ps1`，脚本会分别编译和测试两个版本，在 out 目录生成两个 MSI 和 SHA256SUMS 校验文件。推送与 Directory.Build.props 版本一致的 vX.Y.Z 标签后，GitHub Actions 会构建并校验两份安装包，附件全部上传完成后再发布同一个 Release。

## 从源码运行

构建 4.8 版需要支持 C# 14 的 SDK 和 .NET Framework 4.8 目标包。编译时需要的 SDK 不会打包到安装程序中。

```powershell
dotnet build MiSync.slnx -c Release -p:FrameworkBuild=true
.\tests\MiSync.Tests\bin\Release\net48\MiSync.Tests.exe
.\installer\build.ps1
```

### .NET 10 本地构建

推荐 Windows 11 x64。需要支持云文件的 Windows 环境、本地 NTFS 固定磁盘、PowerShell 和 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。

```powershell
git clone https://github.com/yyckn/mi-cloud-drive.git
Set-Location mi-cloud-drive
.\build.ps1
& ".\out\小米云盘PC.exe"
```

默认生成的单文件应用需要 .NET 10 Windows Desktop Runtime x64。

## 首次连接

1. 用手机「小米账号」的扫一扫扫描登录二维码，在手机上确认。
2. 选择存放位置，核对预览的实际路径，点击「开始同步」。首次默认使用 Windows 用户文件夹，之后会预选该账号上次确认的位置。
3. 等待「云盘已就绪」，点击「打开云盘」。如果官方客户端也注册了同名侧栏入口，可通过此按钮直接进入本应用管理的目录。

应用不分配盘符。单击托盘图标可打开已连接的云盘，右键可显示主窗口。关闭窗口或最小化会收起到托盘。「永久退出」经确认后结束进程，下次启动会尝试自动登录，授权失效时需要重新扫码。

## 同步行为

| 操作 | 结果 |
| --- | --- |
| 浏览目录、打开文件 | 浏览时显示占位文件，打开时下载并校验内容 |
| 新建或编辑文件 | 自动上传。如果云端版本也发生变化，保留本地修改并提示冲突 |
| 在资源管理器中选择「释放空间」 | 校验已同步的本地内容，移除缓存，保留占位文件。再次打开会重新下载 |
| 删除已同步的单个文件 | 对连接期间收到的删除事件，核对云端文件身份和版本后发送非永久删除请求 |
| 点击「刷新」 | 立即核对云端变更，后台也会定期检查 |
| 在首页点击「浏览…」或「默认位置」 | 核对实际路径后点击「确认位置」切换。取消则继续使用原目录。旧目录保留，未上传的修改不会自动迁移 |
| 点击「断开云盘」 | 隐藏本应用的侧栏入口，保留登录和本地缓存 |

### 已知限制

- 暂不支持文件夹整体删除、移动和重命名同步。程序未运行时删除本地文件不会触发云端删除，重新连接时文件可能再次出现。
- 请在退出或切换位置前等待同步完成。未完成的删除请求不会跨进程重放。云端删除接口已通过模拟服务测试，尚未验证真实账号的回收站结果。
- 暂不支持端到端加密账号，以及空文件或超过 4 GiB 的文件上传。
- 文件正在被其他程序占用时，释放空间可能失败。关闭占用文件的程序后点击「刷新」。遇到冲突时，先另存本地修改，再核对云端版本。

## 数据存放与隐私

应用使用 Windows DPAPI 按当前用户加密云盘会话，存放在 `%LOCALAPPDATA%\MiSync\login.bin`。应用无需输入小米账号密码。每个账号使用独立目录，账号标识由小米账号 ID 的 SHA-256 摘要截取得到。

| 路径 | 内容 |
| --- | --- |
| `<所选位置>\MiSync\Drives\<账号标识>\小米云盘` | 资源管理器中的同步文件夹，仅此目录参与同步 |
| `<所选位置>\MiSync\Drives\<账号标识>\catalog.json` | 文件名、相对路径、版本及内容摘要 |
| `%LOCALAPPDATA%\MiSync\Locations` | 各账号上次选择的存放位置 |

退出登录不会清空本地文件。请勿手动移动正在使用的同步根目录，或将索引、二维码、登录信息和个人文件提交到仓库。

## 开发与验证

| 目录 | 职责 |
| --- | --- |
| `src/MiSync` | WPF 主窗口、托盘菜单和同步位置设置 |
| `src/MiSync.Core/Cloud` | 扫码登录、增量目录、文件传输和回收站请求 |
| `src/MiSync.Core/Mount` | Windows 同步根、侧栏、占位文件及缓存管理 |
| `src/MiSync.Core/Sync` | 文件监视、任务调度和网络重试 |
| `tests` | 模拟服务、Windows 文件系统集成测试和 WPF 桌面测试 |

在仓库根目录运行以下命令。桌面和挂载测试需要交互式 Windows 会话，使用临时目录及模拟服务，不需要真实账号。挂载测试会临时注册测试用的 Windows 同步根。

```powershell
dotnet run --project tests/MiSync.Tests -c Release
dotnet run --project tests/MiSync.DesktopTests -c Release
dotnet run --project tests/MiSync.Tests -c Release -- --mount-test
```

已登录时可只读核对资源管理器侧栏是否指向系统登记的同步目录。

```powershell
dotnet run --project tests/MiSync.Tests -c Release -- --check-sidebar
```
