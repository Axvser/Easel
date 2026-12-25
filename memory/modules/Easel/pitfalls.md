# Easel — 坑

## Window 的 DIP 尺寸在句柄创建时才落地

`Src/Easel/Visuals/Window.cs` 的 `OnHandleCreated` 用 `_dipsApplied` 把 `WidthDips`/`HeightDips` 换算成物理尺寸，只套用一次；每个轴只在句柄创建时物理尺寸仍等于设置对应 Dips 时的记录值才应用。`MinimumSize` 会立即改物理尺寸：先设 `MinimumSize`，再设 `WidthDips`/`HeightDips`；顺序反了 DIP 尺寸会被跳过。锚点：`Examples/IndustrialWorkbench/Demo/MainForm.xaml.cs` 的构造函数。

窗口显示前写 `Form.Bounds`/`ClientSize` 的启动代码会在句柄创建时被这次套用覆盖；要按目标屏裁剪物理矩形，先读一次 `Handle`，再写 `Bounds`。`Examples/XamlGallery/Demo/GalleryCapture.cs` 的 `PlaceOnCaptureScreen` 即此顺序：`_ = form.Handle;` 之后才设 `Bounds`。

## 滚动条拇指的拖动高亮要自己失效

`ScrollBar` 拖动中移出条带时，`OnPointerMoved` 的 `UpdateHover` 先把 `_hover` 清成 false；之后 `OnPointerReleased` 只清 `_dragging` 时 `UpdateHover` 不触发重画（`_hover` 已经是 false），必须显式 `InvalidateVisual()`；不调用时松开后屏幕停在高亮的拇指上。回归：`ScrollBar_ReleaseOutsideTheBarSchedulesARepaint`。锚点：`Src/Easel/Visuals/Controls/ScrollBar.cs` 的 `OnPointerReleased`、`OnPointerMoved`。

## 原生岛

