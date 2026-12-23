# Easel — 坑

## Window 的 DIP 尺寸在句柄创建时才落地

`Src/Easel/Visuals/Window.cs` 的 `OnHandleCreated` 用 `_dipsApplied` 把 `WidthDips`/`HeightDips` 换算成物理尺寸，只套用一次。窗口显示前写 `Form.Bounds`/`ClientSize` 的启动代码会在句柄创建时被这次套用覆盖；要按目标屏裁剪物理矩形，先读一次 `Handle`，再写 `Bounds`。

`Examples/XamlGallery/Demo/GalleryCapture.cs` 的 `PlaceOnCaptureScreen` 即此顺序：`_ = form.Handle;` 之后才设 `Bounds`。

## 滚动条拇指的拖动高亮要自己失效

`ScrollBar` 拖动中移出条带时，`OnPointerMoved` 的 `UpdateHover` 先把 `_hover` 清成 false；`OnPointerReleased` 只清 `_dragging` 时 `UpdateHover` 不请求重画，屏幕停在高亮的拇指上，下一次悬停进出才恢复。锚点：`Src/Easel/Visuals/Controls/ScrollBar.cs` 的 `OnPointerReleased`、`OnPointerMoved`。

## 原生岛的底色与像素边界

- 透明 `BackColor` 的控件托管期间会被换成实色（最近祖先/宿主/主题）；`WS_CLIPCHILDREN`/`WS_EX_COMPOSITED` 下父窗口补画不可靠，探针实测 Label 整块变成系统控件色。要它透出某个容器，就把岛放进那个容器、别放在旁边。
- 快照位图的底色取同一个解析色；把岛放在绿色 `Border` 外、指望它透出绿色，只会得到画布色。
- 逻辑矩形的物理摆放是 `floor(起点)`/`ceil(远边)`；先 `Rectangle.Round` 再缩放会在 1.5 倍屏上缩进 1px。
- 快照输入代理也要挖弹层的洞（`VisualHost.RefreshNativeRegions` 会刷新注册过的代理）；缺它时快照岛上的弹层点不到。
- 新岛在 `Controls.Add` 前必须 `Visible = false`：句柄按控件默认尺寸在父窗口 (0,0) 创建时，重定向表面会带上窗口左上角那块，随后被整体搬到岛的位置，形成一帧错位画面；`PlaceNative` 在落位后才第一次显示。锚点：`Src/Easel/Visuals/VisualHost.cs` 的 `PlaceNative`。
- `AutoSize` 原生控件（ToolStrip / StatusStrip / Label）会拒绝布局给的矩形、按 PreferredSize 缩回去，岛比包装元素小；托管期间 `NativeElement` 关掉 AutoSize，测量仍按 `GetPreferredSize`。手势冻结默认关闭（`FreezeNativeIslandsDuringGestures=false`），打开后按元素矩形抓屏而不是窗口尺寸：两者一旦不等，位图铺满元素会被拉伸。锚点：`Src/Easel/Visuals/Controls/NativeElement.cs` 的 `SuppressNativeAutoSize`、`FreezeForGesture`。
- 手势期间布局可能由输入先行触发（`FindElementAt` / `EnsureLayout`），原生岛若此时直接改子 HWND 会跑到父窗口屏幕帧前面，拖动分割条时岛与父帧错位；`QueueOrApplyNative` 在 `_rendering || IsPointerGestureActive` 时一律排队，由 `OnPaint` 末尾的 `FlushNativePlacements` 落位并 `DwmFlush`。布局边界分支（`EnsureLayoutCore` 早退）也要补摆岛并 `RefreshNativeRegions`。回归：`NativeIslandWaitsForTheFrameDuringAGesture`。
- 手势中改变原生岛尺寸或裁剪区后，子 HWND 的 `WM_PAINT` 还排在消息队列里，`DwmFlush` 会先把旧内容合成上屏形成残影；`ApplyNativePlacement` 在 `IsPointerGestureActive && (sizeChanged || regionChanged)` 时调用 `RedrawWindow(..., RDW_INVALIDATE | RDW_UPDATENOW | RDW_ALLCHILDREN)` 当场画完再提交。

依据：`NativeChildrenTests` / `NativeEmbeddingTests`。

## 禁用控件的悬停链不能清空祖先

指针停在禁用控件上时，`VisualHost` 用 `ResolveHoverTarget` 沿父链找最近启用祖先，而不是把整条悬停链清空：后者会合成一次假的根 `PointerExited`，宿主据此取消正在进行的框选/工具拖拽（`WinForms` Full Demo 划过 Controller 的禁用 Run 按钮即触发）。回归：`HoverOverADisabledChild_KeepsTheSurfaceHovered`。

## 自定义 chrome 失活时的系统边框

