# 焊点清点台 · WeldPointChecker

Windows 桌面端（C# / WPF）安川机器人焊点数量核对工具。把机器人工程文件夹或压缩包直接拖进窗口，程序沿 `MAIN.JBI → CALL → SWITCH/CASE → 焊接程序` 追踪 `SVSPOTMOV`，生成与产线焊点统计表同版式的 Excel，并在软件内保存、显示可逐轮追加的台账。

> 桌面原生应用，不使用 WebUI；生成 Excel 不需要安装 Office；发布版是自包含单文件 exe，不需要预装 .NET 运行时。

![1080P 布局：左侧工作流状态机，右侧主程序号 / Config 显式开关与三轮台账（演示数据）](docs/screenshots/workflow_completed.png)

## 获取与运行

本仓库只提供源代码，不包含编译后的发布包。请按下方[构建](#构建)自行生成，或使用内部下发渠道取得的 exe。

1. 运行构建得到的 `WeldPointChecker.exe`（或先运行 `release` 目录里的 `解除网络锁定并启动.cmd`，见下方 SmartScreen 说明）。

2. 把**整个机器人工程文件夹**拖到窗口，程序会自动解析并显示台账。也支持 `.zip / .7z / .rar`、工程内的 `.jbi` 文件；窗口内也有鼠标点选入口。

3. 完成一次核对后**不需要重新打开软件**：直接拖入下一个工程，或点顶部「导入工程」、台账底部「导入下一个工程」。

默认输出目录：`文档\焊点清点台\核对结果`（可在窗口底部更改）。输出文件名自动取工程文件夹或压缩包名，例如 `<工程名>焊点统计表_核对_yyyyMMdd_HHmmss.xlsx`。

## 功能

- **可视化台账并持久化**：台账保存在 `%LOCALAPPDATA%\WeldPointChecker\state.json`。重新打开软件后直接显示上次的台账，不会回到空白页。

- **和导出 Excel 同一版式**：`Robot | 主车型 | Config | 日期/时间列…`，每个日期列下方是「焊点数量」；Robot、主车型按样表只在合并块首行显示，空白表示该轮尚无这一配置。

- **项目 / 工作表 / 轮次切换**：多个工程（如 `MB`、`UB`）可点标签切换；工位工作表（如 `FE020`、`UB10`）可点击切换；每个历史轮次是一个按钮，点击打开那一轮原始 Excel 快照。

- **每轮自动追加**：每次核对生成一个新的带时间戳 Excel（旧快照不覆盖），同时在软件台账中新增一列。当天第一轮列头为 `yyyyMMdd`，同日再次核对为 `yyyyMMdd_HHmmss`。

- **鼠标拖放**：对整棵 WPF 可视树启用 `AllowDrop`，在 Window 根节点用 `handledEventsToo: true` 注册拖放事件，并有 Win32 `WM_DROPFILES` 独立兜底（即使某个内部控件吞掉 WPF 事件，也会收到资源管理器释放）。

- **容错**：缺失子程序、同名歧义、循环调用、无有效焊点程序会提示并跳过；不会把缺失分支伪造成 100 或 0。

- **核对明细**：每次同时写出 `核对明细_*.json`，含工作簿 SHA-256、配置映射、每个配置的焊点数、包含的焊接程序、示例调用链、逐条提示。

- **详细工作流状态机（v1.4.0）**：左侧固定“工作流程 · 状态机”按实际执行依次点亮 12 步：`接收工程 → 定位 MAIN.JBI → 发现机器人与工位 → 读取 MAIN 主程序 → 追踪 CALL 调用链 → 解析 SWITCH / CASE → 识别焊接程序 → 统计 SVSPOTMOV → 应用核对范围开关 → 生成核对表 → 保存台账 → 核对完成`。每一步显示实际细节：输入类型/名称/路径、找到的 MAIN.JBI 数量与首个相对路径、机器人和工位数、逐台追踪进度、I001 主程序号/I003 Config 值、焊接程序数等。进行中黄色、完成打勾、失败停在出错步骤并标红；底部显示当前说明和最近状态转换。

- **主程序号 / Config 显式开关 + 手填车型代号（v1.5.0）**：右侧“核对范围 · 主程序号 / Config”按工程实际 `MAIN.JBI` 的 `SWITCH I001 → Pxx_*` 分支列出程序号（包括 COMM 关闭的候选；文件未用到则不虚构 Config），每个程序号下列出实际用到的 Config（I003 CASE 值；没有 I003 的路径记 Config 1）。**所有发现项默认全开，没有任何自动禁用规则**；由工程师按现场实际情况手动关闭，例如现场只核对 4/5/6 时手动关掉 1/2/3。开关按工程保存在 `state.json`；关闭项不进入下一次核对的 Excel/台账显示，原始历史不删除，重新开启即可恢复，可“全部重新启用”。
- **程序号不等于车型名（v1.5.0）**：`SWITCH I001` 的 CASE 只是主程序号，换一个工厂它的含义可能完全不同；不会把 Pxx 包装程序名（T15/T11/T15C/T1E…）自动当成车型名。每个主程序号下有“车型代号”输入框，**由工程师自己填写**：留空时台账/Excel 的“主车型”列显示中性的“主程序 N”；填写后该列使用你的代号并持久化（清空恢复“主程序 N”）。代号只影响显示，不改变程序号/Config 的识别。旧 v1.4 的自动推导名称和占位 Config 会自动迁移清理。

- **可手动调整流程显示（v1.3.0）**：点“编辑流程”可修改每步名称、说明，用 ↑ ↓ 调整显示顺序，勾选显示/隐藏，可“恢复默认流程”。定义保存到 `%LOCALAPPDATA%\WeldPointChecker\workflow.json`（也可手动编辑该 JSON）。修改只影响前端显示，不改变实际核对步骤。损坏/缺项的定义会自动补齐内置步骤；旧 v1.3 的 5 步配置自动迁移为 12 步。

- **1080P 桌面布局（v1.4.0）**：默认 1720×980、最小 1400×820；左侧 340px 状态机、右侧 340px 核对范围、中间自适应台账/拖放主区，数据表和文本不会随 1920 宽屏被无限拉长。

### 界面

| 空闲（等待工程） | 拖入悬停 |

| --- | --- |

| ![空闲界面](docs/screenshots/idle.png) | ![拖入悬停](docs/screenshots/dragging.png) |

错误提示页会在输入无效时给出原因，并可继续重新选择工程；左侧状态机同时标红失败步骤。

![完成态：12 步详细状态机已全部打勾，右侧为主程序号 / Config 开关、车型代号输入框与三轮台账（演示数据）](docs/screenshots/workflow_completed.png)

![编辑工作流程：名称、说明、显示顺序和显示/隐藏均可手动调整](docs/screenshots/workflow_editor.png)

## 核对规则

核心来自原仓库 `sljssboli/weld-point-parser` 的 JBI 追踪逻辑（`upstream/` 保留原始 Python 实现与公开夹具），重写为 C# 并补强：

- 从每个含 `MAIN.JBI` 的机器人目录开始，递归追踪所有有效 `CALL`（`CALL JOB:...`、带引号任务名，大小写不敏感，自动补 `.JBI`）。

- 跳过 `'` 开头的注释行与 `COMM` 禁用的指令行；解析嵌套 `SWITCH / CASE / DEFAULT / ENDSWITCH`。

- 进入含有效 `SVSPOTMOV` 的焊接程序时按该程序的 `SVSPOTMOV` 行数计点；同一配置路径下的多个焊接程序相加。只统计 `SVSPOTMOV`。

- 在进入焊接程序时记录一次，不在 `Run_Seg`、`Coll_Req` 等辅助程序的叶子节点重复乘算。

- 路径级祖先集合防循环，限制最大调用深度；支持 GBK 的 JBI 文本，兼容 UTF-8 / UTF-16 BOM。

### 工位 / 机器人 / 车型 / Config 的归并

- 目录 `UB10R1`、`UB10_R04` → 工作表 `UB10`，机器人 `UB10_R01`、`UB10_R04`；`FE020_R01` → 工作表 `FE020`、机器人 `FE020_R01`。

- 主程序号取 `MAIN.JBI` 顶层 `SWITCH I001` 的 CASE 值作为稳定内部键；同一 CASE 下不同机器人调用的版本包装程序（如 `P04_T1E`、`P04_T1E-NEW`、`P04_T1ENEW`）只做内部归并。从 v1.5.0 起不再把包装名自动显示为车型名：台账/Excel “主车型”列默认显示“主程序 N”，由工程师在右侧填写车型代号。

- Config 直接使用车型内配置 `SWITCH I003` 的真实 CASE 值（如 `1,2,4,8,16,32,40,64`、`50…56`、`60…63`）；外层 `I002` 的取放料路由值不拆分配置。

- 没有 `I003`、直接沿单一焊接路径执行的车型按首个配置 `1` 记。

- **只列真实存在且到达焊点程序的配置行**。没有有效分支的机器人会给出提示并跳过，不写入推测值。

## 输出格式

- 每个工位一个工作表；前三行是 `Robot / 主车型 / Config / 时间`，时间下方是「焊点数量」。

- Robot 块、主车型块纵向合并；薄边框、宋体 11、居中、页脚 `1.0904已设置保护，不可编辑。`、工作表保护。

- 历史核对列依次向右排列，日期表头随列数合并。某配置在后续版本被删除时，会保留其历史行（旧列有数，新列留空）。

- 生成器直接写标准 OOXML，不依赖 Office 或 ClosedXML。日期列宽 17，并按一页宽打印。

## SmartScreen / 代码签名

Windows 可能对从网络下载的未签名应用显示“Windows 已保护你的电脑”，这是文件带 **Mark-of-the-Web**（NTFS `Zone.Identifier`）且发行者信誉不足所致。

- 如果通过浏览器/聊天附件下载 zip 后，解压出的 exe 继承了网络标记：运行构建后 `release` 目录里的 `解除网络锁定并启动.cmd`，或右键 exe → 属性 → 勾选“解除锁定”。每个下载副本只需一次。

- **要让任意电脑下载后也不出现该提示，需要用受信任的 Authenticode 代码签名证书对 exe 签名**（或 Microsoft Store 分发）。本公开仓库的构建没有商业代码签名证书，不包含伪造签名；公司/个人提供合法 PFX 证书后可用 `signtool sign /fd SHA256 /f cert.pfx /tr <timestamp-url> /td SHA256 WeldPointChecker.exe` 并重新打包。

- 不建议关闭系统 SmartScreen 或向受信任根安装自签名证书。

## 验证

仓库内的自动测试（[src/WeldPointChecker.Tests](src/WeldPointChecker.Tests)）共 9 项，全部通过：

1. 自然排序；JBI 解析（GBK、嵌套 SWITCH、COMM/注释）；工位/机器人命名分组。

2. 上游公开夹具 16 个配置分支的焊点数（11 / 8 / 8 / 7）。

3. 工位命名、真实 `I003` Config、外层 `I002` 忽略、同 CASE 包装程序归并。

4. 三机器人演示工程连续三次核对：只列实际配置、同日追加时间列、单程序变更只影响对应配置的新列、旧列保持。

5. ZIP 输入与中文错误提示。

6. 工作流状态机：CheckService/ProjectAnalyzer 12 阶段事件顺序与真实细节、完成/失败定位、定义改名/隐藏/换序保存、旧版迁移与损坏文件补齐。

7. 核对范围开关：主程序号/Config 默认全开、手动关闭后只输出启用行、重新开启恢复、状态持久化；车型代号手填后进入输出、清空恢复中性程序号；旧 v1.4 state 迁移清理自动名与虚构 Config。

另外做过离线 WPF 界面验证：

- 从已保存的三轮演示台账状态重新打开（不提供工程、不重新扫描）→ 自动显示 `FE020` 的 32 行 × 6 列（3 固定列 + 3 个日期列）；切换项目/工作表正常。

- 同一窗口连续三次导入：两次 WPF 路由拖放 + 一次 `WM_DROPFILES`，全部成功并刷新台账列 4 → 5 → 6；每次完成后状态机 `已完成 12/12`；新一次导入从 `待命 0/12` 开始、不继承旧完成态；失败输入时在 `接收工程` 处标红并中断。

- 在 Width=1920 Height=1080 的离屏 WPF 窗口验证布局（渲染工作区 1904×1041）：左状态机、右核对范围开关、中间台账三方布局。工作流编辑器 12 行可编辑，程序化点击下移后步骤顺序实际变化。

- 在真实工程状态副本上验证范围开关：打开时六个主程序号开关全开（包括1/2/3），手动关闭1/2/3后只显示/输出4/5/6，关闭某 Config 后相应行消失，“全部重新启用”后恢复；给主程序号填写车型代号后台账“主车型”列即时采用并持久化，清空恢复“主程序 N”。原始历史记录不删除。另有合成工程自动测试覆盖范围过滤、持久化与恢复。

- Windows 证书库无可用代码签名证书，未做正式 Authenticode 签名。

> 本公开仓库仅包含原始上游夹具及由其派生的演示数据（`samples/演示工程`），**不包含任何真实客户/产线的 JBI 工程、真实焊点结果或本机台账**。演示截图中的项目名、工位和计数均为演示数据。

## 仓库结构

```text

src/WeldPointChecker.Core/     JBI 解析、调用链、配置归并、台账持久化、XLSX 读写

src/WeldPointChecker.Core/Workflow/  12 步详细工作流状态机、默认步骤、workflow.json 配置存储

src/WeldPointChecker.Core/Analysis/ScopeCatalogScanner.cs  从 MAIN SWITCH I001 发现主车型候选（通用、无硬编码）

src/WeldPointChecker.Core/Pipeline/ScopeFilter.cs  按工程师手动开关过滤本轮与历史台账视图

src/WeldPointChecker.App/      WPF 桌面界面（无 WebView / WebUI）

src/WeldPointChecker.App/WorkflowEditorWindow.xaml  手动编辑状态机显示的前端窗口

src/WeldPointChecker.Tests/    自动测试执行器

tools/UiSnapshots/             WPF 离屏界面/拖放回归验证工具

tools/make_icon.py             图标生成脚本

tools/解除网络锁定并启动.cmd    解除下载标记后启动 exe 的辅助脚本

samples/演示工程/              由上游公开夹具复制的演示工程

samples/示例输出/              演示工程两次核对的输出样例

docs/                          使用说明与演示截图

upstream/                      原始 Python 实现（参考）

build.ps1                      测试 + 自包含单文件发布 + 打包脚本

```

## 构建

环境：Windows 10/11 x64、.NET SDK 10.x。仓库只包含源码；首次源码构建需要联网从 NuGet 还原依赖。

```powershell

powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1

```

脚本依次运行测试、`dotnet publish -r win-x64 --self-contained true` 单文件发布、输出到本地 `release` 目录并生成分发包（该目录不提交到仓库）。只构建不测试用 `-SkipTests`。

## 边界

- 静态调用路径核对：会遍历所有有效 `CALL`/`SWITCH/CASE` 分支，不连接 PLC、不模拟 IF 条件/在线执行结果。

- 仅统计 `SVSPOTMOV`；其他品牌或其它焊接指令不在范围内。

- 车型/配置寄存器按 `I001`/`I003` 识别；其它寄存器约定需要按实际 JBI 调整。

- 台账以本机 `%LOCALAPPDATA%\WeldPointChecker\state.json` 保存，按工位/机器人结构识别产线；整体改动工位名会被视为新产线。

- 工作流状态机的步骤名称、说明、顺序和显示/隐藏由 `%LOCALAPPDATA%\WeldPointChecker\workflow.json` 控制，只改变界面显示，不改变静态调用链核对规则或核对的真实阶段顺序。

- 主程序号/Config 的启用范围按工程保存在 `state.json` 的 `project.scope`，由工程师手动决定；默认全开，程序不会自动禁用任何程序号。车型代号由工程师手填（`modelCode/modelCodeIsManual`），程序不把包装程序名当作车型身份。关闭范围只会过滤核对/显示的数据，不会删除原工程或旧快照。

- 第三方组件：SharpCompress 0.42.0（MIT）、ZstdSharp.Port 0.8.6（MIT），详见 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)。

## 来源

原始仓库：[sljssboli/weld-point-parser](https://github.com/sljssboli/weld-point-parser)  

原始基线提交：`1793c6a39aacd696cfb42af66914eb322537da6e`
