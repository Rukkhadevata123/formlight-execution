# 追踪一次工作区操作

从 [Consumer](../tests/Formlight.Execution.Consumer/Program.cs) 的 `session.ApplyPatch` 调用开始。要判断补丁能否提交，先回答三个问题。

| 问题 | 由谁检查 | 什么时候释放 |
| --- | --- | --- |
| 这个进程有权管理目录吗 | [WorkspaceWriter](../src/Formlight.Execution/WorkspaceWriter.cs) 按实际目录取得跨进程写入权。任一目录被占用，构造失败并释放已取得的写入权 | 可写运行实例停止并完成收尾后 |
| 这次调用属于哪个会话 | [WorkspaceSessions](../src/Formlight.Execution/WorkspaceSessions.cs) 核对项目、工作区、会话 ID、调用者及可选对话标识，检查授权 | 调用完成后解除占用。排队和运行中的会话不会按空闲超时回收 |
| 当前可以修改文件吗 | [ProjectWorkspace](../src/Formlight.Execution/ProjectWorkspace.cs) 协调同一工作区的 Bash、补丁预演、提交和恢复。等待后重新核对目标 | 单次操作完成收尾后 |

关闭一个会话不会让另一个进程取得目录。需要两个宿主同时工作时，用不同的 Git worktree，注意分支引用和仓库配置仍可能共享。文件读取不等候整个命令结束，看到的内容可能处在构建中间状态。目录写入约定只能协调采用同一锁的程序。

## 会话和取消

[ExecutionRuntime](../src/Formlight.Execution/ExecutionRuntime.cs) 持有运行 ID、会话表和每个工作区的服务。`Bind` 只构造绑定对象，真正的校验发生在调用时。可写会话记录目录身份与 Git 分支引用或分离 HEAD 的提交。目录替换或切换分支后先确认目标，再开新会话。同一分支的新提交不会改变分支名，不能靠这个检查判断文件内容有无变化。

- 观察 `InspectSessions()` 时使用显示编号和 `RunId + CallId`。`Queued` 表示等待工作区，`CleaningUp` 仍在处理资源或记录。各操作不一定经过所有[阶段](../src/Formlight.Execution/SessionActivity.cs)。
- 取消单个调用用 `CancelAsync`。关闭会话会取消等待和运行中的操作，并等待已进入写入阶段的操作收尾。检查终态才能知道取消是否赶在写入前生效。
- 宿主停止后，旧会话不能用于下一次运行。要接续工作，重新确认工作区并创建新会话。

## 工作区搜索

`ListDirectory`、`FindFiles` 和 `SearchText` 使用[同一套遍历与排除规则](../src/Formlight.Execution/ProjectWorkspace.Search.cs)。一次查询只占用一次只读会话调用，扫描前后核对工作区身份。`ListDirectory` 仅列目标目录的直接子目录与文件，并在预算内优先返回子目录；`FindFiles` 和 `SearchText` 按目录层次递归遍历，每层同一目录中的项按名称顺序处理。每次最多查看 25,000 个目录项。文本搜索额外限制为 4,096 个候选文件和 32 MiB 读取量。单个文件最多 256 KiB。无需安装外部搜索程序。

默认排除点开头的路径、隐藏项、符号链接、联接点、保密文件和常见的构建或依赖目录（`bin`、`obj`、`node_modules`、`build`、`target`、`out`、`dist`、`vendor`、`third_party`）。这些排除项不计入 `Skipped`。扫描还会核对文件句柄，跳过硬链接与特殊文件。文件查找只核对元数据，文本搜索才读取和解码正文。查询面向当前磁盘内容，外部修改可能使结果过期。需要历史版本时由宿主另行读取对应提交。

## 技能目录与资料

工作会话的 `ListSkills` 和 `ReadSkill` 只访问根目录下的 `.agents/skills`。每个会话按需建立自己的[技能目录](../src/Formlight.Execution/SkillDirectory.cs)，先按名称排序读取各个 `SKILL.md` 前 4 KiB 内的头部。再次列目录会清除已读状态。成功读取某项正文后，才能继续读取该技能目录内的文本资料。单份文档最多 64 KiB，读取前后检查工作区与文件身份，拒绝链接和非普通文件。目录读取期间外部程序仍可能改动文件。