- 透明 `BackColor` 的控件托管期间会被换成实色（最近祖先/宿主/主题）；`WS_CLIPCHILDREN`/`WS_EX_COMPOSITED` 下父窗口补画不可靠，探针实测 Label 整块变成系统控件色。要它透出某个容器，就把岛放进那个容器、别放在旁边。
- 快照位图的底色取同一个解析色；把岛放在绿色 `Border` 外、指望它透出绿色，只会得到画布色。
- 逻辑矩形的物理摆放是 `floor(起点)`/`ceil(远边)`；先 `Rectangle.Round` 再缩放会在 1.5 倍屏上缩进 1px。锚点：`VisualHost.ToPhysical(RectangleF)`。回归：`AFractionalIslandCoversWholePhysicalPixels`。
- 快照输入代理也要挖弹层的洞（`VisualHost.RefreshNativeRegions` 会刷新注册过的代理；`ApplyProxyRegion` 减掉 `CollectPopupCuts` 的结果）；缺它时快照岛上的弹层点不到。回归：`APopupCutsAHoleInTheSnapshotInputProxy`。
- 新岛在 `Controls.Add` 前必须 `Visible = false`：句柄按控件默认尺寸在父窗口 (0,0) 创建时，重定向表面会带上窗口左上角那块，随后被整体搬到岛的位置，形成一帧错位画面；`PlaceNative` 在落位后才第一次显示。锚点：`Src/Easel/Visuals/VisualHost.cs` 的 `PlaceNative`。
- `AutoSize` 原生控件（ToolStrip / StatusStrip / Label）会拒绝布局给的矩形、按 PreferredSize 缩回去，岛比包装元素小；托管期间 `NativeElement` 关掉 AutoSize，测量仍按 `GetPreferredSize`。手势冻结默认关闭（`FreezeNativeIslandsDuringGestures=false`），打开后按元素矩形抓屏而不是窗口尺寸：两者一旦不等，位图铺满元素会被拉伸。锚点：`Src/Easel/Visuals/Controls/NativeElement.cs` 的 `SuppressNativeAutoSize`、`FreezeForGesture`。
- 手势期间布局可能由输入先行触发（`FindElementAt` / `EnsureLayout`），原生岛若此时直接改子 HWND 会跑到父窗口屏幕帧前面，拖动分割条时岛与父帧错位；`QueueOrApplyNative` 在 `_rendering || IsPointerGestureActive` 时一律排队，由 `OnPaint` 末尾的 `FlushNativePlacements` 落位并 `DwmFlush`。布局边界分支（`EnsureLayoutCore` 早退）也要补摆岛并 `RefreshNativeRegions`。回归：`NativeIslandWaitsForTheFrameDuringAGesture`。
- 手势中改变原生岛尺寸或裁剪区后，子 HWND 的 `WM_PAINT` 还排在消息队列里，`DwmFlush` 会先把旧内容合成上屏形成残影；`ApplyNativePlacement` 在 `IsPointerGestureActive && (sizeChanged || regionChanged)` 时调用 `RedrawWindow(..., RDW_INVALIDATE | RDW_UPDATENOW | RDW_ALLCHILDREN)` 当场画完再提交。
- `NativeElement.ArrangeOverride` 是 `VisualHost.PlaceNative` 的登记点，但 `VisualElement.Arrange` 在尺寸不变且已安排过时跳过 `ArrangeOverride`；`EnsureLayout` 末尾的扫描因此对仍满足 `host.Surface == this && host.IsVisible` 的宿主按 `AbsoluteBounds` 重新 `PlaceNative`，其余才 `RemoveNative`；漏掉重新摆放会让仍存活的岛脱离宿主、拿不到焦点。回归：`TextBox_NativeEditorSurvivesTheNextLayoutPass`。
- 原生岛拿走原生焦点不算逻辑失焦：`VisualHost.OnLostFocus` 只在 `!ContainsFocus` 时清 `_focused`，`FocusElement` 末尾也只在 `!ContainsFocus` 时重新聚焦宿主；缺这一步时宿主焦点会把岛顶掉，`TextBox.OnLostFocus` 再藏岛，焦点在宿主与岛之间反复来回。回归场景：点击文本框后 `NativeEditor.Focused` 保持且下一次布局不摘岛。
- 原生岛按祖先 Clip 裁剪，但不缩小窗口：`VisualHost.PlaceNative` 把子 HWND 摆到完整排列矩形，再把宿主客户区与祖先 `ClipToBounds`/`Clip` 的交集交给窗口区域；交集小于 1px 就隐藏。按交集缩小窗口会让原生内容跟着重排——视频被缩放、编辑器重折行，拖动分割条时画面尺寸会跳变。回归：`TextBox_NativeEditorIsClippedToTheScrollViewport`、`PartiallyClippedNativeIslandKeepsItsArrangeSize`、`NativeRegionClipsToTheVisibleIntersection`。
- 原生岛在贴屏前统一移动：绘制期间的 `PlaceNative` 只排队，`OnPaint` 末尾 `FlushNativePlacements` 才改子 HWND 的位置与窗口区域；手势期间再 `DwmFlush` 等这一帧合成。父窗口不设 `WS_CLIPCHILDREN`，岛腾出的旧位置在同一帧补画。回归：`NativeIslandMovesWhenTheFrameIsPresented`。
- 手势期间原生岛默认不冻结：`FreezeNativeIslandsDuringGestures` 默认 false，活体岛保持真实 HWND、可见与可交互；显式打开后在指针按下时把每个活体岛截成位图并隐藏 HWND，由视觉管线跟着卡片画，松手后按当前排列矩形摆回。冻结会改变焦点/外观提示；需要消除快速拖动分割条时的子 HWND 拖影才打开。快照模式的元素本来就画位图，不参与冻结。回归：`AGestureFreezesNativeIslandsAndReleaseRestoresThem`。
- 组合触发条件是「元素自身变换/透明度/效果/遮罩/3D，或祖先透明度/效果/遮罩/3D/旋转或斜切」——祖先的轴对齐平移/缩放会被 `AbsoluteBounds` 吸收，不触发快照。全量转位图后，子 HWND 的平移/缩放走位图而不是活体摆放。
- `WS_EX_COMPOSITED` 下透明底色的原生控件会变成系统控件色：托管期间 `NativeElement` 把透明 `BackColor` 换成“表面底色”（自身/最近祖先的 `Background`，其次宿主 `BackColor`，最后主题），摘下时还原调用方的值；快照/代理也取同一色。回归：`LiveTransparentControlTakesTheVisualBackgroundAndRestoresIt`、`SnapshotOfATransparentControlUsesTheAncestorBackground`。
- 快照位图必须先铺表面底色：`DrawToBitmap` 不会为透明区域写像素，新位图的黑色会留在那里；`CaptureSnapshot` 先 `Clear` 成解析出的背景色，`OnRender` 再在同样的矩形上铺一层。回归：`SnapshotOfATransparentControlUsesTheAncestorBackground`。
- 自动快照只在合成需求变化时标脏：`UpdateCompositionMode` 每帧从 `OnRender` 调用；无条件 `InvalidateVisual` 会让“绘制→标脏→绘制”自持成忙循环（有头探针实测窗口不退出）。与 `RequiresSnapshotComposition` 相同就直接返回。回归：`OpacityMovesALiveIslandToTheSnapshotPath`、`TransformMovesALiveIslandToTheSnapshotPath`。
- `NativeSnapshotProxy` 必须 `WS_EX_NOACTIVATE` + `WM_MOUSEACTIVATE` 返回 `MA_NOACTIVATE`（缺它时代理激活会让宿主标题栏/边缘变白）；代理底色用原生控件 `BackColor`，不要用洋红，`PrintWindow` 会把它带进快照。依据：`VisualHost` 的 `WS_EX_COMPOSITED` 行为与 `NativeSnapshotProxy` 注释。
- 原生 TextBox 不支持透明背景：`TextBox.ApplyNativeProperties` 通过 `ResolveNativeBackground` 取自身或最近不透明祖先的颜色（兜底 `Theme.Current.ControlBackground`）。把视觉层的 `Transparent` 直接写进 `_editor.BackColor` 会抛 `ArgumentException: 控件不支持透明的背景色`。回归：`TextBox_TransparentBackgroundFallsBackToTheNearestOpaqueAncestor`。
- `NativeElement`/`NativeControlHost` 是 airspace 岛：子 HWND 永远浮在视觉树之上；活体 HWND 拒绝 `WS_EX_LAYERED` 与仿射变换，`Opacity`/`Transform` 只能走 `IsSnapshot`；弹层靠窗区域挖洞覆盖它。`Content` 的嵌套表面同样受岛边界约束。
- MTA 线程上的宿主不注册 OLE 拖放：`VisualHost` 只在 STA 设置 `AllowDrop`；MTA 宿主仍能创建句柄与渲染，只是没有原生拖放。回归：`AnMtaThreadCanCreateTheSurfaceHandle`。

