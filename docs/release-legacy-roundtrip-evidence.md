# 既有发行 EXE 旧笔记往返取证（A02-02 / A04-03）

本文件记录用已发行 Windows EXE 在隔离数据目录中新建、编辑、保存、关闭、重开旧笔记的
真实运行证据，以及当前版本打开同一批数据后的字段、版本和列表/搜索读回结果。取证工具与
工作流见 `tools/ReleaseRoundtrip/`、`.github/workflows/release-legacy-roundtrip.yml`；
原始报告、逐步文件快照和 UI 控件树在 Actions 工件中，不随仓库提交。

## 发布资产与受测版本

| 项 | 值 |
| --- | --- |
| 标签 | `windows-v26.11.1262`（Latest，非 prerelease） |
| 标签提交 | `92521e584afae8e65418590af4fd6ac4b5c657fa` |
| ZIP 资产 | `pim-windows-v26.11.1262.zip`，资产 ID `808474426` |
| ZIP 大小 / SHA-256 | 21,289,378 B / `b41103907f84982348b73780f687718e02253df4767f25576ca39654dfbfe3f6` |
| 包内 `VERSION` | `26.11.1262` |
| 实际执行文件 | `Pim.Client.App.exe`，SHA-256 `3c1d826568e8f9a8230968b3ee5cf3b16f8c6e099d301cb7158adfd1c1542b32` |
| EXE 版本 | FileVersion `2026.11.1262.0`，ProductVersion `26.11.1262+92521e584afae8e65418590af4fd6ac4b5c657fa` |
| 当前版本 head | `81232fce23b5bc1dc77f45198bb0e6900bc3f1ce`（产品源码与 `d0c0841` 相同，仅取证工具变更） |
| 当前版本 EXE | SHA-256 `ef1a3e4cdf1c806d7dc629687294adec0d8083510d194180c02639358726046e`，FileVersion `1.0.0.0` |

作业内用仓库自带 `scripts/ci/verify-windows-payload.mjs --dir --zip` 校验了 ZIP 条目与
解包目录，必需项 `Pim.Client.App.exe` 在场；ZIP 字节与发布 digest 一致。

## 运行回执（脱敏）

| 项 | 值 |
| --- | --- |
| Actions run | https://github.com/2746267826/pim-windows/actions/runs/46587415296 |
| job | `roundtrip` / `142436567718`（`completed/success`） |
| runner | `Windows-X64`（GitHub `windows-latest`） |
| 工件 | `release-legacy-roundtrip-46587415296`（`report.md`、`report.json`、`harness.log`、`files/`、`ui-dumps/`、`app-logs/`） |
| 隔离方式 | HKCU `User Shell Folders` / `Shell Folders` 的 `Local AppData` 重定向到 runner 临时目录，并以新进程探针回读 `matches=true`；应用进程同时继承 `LOCALAPPDATA` |
| 笔记根 | `D:\a\_temp\PIM-AppData\PIM\Notes` |
| 原用户目录 | `C:\Users\runneradmin\AppData\Local\PIM\Notes` 未被写入（场景结束时 note.json 计数为 0） |
| 网络 | `PIM_SERVER_URL=http://127.0.0.1:59999` 等必拒绝端口；未连接真实/生产服务，未做上传与处理 |

run 内 49 PASS / 1 FAIL / 0 blocked。唯一 FAIL 是下文的 e139「编辑时间未知」产品缺口，
不是取证工具错误。

## 实际窗口操作

每个场景都启动真实 `Pim.Client.App.exe`（`--notes` 启动参数），在隔离目录中完成以下动作，
每步记录窗口名、标题框、SaveState、列表行的自动化文本、`note.json`、`versions/*.json`
及文件 SHA-256：

1. 旧发行新建笔记（不输入内容），等待 `Initial` 检查点落盘。
2. 两次编辑标题/正文并保存，关闭笔记窗口，结束托盘进程，再以新进程重开。
3. 当前版本打开旧发行写出的数据，编辑保存、关闭、重开。
4. 旧发行与当前版本分别打开 #633 已知编辑时间夹具，并各做一次编辑/重开。
5. 旧发行与当前版本分别打开缺少 `updatedAt` 的构造夹具。
6. 当前版本在同一笔记库中混排真实旧笔记、已知夹具、读取失败占位行并做搜索。

## 字段与版本结果

### 旧发行新建/编辑/重开（真实 EXE 数据）

- 新建 `note.json` 字段：`schemaVersion,noteId,createdAt,updatedAt,currentVersionId,title,markdown,materials,serverSource`（9 个）。
- 仅创建时 `createdAt == updatedAt`，版本链只有 1 个 `Initial`（`parentVersionId=null`），
  `currentVersionId` 指向它。
- 两次编辑：`createdAt` 保持不变；`updatedAt` 依次前进
  （本次 `05:54:57.4805911Z → 05:54:59.3984896Z → 05:55:00.838478Z`）；
  版本链变为 `Initial → ManualSave → ManualSave`，无孤儿，head 与 `currentVersionId` 一致。
- 关闭前后文件集合与 SHA-256 完全不变（4 个文件）；新进程重开后 `noteId`、
  `currentVersionId`、两个时间、版本数（3）全部保持。

### 当前版本打开旧发行数据

