# 执行库测试

在仓库根目录运行。需要 .NET 11 SDK、Git、Bash，Linux 还需要 `/usr/bin/setsid`。测试会创建临时目录、Git 仓库、worktree 和子进程。无需模型、MCP 服务或另外两个仓库。

```sh
dotnet restore Formlight.Execution.slnx
dotnet build Formlight.Execution.slnx -c Release --no-restore --no-incremental -p:AnalysisModeStyle=Recommended -warnaserror
dotnet format style Formlight.Execution.slnx --no-restore --verify-no-changes --severity warn
dotnet run --project tests/Formlight.Execution.Consumer -c Release --no-build
dotnet run --project tests/Formlight.Execution.Checks -c Release --no-build
```

[Consumer](../tests/Formlight.Execution.Consumer/Program.cs) 只引用公开接口，适合先确认接入方式。[Checks 入口](../tests/Formlight.Execution.Checks/Program.cs) 按组运行，出现 `FAIL` 时用同一组名复查。

```sh
dotnet run --project tests/Formlight.Execution.Checks -c Release --no-build -- --filter patch_faults
```

| 组名 | 核对内容 |
| --- | --- |
| [sessions](../tests/Formlight.Execution.Checks/SessionChecks.cs) | 调用者和对话归属、容量、空闲回收、关闭与重启。只读搜索覆盖中文路径、深度、glob、正则、上下文、结果上限、硬链接、无效编码和取消。项目技能检查覆盖目录与文档上限、会话独立性、说明变更、链接和越界拒绝 |
| [execution](../tests/Formlight.Execution.Checks/ExecutionChecks.cs) | 同目录排队、跨目录并行、取消、分支变化、退出码、超时、管道和子进程 |
| [workspace_patches](../tests/Formlight.Execution.Checks/WorkspacePatchChecks.cs) | 预演版本错用、差异外改动和移动目标被占时整批拒绝且无记录，另测授权、双 worktree、取消与安装、回滚冲突、停止时收尾 |
| [ownership](../tests/Formlight.Execution.Checks/OwnershipChecks.cs) | 两个进程争用同一目录、只读接入、异常退出、离线恢复和重新取得写入权 |
| [patch_faults](../tests/Formlight.Execution.Checks/PatchFaultChecks.cs) | 安装和最终记录替换前后注入故障，同时检查[恢复目录、链接和配额](../tests/Formlight.Execution.Checks/RecoveryStorageChecks.cs) |

[CI](../.github/workflows/ci.yml) 还对类库启用裁剪和 AOT 兼容性分析。该命令不会生成独立的原生应用，宿主仍须按其实际发布方式验收。

```sh
dotnet build src/Formlight.Execution -c Release --artifacts-path artifacts/analysis -p:IsAotCompatible=true -warnaserror
```
