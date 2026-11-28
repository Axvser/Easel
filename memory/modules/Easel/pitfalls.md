# Easel — 坑

## Window 的 DIP 尺寸在句柄创建时才落地

`Src/Easel/Visuals/Window.cs` 的 `OnHandleCreated` 用 `_dipsApplied` 把 `WidthDips`/`HeightDips` 换算成物理尺寸，只套用一次。窗口显示前写 `Form.Bounds`/`ClientSize` 的启动代码会在句柄创建时被这次套用覆盖；要按目标屏裁剪物理矩形，先读一次 `Handle`，再写 `Bounds`。

`Examples/XamlGallery/Demo/GalleryCapture.cs` 的 `PlaceOnCaptureScreen` 即此顺序：`_ = form.Handle;` 之后才设 `Bounds`。

## 原生岛的底色与像素边界

- 透明 `BackColor` 的控件托管期间会被换成实色（最近祖先/宿主/主题）；`WS_CLIPCHILDREN`/`WS_EX_COMPOSITED` 下父窗口补画不可靠，探针实测 Label 整块变成系统控件色。要它透出某个容器，就把岛放进那个容器、别放在旁边。
- 快照位图的底色取同一个解析色；把岛放在绿色 `Border` 外、指望它透出绿色，只会得到画布色。
- 逻辑矩形的物理摆放是 `floor(起点)`/`ceil(远边)`；先 `Rectangle.Round` 再缩放会在 1.5 倍屏上缩进 1px。
- 快照输入代理也要挖弹层的洞（`VisualHost.RefreshNativeRegions` 会刷新注册过的代理）；缺它时快照岛上的弹层点不到。
- 新岛在 `Controls.Add` 前必须 `Visible = false`：句柄按控件默认尺寸在父窗口 (0,0) 创建时，重定向表面会带上窗口左上角那块，随后被整体搬到岛的位置，形成一帧错位画面；`PlaceNative` 在落位后才第一次显示。锚点：`Src/Easel/Visuals/VisualHost.cs` 的 `PlaceNative`。

依据：`NativeChildrenTests` / `NativeEmbeddingTests`。

## 视频控件

- `VideoView` 的视频必须在控件自己的 `RenderContent` 里画：`TemplatedControl` 模板化时 `RenderContent` 不自绘，模板根是子级、后画；模板里全尺寸不透明背景会盖住视频。
- 媒体用 MF Source Reader，不要用 MFPlay：本机 .NET 下 MFPlay 的 EVR 视频渲染会崩（音频-only 正常）。
- WinMM `MMTIME` 是 20 字节；`waveOutGetPosition` 支持 `TIME_BYTES`/`TIME_MS`，都失败时视频退回自己的时钟。
- Source Reader 的 `SetCurrentPosition` 落在目标之前的关键帧；暂停预览用 `ShowFrameAt` 解码到目标，播放 seek 用 `seekFloor` 丢弃目标前帧；停在关键帧会让 Position 跳回关键帧/起点。
- 拖动只由 `MediaSeekBar` 的 `SeekStarted`/`ValueChanged`/`SeekCompleted` 驱动；拖动中 `UpdateTemplateParts` 不回写 `Value`（拇指会被拉回），释放后保持暂停。
- 播放器按钮和拖动条走各自的隐式样式（`MediaSeekBar`/`MediaButton`/`MediaBigPlayButton`），不要把 keyed Style 塞进 `VideoView` 模板：模板里的 `StaticResource` style 实测不生效，会退回通用 Button/Slider 外观。
- 音量条拖动时 `_volumeDragging` 也要参与 `UpdateChrome` 的可见判定；只靠指针悬停时，条淡出后音量控件不可命中。拖动期间 `UpdateTemplateParts` 不回写 `PART_Volume.Value`，也不调用 `waveOutSetVolume`（松手一次应用）；`MediaSeekBar` 按下不 `Focus()`，避免焦点滚动/布局打断拖动。
- 播放器默认样式用 `VideoScrim`/`VideoTrack`；新增主题（含 Gallery Midnight）要同时提供这两个 brush；缺少时面板/轨道为空。
- 音频填充只搬 `_audioBlockAlign` 的整帧；跨 `waveOut` 缓冲的余量要 `AppendPending` 到下一块，切断 PCM 帧会形成周期性爆音。`SeekAudio` 清空余量并做 5ms 淡入。
