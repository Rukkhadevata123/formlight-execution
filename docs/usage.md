# 在程序中打开工作区

将 `formlight-execution` 与自己的项目目录并排放置。以下命令在两个项目的父目录执行，使用 .NET 11 SDK 创建控制台示例。

```sh
dotnet new console -n Demo -f net11.0
dotnet add Demo/Demo.csproj reference formlight-execution/src/Formlight.Execution/Formlight.Execution.csproj
```

用下面的内容替换 `Demo/Program.cs`。示例只读第一行，不需要打开 Bash 或补丁权限。

```csharp
using Formlight.Execution;
using Formlight.Execution.Processes;

var root = Path.GetFullPath(args[0]);
var history = Path.GetFullPath(args[1]);
var project = new ProjectId("demo");
var workspace = new WorkspaceId("main");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = timeout.Token;
var catalog = await WorkspaceCatalog.CreateAsync(
    [new(project, [new(workspace, root)])], history, token);

await using var runtime = new ExecutionRuntime(catalog, BashExecutable.Find(null),
    capacity: 4, idleTimeout: TimeSpan.FromMinutes(5), readOnly: true);
var session = await runtime.OpenAsync(project, workspace, new SessionCaller("demo-user"),
    SessionAccess.ReadOnly, token);
try
{
    var call = session.ReadFile("README.md", 1, 1, token);
    var result = await call.Completion;
    if (result.Outcome != CallOutcome.Completed || result.Value is null)
        throw new InvalidOperationException(result.Error ?? result.Outcome.ToString());
    Console.Write(result.Value.File.Content);
}
finally
{
    await session.CloseAsync();
}
```

```sh
dotnet run --project Demo -- ./formlight-execution ./demo-history
```

输出应为 `# Formlight Execution`。第一个参数是已有工作区，第二个参数是工作区外的恢复目录。示例沿用宿主的 Bash 查找方式，仅在申请命令权限后才可能执行命令。

## 查找文件和搜索文本

把上面 `try` 内的内容换成下面的代码，可以在当前工作区定位 `OpenAsync`，再按行读取命中处的原文。客户端实现 `@文件` 时，可用 `FindFiles` 提供候选，选中后用 `ReadFile` 预览，发送前重新核对工作区、路径和选区内容。

```csharp
var files = await session.FindFiles(new("src", Name: "runtime", Glob: "*.cs"), token).Completion;
if (files.Value is { } candidates)
    foreach (var path in candidates.Paths)
        Console.WriteLine(path);

var search = await session.SearchText(new("OpenAsync", "src", Glob: "**/*.cs", ContextLines: 1), token).Completion;
if (search.Value is not { } result)
    throw new InvalidOperationException(search.Error ?? search.Outcome.ToString());
if (result.ScanLimited || result.Truncated || result.Skipped > 0)
    Console.WriteLine("Partial search. Narrow the directory or glob.");
foreach (var hit in result.Matches)
    Console.WriteLine($"{hit.Path}:{hit.Line} (from {hit.StartLine})\n{hit.Content}");
if (result.Matches.FirstOrDefault() is { } first)
{
    var line = await session.ReadFile(first.Path, first.Line, first.Line, token).Completion;
    Console.Write(line.Value?.File.Content);
}
```

[查询参数](../src/Formlight.Execution/WorkspaceSearch.cs)的 `Validate()` 只检查输入范围和路径语法。正则编译、目录检查与扫描在会话内执行。

| 参数 | 行为 |
| --- | --- |
| `Directory`、`Glob` | 目录默认 `.`，使用工作区相对路径和 `/`。glob 不区分大小写，不含 `/` 时匹配各层文件名，含 `/` 时匹配相对所选目录的路径。`?` 匹配一个字符，`*` 匹配同一层的任意字符，`**/` 可跨零层或多层目录 |
| `Name`、`MaxDepth` | 文件查找按工作区相对路径做子串匹配，忽略大小写。深度可省略，指定时取 0 到 64，0 只查当前目录 |
| `Query`、`Regex`、`CaseSensitive` | 搜索单行文本，长度 1 到 512，默认区分大小写、按字面匹配。开启正则后使用 .NET 非回溯模式，单次匹配超时为 100 毫秒。反向引用和环视等不支持的模式会被拒绝 |
| `ContextLines` | 命中行前后各保留 0 到 5 行。每个命中行返回一次。行号从 1 开始，`StartLine` 是片段起始行，`Line` 是命中行。片段长于 2,048 个字符时围绕首个命中位置裁剪并标记 `Clipped` |
| `Limit` | 两种查询都能指定 1 到 200 项，文件默认 100，文本默认 50。路径与片段合计最多 16,000 个 UTF-16 代码单元 |

