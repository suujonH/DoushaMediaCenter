# DoushaMedia 总体设计（2026-12-11 起草，所有 DoushaMedia* 子项目共用）

本文件是各子项目的共同约定。改动跨项目契约（调度协议、产物清单、同步协议、远端报告、媒体 Worker API）时，必须同步更新本文件。
参考代码：`E:\prj\DoushaMedia\refRepo`（Jellyfin 全家、metatube-community）。旧实现：`E:\prj\dousha-media`（admin-tools、worker、jellyfin 分支、plans），只参考流程，不照搬。

## 1. 组件与职责

| 项目 | 技术 | 职责 |
| --- | --- | --- |
| DoushaMediaCenter | .NET 10 + Avalonia，Windows 桌面 | 管理端全部：拖入、分析、编辑、码率选择、归档上传、**转码任务分发服务器**、结果登记、缩略图、VMAF、媒体库与刮削、把同步表推送给 Backend（§10）、一键部署媒体 Worker（§12）、MCP 服务 |
| DoushaMediaEditor | .NET 10 + Avalonia，Windows 桌面 | 独立视频编辑器：打开视频文件 → 剪辑（删除时间段，智能剪切）或修复（去台标/文字：选区检测、微调、LTX 重绘）→ 在原文件旁写出新文件（`<名>.cut.mkv` / `<名>.fixed.mkv`），由用户拖入 MediaCenter 作为新文件导入；不读写 MediaCenter 的数据库与设置。脚本 `Tools/delogo`（在 DoushaMedia.Shared 里，两个程序共用）。 |
| DoushaMediaWorker | .NET 10 控制台，win-x64 / linux-x64 | 只做转码：轮询 MediaCenter 领任务 → 从预签名 URL 下载源（归档对象或暂存 `source/<sha256>`）→ 转码 → 上传产物到 MediaCenter 指定的流媒体存储 → 上报文件清单；MediaCenter 不可达时把结果留在磁盘上重试（§11）。自更新（GitHub Release 轮询） |
| DoushaMediaBackend | 官方 Jellyfin v12.4（C# / .NET 10）+ `src/Jellyfin.Dousha`，运行在自己的服务器上 | 播放服务：接收 MediaCenter 的推送（§10）并写成 Jellyfin 条目，沿用 Jellyfin 的登录与权限；视频与音频 302 到 S3 预签名地址或媒体 Worker（§6）；用户管理 `/admin/v1/users`（§13）。这些条目不扫描、不刮削、不转码 |
| DoushaMediaWeb | 官方 jellyfin-web v12.4，未修改 | Web 客户端，由 Jellyfin 以 `--webdir` 提供 |
| 媒体 Worker | `DoushaMediaCenter/Cloudflare/Worker/worker.js`（单文件，内嵌在 MediaCenter），Cloudflare Worker + D1 | 只检查授权并代理存储桶（§6、§12） |

不再存在：运行在 Cloudflare 上的后端、catalog.db、`/dousha/v1` 扩展 API、旧的 Jellyfin 分支服务器、AdminTools、Worker 内的 VMAF/缩略图、归档桶/转码桶之分（统一为“归档目录”）、Request 同步数据库。

## 2. 文件级流程（视频）

1. **拖入**：MediaCenter 计算 SHA-256（大小+修改时间相同则跳过）、ffprobe、读包分析（码率、可变帧率、**每秒码率**）、隔行检测（声明隔行时用 idet 抽样 500 帧，隔行帧 ≥2% 记为隔行 → plan.deinterlace）、HDR（color_transfer 为 PQ/HLG → plan.tonemapHdr）、提取内嵌图片。已登记文件缺少后加的检测项（Interlaced 为空）时，再次添加会重新分析。信息写本地 `resource.db`，拖入文件的本地路径记在 `File.LocalPath`（不显示，供之后优先使用本地资源）。读取时本地有原片用本地，没有直接读 NAS 归档；工作目录只放编辑时需要完整下载的文件。
2. **编辑（可选，流程化）**：编辑元数据（MediaCenter 元数据面板是选中视频的预览，按 文件/视频/章节/音频/字幕/额外数据 分组，只读查看（单选播放用的音轨与字幕，强制字幕始终显示；点章节时间跳转并暂停）；唯一的修改是「额外数据」的「删除属性和个人信息」：弹窗列出 ffprobe 读到的文件标签，确认后显示进度，无损重封装去掉这些标签（只写标准标签、不写 ffmpeg 自己的 encoder/创建时间，TS 转 MKV），同时更新本地原片（旧文件进回收站）与 NAS 归档，不上传分发桶；文件因此得到新 Sha256，resource.db 各表改指新 Sha256，未完成的任务回到待确认。需要重新编码的输出设置存 `MediaEdit`（目前没有编辑界面），随文件改名保留。发布 catalog 时文件标题用作未分类条目名，发行商和其他标签写进 Item.Extra）、删除音轨、去广告、去水印（在独立程序 DoushaMediaEditor 里完成：打开视频文件 → 剪辑或修复 → 在原文件旁写出新文件，再拖入 MediaCenter 作为新文件导入）。字幕处理（校对、生成、时间轴对齐）。编辑产生新文件 = 新 Sha256，旧记录删旧插新（见 resource.db 约定）。
3. **选择码率**：用户选定阶梯（分辨率×编码×CRF/上限）后，加入转码列表。允许先转码，之后再分类、归档、入库。
4. **任务阶段**：每个转码任务分五个阶段，各自记录状态（未开始/进行中/暂停/完成/失败）与进度（`JobStage` 表）。失败不自动重试，由用户点该阶段重试；进行中的阶段可暂停、继续。任务状态在 MediaCenter 内另有 Pending（未确认或已暂停）、Queued（等待领取）。
5. **目标流程**：全部以本地 DB 为准——归档完成后只信 `File.ArchivePath`，不再检查 NAS；不考虑多个 MediaCenter 同时更新，也不考虑归档目录被外部修改（所有修改都经过 MediaCenter）。