`WindowChrome` 接管非客户区后若不拦截 `WM_NCACTIVATE`，`DefWindowProc` 在窗口失活时会画出系统标题栏与浅色边框（Gallery 撕离/回坞瞬间整个窗框变白）；`ChromeSession.HandleMessage` 对无边框顶层窗口把 `WM_NCACTIVATE` 直接返回 1、不交给默认过程。原生标题栏窗口由 `VisualForm.WndProc` 在 `WM_NCACTIVATE` 时调 `NativeWindowTheme.ApplyDarkMode(this, active)`，Dark 下边框/标题恒为 `WindowBackground`、失活文字用 `MutedForeground`。回归：`BorderlessChromeSwallowsNativeNonClientActivation`、`NativeWindowThemeTests.DarkFrameColorsKeepTheBorderDarkWhenInactive`。

## 视频控件

- `VideoView` 的视频必须在控件自己的 `RenderContent` 里画：`TemplatedControl` 模板化时 `RenderContent` 不自绘，模板根是子级、后画；模板里全尺寸不透明背景会盖住视频。
- 媒体用 MF Source Reader，不要用 MFPlay：本机 .NET 下 MFPlay 的 EVR 视频渲染会崩（音频-only 正常）。
- WinMM `MMTIME` 是 20 字节；`waveOutGetPosition` 支持 `TIME_BYTES`/`TIME_MS`，都失败时视频退回自己的时钟。
- Source Reader 的 `SetCurrentPosition` 落在目标之前的关键帧；暂停预览用 `ShowFrameAt` 解码到目标，播放 seek 用 `seekFloor` 丢弃目标前帧；停在关键帧会让 Position 跳回关键帧/起点。
- 拖动只由 `MediaSeekBar` 的 `SeekStarted`/`ValueChanged`/`SeekCompleted` 驱动；拖动中 `UpdateTemplateParts` 不回写 `Value`（拇指会被拉回），释放后保持暂停。
- 流尾后按 Play 必须重开解码线程并从 0 起播：`PlaybackEnded` 在解码线程退出前投递，`IsAlive` 可能仍为 true；沿用末帧位置重开只会立刻再读到流尾，画面在开头与结尾之间闪。`Position` 赋值清掉“已结束”标记。锚点：`Src/Easel/Visuals/Controls/VideoView.cs` 的 `Play`、`DecodeLoop`。
- 播放器按钮和拖动条走各自的隐式样式（`MediaSeekBar`/`MediaButton`/`MediaBigPlayButton`），不要把 keyed Style 塞进 `VideoView` 模板：模板里的 `StaticResource` style 实测不生效，会退回通用 Button/Slider 外观。
- 音量条拖动时 `_volumeDragging` 也要参与 `UpdateChrome` 的可见判定；只靠指针悬停时，条淡出后音量控件不可命中。拖动期间 `UpdateTemplateParts` 不回写 `PART_Volume.Value`；`MediaSeekBar` 按下不 `Focus()`，避免焦点滚动/布局打断拖动。
- `Volume` 是 PCM 采样上的软件增益（`VideoView._audioGainQ16`，`ApplyGain` 在 `FillAudioBuffer` 里逐块应用），拖动中即时生效。不要用 `waveOutSetVolume` 实现它：那改的是本进程的 app-session 音量，同一进程的多个 `VideoView` 共享。增益变化时本块前 10ms 从 `_audioGainAppliedQ16` 线性过渡到新值；直接跳变会在缓冲边界形成爆音（暂停时改音量再播放必现）。
- 音量/暂停的可闻延迟等于 `waveOut` 队列里的音频长度：`VideoView` 用 `AudioBufferCount × (1/AudioSlicesPerSecond)`，4×20ms 约 80ms；缓冲再大就会“松手后过一会儿才变”。
- `MediaSeekBar.Value` 必须 `AffectsRender = true`：拇指/填充是子元素，`ArrangeParts` 只挪 `Bounds`，不会自己失效。靠视频帧驱动的重画只在播放时存在，暂停时拇指会停住不动。
- 捕获被夺走（Alt+Tab、别的窗口取走 capture）时元素收不到 Released：`VisualHost.OnMouseCaptureChanged` 清 `_capture` 与 `_buttons`；`MediaSeekBar` 在“无左键按下”的移动里结束拖动并发一次 `SeekCompleted`。缺任一处，之后单纯悬停就会改值（进度条会直接跳播）。
- 播放器默认样式用 `VideoScrim`/`VideoTrack`；新增主题（含 Gallery Midnight）要同时提供这两个 brush；缺少时面板/轨道为空。
- 音频填充只搬 `_audioBlockAlign` 的整帧；跨 `waveOut` 缓冲的余量要 `AppendPending` 到下一块，切断 PCM 帧会形成周期性爆音。`SeekAudio` 清空余量并做 5ms 淡入。