## 输入与焦点

- 禁用控件的悬停链不能清空祖先：指针停在禁用控件上时，`VisualHost` 用 `ResolveHoverTarget` 沿父链找最近启用祖先，而不是把整条悬停链清空；后者会合成一次假的根 `PointerExited`，宿主据此取消正在进行的框选/工具拖拽（`WinForms` Full Demo 划过 Controller 的禁用 Run 按钮即触发）。回归：`HoverOverADisabledChild_KeepsTheSurfaceHovered`。
- 点不可聚焦区域要让焦点退出：`ProcessPointerDown` 找不到可聚焦祖先时，若目标不在当前焦点子树且不在 `VisualPopup` 里就 `FocusElement(null)`；缺这一句时点卡片/面板不会退出输入框。回归：`ClickingANonFocusableAreaOutsideTheFieldClearsFocus`。

## 布局与渲染

- **`Grid` 先按轨道量、再按格子收紧**：`Grid.ResolveTracks` 第一遍 Auto 轨道沿该轴不设限（`int.MaxValue`，容器可用尺寸达到 `UnboundedMeasureProbe / 2` 时按不设限处理），像素轨道按像素量；星号轨道在不设限（`int.MaxValue` 或 `ScrollContentPresenter` 的 `100_000` 横向探针）下像 Auto 一样取内容尺寸，有限宽下平分剩余；轨道尺寸定下后，跨星号轨道的子项按分到的格子再量一次。少第二遍时 `ScrollViewer` 会把内容算成整格宽，安排进窄轨道后右对齐内容被推出裁剪区，槽位锚点也落在裁剪区外。回归：`Grid_MeasuresAChildInsideItsFixedTrack`、`Grid_AutoRowMeasuresANestedStarGridAtItsContentHeight`、`ScrollViewer_ShowsHorizontalBarForWideContentInAStarGrid`。
- **`ScrollContentPresenter` 宽按视口、纵向不设限量内容**：横向滚动用 `100_000` 探针，面板按 `UnboundedMeasureProbe` 当不设限（`Grid` 星号轨道按内容尺寸）；回填探针宽的面板（虚拟列表）退回视口宽重测，避免把 `int.MaxValue` 宽吃进虚拟列表算术。纵向不设限才能让列表报告完整 extent。回归：`VirtualizingListBox_RealizesOnlyVisibleRowsAndFollowsTheScrollOffset`、`ScrollViewer_MeasuresStarContentAtItsNaturalHeight`。
- **DataContext 绑定的源是父级上下文**：`VisualBindingExpression` 对 `DataContext` 目标的绑定取 `ParentElement.DataContext`，并同时订阅父级的 DataContext 变化与目标的 `ParentChanged`；父上下文/父级变化后重新解析源，复用视图的本地 DataContext 绑定才不会停在旧值。回归：`DataContextBinding_FollowsTheParentContext`、`NestedBinding_ReadsTheInheritedContextWhenTheSubtreeIsAttached`。
- **重绘脏区按本地矩形变换**：`InvalidateVisual` 取 `GetInvalidationBounds()`（元素可覆写成实际绘制区）经 `PointToSurface` 变成表面包围盒，祖先有 `Transform` 时也不整面重画；位图缓存祖先存在时整面重画，`Effect`/`OpacityMask`/3D 按外扩边距画局部。`Visual.RenderDamage` 只对局部脏区裁剪不相交子树，位图缓存/Effect 不裁。
- **局部重绘的裁剪区要外扩 1 个逻辑单位**：`OnPaint` 先用 `BackColor` 铺脏区，`RenderPhysical` 再把物理脏区转成逻辑裁剪；DPI/GDI+ 取整会让脏区最后一列/行没被视觉树覆盖，拖动时留下一条宿主底色的 1px 竖线。`RenderPhysical` 把逻辑裁剪 `Inflate(1,1)`。`Slider` 会被水平栈拉伸到整列高，整列失效会把这条缝拉满高度；它的 `GetInvalidationBounds` 只报中间轨道带。
- **子元素实际尺寸变化自动反映到 extent/条**：内容 `Width/Height` 或 desired 改变后，presenter 重测并更新 extent/viewport，条的最大值随之变化；工作流把世界范围写进 `PART_Canvas.Width/Height`，条仍由控件层测量驱动，相机只决定子元素该多大。回归：`ScrollViewer_FollowsChildSizeChanges`。
- **`ScrollViewer` 的 desired 要回到 presenter 的内容尺寸**：默认模板的 `Grid` 有星号轨道，会按可用尺寸铺满；`ScrollViewer.MeasureOverride` 必须返回 presenter 的 desired（+ Padding）；返回整个可用尺寸时，放进 ComboBox 下拉弹层/StackPanel 的 Auto 尺寸会把整条可用宽度占掉。回归：`ComboBox_OutsidePressClosesAndFocusesTheClickedElement`。
- **布局期间的新失效不能被本轮结尾吞掉**：`VisualHost.EnsureLayoutCore` 在进入时置 `_layoutValid = true`，结束时不写 true；measure/arrange 里触发的 `InvalidateMeasure` 会把它留成 false，下一帧再排。滚动条第一次算出范围就是在 presenter 的 Arrange 里改 `Visibility`，少了这条会永远错过第二次测量。回归：`ScrollViewer_AutoBarsSettleAfterTheFirstLayout`。
- **`DockPanel` 顶部子项要显式高度**：没有 `RowDefinitions` 的 `Grid` 默认一行星号，会吃掉全部可用高度。
- **`DataGrid` 表头先画、行后画**：滚动偏移不是行高整数倍时首行会越过 `_bodyTop`，行文字与选中色盖到表头上；`DrawRows`/`DrawDropIndicator` 必须裁到 `_bodyTop.._bodyBottom`。回归：`ScrollingAPartialRowKeepsItUnderTheHeader`。
- **Z 序缓冲不能跨渲染重入复用**：`ContainerVisual` 的 `_zOrder` 是每帧复用的列表；子项绘制期间对同一容器做命中（或其它重入）会清空它，外层 `foreach` 随即抛 `Collection was modified`。`BeginZOrder`/`EndZOrder` 在重入层改用独立列表，正常情况下仍然零分配。回归：`AReentrantHitTestDuringAChildRenderDoesNotBreakTheWalk`。