| 步骤 | 谁做 | 结果 / 状态 |
| --- | --- | --- |
| 添加 | MediaCenter | 未设置归档存储 → 提示「未设置归档存储，无法添加媒体。」并可前往设置，不添加。否则登记文件（`File` 行自动得到 `Uid`），建 Pending 任务。在转码列表添加即确认（Confirm = Done），随即归档和转码；在导入窗口点「设置」建的任务到「确定」才开始。 |
| 归档 | MediaCenter | 写入归档存储，键 = `File.ArchivePath`；新文件为 `未分类/<Uid>.<ext>`（对象存储前面加归档前缀）。成功后写 `File.ArchiveStorageId / ArchivePath`。只有成功的归档绑定存储：启动时和更换归档存储后，未完成或失败的归档都改用当前归档存储重来；其余情况失败 → 阶段 Failed，用户点重试。用户拖入的原片永不自动删除；工作目录里程序自己的副本在归档与分发都完成后删除。 |
| 只用 GPU 转码（设置，默认开） | MediaCenter | 同时编码数量由 `PipelineSettings.MaxConcurrentEncodes`（1～4，默认 1，即 Encoder 池容量）决定；编码之间共用 GPU，编辑任务（训练/扫描/去除）独占（`GpuGate`，先到先得）。已确认的任务由本机 GPU 整片转码计划中的最高画质（VMAF 同时得出，中断后续转）→ 打包 HLS → 上传到流媒体存储 → 任务 Completed。不上传也不删除 `source/<sha256>`（原片只归档），不进入 Queued，不分给 Worker；失败时对应阶段变红，点击重试。下面的「分发、排队、领取」只在关闭此设置时适用。 |
| 确认编码 | 用户 | 转码设置与编辑（去广告、去水印等）已定稿，Confirm = Done。 |
| 分发（Bucket 阶段） | MediaCenter | 归档存储是 R2/S3 → 归档完成即 Done（Worker 直接读归档对象）。归档存储是本地目录 → 上传 `source/<sha256>` 到该文件的流媒体存储（§5），记 `TranscodeJob.SourceStorageId`。设置「自动上传分发桶」开启时加入即上传，否则确认时上传，也可手动上传。 |
| 排队 | MediaCenter | Confirm + Bucket 完成 → Queued。没有任何可用的流媒体存储时不发任务；文件所在媒体库未设置流媒体位置时，该任务留在队列并写明原因，不影响后面的任务。 |
| 领取 | 转码 Worker | 源 URL = 预签名（归档对象或 `source/<sha256>`）；输出存储 = 该媒体单独指定的流媒体存储，否则所在媒体库的（由 MediaCenter 决定）；输出前缀 `media/<jobId>-<attempt>/`（每次领取不同）。记 `TranscodeJob.OutputStorageId`。 |
| 完成 | MediaCenter | 一个事务：任务 Completed；新增 `TranscodeOutput`（Id = `<jobId>-<attempt>`）；`File.OutputId` 指向新产物，旧产物 Retired 并排入清理（1 小时后删前缀）；释放等待该 sha 的旧归档回收站；文件不在任何条目 → 在「未分类」库建 Video 条目（真实 uuid，替换后不变）。删除 `source/<sha256>`。触发发布。 |
| 本机转码设置 | 用户 / MediaCenter | 导入窗口可批量 GPU 测试（取样段数、时长、跳过比例和 CRF 可设）与整片转码（保留编码结果）；「设置」后本地封装成与 Worker 相同的产物布局，任务按初始 CRF 待确认并显示「入库后开始」；导入「确定」时删除该文件其他保留的整片编码，上传完成后全部删除（测量记录保留）；文件进入「未分类」以外的库后自动确认（归档、分发、排队），并把本地包上传到 media/adopt-<guid>/、写 TranscodeOutput 先行播放；Worker 完成后按「完成」规则替换并清理。 |
| 失败 / 失联 / 暂停 / 取消 | MediaCenter | 状态同 §4 约定；本次领取的输出前缀排入清理（10 分钟后删除，等 Worker 收到 409 停手）。 |
| 删除（转码列表右键） | 用户 | 停止该文件的所有处理，删除任务、归档和 HLS，移除「未分类」条目；`TranscodeOutput` 标为 Retired，VMAF、码率信息、媒体信息、媒体库条目和本地原文件保留。存储不可达时由 `PurgeService` 继续重试。 |
| 整理 | 用户 | 媒体库面板：「未分类」只含已转码条目；拖入媒体后归档按固定格式重命名（`ArchiveOrganizer`，只按 DB 计算，移动后改 DB，规则见 §5）。导入窗口里「设置」了本机整片转码的文件也会先进「未分类」。 |
| 替换（删除属性） | MediaCenter | 任何状态都可以：停掉本地归档/上传，运行中的任务收回（409）并清理部分产物；旧归档移到 `.replaced/` 回收站，新内容写到同一命名位置；`FileRekey` 迁到新 sha（`Uid`、`OutputId`、条目都跟着走）；旧产物继续提供播放；没有未完成任务时自动加一个 Pending 任务（仍需用户确认编码）。新产物完成 → 旧产物与回收站清理。 |
| 缩略图（用户手动开始） | MediaCenter | 通过 HTTP Range 拉取 HLS 产物截取原图，原图存本地 `resource.db`，发布时按设置缩小后上传到图片存储。 |
| VMAF | MediaCenter | 一律用 GPU 计算（`ffmpeg-vmaf.exe`），永久保存在本地 `resource.db` 的 `OutputVmaf`。本机转码直接得出；Worker 转码的留空。 |
| 发布 | MediaCenter | 媒体库、刮削信息、产物信息变更后，由 `SyncService` 按同步协议（§10）把同步表推送给 Backend（图片先上传到图片存储，§5）。 |
| 断连 | — | 归档存储不可达：归档/上传阶段失败，用户重试；转码 Worker 失联：沿用 §4 的失联规则；远端不可达：变更留在 `ChangeLog`，重连后续推；MediaCenter 不可达时，转码 Worker 把完成/失败结果交给 Backend（§11），MediaCenter 下次同步时拉取并落地；另一台 MediaCenter 持有租约：只显示状态，不推送。 |
| 启动 | MediaCenter | 继续未完成的任务；`PurgeService` 处理到期清理；`ArchiveOrganizer` 把命名不符的归档改名。 |

