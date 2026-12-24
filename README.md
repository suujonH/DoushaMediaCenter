# DoushaMediaCenter

DoushaMedia 的 Windows 桌面管理端（.NET 10 + Avalonia）。总体设计见 `ARCHITECTURE.md`。

## MCP

MediaCenter 内置 MCP 服务，供 AI Agent 设置转码：列出文件、查看预设、推算计划、加入转码。文件只以 sha256 标识，不返回文件名和媒体名。

- 默认开启，只监听本机：`http://127.0.0.1:8781/mcp`（Streamable HTTP）。
- 设置 › MCP：开关、状态、“复制配置”（生成下面的 `.mcp.json`）；端口与访问令牌在“高级”里。
- 无窗口模式：`DoushaMediaCenter.exe --mcp-stdio`，供以子进程方式启动 MCP 的 Agent 使用。
- `cancel_job`、`publish_catalog`、`delete_library_item` 需要传 `confirm=true`；`get_settings` 不返回任何密钥。

```json
{
  "mcpServers": {
    "doushamedia": {
      "type": "http",
      "url": "http://127.0.0.1:8781/mcp",
      "headers": { "Authorization": "Bearer <令牌，未设置则删去 headers>" }
    },
    "doushamedia-stdio": {
      "type": "stdio",
      "command": "C:\\path\\to\\DoushaMediaCenter.exe",
      "args": ["--mcp-stdio"]
    }
  }
}
```

工具：`list_files`、`get_file`、`find_orphans`、`add_files`、`list_tasks`、`get_task`、`list_presets`、`plan_transcode`、`queue_transcode`、`list_jobs`、`get_job`、`retry_job`、`cancel_job`、`list_workers`、`export_catalog`、`publish_catalog`、`get_settings`；媒体库：`list_libraries`、`list_library_items`、`search_metadata`、`add_to_library`、`delete_library_item`。
资源：`doushamedia://architecture`（设计文档）、`doushamedia://schema`（resource.db 结构）。

## 编辑器

`DoushaMediaEditor`（同一仓库）是独立的视频编辑程序：打开视频文件 → 剪辑 / 修复 → 在原文件旁写出 `<名>.cut.mkv` / `<名>.fixed.mkv`（或另存为），再拖进 MediaCenter 导入；可同时打开多个文件。「音视轨」不编码，直接从原文件删除未勾选的章节、封面和音轨；「合并」把分辨率和编码相同的多个视频不转码接成一个，每个原文件成为一个章节。设置在 `%LOCALAPPDATA%\DoushaMediaEditor\settings.json`，需要 PATH 上的 ffmpeg/ffprobe 和装好 Tools/delogo 依赖的 Python。
