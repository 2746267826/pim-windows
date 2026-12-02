# S01 安装器实装与首启取证

本目录/工作流只存在于取证分支，不进入产品 PR，不参与 CI Gate。目的是在
Windows runner 上对正式与预发行安装器做真实静默安装、首启读回、截图与卸载，
不修改产品代码、正式契约或发布资产。

## 覆盖对象

| 通道 | Release | 资产 |
| --- | --- | --- |
| 正式 | `windows-v26.11.1262` | `PIM-Setup-v26.11.1262.exe` |
| 预发行 | `windows-v26.12.1551` | `PIM-Setup-v26.12.1551.exe` |

## 判定

- 安装器 SHA-256 必须与 Release digest 一致。
- 静默安装退出码 0，`%ProgramFiles%\PIM\Pim.Client.App.exe` 与 `VERSION` 存在。
- 首启出现真实 `PIM 登录` 窗口，截图 artifact 同时保存；点击「跳过」后
  `bootstrap.log` 出现 `Tray icon shown` 与 `Heartbeat loop started`。
- 静默卸载退出码 0，安装目录、卸载注册项与 `\PIM\PIM Daemon` 计划任务消失。

runner 为 GitHub 托管 `windows-latest`，不是物理设备；真实用户机器安装、
交互式 UAC、托盘视觉与长时间驻留仍按 `NOT-VERIFIED` 单列。