- 本地没有文件而需要再编辑时：从归档存储下载 → 修改 → 按替换流程写回归档 → 重新加入转码列表。MediaCenter 里选中任务只读数据库显示元数据，播放时才打开文件：本地原片优先，没有则读归档副本。

### 音频规则
- 响度归一化（EBU R128 两遍 loudnorm，目标 -16 LUFS / -1.5 dBTP，可设置）。
- 输出码率上限 = min(设定码率, 源音轨码率)，绝不高于源。
- 本机打包时 AAC 音轨含坏帧导致 ffmpeg 中止：先无损换成每帧自带参数的 TS 再重试，只丢坏帧（`PackageArgs.AudioReframe`）。

## 3. 数据库：resource.db / app.db / 远端

本地两个库都遵守模板规则：结构随仓库提交（`resource.db`、`app.db`），输出为 `schema/<name>` 模板；代码不建表；启动时缺失则复制模板，user_version 变大则旧文件改名为 `<name>.v{n}.db` 并按同名列搬迁数据（通用实现 `SqliteTemplate`）。

| 库 | 所在 | 内容 |
| --- | --- | --- |
| `app.db`（MediaCenter 库，与媒体无关） | MediaCenter 运行目录 | `Setting`（pipeline / app / mcp 三份设置的 JSON，密钥为 `dpapi:` 前缀的 DPAPI 字符串）、`Storage`（存储表，含外部访问配置，见 §5）、`Worker`（转码 Worker 注册表）、`Log`（每次运行的全部日志，界面只显示本次）。窗口与界面状态（`ui.json`、`layout.json`）仍是文件 |
| `resource.db`（媒体资源库，本地权威） | MediaCenter 运行目录 | 同步的表（见下）+ 本地专用表：`TranscodeJob`、`JobStage`（转码任务与阶段，按文件 sha 关联，替换时随文件改键）、`ChangeLog`、`SyncState`、`PendingPurge`（待清理的对象 / 前缀，带到期时间）、`ImageUpload`（已上传到流媒体存储的图片记录，v15）、`AdoptedEncode`（导入窗口「设置」的本机整片转码：质量、CRF、CPU/GPU、本地包、上传后的产物，v16）、`OutputVmaf`（每个产物各画质的 VMAF，v18）、`ItemUpload`（用户给条目上传的图片，不论是否在用，v21）；另有 FileDerivation、每秒码率、原图缩略图、VMAF 等只供管理用的数据 |
| 远端 `<数据目录>/dousha/dousha.db`（SQLite） | Jellyfin 服务器 | 13 个同步表的镜像与快照暂存表、租约、推送的配置（含 S3 密钥与 Worker 密钥，明文，注意目录权限）、播放票据、待发送的撤销、已写入 Jellyfin 的条目状态。Jellyfin 自己的用户、播放进度在它自己的库里。只接受 1 个 MediaCenter（租约），见 §10 |

**同步的表与主键**：`File(Sha256)`、`MediaInfo(Sha256)`、`AudioInfo(Sha256, TrackIndex)`、`SubtitleInfo(Sha256, TrackIndex)`、`ImageInfo(Sha256)`、`Chapter(Sha256, ChapterIndex)`、`MediaEdit(Sha256, Stream, TrackIndex, Field)`、`Library(Id)`、`Item(Id)`、`ItemFile(ItemId, Role)`、`ItemImage(ItemId, Type, Ordinal)`（含 `Side`）、`LibraryImage(LibraryId, Type, Ordinal)`、`TranscodeOutput(Id)`。本地专用列（不推送）：`File.LocalPath`、`File.Imported`、`File.ArchiveStorageId`、`File.ArchivePath`。每个同步表有 insert / update / delete 三个触发器写入 `ChangeLog(Seq, TableName, RowKey, Op)`（File 的 update 触发器只监视 Uid、Size、Mime、OutputId）。