直接在进程内接入时，宿主可用 `SkillDirectory.ForWorkspace` 固定工作区，用独立的 `SkillDirectory` 实例指定自己的全局目录，传入需排除的配置和凭据路径。两者共用 `ISkillDirectory`。全局与项目来源的优先级、模型可见的目录预算、内容脱敏和每轮清空由宿主决定。库只读文本，不执行技能中的命令。

## Bash 的输出和产物

[BashRunner](../src/Formlight.Execution/Processes/BashRunner.cs) 为每条命令启动一次非交互 Bash，并只透传受控环境白名单（常见路径、临时目录与代理变量；Windows 另保留 `SystemDrive`、`ProgramData` 与 `ALLUSERSPROFILE`，避免系统命令在工作区生成字面环境变量目录）。超时默认 30 秒，范围 1 到 600 秒，等待工作区的时间另计。进程退出和管道读完是两件事。[ProcessGroup](../src/Formlight.Execution/Processes/ProcessGroup.cs) 在 Windows 使用 Job Object，在 Linux 使用 `setsid` 管理进程组。

`TimedOut` 可以带有部分输出。`Cleanup == Unconfirmed` 时，先检查残留进程和文件。宿主异常退出尤其要留意 Linux 下继承了目录句柄的子进程。脱离进程组的程序不受这套清理机制保证。

可信宿主可传入 [BashCapture](../src/Formlight.Execution/Processes/BashCapture.cs)。stdout 与 stderr 的回调可能并发，字符片段只在回调内有效。退出码为零时，可以在释放工作区锁前复制一个项目文件。回调必须在返回前读取借用的流。用 `OutputIncomplete` 和 `ArtifactSaved` 单独检查采集结果。日志上限、产物留存和后台任务身份由宿主决定。

## 从预演到恢复

[PatchService](../src/Formlight.Execution/Patching/PatchService.cs) 先检查整批文件。预演返回差异和 [PatchPlan](../src/Formlight.Execution/Patching/PatchPlan.cs) 的版本标识，随后释放工作区锁。标识覆盖运行实例、会话、工作区身份与 Git 目标、操作路径、源文件身份、原始字节、Unix 权限和预期写入内容。只比较展示的差异会漏掉上下文之外的修改。

带上 `expectedRevision` 提交时，执行库在同一把工作区锁内重新准备并核对整批计划。版本不符时返回 `Conflict`，不创建恢复记录。匹配后先保存备份和清单，再分阶段复核文件、安装变更并校验最终记录。外部编辑器不受这把锁控制，仍需避免并发写入。

版本标识只用于比较计划。宿主自行决定是否要求人工确认、是否只允许使用一次。`Committed` 是一次文件修改的状态，与 Git 提交无关。

若结果为 `PartialFailure`、`Uncertain`，或 `RecordVerified` 为假，保留原目录和恢复数据。按 `RunId`、`ChangeId` 核对实际文件、备份和清单。清单写入失败与文件安装失败可能分别发生，不能直接再执行一遍补丁。

只有本机宿主能调用 [LocalRecoverySession](../src/Formlight.Execution/Recovery/LocalRecoverySession.cs) 进行恢复。

1. 运行中使用 `runtime.Recovery(project, workspace)`，停服维护使用 `LocalRecoverySession.Open(catalog, key)`。沿用原恢复目录和工作区。
2. 用 `ListAsync` 查记录，用 `ReviewAsync(changeId)` 查看反向差异和阻止恢复的原因。仅完整、无冲突且符合条件的记录会提供 `Preparation`。
3. 向本机操作者展示完整差异。确认后将同一份预览凭据交给 `RestoreAsync`，它会重新核验并生成新的修改记录。遇到冲突重新审阅。

恢复只覆盖由补丁引擎记录的文件变化。Bash 写入、Git 操作、外部网络请求和其他程序的改动不在其中。故障注入与跨进程验证见[测试指南](testing.md)。
