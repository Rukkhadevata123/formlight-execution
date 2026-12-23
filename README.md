# Formlight Execution

Formlight Execution 是一个 .NET 11 类库。宿主选定工作区并建立会话，随后可以[查找文件、搜索文本](docs/usage.md#查找文件和搜索文本)、读取源码与项目技能、运行 Bash、预演和提交补丁。库负责协调目录写入、清理进程和记录可恢复的修改。它可以独立使用，无需启动 HTTP 服务或配置模型。

- [MiniMcp](https://github.com/Rukkhadevata123/formlight-minimcp) 把会话和操作提供给 MCP 客户端，在管理页展示调用和恢复记录。
- [Formlight Agent](https://github.com/Rukkhadevata123/formlight-agent) 默认在进程内调用这个库，自己管理对话、模型请求和后台任务。

## 运行第一个示例

准备 .NET 11 SDK 和 Git。Windows x64 安装 Git for Windows，Linux x64 需要 Bash 和 `/usr/bin/setsid`。在仓库根目录运行以下命令。

```sh
dotnet build Formlight.Execution.slnx -c Release
dotnet run --project tests/Formlight.Execution.Consumer -c Release --no-build
```

[示例程序](tests/Formlight.Execution.Consumer/Program.cs)只访问公共 API。它在临时目录读取 `target.txt` 第二行，预演把 `base` 改成 `changed`，确认预演没有写盘，再带上预演版本提交并用 Bash 验证。最后它关闭会话、释放目录，在新的运行实例里找回同一笔修改。看到 `PASS public API` 即为通过。

## 继续阅读

- [接入与调用示例](docs/usage.md) · 选择工作区、申请权限、等待结果、取消调用。
- [执行与恢复](docs/architecture.md) · 追踪一次修改，判断何时可以重试或恢复。
- [测试指南](docs/testing.md) · 独立消费者、五组回归、兼容性分析。

Bash 具有宿主账号的文件和网络权限。只向可信调用者开放，需隔离时请在独立账号、容器或虚拟机内运行宿主。

[MIT 许可证](LICENSE) · [代码来源](NOTICE)