**关键列**：
- `File`：`Uid`（随机、唯一，替换后不变，用于未分类归档命名与稳定标识）、`ArchiveStorageId / ArchivePath`（归档位置，只信 DB）、`OutputId`（当前播放用的产物，指向 `TranscodeOutput.Id`）。
- `TranscodeOutput`：`Id = <jobId>-<attempt>`、`Sha256`、`StorageId`（产物所在的存储）、`Prefix`（`media/<jobId>-<attempt>/`；旧数据为 `media/<sha256>/`）、`Manifest`、`Retired`。同一内容可有多份产物，`File.OutputId` 指向当前的一份，新产物完成前继续用旧产物。
- `Item.StreamingStorageId`：该媒体单独指定的流媒体存储（空 = 跟随媒体库）；`Library.StreamingStorageId`（v17，仅本地，不同步）：媒体库的流媒体位置；`Item.Number`：季号等序号，用于归档命名。`Item.ArchiveFolder`：该媒体在归档里的目录（相对归档根，`/` 分隔；空 = 以媒体名命名），仅本机，不同步。媒体库右键「归档目录…」设置，`ArchiveOrganizer` 随后把归档移过去，季文件夹和文件名规则不变。`Library.NameField`（必填，默认 `Title`，仅本机，不同步）：库中的媒体在媒体库树里显示哪个字段，没有该字段的显示名称。
- `TranscodeJob.SourceStorageId / OutputStorageId`：本次任务的源暂存存储与输出存储。

库内任何资源只通过 MediaCenter 修改，本地为准。

用户、登录令牌、播放进度、收藏在 Jellyfin 自己的库里，条目 id 由 MediaCenter 的条目 id 推出，重新推送后不变。

## 4. 调度协议（MediaCenter ⇄ Worker，HTTP+JSON，Worker 轮询）

- MediaCenter 内嵌 Kestrel，默认 `http://0.0.0.0:8780`，前缀 `/api/dispatch/v1`。JSON 用 camelCase，枚举为字符串。
- 鉴权：首次 `POST /workers/register {joinSecret, name, host}` → `{workerId, token}`；之后所有请求带 `Authorization: Bearer <token>`。
- `POST /workers/heartbeat {slots, running:[jobId], host:{cpu, memory, gpu?}, version}` → `{settings:{maxSlots, cpuLimit, reportUrl}}`（每 15 秒；`reportUrl` 为 Backend 的 `/report/v1` 基址，未配置远端时为空，见 §11）。
- `POST /jobs/claim {freeSlots}` → `200 Job` 或 `204`（Worker 每 10 秒或空闲即调）。
- `POST /jobs/{id}/progress {phase: Downloading|Transcoding|Merging|Uploading, percent, speed?}`。
- `POST /jobs/{id}/complete {manifest}`；`POST /jobs/{id}/fail {error, log?}`。
- 任务 30 分钟无心跳/进度即收回，标为失败（不自动重新分配，由用户重试）。只计 MediaCenter 调度服务运行期间的沉默：MediaCenter 关闭期间 Worker 无法上报，重新启动后要再等满 30 分钟才收回。
- progress/complete/fail 在任务已不属于该 Worker（取消或收回）时返回 409；阶段无效或 manifest 的 sha 不符返回 400；令牌无效 401。
- 心跳中缺少某个已领取超过 2 分钟的任务 = Worker 重启，任务标为失败（Worker 失联）。`fail` 同样不自动重试。
- 用户暂停转码/资源处理时，任务收回，Worker 之后的 progress/complete 得到 409，应停止该任务；继续时重新排队。
- `Job.output.endpoint` 是完整 URL（`https://host` 或 `http://host`，由存储的「使用 HTTP」决定）；`Job.output.forcePathStyle`（bool）；`sessionToken` 有则下发。
- **输出存储与前缀由 MediaCenter 决定**：该媒体单独指定了流媒体存储则用它，否则用所在媒体库的；前缀为 `media/<jobId>-<attempt>/`（每次领取不同，重新转码不会覆盖正在播放的产物）。Worker 只管往 `output` 里写。
- 源 URL 是预签名 GET：归档存储是对象存储时直接指向归档对象，否则指向暂存的 `source/<sha256>`。
- Worker 的 complete/fail 结果先持久化到磁盘（「待完成」，`complete.json` / `fail.json`），MediaCenter 不可达时重试并改投 `reportUrl`（§11，只投一次），投递成功后才删除；重启后立即续投。网络类失败（存储不可达、超时等）不算任务失败，保留工作目录：MediaCenter 可达时照常上报失败（用户重试时复用目录）；MediaCenter 不可达时任务仍算运行中（占槽位、留在心跳列表），Worker 按退避（30 秒、1、2、4、5 分钟封顶）从工作目录在本机续做，直到完成、真正失败或 MediaCenter 回 409/404/410；不改投后端。
- 任务状态在 MediaCenter 内另有 Pending（未确认或已暂停）；各阶段与目标流程见 §2 第 4、5 步。

```jsonc
// Job
{
  "id": "uuid", "sourceSha256": "...", "sourceSize": 123,
  "source": { "url": "S3 预签名 GET（归档对象或 source/<sha256>）", "fileName": "a.mkv" },
  "output": { "endpoint": "https://host", "region": "...", "bucket": "...", "accessKeyId": "...", "secretAccessKey": "...",
              "sessionToken": null, "prefix": "media/<jobId>-<attempt>/" },
  "plan": {
    "segmentSeconds": 6, "preset": "slow",
    "video": [ { "id": "1080-h265", "codec": "h265", "width": 1920, "height": 1080, "crf": 22, "maxKbps": 6000 } ],
    "audio": [ { "trackIndex": 0, "codec": "aac", "kbps": 192, "channels": 2, "normalize": true,
                 "loudnessTarget": -16, "truePeak": -1.5 } ],
    "subtitles": [ { "trackIndex": 0, "format": "webvtt" } ],
    "tonemapHdr": false, "deinterlace": false
  }
}
```