- 列表显示 `创建 2026-12-01 05:54` / `最后编辑 2026-12-01 05:55`，来自旧文件字段。
- 编辑后 `createdAt` 保留，`updatedAt` 前进到 `05:55:09.3273317Z`；旧发行写出的两段正文
  都保留，版本链从 3 个变为 4 个，新增 `ManualSave` 接在旧 head 之后。
- `note.json` 仍为 9 字段（含 `serverSource`），没有 `updatedAtMillis`；
  关闭前后 5 个文件 SHA-256 不变；重开后身份、时间、内容保持。

### #633 已知编辑时间夹具（合成，形状取自发行写出版本）

- 夹具 `note.json` 为 9/1 创建、9/12 编辑（8 字段，无 `serverSource`）；旧发行列表能列出该行，行的绑定对象携带
  `CreatedAt=9/1/2026 8:00:00 AM +00:00`、`UpdatedAt=9/12/2026 10:00:00 AM +00:00`。
  旧发行列表 XAML 是 `DisplayMemberPath="Title"`，界面只渲染标题，时间只存在于行数据与
  自动化 Name 中；当前版本列表则直接显示「创建/最后编辑」文本。
- 旧发行编辑后 `createdAt` 保留为 `2026-09-01T08:00:00+00:00`，`updatedAt` 替换为编辑时刻；
  新版本 `parentVersionId` 指向夹具的根版本，重开后两时间与版本链保持。
- 改写时旧发行把 8 字段夹具补成 9 字段（新增 `serverSource: null`），说明该字段是
  序列化形状的一部分而非从夹具继承。
- 当前版本混排列表显示「创建 2026-09-01 08:00 / 最后编辑 2026-12-01 05:55」，
  两个值都来自夹具 `note.json` 的源字段，不是 mtime 或任务时间。

### 缺 `updatedAt` 夹具（构造，非发行产物）

- 该形状没有任何已发行版本写出过（发行版自己写出的 `note.json` 一定带 `updatedAt`），
  只用于验证 e139 的「编辑时间不可查」分支；仓库中与真实数据分开记录。
- 旧发行 `LocalNoteStore.ListAsync` 对反序列化失败是 catch 后 `continue`：列表直接隐藏
  这条记录，也没有读取失败提示。
- 当前版本保留为「无法读取的笔记 33333333」行，并显示「读取失败 / 本机读取失败：
  笔记数据损坏：note.json / 重试读取」；创建与最后编辑都填 `note.json` 的 mtime
  （`2026-09-15 01:02`），没有使用文件内可信的 `createdAt=2026-09-14T00:00:00Z`。
- **产品缺口**：验收 v2 §10 / e139 要求「创建可信、编辑时间不可查」时显示
  「编辑时间未知」；当前 #70 head 的产品源码与测试中均无该文案
  （`NativeNoteListPresentation` 固定输出 `yyyy-MM-dd HH:mm`，读取失败行用 mtime 填两时间）。
  该项在报告中保留为 FAIL（`e139.currentShouldShowUnknownEditLabel`），与独立岗
  `review-disposition-e139.md` 的「旧笔记未知态未实现、无用例」一致。

### 混排与搜索（当前版本）

- 真实旧笔记、已知夹具、缺字段读取失败行同库并存；读取失败行可见且不参与搜索匹配。
- 搜索「旧发行」命中真实旧笔记，不命中已知夹具；搜索「编辑时间不可查」不命中读取失败
  占位标题（只匹配成功读出的 title/markdown）。

## 来源区分

| 样本 | 来源 | 可否代表真实旧数据 |
| --- | --- | --- |
| 旧发行真实笔记 | windows-v26.11.1262 真实 EXE 在隔离目录新建/编辑 | 是；本轮主要证据 |
| 已知编辑时间夹具 | 合成；`note.json` 形状与 `NativeNoteClockEvidenceTests.cs:203` 手写夹具一致 | 形状可比，但不是旧用户数据 |
| 缺 `updatedAt` 夹具 | 构造缺值（发行版从未写出该形状） | 否；只用于 e139 未知分支 |

## 限制与对照

- 取证运行在一次性 GitHub Windows runner，不是真实用户机器；隔离依赖注册表已知文件夹
  重定向与 `LOCALAPPDATA` 环境变量双重设置，探针回读已验证，但不等同于真实用户环境。
- 旧发行列表只渲染标题（`DisplayMemberPath="Title"`），因此旧发行侧的时间证据来自
  行的绑定对象/自动化 Name，而非可见模板文本；当前版本列表才是「创建/最后编辑」文本。
- 未连接隔离 API、未做真实上传或处理；这些属于其它原岗的工作单。
- 源码对照：`92521e58` 的 `NativeNotesWindow.xaml`、`LocalNoteStore.ListAsync`、
  `Startup.cs` 与当前 head 的同名路径；核心读回/组包断言复用
  `tests/ClientWindows/NativeNoteClockEvidenceTests.cs:203`。

## 复现

```sh
gh workflow run release-legacy-roundtrip.yml --ref 2746267826/a02-win-release-roundtrip
```

工作流固定 `RELEASE_TAG` / `RELEASE_TAG_COMMIT` / `RELEASE_ASSET_ID` / ZIP SHA-256，
下载并校验发行 ZIP、跑 `verify-windows-payload.mjs`、发布当前分支、执行取证工具并上传
`release-legacy-roundtrip-<run_id>` 工件。