## 文本输入

- **插入符按字形推进定位**：TextBox 的文字绘制与前缀测量使用 `VisualText.DrawTight`/`MeasureWidthTight`（GenericTypographic）；默认 `MeasureString` 首尾各留约 1/6 em padding，插入符会停在最后一个字之后的一段空白上。回归：`TextBox_CaretSitsAtTheEndOfTheLastCharacter`。
- **插入符默认取主题的 `Caret`**：`ThemePalette.Caret`（缺省回退 `FocusRing`）；TextBox/RichTextBox 的 `CaretBrush` 未设置时用它，Dark+/Light+ 是聚焦色，Gallery 的 Midnight 自定义主题是青色 `#FF4CC9F0`。回归：`TextBox_UsesTheThemeCaretByDefault`。
- **Ins 切换覆盖模式**：`IsOverwriteMode`（Insert 键切换）在视觉路径画方块插入符并覆盖后续字符，换行仍插入；方块按 `CaretBlockOpacity`（默认 0.35）半透明填充，并描 1px 实色边，字符仍可见。原生岛沿用系统的插入行为。回归：`TextBox_InsertKeyTogglesOverwriteMode`、`TextBox_OverwriteReplacesTheNextCharacter`、`TextBox_OverwriteModeDrawsABlockCaret`。
- **Backspace 不能在 `Text` 变更后再自减**：`Text` 的变更回调会 `ClampSelection` 把行尾光标夹到新长度；先算 `removeAt` 再删、删除后用 `removeAt` 赋回光标。先删再减的顺序在行尾删除会多退一格。回归：`TextBox_DeleteAndBackspaceKeepTheCaretAcrossModes`。
- **单行文本在内容矩形里垂直居中**：`RenderEditorSurface` 用 `textTop` 偏移把单行文本、选区与插入符一起居中；多行（`AcceptsReturn`/`Wrap`）保持顶部对齐。回归：`TextBox_CentersSingleLineTextVertically`。
- **第一次点原生文本框要同步光标并补焦点**：`OnPointerPressed`/`OnPointerMoved` 在 `_nativeActive` 时调用 `SyncEditorFromVisual()`；`ShowNativeEditor` 在布局之后投递一次 `FocusNativeEditorIfNeeded`，并用 40 ms × 25 次重试与宿主 `GotFocus` 兜底（激活与焦点归还可能跨消息），`ProcessPointerDown` 先让宿主取得 WinForms 焦点。缺这步时第一次点击只打开编辑器，插入符要再点一次才出现。回归：`FirstClickPositionsTheNativeEditorCaret`、`FirstClickFocusesTheNativeEditor`。
- **`TextBox` 的选择索引可能落在文本之外**：原生编辑器同步、绑定回写与布局都会改文本；`SelectionStart`/`SelectionLength`/`CaretIndex` 夹到 `0..Text.Length`，文本修改入口先 `ClampSelection()`，替换后再按新文本长度夹一次。回归：`TypingSurvivesAnOutOfRangeSelection`。
- **密码插入符按固定单元推进**：单行密码按 `PasswordCellWidth`（`MeasureWidthTight("●")`）逐点绘制掩码，插入符/选区/命中都用同一 cell；不要用整串 `MeasureString` 定位，150% DPI 下会把 trailing bearing 算进前缀而差一格。锚点：`Src/Easel/Visuals/Controls/InteractiveControls.cs` 的 `PasswordCellWidth`、`MeasurePrefix`。