### Worker 转码方式
- 每个 I 帧（每 `segmentSeconds` 强制 IDR，闭合 GOP）为一段 HLS，先在本地工作目录逐段保存（可断点续做），最后合并为**每个产物一个 fMP4 文件**，HLS 播放列表用 `#EXT-X-BYTERANGE` 指向该文件。
- 上传的成果：每个视频阶梯一个文件、每条音轨一个文件、每条字幕一个 `.vtt`（PGS 原样 `.sup`）、各自的 media playlist、`bitrate.json`（每秒码率）、`manifest.json`。**不做缩略图、不做 VMAF。**
- ffmpeg/ffprobe 不随包分发：首次运行与更新时自动下载（jellyfin-ffmpeg 或 BtbN 构建），校验所需编码器（libx265、libx264、libfdk/aac、loudnorm）。
- 更新与下载分离：独立的 updater 轮询 GitHub Release（`suujonH/DoushaMediaWorker`），发现新版本立即下载并在任务间隙切换。

```jsonc
// manifest（上传到 <prefix>manifest.json，并作为 complete 的请求体）
{
  "jobId": "uuid", "sourceSha256": "...", "durationMs": 1234567,
  "video": [ { "id": "1080-h265", "codec": "h265", "width": 1920, "height": 1080, "frameRate": 23.976,
               "bitRate": 4800000, "peakBitRate": 9000000, "key": "media/<jobId>-<attempt>/video/1080-h265.mp4",
               "playlistKey": "media/<jobId>-<attempt>/video/1080-h265.m3u8", "codecs": "hvc1.2.4.L120.90", "size": 123 } ],
  "audio": [ { "trackIndex": 0, "codec": "aac", "channels": 2, "bitRate": 192000, "language": "jpn", "title": null,
               "isDefault": true, "key": "media/<jobId>-<attempt>/audio/0.mp4", "playlistKey": "media/<jobId>-<attempt>/audio/0.m3u8",
               "codecs": "mp4a.40.2", "loudness": -16.0, "size": 123 } ],
  "subtitles": [ { "trackIndex": 0, "format": "webvtt", "language": "chi", "title": null, "isDefault": false,
                   "isForced": false, "key": "media/<jobId>-<attempt>/subs/0.vtt", "size": 123 } ],
  "bitrateKey": "media/<jobId>-<attempt>/bitrate.json",
  "files": [ { "key": "...", "size": 123, "sha256": "..." } ]
}
```

### bitrate.json（Worker 输出）
`{"intervalSeconds":1,"video":[{"id":"1080-h265","kbps":[...]}],"audio":[{"id":"0","kbps":[...]}]}`
trackIndex = 同类流中的序号（ffmpeg `0:a:N` / `0:s:N`），与 resource.db 的 AudioInfo/SubtitleInfo.TrackIndex 一致。progress.speed：转码时为倍速，下载/上传时为 B/s。音频编码可为 aac/opus/flac。
Worker 补充：409/404/410 = 丢弃任务，401 = 重新注册；心跳列出所有运行中任务（含重启后从磁盘恢复的）。不支持的位图字幕跳过并警告。

## 5. 存储

存储是 `app.db` 的 `Storage` 表（可多个），取代原来的「NAS 归档目录 / S3 分发桶 / S3 媒体桶」三个固定位置。

- **类型（Kind）**：`R2`、`Local`（本地目录或 NAS，可为 UNC）、`S3`（Amazon S3 或兼容存储）。Endpoint 只存主机名，协议由 `UseHttp` 决定（下发给 Worker 时拼成完整 URL）。密钥为 DPAPI 字符串，凭据只存在 MediaCenter 设置里，通过任务下发给 Worker。
- **角色**：0 或 1 个**归档**存储（任何类型，`IsArchive`）；0 或 1 个**图片存储**（`IsDefaultStreaming`，开启了外部访问的 R2/S3，自动指定且不轻易变动，不是用户设置；后端把 `StorageId` 为空的产物也当作在这里）。本地目录只能做归档（Worker 无法上传到本机目录）。添加存储时若还没有归档存储，自动设为归档。流媒体位置：媒体单独指定的（`Item.StreamingStorageId`）优先，否则用媒体库的（`Library.StreamingStorageId`，未分类也有）；媒体库未设置且只有一个可用存储时自动用它，有多个则任务等待。
- **外部访问**（每个存储单独设置）：`AccessMode` = `None`（不提供）/ `Backend`（S3：Jellyfin 服务器签名直连，`HmacTtlSeconds`）/ `Worker`（媒体 Worker 代理，`CacheControl`）。`Delivery` 由 `AccessMode` 决定，不再单独设置。`None` 时不能作流媒体位置。
- **键布局**：

| 内容 | 键 |
| --- | --- |
| 归档 | `File.ArchivePath`（对象存储在前面加归档前缀，默认 `archive/`，由存储的 Path 设定） |
| 源暂存（仅归档在本地目录时） | `source/<sha256>`，在该文件的流媒体存储中，任务结束即删除 |
| 图片（MediaCenter 缩小后上传，只在图片存储） | `images/<sha256>/1280`、`images/<sha256>/2560`（`<sha256>` 为图片字节的 SHA-256；Image 条目本身用 2560） |
| 转码产物 | `media/<jobId>-<attempt>/`（旧数据为 `media/<sha256>/`，以 `TranscodeOutput.Prefix` 为准） |
| 回收站 | `.replaced/<旧sha256>.<ext>`（对象存储同样在归档前缀之下） |

