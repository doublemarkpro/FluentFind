# FluentFind 0.9.2

Windows 文件名搜索工具，使用 WinUI 3 和独立的 Rust 索引进程。支持 NTFS 快速索引、拼音搜索、全局快捷键和托盘常驻。无需安装 Everything、索引服务或驱动，也不调用 Windows Search。

**[下载 Windows x64 安装程序](https://github.com/doublemarkpro/FluentFind/releases/latest/download/FluentFind-Setup-x64.exe)** · [便携 ZIP](https://github.com/doublemarkpro/FluentFind/releases/latest/download/FluentFind-win-x64.zip) · [结果列表](#结果列表) · [开机启动](#开机启动) · [增量更新](#增量更新) · [版本说明](https://github.com/doublemarkpro/FluentFind/releases/latest)

![深色海风主题下搜索 PCB，结果按名称高亮并显示 Windows 文件图标](docs/images/search.jpg)

## 安装和运行

适用于 Windows 10 2004 及更高版本的 x64 系统。首次使用推荐下载 **FluentFind-Setup-x64.exe**（约 7 MiB）。向导会检查本机的 .NET 11、Windows App Runtime 2.7 和 Visual C++ x64。运行库齐全时可以断网安装。

打开安装程序即可选择路径和桌面快捷方式。向导默认采用 Windows 的浅色或深色外观，点击右上角的月亮或太阳即可切换。选择“浏览”可切换磁盘和目录，也可以直接粘贴完整路径。运行环境就绪后点击“立即安装”。

<p>
  <img src="docs/images/setup.png" width="49%" alt="浅色安装首页，运行环境已就绪">
  <img src="docs/images/runtime-check.png" width="49%" alt="深色安装向导，示例中需要下载三项运行库">
</p>

如果缺少组件或版本过低，点击“查看组件”可核对清单和下载量。例如只缺 .NET 11 时，额外下载约 31.5 MiB。点击“下载并安装”后才会从微软下载，所有文件通过大小、SHA-256 和微软数字签名校验后再安装。下载时可以取消，失败时可以重试。补装运行库可能需要 Windows 授权。

- 默认安装到当前用户的 `%LOCALAPPDATA%\Programs\FluentFind`，自动创建开始菜单快捷方式。安装完成后可选择立即打开应用或退出向导。
- 已有运行库的用户也可以完整解压 `FluentFind-win-x64.zip`，保留引擎、资源和 `updater` 子目录，双击 `FluentFind\FluentFind.exe`。两种版本均无需手动下载 JSON。
- 已安装 0.6.0 或更高版本的用户可通过“设置 → 更新”升级，保留原安装方式。若要改为安装版，请先退出旧版，选择独立的空目录安装，再从开始菜单启动。0.5.1 及更早版本需要手动升级。
- 静默安装（`/S`）要求本机已有所需运行库，缺少组件时返回退出码 `2`，不会自动下载。
- 在 Windows“已安装的应用”中卸载时，移除该安装目录对应的启动项，保留共享运行库及 `%LOCALAPPDATA%\FluentFind` 下的个人设置和索引。

首次运行默认使用普通权限扫描所有本地固定磁盘。再次运行时会先显示快照，再在后台核对目录。右上角齿轮里的“索引”可选择磁盘、添加文件夹。只需索引子目录时，同时取消勾选包含它的整盘。工具栏的“全部位置”只限定本次查询范围。

## 增量更新

从 0.6.0 起，打开主窗口的 **[设置 → 更新](docs/images/settings-update.jpg)** 即可检查 GitHub 正式版。仅在手动检查或下载时联网，无需登录 GitHub。检查不会上传文件名、搜索词或索引内容。

1. 点击 **检查更新**。发现新版时，先在本地比对文件，再显示发布说明、变化的文件数、预计下载量和完整包大小。
2. 点击 **下载增量更新**。仅请求 ZIP 中变动文件对应的字节区间。服务器忽略或拒绝分段请求时会自动下载完整包。关闭设置会取消操作并丢弃本次下载。
3. 校验通过后，点击 **保存并重启更新**。应用会退出托盘，独立助手备份要替换的文件，完成安装后重新打开搜索。启用了 NTFS 快速索引时，重启后需要再次同意卷读取授权。

![隔离测试版发现 v0.6.0，显示增量下载量和完整包大小](docs/images/incremental-update.jpg)

图中使用隔离测试版和示例文件演示升级，实际流量取决于本地版本、文件差异和网络对分段请求的支持。

更新器核对 GitHub 提供的 SHA-256 摘要、清单中的文件路径和各文件内容。文件校验失败时停止安装。替换失败或新版启动即退出时，助手会尝试回滚。如果新版进程仍在运行但长时间没有确认启动，助手会保留备份，避免强制结束程序。遇到目录不可写、网络受限或无法启动时，可退出应用，将完整包解压到新的本地文件夹再运行。

## 结果列表

打开 **设置 → 列表**，勾选要显示的列，用上移、下移调整顺序。也可以从“全部位置”右侧的列表按钮进入“管理列…”。

![列表设置中勾选要显示的列并调整顺序](docs/images/columns.jpg)

- **拖动表头**调整列的顺序，拖动列之间的分隔线调整宽度。列的总宽度超过窗口时，可以拖动底部滚动条，或按住 Shift 滚动鼠标滚轮。
- **右键表头**可显示或隐藏列、将当前列左移或右移、打开“管理列…”或恢复默认布局。
- **点击表头**可按该列排序。隐藏当前排序列后，列表会改按从左到右第一个可排序的可见列排序。

| 显示方式 | 列 | 排序 |
| --- | --- | --- |
| 默认显示 | 名称、路径、大小、修改日期 | 支持 |
| 可选 | 扩展名、类型、完整路径、主文件名、大小（字节） | 支持 |
| 可选，仅按需读取可见行 | 创建日期、访问日期、属性 | 不支持 |

“类型”将目录标为文件夹，文件按扩展名归类。“主文件名”只去掉最后一个扩展名，例如 `设计.v2.pdf` 显示为 `设计.v2`。

## 个性化

点击右上角齿轮或按 Ctrl+, 打开“个性化”。主窗口随选择即时预览，点“取消”回到打开设置前的外观。“恢复默认”只重置外观选项。单独保存外观不会重新扫描磁盘。

![个性化设置中的应用图标跟随主题色、配色和高度选项](docs/images/icon-sync.png)

- **主题配色**统一控制窗口、搜索框、表头、列表和强调色。可选 8 套预设，或选“系统色”跟随 Windows 强调色。外观模式可跟随系统，也可固定为浅色或深色。
- **应用图标跟随主题色**默认关闭。勾选后，窗口、托盘和标题栏会实时预览新颜色。点“保存”后，桌面、开始菜单和任务栏固定快捷方式也会跟随预设主题、系统强调色或自定义色。点“取消”不会写入快捷方式。关闭跟色并保存可恢复默认蓝色。
- **自定义**可从色谱中选色，或输入六位十六进制色值，例如 `#5619A5`。点主题配色右侧的铅笔可从当前颜色开始调整。预览满意后点击“应用配色”，再保存设置。切换到其他主题后仍会记住上次的自定义色。
- FluentFind 根据色值生成浅色和深色两套背景及交替行颜色。对比度不足时会调整显示用的强调色亮度，输入的色值保持不变。交替行对比度可以再选关闭、轻柔、适中或明显。

| 主题 | 默认强调色 | 交替行对比度 | 主题 | 默认强调色 | 交替行对比度 |
| --- | --- | --- | --- | --- | --- |
| 经典 | 海蓝 | 关闭 | 暖砂 | 琥珀 | 适中 |
| 海风 | 天青 | 适中 | 樱花 | 玫瑰 | 轻柔 |
| 青瓷 | 青碧 | 轻柔 | 紫藤 | 紫罗兰 | 适中 |
| 松林 | 松绿 | 明显 | 石墨 | 石墨 | 明显 |

![默认蓝色及八套预设主题下的 FluentFind 图标](docs/images/app-icons.png)

### 快捷方式跟色

- 已在 v0.9.1 开启跟色的用户，升级后首次运行会自动同步。运行期间新建的桌面快捷方式或新固定的任务栏入口也会自动检查。
- 仅处理当前用户可写、直接指向这份 FluentFind 的 Windows 快捷方式（`.lnk`）。改过快捷方式名称也可以识别。其他安装副本、手动指定的第三方图标及搜索结果中的文件图标保持原样。
- 图标保存在 `%LOCALAPPDATA%\FluentFind\ShortcutIcons`，退出后仍可显示。程序不会自动固定或取消固定项目，也不会重启资源管理器。安装文件仍使用蓝色图标。
- 部分 Windows 任务栏固定项没有可编辑的快捷方式，或仍显示缓存图标。如果桌面已经换色而任务栏仍为旧色，可以从已换色的桌面或开始菜单快捷方式重新固定一次。

### 高度和图标

拖动滑块或直接输入整数，每项都能独立调整。想多看几行结果，可以试试 [32 px 搜索栏搭配 30 px 分类栏](docs/images/compact-search.jpg)，再把列表行高调到 26 px。

| 选项 | 调整范围 | 默认值 |
| --- | --- | --- |
| 搜索栏高度 | 32–72 px | 45 px |
| 分类栏高度 | 28–60 px | 47 px |
| 表头高度 | 24–56 px | 33 px |
| 列表行高 | 22–60 px | 32 px |

- 点击“全部位置”右侧的列表按钮，可快速切换紧凑（26 px）、标准（32 px）、宽松（40 px）三档行高，选择立即保存。升级后会保留原来的行高。
- 默认按文件类型显示 Windows 图标，也可选“彩色标签”或隐藏图标。图标由后台按需获取，最多缓存 256 个。为避免滚动时打开结果文件，程序和快捷方式也按类型显示，个别文件的自定义图标、缩略图和叠加标记不会显示。
- 关键词高亮、分类图标可以独立开关。窄窗口自动收起分类图标。若旧版主题与强调色曾单独搭配，升级后按原强调色选择对应主题，保留原来的行对比度和图标。

界面参考了 [EverythingToolbar](https://github.com/srwi/EverythingToolbar) 的系统主题适配和 [Files 的外观设置](https://files.community/docs/customize-settings/appearance) 中的主题与配色选项。文件图标通过 Windows [SHGetFileInfoW](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shgetfileinfow) 读取。

## 使用 MFT 和 USN

1. 打开右上角齿轮，进入“索引”，勾选“快速索引 · MFT 直读与 USN 增量更新”。仅勾选完整的本地 NTFS 卷，然后点“保存”。
2. Windows 弹出授权时，核对同目录下的 fluentfind-ntfs.exe。只有这个只读卷助手需要管理员权限，界面和搜索进程保持原权限。取消授权会切换到普通目录索引。彻底退出后助手随之退出，再次启动快速索引需要重新授权。隐藏到托盘再唤起会继续使用原来的索引进程。
3. 看右下角状态。首次建库显示“MFT + USN”，复用快照后显示“缓存 + USN”。悬停可查看卷数、回放量、耗时，以及发生补查或自动重建时的说明。选择“重建索引”将忽略快照重新建库。

### 启动时会重新扫描吗

快速索引每次启动需要卷读取权限。若所有卷的快照和 USN 检查点有效，程序直接加载已有快照，再回放停用期间的变化。管理员授权本身不会触发全盘扫描。快照损坏、卷或日志更换、日志已滚出记录窗口等情况才需要重新扫描。未开启日志的卷无法离线追赶变更。

旧版提示“unresolved USN parent”表示一条变更记录无法关联到父目录。0.3.1 会先核对同一批变更，再按卷和包含序列号的文件引用号补查缺失的目录链。已确认删除的临时子树、NTFS 内部元数据子树不会连带丢弃其他位置的有效硬链接。无法确认身份、出现循环或超出补查上限时仍保留重建兜底。现有快照格式不变，更新时请保持程序与两个引擎文件为同一发布版本。

快速索引按照 NTFS 数据区段分块读取 $MFT，校验扇区更新序列，解析文件名、大小、时间及目录关系。遇到不支持的物理布局可能使用 Windows 的 NTFS 枚举接口，状态栏会区别标注。每卷扫描前取得 USN 位置，扫描完成后追赶期间发生的变化。索引连同卷序列号、日志 ID 和下次读取位置一起保存。快照不能使用、卷被替换或历史已滚出日志时重新建库。未开启日志的卷采用目录监控，下次启动会重新扫描。应用不会创建、清空或调整系统日志。

## 开机启动

打开 **设置 → 快捷键 → 启动与全局快捷键**，勾选 **开机自动启动 FluentFind** 后保存。默认关闭，仅对当前 Windows 用户生效。取消勾选并保存即可关闭。

| 同时启用的选项 | 登录 Windows 后的行为 |
| --- | --- |
| 关闭窗口后常驻系统托盘 | 在托盘运行，点击图标或使用已启用的全局快捷键唤起搜索 |
| 未开启托盘常驻 | 直接打开搜索窗口 |

![启动与全局快捷键面板](docs/images/startup.jpg)

启用 NTFS 快速索引后，登录启动也需要授权读取卷。若曾在 Windows“启动应用”中禁用 FluentFind，请在那里重新启用。便携版移动目录前，先在旧路径关闭自启动，再在新路径开启。应用不会覆盖另一份程序占用的同名启动项。

## 常驻系统托盘

在“设置 → 快捷键”中勾选“关闭窗口后常驻系统托盘”。首次开启全局唤起时，常驻选项会一起开启，已配置全局唤起的旧版用户升级后也会默认开启。手动切换过常驻选项后，两项独立保存。

- 主窗口按 **Esc** 即可保留搜索词并收起到托盘。未开启常驻或托盘不可用时，Esc 会最小化窗口。设置、菜单、帮助和输入法候选框优先处理 Esc。
- 开启常驻后，点击 × 或按 Alt+F4 也会隐藏窗口。索引进程继续跟踪文件变化，搜索窗口暂停刷新。最小化仍会保留任务栏按钮。
- 按已设置的全局快捷键、点击任务栏通知区域的 FluentFind 图标，或再次启动程序，都可以恢复原窗口并选中搜索文字。图标可能在任务栏的隐藏图标菜单中。
- 右键图标可打开搜索、进入设置或选择“退出 FluentFind”。彻底退出会释放全局快捷键并停止索引。取消勾选常驻选项后，关闭窗口也会直接退出。常驻不会设置开机自启。

也可单独启动仅覆盖某个目录的临时窗口，临时窗口不注册全局快捷键、不常驻托盘，设置不写回主窗口。

```powershell
.\artifacts\FluentFind\FluentFind.exe --root "D:\Projects"
```

## 自定义快捷键

点击右上角齿轮，选择“快捷键”。勾选“唤起搜索”即可在 FluentFind 运行期间从其他应用唤起窗口，默认组合为 Ctrl+Alt+空格。旧版的启用状态会保留。聚焦搜索框、打开所在位置、复制完整路径、刷新结果、搜索帮助和打开设置也可逐项修改，仅在应用内生效。

1. 点击要修改的组合键，直接按下新组合。也可以手动选 Ctrl、Alt、Shift 和主键，点“使用组合”。若按键已被其他应用拦截，请用手动选择检查占用情况。录入时按 Esc 放弃本次修改。
2. 点击“保存”生效。修改全局组合会启用唤起功能。每行的还原按钮可恢复该项默认值，本页的“恢复默认”会重置全部快捷键并关闭全局唤起。直接取消设置会保留原来的绑定。修改快捷键不会重建索引。
3. 遇到重复绑定、保留键或 Windows 已注册的热键，面板会提示原因。保存时会再次检查新组合，注册失败时原全局快捷键仍有效。若启动时组合被占用，释放冲突后可进入“快捷键”页再点保存重试。

普通按键需要搭配 Ctrl 或 Alt，功能键可单独使用。Ctrl+L、常用文本编辑键、方向键、Enter 和 Esc 保留原用途。Windows 无法预告其他应用仅在自身窗口中使用的快捷键，或所有由第三方键盘钩子拦截的组合。

## 搜索与操作

| 查询 | 意义 |
| --- | --- |
| `方案 !草稿` | 包含“方案”且排除“草稿” |
| `"release notes"` | 将含空格的短语作为一个条件 |
| `ext:pdf;docx` | 限定扩展名 |
| `folder:src`、`file:readme` | 只查文件夹或文件 |
| `path:\Projects\` | 匹配完整路径 |
| `*.png size:>1mb` | 大于 1 MiB 的 PNG |
| `size:10kb..2mb` | 指定大小区间 |
| `bg`、`baogao` | 打开“拼”后匹配“报告” |

搜索框右侧可切换大小写、路径、正则表达式和拼音。正则模式将整个输入作为 Rust 正则表达式处理。拼音采用离线单字首读音，普通文件名查询需至少两个英数字。拼音不做多音词消歧，大小写敏感、路径或正则模式下不会展开拼音。自带语法仅覆盖 Everything 的一部分。

| 默认快捷键 | 操作 |
| --- | --- |
| Ctrl+F / Ctrl+L | 聚焦并选中查询文字 |
| Ctrl+, | 打开设置 |
| ↑ / ↓、Page Up / Page Down | 选择并移动 |
| Ctrl+Home / Ctrl+End | 跳转首项或末项 |
| Enter / 双击 | 用系统关联程序打开 |
| Ctrl+Enter | 在资源管理器中定位 |
| Ctrl+C | 复制选中项目，搜索框选中的文字优先 |
| Ctrl+Shift+C | 复制路径 |
| Esc | 保留查询并收起窗口 |
| F1 / F5 | 搜索帮助、刷新结果 |

右键点击搜索结果可复制名称、路径或文件项目，也可以把结果拖到支持复制的窗口。列的显示、排序和宽度调整见[结果列表](#结果列表)。

## 索引范围与隐私

- 普通模式只枚举当前账户可访问的目录，跳过回收站、部分系统目录和索引缓存目录，避免递归进入目录联接和其他重解析点。
- 快速模式按完整路径计数。同一个 NTFS 文件可以有多个硬链接，每条真实路径都可独立检索。卷根不计入结果，纯 DOS 短名也不单列。比较索引时应同时核对两端独有的路径、权限和快照时间。
- 快速模式可能返回其他账户和受限目录的文件名、路径、大小和时间。请仅在有权查看相应卷元数据时启用。卷助手读到的原始 MFT 记录可能包含驻留数据，程序只输出索引元数据，不做正文检索。打开结果时仍由 Windows 校验当前账户权限。
- 普通权限版用目录枚举和 `ReadDirectoryChangesW`。全量首扫可能需要数分钟。程序关闭时停止监控，再次启动后会先显示快照；补扫完成前可能短暂显示旧结果。通知溢出会触发重新核对。设置中的“重建索引”会从磁盘重新扫描。
- 索引和偏好位于 `%LOCALAPPDATA%\FluentFind`。快照含路径、名称、大小和时间，不含文件内容。新索引文件设置为只允许当前账户访问，数据未加密。不同索引范围各自保存缓存，改变范围后旧缓存仍保留。退出程序后可按需清除该目录的 Index 子目录以释放空间。错误写入同级 app.log。
- 两种模式的快照分别使用 .ffidx 和 .ntfs 扩展名。程序不安装常驻服务。仅在用户主动开启自启动时，写入当前用户的 Windows Run 启动项。

## 开发

需要 .NET 11 SDK、Visual Studio C++ x64 构建工具、Windows SDK、Rust stable x86_64-pc-windows-msvc 和 PowerShell 7。使用 `FluentFind.slnx` 打开应用工程，MSBuild 会在编译应用前调用 Cargo，复制匹配的引擎和拼音许可。

```powershell
.\build.ps1
# 本机已有 NuGet 和 Cargo 缓存时可用
.\build.ps1 -Offline
```

脚本运行 Rust 发布版测试，分别发布 WinUI 应用和更新助手，生成 `artifacts\FluentFind-win-x64.zip` 及同名 `.json` 清单。重新打包前请退出同目录运行中的发布版，也可使用 `-OutputDir .\artifacts\candidate` 构建到独立目录。手工编译可用 `dotnet build app -c Release`。

构建安装包需要 NSIS 3（含简体中文语言文件）和 Windows 自带的 .NET Framework 4.8 编译器。可将环境变量 `MAKENSIS` 指向 `makensis.exe`。运行 `.\build.ps1 -Setup` 生成轻量安装包，构建时无需下载运行库。`-Setup -Offline` 只影响本地构建，安装时仍会按需询问是否下载。升级运行库时，核实微软原始发行文件并同步更新 `installer/RuntimeDownload.cs` 中的直链、大小和摘要，以及 `installer/Dependencies.nsh` 中的检测条件和提示。

发布时递增 `app/FluentFind.csproj` 中的版本号，使用对应的 `v主版本.次版本.修订号` 标签。将同一次构建生成的 Setup、ZIP 和 JSON 一起上传到 GitHub Release，确认摘要后再公开为最新正式版。不要重新压缩 ZIP，清单记录了各文件的精确字节位置。新增分发文件时须同步检查 `updater/ValidPath.cs` 的允许路径。

```powershell
# 离线验证真实 ZIP 的增量下载、整包回退、损坏拒绝及取消
dotnet run --project tests/Updates -- artifacts
# 检查 4,095 种非空列组合、列宽、排序回退及可见行的文件信息读取
pwsh -NoProfile -File scripts/verify_columns.ps1
pwsh -NoProfile -File scripts/verify_file_details.ps1
# 验证图标资源、原生窗口换色和句柄释放
pwsh -NoProfile -File scripts/verify_app_icons.ps1
pwsh -NoProfile -File scripts/verify_window_icons.ps1
# 在隔离目录验证快捷方式、Windows 外壳读回的颜色及后台监听
pwsh -NoProfile -STA -File scripts/verify_shortcut_icons.ps1
pwsh -NoProfile -STA -File scripts/verify_shortcut_link.ps1
pwsh -NoProfile -STA -File scripts/verify_shortcut_sync.ps1
pwsh -NoProfile -STA -File scripts/verify_shortcut_monitor.ps1
# 在独立目录测试安装、回滚、占用和启动超时
pwsh -NoProfile -File scripts/verify_install.ps1 -Slow
# 隔离验证开机启动项及 Setup 安装、覆盖和卸载
pwsh -NoProfile -File scripts/verify_startup.ps1
pwsh -NoProfile -File scripts/build_setup.ps1 -OutputDir artifacts -TestBuild
pwsh -NoProfile -File scripts/verify_setup.ps1 -SourceDir artifacts
# 本机运行库齐全时，验证真实检测、安装和卸载流程
pwsh -NoProfile -STA -File scripts/verify_setup.ps1 -SourceDir artifacts -UseInstalledRuntimes -CheckShortcutIcons
# 从微软下载并校验三项运行库（约 169 MiB），不执行安装程序
pwsh -NoProfile -File scripts/verify_runtime_download.ps1 -Live
# 发布后核对线上文件并实测 Range 下载，不安装到用户目录
dotnet run --project tests/Updates -- artifacts --live
```

发布后可用 PowerShell 7.7 或更高版本运行 `pwsh -NoProfile -File scripts\verify_themes.ps1`，验证旧版偏好迁移、四项高度设置、主题切换、配置读写和预设配色。运行 `pwsh -NoProfile -File scripts\verify_custom_colors.ps1` 检查自定义色在浅色与深色模式下的普通行、交替行、悬停、选中和关键词对比度。测试只使用内存中的样例偏好。

运行 `pwsh -NoProfile -File scripts\verify_shortcuts.ps1` 检查快捷键配置迁移、匹配和冲突处理。运行 `pwsh -NoProfile -File scripts\verify_hotkey.ps1` 用两个仅消息窗口检查 Windows 热键占用、切换失败回滚及释放。两个脚本均不读写用户设置。

在 Windows 桌面会话中运行 `pwsh -NoProfile -File scripts\verify_tray.ps1`，用隐藏的测试窗口验证托盘图标创建、更新、选择回调、任务栏重建后恢复及退出清理。测试只模拟发给自身的任务栏重建通知。

- `app/` 包含 WinUI 窗口、设置、可见行复用、快捷键与进程通信。
- `engine/src/` 包含目录扫描、持久化、变更监听、查询和按需排序。父子进程通过标准输入输出交换 UTF-8 JSON 行，支持 start、search、page、quit。查询编号用于取消过期请求。
- [上游引擎对照](research/README.md) 包含 FindX 和 Find My Files 核查、合成数据和复现步骤。
- [0.2.1 查询、内存与索引差异核对](research/search-0.2.1.md) 包含四卷逐路径核验、拼音输入、分页、回归检查和复测命令。
- [0.2.0 与 Everything 1.4 的实机对照](research/ntfs-performance.md) 包含整盘 MFT 建库、USN 恢复、交替查询、翻页、内存和变更延迟。
- [旧版目录索引记录](research/performance.md) 保留 0.1.0 快照基线。
- 拼音数据来源和 MIT 许可见 [PINYIN-NOTICE.txt](engine/PINYIN-NOTICE.txt)。