## Calendar

- **`Calendar` 不在“今天”上留标记**：只画选中日的 accent 填充。焦点环矩形或小圆点都会在换选日期后留在旧日期上，看起来像没清掉的选中框。回归：`Calendar_SelectingAnotherDayLeavesNoMarkerOnToday`。

## 自定义 chrome 失活时的系统边框

`WindowChrome` 接管非客户区后若不拦截 `WM_NCACTIVATE`，`DefWindowProc` 在窗口失活时会画出系统标题栏与浅色边框（Gallery 撕离/回坞瞬间整个窗框变白）；`ChromeSession.HandleMessage` 对无边框顶层窗口把 `WM_NCACTIVATE` 直接返回 1、不交给默认过程。原生标题栏窗口由 `VisualForm.WndProc` 在 `WM_NCACTIVATE` 时调 `NativeWindowTheme.ApplyDarkMode(this, active)`，Dark 下边框/标题恒为 `WindowBackground`、失活文字用 `MutedForeground`。回归：`BorderlessChromeSwallowsNativeNonClientActivation`、`NativeWindowThemeTests.DarkFrameColorsKeepTheBorderDarkWhenInactive`。

## 视频控件

- `VideoView` 的视频必须在控件自己的 `RenderContent` 里画：`TemplatedControl` 模板化时 `RenderContent` 不自绘，模板根是子级、后画；模板里全尺寸不透明背景会盖住视频。
- 媒体用 MF Source Reader，不要用 MFPlay：本机 .NET 下 MFPlay 的 EVR 视频渲染会崩（音频-only 正常）。`Src/Easel/Visuals/Controls/VideoView.cs` 的 `Open`/`StartDecode` 只走 Source Reader。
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