- **归档命名**（`ArchiveNaming`，只按 DB 的媒体库树计算，从不读磁盘；段内非法字符换成 `_`，每段不超过 100 字符）：
  - 未分类或尚未整理：`未分类/<Uid>.<ext>`（扩展名小写）。
  - 归档用哪个字段命名由媒体库决定（`Library.ArchiveField`，必填，默认 `Title`，仅本机，不同步）。有该字段的媒体或视频，下面的 `片名 (年份)`、`媒体名` 都换成它的值，不带年份；没有的仍用名称，并在媒体库树中标红。选「名称」等于全部用 `片名 (年份)`。按番号命名时，同一媒体下番号与媒体不同的视频，文件名直接用自己的番号；其他字段下视频仍按序号命名。用户指定的归档目录优先。
  - 单片（库直属视频）：`片名 (年份)/片名 (年份).ext`。
  - 剧集（媒体 > 季）：`媒体名/Season 01/媒体名 - S01E03.ext`（季号取自 `Item.Number`，否则从名称识别「第 N 季 / Season N / S N」）。
  - 媒体下的其他分组：`媒体名/分组名/媒体名 - 分组名 - 03.ext`。
  - 媒体直属视频：`媒体名/媒体名 - 03.ext`；只有分组没有媒体时分组代替媒体：`分组名/分组名 - 03.ext`。
  - 序号为同级视频的位置（两位）；名称冲突在 DB 内加 ` (2)`。拖入媒体库后由 `ArchiveOrganizer` 移动归档并改 DB，启动时把命名不符的改名。
- **替换与回收站**：替换文件时旧归档先移到 `.replaced/`，新内容写到同一命名位置；回收站文件在该内容的新产物完成后才清理（延迟清理，到期由 `PurgeService` 每 5 分钟处理 `PendingPurge`，失败按指数退避重试）。被淘汰的旧产物前缀在新产物完成 1 小时后删除；失败/取消/收回的本次输出前缀 10 分钟后删除。
- **删除存储**：15 秒内测得为空 → 确认后删除；无法连接 → 「无法连接，仍要删除？」；不为空 → 「目录不为空，请先迁移资源。」。删除后清除指向它的 `File.Archive*`。默认不读取目录内容。
- **播放时的取用**：见 §6。
- **凭据**：`AccessMode = Backend` 的 S3 密钥随 `PUT /sync/v1/config` 发给 Jellyfin 服务器，只在 https 或本机 / 局域网 IP 时发送；`AccessMode = Worker` 的密钥只写成 Worker 秘密键 `STORAGE_<存储 Id 去掉连字符并大写>`，值为 JSON `{"accessKeyId","secretAccessKey","sessionToken"}`。


## 6. 播放与授权（Jellyfin 服务器 ⇄ 媒体 Worker）

- `PlaybackInfo` 返回单一 HLS 源，`/Videos/{id}/master.m3u8` 按清单生成（按码率上限和设备编码选档）。直接播放、下载原文件、ffmpeg 转码对这些条目一律 404。
- **S3**：`/Videos/{id}/dousha/video|audio/x.m3u8` 返回改写后的播放列表；每个分片请求 `/Videos/{id}/dousha/media/<file>` 重新验证后 302 到 SigV4 预签名地址。浏览器播放要求存储桶允许 CORS（GET/HEAD，`Range`）。
- **Worker**：播放列表 302 到 `<Worker>/m/<票据>/<storageId>/media/…`，分片是相对地址，之后都由 Worker 直接提供。票据 = HMAC-SHA256(Worker 密钥, 登录令牌)，不含登录令牌本身。
- **授权**：D1 表 `Grant_(Ticket, StorageId, Prefix, UserId, ExpiresAt)`，24 小时。服务器在 302 之前写入；Worker 查不到时 `POST <服务器>/dousha/v1/authorize {ticket, storageId, prefix}`（Bearer = Worker 密钥），服务器验证登录令牌、用户与条目权限，写入 D1 并返回 `{expiresAt}`，否则 401/403/404。Worker 内存缓存允许 15 秒、拒绝 10 秒。只用 D1：KV 是最终一致，撤销会滞后。
- **撤销**：用户策略变更、改密码、锁定、删除、登出、删除 API Key，以及条目删除、换库、分级变化时，服务器 `POST /admin/v1/revoke {tickets, userIds, prefixes, all}`；失败会存盘重试。
- Worker 其他接口（Bearer = Worker 密钥）：`POST /admin/v1/grants {grants:[…]}`、`GET /admin/v1/object/<storageId>/<key>`（服务器取图片与字幕，仅 `media/`、`images/`）；`GET /health` 无鉴权。

### MediaCenter 发布规则
- 只发布可播放内容：Video/Audio 需源文件已完成转码，Image 需原图在缓存中；没有可发布子项的 Collection/Session 不写入。
- 「未分类」库为空时不发布。从媒体库删除的视频不再退回「未分类」，也不再发布；文件和转码产物保留。
- 图片按最长边缩放：海报等条目图片 1280（可在编辑里改选 960/640；背景默认 2560，可选 1920/1280，记在 `ItemImage.Side`，空 = 最高；选了别的尺寸时另外上传 `images/<sha256>/<尺寸>`，1280 始终有），Image 条目本身的图片 2560；已是 JPEG/PNG/WebP 且够小则原样。输出 JPEG（透明时 WebP），图片 id = 输出字节的 SHA-256。上传到图片存储 `images/<sha256>/1280|2560`（§5）；Jellyfin 服务器下载一次后存在本地。
- 没有 Primary 图片的视频条目，入库时自动设默认海报：视频内嵌封面，没有则截取第一帧（去隔行、方形像素）。之后可在条目编辑里改选：引用视频内的图片（封面或其他内嵌图片，直接引用同一文件），或上传图片（视频外的图片或视频截图都按上传处理，不与视频建立关联）。MediaCenter 转码列表的预览图同样是「封面，否则第一帧」，缓存在 cache/frames。
- 剧集/季的 SortOrder 默认等于集号/季号，用户可重排。
- ProviderIds：TMDb 电影与剧集都用 `"Tmdb"`；MetaTube 为 `"MetaTube": "provider:id"`。
- 文件标签：Item.Extra 依次是发行商（用户修改过的值，否则片源自带的值）和用户设置过的其他字段（不含标题，已删除的不写），名称用 MediaCenter 显示的中文名，自定义字段用用户起的名字。只供后续处理和关联推荐使用，Jellyfin 接口和 Web 都不显示，也不并入 Studios。

