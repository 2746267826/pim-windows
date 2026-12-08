# API 模块契约

`modules/` 保存本客户端调用的 OpenAPI 路径与私有组件，`shared.json` 提供共享定义。`locks/` 按文件记录对应的 API commit、来源 URL 和 SHA-256。`scripts/contract/operations/` 从 HTTP 声明生成。C# 模型生成前将所需模块组合为自包含输入。

```bash
python3 scripts/contract/module-refresh.py --ref <api-commit> --module <module>
python3 scripts/contract/module-input.py verify
python3 scripts/contract/module-codegen.py check
```

同一更新需要多份模块时重复传入 `--module`。普通 PR 验证锁定来源、调用清单和生成物，契约 PR 还对本次涉及的模块比较上游，发布时比较所有消费模块。共享定义更新只写共享快照和共享锁，生成器重新校验依赖模块。

`Contract sync` 根据 API 模块通知读取主线 commit、按快照内容更新锁，并通过 PR 提交。开发者在契约 PR 标注 `contract:<module>`，并把同一个 `WO-YYYYMMDD-NN` 写入相关 PR 的标题或正文。