## 动画与拆解

- **拆解元素会触发隐式过渡，必须抑制并最后停动画**：`VisualElement.Dispose` 开头置 `_transitionHold = true`，等样式卸载、资源与子元素释放完再 `VisualTransition.Stop(this)`。顺序反了（先 Stop 再摘样式）时，摘样式把属性写回默认值会按 `Transitions` 新起一趟过渡，计时器回调通过模板部件的 `TemplatedParent` 把已释放的控件整棵树钉到动画结束；`Easel.GcAnalysis` 的 `template-lifecycle` 每轮报 36 个存活（ComboBox 模板环形过渡），修正后泄漏为 0。回归：`AnimationSchedulingTests.DisposedControlTree_StopsTemplateTransitionsAndIsCollectible`、`DisposedElement_ReleasesItsRunningTransitionWithoutWaitingForDuration`。
- **取消的动画等待不能留续体**：`AnimationTimerWait.CancelPending` / `Dispose` 先摘堆条目再 `Interlocked.Exchange` 清 `_continuation`，调度线程排队的工作项只持有等待对象；残留续体会让已停止的动画继续钉住目标。回归：`AnimationSchedulingTests.AnimationTimerWait_CancelDropsTheContinuation`。


## 布局与脏区

- **画布局部移动的 `frameFull:false` 不能升级成 `_damageFull`**：`NotifyBoundaryLayoutInvalidated(false)` 只登记脏边界；旧/新脏区由 `RecordLocalMove`（预测新位置）和 `FlushMovedVisuals`（排版后校验）记入。`OnPaint` 必须先 `EnsureLayout`+`FlushMovedVisuals` 再取脏区，漏掉这一步时新位置落在 WinForms 失效区域外。回归：`PartialDamageLayoutTests`、`MovingANode_KeepsPaintDamageLocalInsteadOfRepaintingTheCanvas`。
- **布局边界标脏按祖先裁剪视口，不按边界自身 Bounds**：`ClipSurfaceBounds` 从客户区起逐层交祖先 `Clip`/`ClipToBounds`；未裁剪内容可能越界，按边界 Bounds 会漏画，无裁剪/空结果必须回退整面。回归：`ResizingInsideANestedCanvas_DamagesOnlyTheCanvasArea`、`ClipViewportElementLayoutChange_DamagesOnlyItsVisibleClip`。
- **显式 `GetInvalidationBounds` 是剔除契约**：无界命中控件（如连线视图）靠它在局部帧被剔除，返回值必须覆盖全部实际绘制（含 glow/外扩）；漏画时局部帧缺该范围。未覆写的无界控件仍保守整棵必画。回归：`UnboundedVisualWithExplicitDamageBounds_IsCulledOutsideThem`。


