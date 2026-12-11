# BetterGI 训练数据采集

玩原神时在后台记录**画面 + 键鼠操作**，用作训练数据（GameScaling 格式或 BetterGI 的辅助决策模型）。不需要启动 BetterGI。

画面有两种录法（`RecordMode`）：

- **video**：整段录成视频（日常配置是 1080p、15 帧/秒、显卡 HEVC 编码，约 1.8 GB/小时）。体积小，以后要什么分辨率都能从里面抽，日常"顺手录"用这个。需要 ffmpeg。
  15 帧/秒是 GameScaling 每秒 5 步的整数倍；4K 画质下激烈战斗时 30 帧/秒的截图和编码都可能跟不上，所以默认不用 30。
- **images**：逐帧存图片（JPEG 或无损 PNG）。战斗分析要求颜色完全一致（伤害数字、血条），有损视频不行，用 PNG。

两种配置分开放：`collector.json`（训练用视频，双击 exe 默认读它）和 `collector.combat.json`（战斗分析用 PNG，用 `--config collector.combat.json` 启动）。

## 怎么用

1. 双击 `BetterGI.DataCollector.exe`。它会请求管理员权限：原神以管理员身份运行，不提权就收不到游戏在前台时的键鼠输入。
2. 先开游戏还是先开采集程序都行，程序会自己等游戏窗口出现。
3. 正常玩。只有**原神窗口在前台**时才记录；切到别的窗口、最小化时自动暂停，其他程序里的按键不会被记录。
4. 玩完关掉窗口或按 `Ctrl+C`，数据会先写完再退出。

第一次使用建议先跑一次截图自检（游戏需要已经打开）：

```
BetterGI.DataCollector.exe --snapshot
```

它会在数据目录里保存一张 `snapshot-*.jpg`。如果画面全黑，就在 `collector.json` 里把 `CaptureMode` 换成 `BitBlt` 或 `WindowsGraphicsCapture` 再试。

## 热键（只在游戏前台时生效，不会传给游戏）

| 键 | 作用 |
|---|---|
| F9 | 开始 / 暂停录制（开始是高音，暂停是低音） |
| F10 | 标记丢弃最近 30 秒（响两声）。比如操作失误或者在挂机时按一下，转换时会跳过这段，文件不会被删 |

默认找到游戏就自动开始录制（`AutoStart`），可以在 `collector.json` 里改。

## 录制前请固定

- 游戏分辨率（16:9；4K 也可以，保存时缩到配置的尺寸）和**游戏内鼠标灵敏度**。鼠标位移是按原始计数记录的，灵敏度一变，同样的位移对应的转角就不一样了。
- 把这些写进 `collector.json` 的 `Notes`，会原样存进每次会话的 `meta.json`。
- 可以开着 BetterGI 的自动拾取：它注入的 F 和滚轮会被标成 `inj:1`，转换成训练样本时和手动按的同等对待（以后运行时也是 BetterGI 按 F）。
- 不要开会移动角色或转视角的自动功能（自动战斗、自动寻路）：那些片段的走位不是你的，转换时只能整段丢掉。

## collector.json

第一次运行时在程序目录生成，常用字段（"默认"指配置里不写这一项时的值）：

| 字段 | 默认 | 说明 |
|---|---|---|
| `RecordMode` | `images` | `video` 或 `images`，见开头 |
| `OutputDirectory` | `TrainingData` | 数据目录，相对路径按程序目录解析 |
| `FfmpegPath` | | video 模式必填：ffmpeg.exe 的路径 |
| `VideoBitrateKbps` / `VideoMaxBitrateKbps` | 4000 / 6000 | 视频平均 / 最高码率，决定体积：4000 约 1.8 GB/小时 |
| `VideoEncoderArgs` | 显卡 HEVC（`hevc_nvenc`） | 传给 ffmpeg 的编码参数，可用占位符 `{BitrateKbps}` `{MaxBitrateKbps}` `{BufferKbps}` `{Gop}` |
| `VideoQueueFrames` | 15 | 写入队列最多缓存几帧；编码跟不上时丢帧，不会拖慢截图和游戏 |
| `MinFramesPerSecond` | 0 | 持续跟不上（10 秒内一成以上的帧没存下来）时自动降到这个帧率；之后连续 30 秒都跟得上就升回 `FramesPerSecond`（升回后一分钟内又跟不上，下次等待时间加倍，最长 4 分钟）；0 表示不降 |
| `IdlePauseSeconds` | 0 | 多少秒没有真人键鼠输入就暂停保存画面，一动就恢复；0 表示不暂停 |
| `FramesPerSecond` | 5 | 截图频率 |
| `OutputWidth` / `OutputHeight` | 854 / 480 | 保存尺寸（GameScaling 训练尺寸） |
| `JpegQuality` | 90 | |
| `ImageFormat` | `jpg` | `jpg` 或 `png`。`png` 是无损格式：保存尺寸和游戏分辨率相同时不缩放；需要缩放时用双线性插值，和 BetterGI 把截图缩到 1080P 的方式一致 |
| `CaptureMode` | `WindowsGraphicsCaptureV2` | 截图方式，复用 BetterGI 的 Fischless.GameCapture |
| `AutoStart` | true | 找到游戏窗口后自动开始录制 |
| `ToggleHotkey` / `DiscardHotkey` | F9 / F10 | 按键名同 WinForms `Keys` |
| `DiscardSeconds` | 30 | F10 丢弃的时长 |
| `MouseBucketMs` | 8 | 鼠标位移按多少毫秒累加一次 |
| `MinFreeDiskGb` | 10 | 剩余空间低于这个值时停止录制 |
| `Notes` | | 录制条件备注 |