### Jellyfin 映射（`src/Jellyfin.Dousha/Library`）
- Library → 媒体库，类型由内容决定：只有剧集 → tvshows，只有电影 → movies，都有 → 混合。「未分类」不显示。
- 含 Session 的 Collection → Series，Session → Season，其下 Video → Episode（IndexNumber = `SortOrder`）。
- 不含 Session 的 Collection：只有 1 个视频 → Movie（用 Collection 的信息）；有多个 → 文件夹，视频为其中的 Movie。**从不创建 BoxSet**。直属媒体库的 Video → Movie，直属的 Session → 文件夹。
- 目前只有视频；图片、音乐条目和额外数据标签不写入 Jellyfin。
- 条目 Path 为 `dousha://<kind>/<id>`，已锁定；Jellyfin 的扫描、刮削、章节图与 trickplay 都跳过它们。

## 8. MediaCenter 其余功能（与旧 AdminTools 对齐并扩展）
- 媒体库：新建库 → 添加媒体（窗口：手动输入，或选“自动”+ 刮削站点（MetaTube 提供者、TMDb 等 Jellyfin 默认刮削源）+ ID 先行刮削）；预存封面等图片到本地；进入项目后右侧可确认/选择已编码的数据。刮削剧集时，已播出但没有文件的分集也建 `Item`（无 `ItemFile`，显示「无文件」，Web 不显示），以后加入文件时按 TMDb 编号接上；右键「更新分集」给已有剧集补齐，并把 未分类 里同名的 SxxEyy 文件归入对应分集。特别篇只随文件加入。
- 转码列表、Worker 列表（在线、槽位、进度、错误）、错误列表、无损剪切、合并/拆分、片头片尾、字幕编辑与测试、封面选帧、重复检测（来自旧 AdminTools 的功能清单）。
- 字幕组式流水线：字幕校对、ASR 生成、时间轴对齐、压制前后质量比对（VMAF/SSIM/PSNR）。
- MCP 服务：只提供设置转码所需的工具（列出文件、预设、推算计划、加入转码）；文件只以 sha256 标识，不返回文件名和媒体名。

## 9. 通用约定（所有子项目）
- 代码注释英文、只写关键处；面向用户的界面文字中文；README 简略。
- 每个仓库有 CI（GitHub Actions）：push/PR 时构建与测试；打 `v*` 标签时出 Release 产物。
- 及时 Commit 并 Push；信息简短，无署名行。
- 外部二进制（ffmpeg 等）不进包，由脚本/程序自动下载安装。
- 更新走 GitHub Release，不再单独抓取。
- **用户体验优先**：所有选项都在设置界面中可见、可改，但日常操作尽量简单、智能：
  - 能推算的信息不让用户输入（分辨率阶梯、码率上限、语言、路径等）；
  - 用可修改的预设（带合理默认值）驱动流程，常用操作一键完成；
  - 高级项折叠在“高级”里；设置按少量清晰的分类组织。

## 10. 同步协议（MediaCenter ⇄ Backend；客户端 `SyncService`，服务端 `DoushaMediaBackend/src/Jellyfin.Dousha/Sync`）