- **窗口双缓冲的脏区矩形必须覆盖整块 `e.ClipRectangle`**：`ControlStyles.OptimizedDoubleBuffer` 会把更新区的包围矩形从后缓冲整块贴回；只按多块精确脏区裁剪并铺底会留下未绘制的黑块/旧帧残影，缩放或窗口重排时最明显。改回单块 `e.ClipRectangle` 全铺底 + `RenderPhysical`，局部优化只靠裁剪视口缩小 `e.ClipRectangle`。

- **预先最大化的 Window 仍要把 XAML DIP 写入还原尺寸**：`Window.SetBoundsCore` 记录句柄创建前显式 `Width`/`Height` 写入（`WindowState` 切换不算），`OnHandleCreated` 只跳过 code-behind 显式尺寸；`ApplyDipsSize` 在非 Normal 状态先切回 Normal 写 `Size` 再恢复状态。用 `Width == _widthBeforeDips` 判断会在预先最大化时误判，还原尺寸落到默认 300×300。回归：`XamlWindowTests.MaximizedWindow_KeepsTheDipsSizeAsItsRestoreSize`。
- **源属性通知按路径过滤，重建行先释放**：`VisualBindingExpression`/`TemplateBindingExpression` 只在 `PropertyChanged.PropertyName` 命中路径段（空名或含索引器的路径全量监听）时重算目标；无关属性通知会让每次返回新集合/数组的属性重设目标并触发 `ItemsSource` 重建。`ItemsControl.ClearRealizedItems` 释放旧行视觉；重建动态面板时必须先 Dispose 再 Clear，行内主题指标与资源订阅仍持有旧子树。回归：`Binding_IgnoresUnrelatedSourcePropertyChanges`、`ItemsControl_DisposesOldItemVisualsWhenItemsSourceChanges`。
- **每帧绘制不新建 GDI+ 资源**：`NativePenPool` 按颜色/线宽/连接/端帽/虚线样式缓存描边笔（调用方不得修改返回的 Pen），`NativeBrushPool` 按颜色缓存纯色画刷；内置自绘控件通过 `XamlDrawing.RentRoundedRectangle` 复用线程内两条圆角路径（超过两条才新建），并统一用 `XamlDrawing` 的 Fill/Draw 辅助走池。`ShapeElement`、`Path`、`ScrollBar`、`Viewbox` 同样复用路径或双 `Matrix`；`ShapeVisual`/`CurveBatchVisual`/`GeometryDrawing` 经 `XamlDrawing.RentPath` 与 `Geometry.AppendPath` 写入租借路径；`Brush` 的纯色退化分支也走池。demo 的 `GridDecorator`、`FullSlotView`、`NodeSelectionOverlay` 缓存各自画笔/画刷，避免持续重绘造成原生内存锯齿。回归：`ShapeRendering_ReusesScratchPathsAndPensAcrossFrames`、`GeometryVisuals_ReuseScratchPathsAcrossFrames`、`ScrollBarDefaultChrome_ReusesArrowAndThumbPaths`、`Viewbox_ReusesTransformMatricesAcrossArranges`、`BuiltInControls_ReuseNativeDrawingWrappersAcrossFrames`。