## 数据格式

每次开始录制生成一个会话目录：

```
TrainingData/20261103-201500/
  meta.json        录制参数、游戏窗口信息、Windows 鼠标设置、结束时的统计
  inputs.jsonl     键鼠事件，一行一个
  frames.jsonl     每帧画面一行
  video/seg_0000.mkv …            video 模式：每 5 分钟一个视频（降帧率、升帧率时也会换一段）
  frames/seg_0000/0000000.jpg …   images 模式：每 5 分钟一个子目录
```

视频的帧率只是写进文件的标称值，播放用；**对齐以 `frames.jsonl` 为准**：第几帧、什么时刻截的都记在那里，跳拍、丢帧、空闲暂停都不会让视频和时间错位。

**时间**：所有 `t` 都是毫秒，Stopwatch 计时，相对会话开始。键鼠和截图共用这个时钟，按 `t` 就能对齐。

`inputs.jsonl` 的事件类型（`e` 字段）：

| e | 字段 | 含义 |
|---|---|---|
| `kd` / `ku` | `vk` 虚拟键码，`sc` 扫描码 | 按下 / 抬起。长按的自动重复不记录 |
| `md` / `mu` | `b`：L/R/M/X1/X2，`x`,`y` 屏幕坐标 | 鼠标按键 |
| `wh` | `d` 滚动量（120 的倍数），`h`=1 表示横向 | 滚轮 |
| `mv` | `dx`,`dy` 原始计数之和，`n` 合并的条数 | RawInput 相对位移；`t` 是这一组第一次移动的时刻 |
| `focus` | `fg`：1 进入前台，0 离开 | 离开前台期间没有任何记录 |
| `idle` | `on`：1 开始空闲暂停，0 恢复 | 空闲期间不保存画面，键鼠照常记录 |
| `fps` | `fps` 新帧率，`missRatio` 最近 10 秒没存下来的比例，`reason`：`overload` 跟不上而降、`recovered` 负载回落后升回 | 自动切换帧率 |
| `discard` | `from`,`to` | F10 标记的丢弃区间 |
| `stop` | | 录制结束 |

所有输入事件都带 `inj`：1 表示是程序注入的（SendInput），不是真人操作。

`frames.jsonl`：

| 字段 | 含义 |
|---|---|
| `i` | 序号 |
| `t` / `t1` | 截图调用前 / 后的时间，帧时间用 `t` |
| `w`,`h` | 原始画面尺寸 |
| `cur` | 鼠标指针是否可见。主界面里指针是隐藏的，打开菜单或地图时可见，可以用来粗略区分界面 |
| `cx`,`cy` | 指针的屏幕坐标 |
| `f` | images 模式：图片相对会话目录的路径 |
| `v`,`vi` | video 模式：所在视频文件、在这个文件里是第几帧（从 0 开始） |

## 占用

1920×1080 视频，显卡 HEVC 平均 4 Mbps：每小时约 1.8 GB（最高约 2.7 GB），体积由码率决定，和帧率关系不大。ffmpeg 约占 10% 个核，编码在显卡上做。
30 帧/秒时采集程序本身约占 2 个核（主要是把 4K 画面从显卡读回并缩小），15 帧/秒约减半。

854×480 JPEG 每张约 40–60 KB，每小时约 18000 张、1 GB 左右；`inputs.jsonl` 每小时约 20 MB。

1920×1080 PNG 每张约 2–3 MB。4 帧/秒时每分钟约 600 MB，15 分钟约 9 GB。

## 战斗分析用的设置

BetterGI 的血条和伤害数字识别要求颜色完全相等，有损的 JPEG 会改变颜色，所以分析战斗时要录原分辨率的 PNG：

```json
"FramesPerSecond": 4.0,
"OutputWidth": 1920,
"OutputHeight": 1080,
"ImageFormat": "png"
```

战斗之间按 F9 暂停可以省空间。这套设置放在 `collector.combat.json` 里，用 `--config collector.combat.json` 启动。

## 命令行参数

| 参数 | 作用 |
|---|---|
| `--config 文件名` | 改用另一份配置，相对路径按程序目录解析 |
| `--video-test 图片目录 [秒数]` | 视频自检，不需要游戏：拿一组截图按配置实时编成视频，报告丢帧、码率、CPU，并回读核对帧数 |
| `--snapshot` | 截一张图检查截图方式，然后退出 |
| `--duration 秒数` | 运行指定时间后自动结束 |
| `--window 进程名` | 改为采集指定进程的最大窗口（自检用） |
| `--no-elevate` | 不自动以管理员身份重启 |

## 隐私

数据只保存在本地。游戏里打字聊天的按键也会被记录，截图右下角有 UID，不要公开分享这些数据。
