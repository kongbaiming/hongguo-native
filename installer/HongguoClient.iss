; 红果短剧 · 原生客户端 安装脚本
; 编译: 推荐 scripts\build-installer.ps1 (自动 publish、读取版本号并传入路径)
;       或手动 ISCC.exe /DAppVersion=... /DClientDir=... /DBackendDir=... HongguoClient.iss
;
; 布局: 客户端装到 Program Files, 运行时数据由客户端自己写到
;       %LOCALAPPDATA%\HongguoNative\data, 卸载不删数据目录(保留追剧记录)。

#define AppName "红果短剧 · 原生客户端"
#ifndef AppVersion
#define AppVersion GetEnv("HONGGUO_APP_VERSION")
#endif
#if AppVersion == ""
#define AppVersion "0.1.0"
#endif
#define AppExeName "HongguoClient.exe"

; 客户端发布产物(dotnet publish 自包含, 含 .NET 运行时)
#ifndef ClientDir
#define ClientDir GetEnv("HONGGUO_CLIENT_DIR")
#endif
#if ClientDir == ""
#define ClientDir SourcePath + "..\publish\app"
#endif
; 后端运行时: 取自官方安装目录的真实文件(不含联接), 排除 __pycache__
#ifndef BackendDir
#define BackendDir GetEnv("HONGGUO_BACKEND_DIR")
#endif
#if BackendDir == ""
#define BackendDir GetEnv("LOCALAPPDATA") + "\红果免费短剧\backend"
#endif
; 后端内容配置模板: 官方目录没有 config.json, 需要提供 9 键 base_query 的 config.json
#ifndef BackendConfig
#define BackendConfig GetEnv("HONGGUO_BACKEND_CONFIG")
#endif
; 打过补丁的 hongguo.py: 搜索身份走 extra_query(_search_identity), base_query 保持官方 9 键。
; 官方目录那份不带这个改动, 所以整份文件从 dev 副本覆盖进去。
; 升级后端后要重新核对这份补丁是否还需要、是否还能套用。
#ifndef BackendHongguo
#define BackendHongguo GetEnv("HONGGUO_BACKEND_HONGGUO")
#endif
; 剧集列表在播放设备被上游 110001 时, 回退到 playback-catalog.dpapi。
#ifndef BackendGuestEpisodes
#define BackendGuestEpisodes GetEnv("HONGGUO_BACKEND_GUEST_EPISODES")
#endif
#ifndef OutputDir
#define OutputDir GetEnv("HONGGUO_INSTALLER_OUTPUT")
#endif
#if OutputDir == ""
#define OutputDir SourcePath + "..\publish\installer"
#endif

#if BackendConfig == ""
#error "BackendConfig is required: pass /DBackendConfig=... or set HONGGUO_BACKEND_CONFIG (see scripts/build-installer.ps1)"
#endif
#if BackendHongguo == ""
#error "BackendHongguo is required: pass /DBackendHongguo=... or set HONGGUO_BACKEND_HONGGUO"
#endif
#if BackendGuestEpisodes == ""
#error "BackendGuestEpisodes is required: pass /DBackendGuestEpisodes=... or set HONGGUO_BACKEND_GUEST_EPISODES"
#endif

[Setup]
AppId={{8F2A6C1E-4B7D-4E3A-9C55-2D6F0B1A7E94}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
DefaultDirName={autopf}\HongguoShortDrama
DefaultGroupName={#AppName}
; 安装到 Program Files 需要管理员权限; 允许用户在安装时改选当前用户
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=HongguoShortDrama-{#AppVersion}-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#AppExeName}
DisableProgramGroupPage=yes

[Languages]
; Inno Setup 官方包不含简体中文, 这里用社区维护的翻译(6.5.0+, 已补 UTF-8 BOM)
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加图标:"

[Files]
; 客户端: exe + 自包含 .NET 运行时 + Assets\prepare_identity.py
Source: "{#ClientDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion
; 后端: python 运行时 / jre / 签名器 / licenses 等, 原样分发
Source: "{#BackendDir}\*"; DestDir: "{app}\backend"; Flags: recursesubdirs createallsubdirs ignoreversion; Excludes: "__pycache__"
Source: "{#BackendConfig}"; DestDir: "{app}\backend"; Flags: ignoreversion
; 覆盖官方那份 hongguo.py: 搜索身份补丁只在 dev 副本里
Source: "{#BackendHongguo}"; DestDir: "{app}\backend"; Flags: ignoreversion
Source: "{#BackendGuestEpisodes}"; DestDir: "{app}\backend"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "启动 {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; 只清安装目录里可能残留的空目录; 用户数据目录保留
Type: filesandordirs; Name: "{app}\backend"
