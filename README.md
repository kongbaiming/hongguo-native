# 红果短剧 · 原生客户端（hongguo-native）

Windows 原生桌面客户端：.NET 10 WPF 外壳 + WebView2 播放器 + 本地 Python 后端（`src/HongguoClient/Assets` 与外部后端目录配合）。客户端进程只负责界面、账号/搜索/下载、播放代理与本地数据，后端通过本机回环端口提供 API。

> 说明：本仓库包含客户端源码、测试、构建脚本与接口样例，不包含后端 Python 运行时、`config.json`、设备身份文件（`*.dpapi`）、SDK 素材（`src/HongguoClient/Assets/playback-sdk/`）以及开发期抓取脚本、探测脚本与界面截图（这些路径已在 `.gitignore` 中排除）。构建安装包前需要从合法来源准备后端与 SDK 文件，并通过脚本参数或环境变量传入。

## 环境要求

- Windows 10/11 x64
- [.NET SDK 10](https://dotnet.microsoft.com/)（`global.json` 固定 10.0.100+，roll-forward 到已安装的 10.0.x）
- WebView2 Runtime（Win10/11 通常已自带）
- 运行测试：无额外依赖；安装包构建：Inno Setup 6（`ISCC.exe`）
- 运行客户端/后端：需要可用的 Python 后端目录，包含 `backend_launch.py` 所需模块
- 播放取流：后端通过 `desktop_v5_playback.py` 调用 `playback_thl_helper.js`（匿名设备注册 + THL 签名）；打包时需在 `-BackendDir` 中提供 `thl-sign.js`、`playback_thl_helper.js` 与 `node/node.exe`（或设置 `HONGGUO_NODE` 指向本机 Node.js）

## 目录结构

```
src/HongguoClient/        WPF 客户端
  Api/                    HTTP 客户端（自动解压、GET 重试、断点下载）
  Backend/                后端进程与账号 worker 管理
  Playback/               播放代理（会话前缀鉴权）、进度存储
  ViewModels/             MVVM 视图模型
  Views/                  XAML 视图（Home/Theatre/Detail/...）
  PlayerWindow.xaml(.cs)  播放器（WebView2 + MediaElement 兜底 + PIP 宿主）
  Qr/                     自研二维码编码/渲染
  Diagnostics/            日志（脱敏、轮转、后台写入）
  Assets/                 player.html/js、prepare_identity.py、backend_launch.py
tests/                    独立可执行验证程序（见下）
installer/                Inno Setup 脚本
scripts/build-installer.ps1  发布 + 打包脚本
docs/api-samples/         本地后端接口样例（OpenAPI 与公开短剧数据）
LICENSE                   GPL-3.0-only 许可证全文
```

## 构建与运行

```powershell
# 还原 + 构建整个解决方案
dotnet build HongguoNative.sln -c Debug

# 直接运行客户端（需要本机已配置好后端路径，见下一节）
dotnet run --project src/HongguoClient/HongguoClient.csproj
```

客户端启动时按以下顺序查找后端目录：

1. `HONGGUO_BACKEND_DIR`
2. 安装目录下 `backend/`

开发时请先把 `HONGGUO_BACKEND_DIR` 指到本地后端目录（例如 `..\hongguo-reverse\dev\backend`）。

数据目录默认在 `%LOCALAPPDATA%\HongguoNative\data`，包含下载、追剧清单、播放进度与设备身份。

## 测试

所有测试都是独立控制台/WPF 程序，不依赖 xUnit：

```powershell
dotnet run --project tests/PlaybackProxyCheck/PlaybackProxyCheck.csproj
dotnet run --project tests/QrDecodeCheck/QrDecodeCheck.csproj
dotnet run --project tests/QrSelfTest/QrSelfTest.csproj
dotnet run --project tests/QrRenderCheck/QrRenderCheck.csproj
dotnet run --project tests/PlayerSmoke/PlayerSmoke.csproj   # 需要桌面会话 + WebView2
```

- `PlaybackProxyCheck`：播放代理转发、分段、会话前缀访问控制、进度存储有界/原子写入。
- `QrDecodeCheck` / `QrSelfTest` / `QrRenderCheck`：二维码编码、独立解码交叉验证与 WPF 渲染像素校验。
- `PlayerSmoke`：把 `PlayerWindow` 放进真实窗口，用假文件验证到「解码失败/播放失败」状态。

CI（`.github/workflows/ci.yml`）在 Windows runner 上构建解决方案并运行前四个无界面测试；`PlayerSmoke` 因依赖桌面会话/WebView2 仅本地运行。

## 构建安装包

```powershell
pwsh -File scripts/build-installer.ps1
```

脚本会：

1. 从 `src/HongguoClient/HongguoClient.csproj` 读取 `Version`（当前唯一版本来源）；
2. `dotnet publish -c Release -r win-x64 --self-contained true -o publish/app`；
3. 调用 `ISCC.exe` 生成 `publish/installer/HongguoShortDrama-<Version>-setup.exe`。

外部目录通过参数或环境变量指定（默认值可在本机直接覆盖）：

| 参数 | 环境变量 | 默认值 |
| --- | --- | --- |
| `-ClientDir` | `HONGGUO_CLIENT_DIR` | `publish/app` |
| `-BackendDir` | `HONGGUO_BACKEND_DIR` | `%LOCALAPPDATA%\红果免费短剧\backend` |
| `-BackendConfig` | `HONGGUO_BACKEND_CONFIG` | `<parent>\hongguo-reverse\dev\backend\config.json` |
| `-BackendHongguo` | `HONGGUO_BACKEND_HONGGUO` | `<parent>\hongguo-reverse\dev\backend\hongguo.py` |
| `-BackendGuestEpisodes` | `HONGGUO_BACKEND_GUEST_EPISODES` | `<parent>\hongguo-reverse\dev\backend\desktop_guest_episodes.py` |
| `-OutputDir` | `HONGGUO_INSTALLER_OUTPUT` | `publish/installer` |

也可直接调用 ISCC 并传 `/D` 定义；缺少 `BackendConfig`/`BackendHongguo`/`BackendGuestEpisodes` 时脚本会在预处理阶段报错，而不是静默带入本机绝对路径。

## 安全与隐私

- 日志（`Diagnostics/ClientLog.cs`）在写入前脱敏查询串中的 `api_key`/`key`/`token` 与 32 位十六进制令牌；单文件 5 MB 轮转，异常日志 2 MB 轮转。
- 播放代理为每个播放会话生成随机前缀（`http://127.0.0.1:<port>/<session>/...`），无会话前缀的请求返回 404，避免本机其它进程直接访问页面或媒体；代理只允许白名单路径，转发时拒绝跨主机重定向。
- 后端 API key 仅通过回环地址传给本地播放器/客户端；不会写入 `player.js` 的日志 URL。
- 下载、追剧、播放进度、登录设备身份保存在 `%LOCALAPPDATA%\HongguoNative\data`；卸载不删除用户数据。
- 安装包内后端文件来自用户提供的合法目录；请勿分发未获授权的运行时或身份素材。
- 后端附带 Node.js v26.15.0（MIT）与 GPL-3.0-only 的 THL 签名器；对应声明见安装目录 `backend\phone-account-protocol\THIRD_PARTY_NOTICES.md` 与 `backend\licenses\playback-thl\SOURCE-NOTICE.txt`、`backend\licenses\node\LICENSE`。

## 已知限制

- 评论、弹幕功能当前为占位状态（按钮禁用，界面提示「评论功能暂未接入」），不会再显示演示数据或伪造广告金币。
- 播放器 `PlayerWindow` 仍是较大的代码隐藏文件（约 2600 行），后续可拆分为 PlaybackController / WebBridge / Overlay 等组件；当前优先保证行为正确。
- 首页/剧场列表与详情页选集列表为小数据量设计，榜单单页通常几十条，暂未启用容器虚拟化。
- 搜索身份准备脚本（`Assets/prepare_identity.py`）默认 12 小时 TTL 缓存；设置 `HONGGUO_ROTATE_PLAYBACK=1` 或 `HONGGUO_IDENTITY_TTL_HOURS<=0` 可强制完整刷新。

## 许可证

本项目以 [GNU General Public License v3.0](LICENSE)（SPDX：`GPL-3.0-only`）发布。

客户端运行所配合的播放取流后端包含 GPL-3.0-only 的 THL 签名组件，其分发声明要求组合作品同样遵守 GPL-3.0。相关第三方声明：

- 播放页面内嵌的 hls.js 采用 Apache-2.0，许可证见 `src/HongguoClient/Assets/player/hlsjs.LICENSE`；
- 安装包构建产物中随附的 Node.js 与 THL 签名器声明，见安装目录 `backend/licenses/` 与 `backend/phone-account-protocol/THIRD_PARTY_NOTICES.md`（本仓库不包含这些二进制/第三方源码）；
- 第三方 NuGet 包与 Inno Setup 翻译文件遵循其各自许可证。

本项目与红果短剧官方及其关联公司无任何隶属或授权关系，仅供学习与个人使用；请遵守所在地法律法规及目标服务的使用条款。