空列表只说明已检查的候选中没有匹配。`FindFiles` 会列出空文件。`Skipped` 统计不可读取、超出大小限制等跳过项，`SearchText` 还会跳过空文件、非 UTF-8 和含 NUL 的文件。`ScanLimited` 表示扫描达到上限，`Truncated` 表示匹配项因返回条数或总长度限制被省略。遇到限制时缩小目录或筛选文件名，见[扫描范围](architecture.md#工作区搜索)。

## 给宿主接入写操作

1. 用 [WorkspaceCatalog](../src/Formlight.Execution/WorkspaceCatalog.cs) 登记项目 ID、工作区 ID 和绝对路径。把配置、密钥等宿主私有路径一并传给 `CreateAsync` 检查，避免放进工作区。`ListAsync` 返回本地路径，外部客户端通常只需要 ID、可用性和分支。
2. 创建可写的 [ExecutionRuntime](../src/Formlight.Execution/ExecutionRuntime.cs)，省略 `readOnly: true`。它在构造时就保留清单中所有目录的写入权。只需要查看文件的宿主应使用只读实例。
3. `OpenAsync` 由宿主传入已核实的 `SessionCaller`。按需要授予 `SessionAccess.Bash`、`SessionAccess.Patch` 或两者。`ReadOnly` 是零值，所有会话都能读取。`Bash` 自身就能写文件，关闭 `Patch` 不能限制 shell 的权限。
4. 每次操作返回 [ExecutionCall](../src/Formlight.Execution/ExecutionResult.cs)。保存 `Key`，通过 `Phase` 观察状态，必要时调用 `runtime.CancelAsync(call.Key)`。最终结果以 `await call.Completion` 为准。不要把可复用的 `Handle` 写进日志。
5. 对话结束时等待 `session.CloseAsync()`。关闭运行实例用 `await using`，让其他宿主在清理完成后接管目录。

## 怎样判断执行成功

| 操作 | 检查项 |
| --- | --- |
| `ListDirectory(query)` | 仅列 `Directory`（默认 `.`）下的直接子目录与文件，`Limit` 1–200（默认 200），预算内优先返回子目录。遵守隐藏、保护、构建目录和链接过滤，扫描前后核对工作区身份 |
| `ReadFile(path, startLine, endLine)` | 行号从 1 起，两端都包含。查看 `Value.File.Content` 和截断标记。路径相对工作区，读取有大小上限 |
| `ListSkills()` | 刷新本会话的项目技能目录。`Value.Skills` 仅含名称和说明，`Invalid` 是跳过的无效项数。超过 128 个子目录时 `TooMany` 为真，结果为空 |
| `ReadSkill(name, file)` | 先省略 `file` 读已列出的 `SKILL.md`，再用相对路径读该技能内的 `.md` 或 `.txt`。检查 `Value.Content`。技能说明变化时需重新列目录 |
| `Bash(command, workdir, timeoutSeconds)` | 正常通过测试一般要求 `Outcome == Completed`、`Cleanup == Complete`、`Value.ExitCode == 0`。命令主动退出 7 也可能是 `Completed` |
| `ApplyPatch(patch, dryRun: true)` | 预演返回差异和 `Value.Revision`，不生成提交记录。检查目标和完整差异后再决定是否写入 |
| `ApplyPatch(patch, dryRun: false, expectedRevision: revision)` | 在同一会话内核对预演版本。提交后检查 `Outcome`、`Patch.ChangeId`、`Patch.RecordVerified` 和清理状态，遇到异常先查记录与磁盘 |

在当前会话首次读取技能前要先调用 `ListSkills()`。空目录也算一次有效的列举。已列过目录但名称不在索引中时，检查返回的名称和 `TooMany`，无需反复查询同一目录。

如果写入取决于先前的审阅结果，宿主应保管原补丁和版本，缺少版本时停止提交。预演后即使只改了差异片段之外的一行，提交也可能返回 `Conflict`。重新读取文件并预演，确认新的差异再提交。省略 `expectedRevision` 会直接针对调用时的文件准备并执行补丁。

可写示例的完整补丁、退出码断言和重启检查见 [Consumer](../tests/Formlight.Execution.Consumer/Program.cs)。需要保留日志、产物或恢复文件时，继续看[执行与恢复](architecture.md)。