- 目的：把本地 `resource.db` 的同步表（§3）推送到 Jellyfin 服务器，远端同一时间只接受 1 个 MediaCenter（租约）。本地为准；重新连上时再推送。不做多 MediaCenter 合并，也不做冲突解决。
- 基址 `<BackendUrl>/sync/v1`，`Authorization: Bearer <Jellyfin API Key>`（用户登录令牌不接受，错误 → 401）。JSON camelCase；**例外**：同步行对象（`row`、快照 `tables` 下的行）的键是列名原样（如 `"Sha256"`），`tables` 的键是表名原样（如 `"File"`）。所有响应体都是 JSON（成功至少 `{}`）；错误体 `{"error":"中文说明"}`；时间为 Unix 毫秒。
- 远端表结构：无类型、无外键、无触发器（§3）。`ChangeReader` 按「当前内容」发送行，跨批次可能先到引用方（如 `File.OutputId` 先于其 `TranscodeOutput`），远端外键会让该批永远失败；本地删除的级联会触发子表 DELETE 触发器，`ChangeLog` 已带上每一行的 `D`，远端无需级联。
- `POST /lease {centerId, token?}`（`token` 可为 null）→ 200 `{token, expiresAt, appliedSeq, schemaVersion}`；409 `{holder, expiresAt}`（其他 MediaCenter 持有未过期租约）。租约 300 秒，每个带 token 的合法请求都顺延到 now + 300 秒；MediaCenter 每 60 秒同步一次即续租；同一 `centerId` 可直接重取（重启后无需等过期）。`schemaVersion` 在第一次快照完成前为 0，之后为后端编译常量 `SYNC_SCHEMA_VERSION`。
- `POST /push {token, baseSeq, upToSeq, changes:[{table, key:[…], op:"U"|"D", row:{列:值}|null}]}` → 200 `{appliedSeq}`（= upToSeq）；409 租约失效；412 `{appliedSeq}`（baseSeq ≠ 远端 appliedSeq）；`changes.length > 2000` 或 `upToSeq < baseSeq` → 400。`changes` 可为空（ChangeLog 里只有非同步表的条目时仍推进 upToSeq）。同一批里同 (表, 键) 只保留最后一次，行按当前内容读取，已不存在则 op 为 `D`。后端在一个事务内先删后写。
- `POST /snapshot {token, part, last, upToSeq, tables:{表:[行]}}`：每个分片只带 1 个表、≤ 500 行，分片号跨表连续递增，不连续 → 400；空库只发一个 `{part:0, last:true, tables:{}}`。各分片写入 `Snap_<表>`；`last = true` 的分片在一个 batch 内清空正式表、从暂存表复制、清空暂存表、写 `AppliedSeq = upToSeq` 与 `SchemaVersion`，读者不会看到半空的库。→ 200 `{appliedSeq}`。
- `GET /remote-changes?after=<seq>&token=<t>` → `{changes:[{seq, table, key, op, row}], lastSeq}`，每次最多 500 条，`lastSeq` 为最后一条的 seq（没有则等于 after）；`POST /ack {token, seq}` → 删除 `Seq ≤ seq` 的远端变更，200 `{}`。目前服务器从不产生远端变更，恒为空。本地应用规则：同一键在本地有未推送变更 → 本地为准，跳过。
- `PUT /config {token, storages:[…], workers:[], worker:{url, secret}|null, libraries:[{id, imageStorageId}]}` → 200 `{}`。`storages` 只含 `AccessMode ≠ None` 的 R2/S3 存储：`{id, kind, bucket?, endpoint?, region?, useHttp, forcePathStyle, accessMode: "Backend"|"Worker", delivery, hmacTtlSeconds, cacheControl?, isDefaultStreaming}`，`Backend` 的另带 `accessKeyId, secretAccessKey, sessionToken?`（`endpoint` 为 null 表示 AWS）。`workers` 恒为空，`kind`、`delivery` 服务器忽略。
- 图片：推送 `ItemImage` / `ImageInfo` 前，`ImagePublisher` 把引用到的图片缩小后上传到图片存储 `images/<sha256>/1280|2560`，用 `ImageUpload` 记录已上传的（§5）。
- 客户端流程（`SyncService`）：取租约 → `appliedSeq < PushedSeq` 或 `schemaVersion` 不符 → 发送快照；`appliedSeq > PushedSeq` → 以远端为准对齐 → `PUT /config` → 拉取远端变更、应用、`ack` → 循环推送（412 回到对齐步骤）。变更来自 `ChangeLog`（本地序号 `Seq`），`SyncState` 记 `PushedSeq / PulledSeq / LastError`；每批成功后清理已推送的 `ChangeLog`。网络错误显示「离线」并保留变更，下次重试；租约被占用时只显示状态、不推送；后端 `syncSchemaVersion` 与本机不一致时提示更新后端。
- 同步表结构版本 `SyncSchema.Version`（当前 15）只在同步表结构变化时提升，与 `resource.db` 的 user_version（当前 25）脱钩；必须等于后端 `SyncTables` 里的版本。

## 11. 远端报告（转码 Worker，MediaCenter 离线期间）

转码 Worker 完成/失败时报给 MediaCenter（§4）；不可达时结果保留在 Worker 磁盘上重试。原先改投 Backend 的 `/report/v1`，Jellyfin 后端没有这个接口，结果会等到 MediaCenter 重新上线后送达。

## 12. 媒体 Worker 部署（MediaCenter 一键完成）

- 脚本内嵌在 MediaCenter（`Cloudflare/Worker/worker.js`），版本 = 脚本哈希前 12 位，无需下载。测试：`node --test tests/worker/`。
- 资源命名：Worker `<name>`，D1 数据库 `<name>-db`。不再使用 KV；旧部署的 KV 在删除 Worker 时一并删除。
- 绑定：`DB`（D1）、变量 `ORIGIN_URL`（Jellyfin 地址，Worker 必须能访问到）与 `STORAGES`（公开的存储信息）；秘密键 `ADMIN_SECRET`、`STORAGE_<ID>`（只为 `AccessMode = Worker` 的存储写）。地址或存储变化时自动更新。
- 部署后健康检查 `GET <Url>/health`。旧的后端部署可原地更新，名称、域名、D1、密钥不变。

## 13. 用户管理

Jellyfin/Web 用户可在 MediaCenter「外部访问 › 用户」管理，也可以用 Jellyfin 自己的控制台（首个管理员由首次启动向导创建）。MediaCenter 用发布设置里的 `BackendUrl` 与令牌（`Authorization: Bearer <Jellyfin API Key>`）调用：

- `GET /admin/v1/users` → `{users:[{id, name, isAdmin, hasPassword, lastLoginAt}]}`（`lastLoginAt` 毫秒或 null，按名字排序）。
- `POST /admin/v1/users {name, password?, isAdmin?}` → `{id}`；名字为空 400，重名（不分大小写）409。
- `PUT /admin/v1/users/{id} {name?, password?, isAdmin?}` → `{}`；`password` 为 `""` 清除密码；改密码会注销该用户所有令牌；不存在 404；重名 409；取消最后一个管理员 409。
- `DELETE /admin/v1/users/{id}` → `{}`；同时删除令牌、播放状态与显示偏好；删除最后一个管理员 409。
- 错误体统一为 `{error}`；令牌错误 401。
