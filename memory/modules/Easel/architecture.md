# Easel — XAML 运行时架构

> 包：`WinForms.Easel` / `WinForms.Easel.Generator`；独立仓 Easel。
> 定位：一套视觉 XAML 后端。控件是 `VisualElement`，`VisualHost` 是唯一 HWND；不是 WPF 兼容层，没有设计器、热重载或运行时 XAML 解析器。
> 代码：运行时 `Src/Easel/`（`Primitives/`、`Visuals/`、`Visuals/Controls/`、`Theme.cs`）；生成器 `Src/Generators/Easel.Generator/`。命名空间 `Easel*`（控件 `Easel.Visuals.Controls*`，形状 `Easel.Visuals.Controls.Shapes`，共享原语 `Easel.Controls`）。
> 面向消费者的手册在 `skills/easel-build-winforms-xaml-ui/`。抽取与集成约定见 [easel-extraction.md](easel-extraction.md)；扩展路径见 [extension.md](extension.md)；实测坑见 [pitfalls.md](pitfalls.md)；控件解耦见 [decoupling.md](decoupling.md)。

## 一、运行时职责与流向

### 树、宿主与窗口

- `Visual`（`Visuals/Visual.cs`）是布局无关的视觉节点：`Bounds`（父坐标）/ `Transform` / `Opacity` / `Clip` / `ClipToBounds` / `Effect` / `OpacityMask` / `CacheAsBitmap` / `Transform3D`，通过 `RenderContent` / `RenderChildren` / `HitTestContent` 自绘与命中。`ContainerVisual` 用 `Children` 和 `Panel.ZIndex` 排序；`ShapeVisual`/`TextVisual`/`CurveBatchVisual` 是轻量装饰树类型，`DropShadowEffect` 是 `VisualEffect` 实现（`Padding` 申请额外空间，`Render` 在临时位图上合成）。
- `VisualElement : ContainerVisual, IDisposable`（`Visuals/VisualElement.cs`）加上 DP、布局、输入、焦点、样式、模板、资源链、拖放、`Transitions` 和宿主行为；它的 `RenderContent` 负责自绘背景/边框，子项随后绘制。渲染与输入属性本身都是 DP；`FontSize`/`FontFamily`/`FontWeight`/`IsEnabled` 继承，`Foreground` 以 Brush 存储并保留 Color 访问器，`TabIndex`/`IsTabStop` 参与焦点顺序。
- `VisualHost : System.Windows.Forms.Control`（`Visuals/VisualHost.cs`）是唯一顶层 HWND：拥有 `Root`（`ContainerVisual`）、`Resources`、`Styles`、`DpiScaleOverride`、`OverlayHost`、原生子级、逻辑焦点与指针捕获。根树之后绘制覆盖层，命中时覆盖层先于根树；`VisualPopup` 挂在覆盖层里，脱离根树但不受祖先 `ScrollViewer.Clip` 裁切，打开时把目标 `DataContext` 以 `Inherited` 层推给内容；模态对话框也在覆盖层里并收起原生岛。
- `VisualHost` 按 `DeviceDpi/96` 建立 `DpiScale` 并用逻辑 DIP 排版/绘制；`RenderTo(Graphics, Size)` 是恒等逻辑坐标的导出/测试路径，`RenderPhysical` 走真实客户区。DPI 感知是进程级的：WinForms 的 `DeviceDpi` 与 `WM_DPICHANGED` 只在 PerMonitorV2 下生效；`EaselApplication.IsPerMonitorV2Active()` 先查 `GetProcessDpiAwareness` 再比 `AreDpiAwarenessContextsEqual`。包内 `Src/Easel/build/WinForms.Easel.props` 默认设 `ApplicationHighDpiMode=PerMonitorV2`，其它启动方式在首个窗口前调 `EaselApplication.Initialize()`。
- `VisualForm : Form`（`Visuals/VisualForm.cs`）内部持有 dock-filled 的 `VisualHost`；`Root` 设为根元素时经 `VisualBootRoot.Wrap` 包一层 `DockPanel`，`DataContext` 转发给宿主，换根不释放调用方的根。`Window : VisualForm`（`Visuals/Window.cs`）增加 XAML 根形状：`Content`（单根）、`Title`（映射 `Text`）、`Resources`（宿主字典）；根元素上的其它 CLR 属性直接写窗口；XAML `Width`/`Height` 写 `WidthDips`/`HeightDips`（句柄创建时按 DPI 应用，code-behind 的 `Form.Width`/`Height` 是物理像素）；原生标题栏按 `Theme.EffectiveMode` 设 DWM 深/浅色；未显式设 `Icon` 的子窗口在句柄创建/显示时继承 `Owner.Icon`（`VisualForm.ApplyInheritedIcon`）。
- `WindowChrome` + `VisualTitleBar` 接管无边框标题栏：空白标题区返回 `HTCAPTION`，按钮与可聚焦元素返回 `HTCLIENT`，未最大化时 8 DIP 边缘返回对应 `HT*`；最大化按工作区。`VisualDialog` 铺 40% 遮罩（高对比 60%）和居中卡片（Surface、1px 边框、12 圆角、阴影），焦点锁在顶层对话框内、Tab 循环、Enter 主按钮、Esc 取消。
- 宿主行为契约：`IVisualHostBehavior.Attach(VisualHost)` / `Detach()` 由 `VisualElement.AddHostBehavior` / `RemoveHostBehavior` 注册；元素解析出 `Surface` 时 attach，换宿主或释放时 detach，同一实例只挂一次。`VisualHost.Post(Action)` 有句柄时 `BeginInvoke` 到 UI 线程，无句柄时同步执行。

### 布局、渲染与不变量

- `VisualElement.Measure`/`Arrange` 处理 Margin、显式尺寸、Min/Max、对齐与 `Visibility`；面板的 `MeasureOverride`/`ArrangeOverride` 只算内容。`Hidden` 占位不绘制，`Collapsed` 不测量不占位。`PropertyMetadata.AffectsMeasure/AffectsArrange/AffectsRender` 驱动失效。`InvalidateArrange` 只失效摆放，保留测量缓存；`Arrange` 在最终尺寸不变且已安排时跳过 `ArrangeOverride`；可用尺寸变化时 `Measure` 自己按 `available` 比较重测。`IsLayoutBoundary` 让内部尺寸变化只重排边界子树（边界自身尺寸由父级固定）；`InvalidateMeasure`/`InvalidateArrange` 委托给宿主收集脏边界。
- `VisualHost.EnsureLayout` 进入排版时先置 `_layoutValid = true`，结束时不写回，因此 measure/arrange 中再次触发的失效会保留到下一帧；`OnPaint` 末尾的 `FlushNativePlacements` 与 `DwmFlush` 保证岛的摆放跟父帧同帧提交。
- 重绘失效由 `VisualElement.InvalidateVisual(localBounds)` 计算：有 `CacheAsBitmap` 祖先时整面重画；没有时把本地矩形经祖先变换换算成表面包围盒，并按 `Effect.Padding`、3D 投影、`OpacityMask` 外扩。`VisualHost.RenderTo` 在根为 `VisualElement` 且目标 `Graphics` 为恒等变换时维护逻辑分辨率帧缓存：静态帧贴回、局部脏区从缓存重画、根纯平移在整像素位移且覆盖层与拖影为空时按旧帧移位+暴露条带；根自绘、失效来自子树、缓存过期无脏区或整帧失效时直接重画目标。`VisualHost.LastPaintTimestamp`/`PaintCount`/`LastPaintWasClockDriven` 记录绘制来源，`MotionScale`（默认 1）让手势帧降分辨率。
- 文本绘制统一走 `VisualText.Draw`（GDI+ `DrawString`），不用 `TextRenderer`；`TextRenderer` 直接写 HDC，不认视觉树的 world transform。`RichTextBox` 用扁平字符缓冲，每字符带 `RichTextStyle`；`TextBox` 的 `VisualText.DrawTight`/`MeasureWidthTight` 用 GenericTypographic 推进，避免首尾 padding 让插入符停偏。
- 3D 变换 `Transform3D` 家族挂在 `Visual.Transform3D` 与 `VisualElement.Transform3DProperty`；`Src/Easel/Transform3D.cs` 自带 `Matrix4x4` 与单应性 `Projection3D`，不依赖 `System.Numerics`。投影采样走 `VisualProjectionFilter.Sample`：源足迹 ≥1.1 时各向异性面积采样（每轴 1..4），≤0.9 时 Catmull-Rom，其余双线性，源矩形边缘 2×2 覆盖率；单轴 >4096px 或目标 >16M 像素退回分格仿射。`Depth <= 0` 视为正交；命中、`AbsoluteBounds` 与失效共用同一逆映射；`CacheAsBitmap` 缓存投影前的层，只改角度/深度/透明度时不重绘子树。
- 合成顺序：`Opacity`/`Effect`/`OpacityMask`/3D 通过临时位图合成子树；`OpacityMaskMode.Alpha` 取笔刷 alpha，`Luminance` 取预乘遮罩的亮度×alpha。`ContainerVisual` 的 Z 序缓冲在重入渲染时改用独立列表。

### 输入、焦点与文本

- `VisualHost` 命中测试最深元素，事件沿 `ParentElement` 冒泡；指针捕获、Enter/Leave、滚轮（含横向与 Shift）和文本输入都集中在宿主。焦点是逻辑焦点：`FocusElement` 把原生焦点留在 Host 上（原生编辑器岛已拿焦点时除外），Tab 按 `TabIndex` 稳定 DFS 在焦点链里走，禁用的容器连同子树跳过；点在不可聚焦且不在当前焦点子树的非弹层区域会清焦点。
- `TextBox`（`Visuals/Controls/InteractiveControls.cs`）自绘插入符/选区/剪贴板，默认走视觉路径（DP、模板、绑定、撤销都保留）；`UseNativeEditor=true` 时聚焦字段才用 `NativeControlHost` + 原生 `System.Windows.Forms.TextBox` 岛兜底 IME/无障碍，岛显示期间文字/插入符隐藏、选区和插入符由系统绘制。选区/插入符外观由 `SelectionBrush`/`SelectionForeground`/`CaretBrush`/`CaretThickness`/`CaretBlinkInterval` 定制；`IsOverwriteMode` 画半透明方块插入符（`CaretBlockOpacity`，默认 0.35，带 1px 实线边）；单行字段在内容矩形里垂直居中，多行顶部对齐；聚焦空字段不画占位文字。模板里的 `PART_ContentHost`（`TextBoxContentHost`）负责画字面并定位岛，岛只能在矩形上覆盖，不随视觉变换/裁剪。
- `RichTextBox` 也是 `TemplatedControl`，模板需 `PART_ContentHost`（`RichTextContentHost`，可选外层 `PART_ScrollViewer`）；其它自绘控件（`ComboBox`、`Calendar`、`DatePicker`、`TreeView`、`DataGrid`、`Menu`、`VirtualizingListBox` 等）都应用 `Template` 与模板触发器，缺失必需部件时抛出 `InvalidOperationException`。

### 内容、样式、模板与资源

- `ContentControl` 的 `ContentTemplate` 只作用于非 `VisualElement` 内容：模板创建视觉并设 `DataContext = Content`；`VisualElement` 内容直通。解析顺序：presenter 自己的 selector → 自己的 `ContentTemplate` → `TemplatedParent` 的 selector → `ContentTemplate` → 文本投影；`ContentTemplateSelector` 拿到原始 `Content`；`ContentStringFormat` 只在文本投影路径按当前文化 `string.Format`。`ContentControl.Template` 走 `VisualControlTemplate`，与内容模板是两条路。
- `VisualStyle` 是描述不是活对象：setter 写 `Style` 层、trigger 写 `StyleTrigger` 层、模板触发器写 `Template` 层（低于本地值）；`EnterAction`/`ExitAction` 在激活/失效时各跑一次；移除只清自己那两层；`BasedOn` 先应用基样式；修改已应用样式不会自动重应用。`VisualControlTemplate` 每实例一个 `VisualNameScope` 和 `TemplatedParent`（嵌套模板保留内层原本的源但继续下传）；`TargetName` 指模板部件，`GetTemplateChild<T>` 取部件。`Src/Easel/Visuals/VisualTriggerActions.cs` 提供 `TransitionAction`（单段）、`KeyFrameAnimation`、`TriggerActionGroup` 与静态门面 `VisualTransition`。动画引擎在 `Src/Easel/Animation/`：支持数值、`Point`/`Size`/`Rectangle` 家族、`Thickness`/`Padding`、`Matrix`/`Matrix4x4`、`Color`/`Brush`/`Transform3D` 与 nullable，未支持类型在启动时抛 `NotSupportedException`；显式动作/关键帧写到 `Animation` 层、收尾落 `LocalValue`、取代按 DP；`VisualElement.Transitions` 的隐式过渡收尾只摘 `Animation` 层、不落 `Local`，动画层在跑时底层写入由 `VisualElement.OnLayerValueChanged` 从当前帧改道。
- 资源查找顺序：元素 → 祖先 → `VisualHost.Resources` → `EaselApplication.Resources`；`VisualElement.Resources` 与 `VisualHost.Resources` 是普通 `ResourceDictionary`，建立前的 `{StaticResource}` 属性按父链懒解析（`VisualResourceLookup.ApplyStatic`），而 style setter / `BasedOn` / 触发动作属性 / 独立字典内部引用等 eager 读取在声明处解析、缺键即抛。`{DynamicResource}` 持续跟随可达字典的增删改，移除时清回 DP 默认值；同一目标属性上的多个资源引用按“后写接管”处理；`DynamicResource` 不能写进 `VisualStyle`/`VisualTrigger` setter 值，也不能写在 `TextBlock.Foreground` 这类 Color 访问器上。
- `EaselApplication.Resources`/`EaselApplication.Styles` 是进程级兜底：应用资源在宿主字典之后查，应用隐式样式在宿主 `Styles` 之后、主题默认之前；应用字典里无键 `<Style TargetType="T">` 按 `typeof(T)` 成为隐式样式。都应在首个窗口创建前放好。
- `DataTemplate` 的工厂由生成器填充，每次 `Create()` 建立独立的 `VisualNameScope`；`DataTemplateSelector` 接收原始项和所属 `ContentControl`，返回模板工厂；`VisualTemplateSelector` 直接返回元素，是视图池/整元素选择的接缝（`DataTemplateSelectorAdapter` 做桥接）。`ItemsControl` 的项模板走 `ItemTemplateSelector`/`ItemTemplate`/`ItemFactory`。
- `Theme` 内置 `Dark` / `Light` / `HighContrast` 三套调色板（`Src/Easel/Themes/{Dark,Light,HighContrast}Theme.xaml`），`ThemeMode.System` 解析为具体模式（Windows `AppsUseLightTheme` 与 `SystemInformation.HighContrast`）。`Theme.SyncResourceDictionary` 把当前模式资源原地同步进宿主的 `_themeResources`（画笔原地改色，不重建字典）；`Theme.Changed` 触发宿主刷新资源和重绘。默认外观在 `Src/Easel/Themes/Defaults/`，由 `DefaultStyles` 合并，`VisualElement.ResolveImplicitStyle` 在元素/祖先 `Styles` → 宿主 `Styles` → 应用 `Styles` → 应用字典的 `typeof(T)` 后回退到 `Theme.FindDefaultStyle`；默认样式按确切类型匹配。模板 chrome 读控件的 `ChromeBackground`/`ChromeBorderBrush`/`ChromeBorderThickness`/`ChromeBorderWidth`，由 `SetChromeTheme` 提供调色板回退。属性没有别名：一个概念只有一个 DP 名（`Background`/`Foreground`，不是 `BackColor`/`ForeColor`）。

### 数据上下文与绑定

- `DataContext` 是 inherited 属性：没有本地层时从 `ParentElement` 解析，视觉根没有本地值时继承 `VisualHost.DataContext`；祖先切换向无本地值的直接子级补发 `Inherited` 变更（`RaisePropertyChanged` 继续下传，不递归遍历），子树换父级时 `VisualElement.OnParentChanged` 也给自身与后代补这一跳。绑定只监听本元素的 DataContext 变化；`VisualForm`/`Window` 把 Form 的 `DataContext` 同步到宿主。树上下文的单一来源是 `DataContext`。
- `VisualBindingExpression` 支持 `OneWay`/`OneTime`/`TwoWay`/`OneWayToSource`、`Source`/`ElementName`/`RelativeSource`（`Self`/`TemplatedParent`/`FindAncestor` + `AncestorLevel`）、Converter/`ConverterCulture`/`StringFormat`/`FallbackValue`/`TargetNullValue`、`UpdateSourceTrigger`（`PropertyChanged`/`LostFocus`/`Explicit`）与 `ValidatesOnExceptions`/`DataErrors`/`NotifyDataErrors`；没有 `ValidationRule` 集合。目标是 `DataContext` 的绑定时从 `ParentElement.DataContext` 取源，并订阅父级 DataContext 变化与目标 `ParentChanged`。`x:DataType`/`x:CompileBindings` 按最近 XAML 祖先继承，生成 `CompiledBinding`（直接属性访问与 `CompiledBinding.TryGetIndex`/`CreateWriter`，非可空引用叶子用 `SkipNullWrite`）；`Source`/`ElementName`/`RelativeSource`/`TemplateBinding` 与 `DataContext` 目标仍是运行时绑定。

### 滚动、虚拟化与数据控件

- `ScrollViewer : ContentControl` 默认 `HorizontalScrollBarVisibility=Disabled`、`VerticalScrollBarVisibility=Auto`。`DefaultTemplate` 是 `Grid`：星号主格放 `ScrollContentPresenter(PART_ScrollContentPresenter)`，右列/下行各是 `Auto` 轨道放 `ScrollBar(PART_HorizontalScrollBar`/`PART_VerticalScrollBar)`，两条占用视口而不是覆盖内容；调用方 `Template` 或样式模板优先。`ScrollContentPresenter` 横向滚动用 `100_000` 探针、纵向不设限，回填探针宽的面板退回视口宽重测；裁切并偏移内容，实现 `IScrollInfo`。`ScrollBar` 的 `Maximum` 是最大偏移（`ScrollViewer` 传 extent − viewport，`DataGrid` 传范围上限），`ViewportSize` 只决定拇指长度：`track * ViewportSize / (Maximum - Minimum + ViewportSize)`。默认 chrome 条槽宽 12（拇指 8 内缩 2）、两端 12 长箭头按钮，箭头按 `SmallChange` 连发（400ms 后每 50ms），轨道按下把拇指中心跳到按下点并继续拖动；`CanContentScroll=true` 且内容是 `IScrollInfo` 时由其报告 extent/viewport/offset 驱动条与滚轮/分页；外部相机模式（`IsExternalScroll` + `SetExternalOffset`）只报范围、条的手势转成 `ScrollOffsetRequested`。
- `VirtualizingPanel` 是 abstract 引擎：子类实现 `MeasureLayout`/`BuildLayout` 返回 `VirtualizationLayoutContext`，基类负责可见窗 keep/recycle/reuse/create、池和 host 顺序；应用层可用 `VirtualizingLayoutPanel` + `IVirtualizingLayout`/`DelegateVirtualizingLayout`。具体布局有 `VirtualizingStackPanel`（`ItemExtent`/`Spacing`，固定步长）、`VirtualizingListBox : VirtualizingStackPanel`（`ItemHeight` 是 `ItemExtent` 别名，每项 `ListBoxItem` 容器，内容延迟到进入视口或读取 `Content`）、`VirtualizingWrapPanel`、`VirtualizingUniformGrid`；`VirtualizationSpatialIndex` 是二维网格哈希。
- `ItemsControl`/`ListBox` 的每源项在 `ListBox` 中保持一个 index-stable `ListBoxItem`（内容/行模板延迟到进入视口）；`ScrollViewer` 决定像素或逻辑滚动。`DataGrid` 是自绘二维表加可模板化单元格：行/表头/文本列在几何部件内自绘，Badge/Check/Progress 列通过内置模板（`DataGrid.BadgeCell`/`CheckCell`/`ProgressCell`）或列自己的 `CellTemplate`/`CellFactory` 实现可见单元格元素；行 item 是 DataContext。`Easel.Visuals.Spatial` 的 `SpatialGridHashMap<T>`/`SpatialVirtualization<T>` 用 `RectangleF` 做视口与深度查询；Easel 布局不发 bounds-changed 事件，`VisualSpatialBoundsProvider` 需显式 `Refresh()`。

### 视频与原生岛

- `VideoView : TemplatedControl`（`Src/Easel/Visuals/Controls/VideoView.cs`）：视频由控件自己的 `RenderContent` 画，模板根是子级、后画；MF Source Reader 解 H.264 为 RGB32，AAC 解 PCM 后走 WinMM `waveOut`（音频软件增益，不用 `waveOutSetVolume`）。默认模板在 `Themes/Defaults/VideoViewDefaults.xaml`：`PART_Transport` 是底部半透明 overlay（`VideoScrim`/`VideoTrack`，时间、全宽 `MediaSeekBar`、`MediaButton` 播放/±10s、扬声器图标、音量 `MediaSeekBar`，播放中空闲 2.5s 淡出，暂停时保持可见），`PART_BigPlay` 是 `MediaBigPlayButton`。拖动 `PART_Seek` 时暂停并预览目标帧，释放后保持暂停；`MediaSeekBar` 发 `SeekStarted`/`ValueChanged`/`SeekCompleted`。Source Reader 的 seek 落在目标之前的关键帧；`ShowFrameAt`（暂停预览）和 `seekFloor`（播放 seek）都要走到目标帧。
- 原生控件经 `NativeElement`（或 `native:`）进视觉树：量 `GetPreferredSize`、按 `Bounds` 摆放，仍是矩形轴对齐 HWND 岛；`Content` 由挂在原生控件上的嵌套 `VisualHost` 画在 `DisplayRectangle` 内；子级由生成器包进隐式纵向 `StackPanel`，或代码用 `element.AddNative(control)`（`Panel` 用自己的布局摆，其它元素按 `Padding` 内容区摆）。`CornerRadius` 用窗口区域圆角化；打开的弹层用 `RGN_DIFF` 从岛（以及快照输入代理）的区域挖掉矩形。元素自身出现透明度/变换/效果/遮罩/3D，或祖先出现透明度/效果/遮罩/3D/旋转斜切时，自动摘掉 HWND、把 `DrawToBitmap` 位图放进视觉管线（`IsSnapshot=true` 可强制；纯轴对齐祖先平移/缩放不触发）；有 Form 时配一个 `Opacity=1/255` 的 owned 输入代理保留真实鼠标/键盘/IME。没有 `INotifyPropertyChanged`/`XxxChanged` 的原生属性由控件显式调用 `NativePropertyBinding.NotifyChanged` 回报（不轮询）；CLR 属性绑定经 `NativePropertyBinding.For` 代理 DP，`Mode=TwoWay` 用 `TrackTwoWay` 订阅 INPC 或 `XxxChanged`。
- 原生岛的布局与窗口细节（跳过 `ArrangeOverride` 的补摆、裁剪区、手势排队、透明底色、快照背景、冻结选项）见 [pitfalls.md](pitfalls.md)。

## 二、源生成器

- `Src/Generators/Easel.Generator/` 把每个 `AdditionalFiles` 中的 `*.xaml` 编成 `private void InitializeComponent()`（普通方法，不要求/不生成 partial 声明；已存在则报 `EASEL_XAML015`）。
- `[XamlProperty]`：partial 属性 → 静态 `DependencyProperty` + CLR 包装；`[XamlAttachedProperty]`：静态 partial `GetX`/`SetX` → `RegisterAttached`；两者可用 `ChangedCallback = nameof(...)` 指向声明类型上的静态 `(IWinformsObject, DependencyPropertyChangedEventArgs)` 方法（`VisualPropertyChangedCallback`，签名不对报 `EASEL_XAMLP006`）。没有 `DefaultValue` 时写 `default(T)`；非可空引用类型必须给 `DefaultValue` 或声明可空，缺省报 `EASEL_XAMLP005`。所有 TFM（含 net45/netcoreapp3.0）按 `Nullable` 零警告构建。
- 不改写 XAML 类型名：不带前缀按 `Easel.Visuals.Controls` → `.Visuals.Controls.Shapes` → `Easel.Visuals` → `Easel.Controls` / `Easel.Controls.Shapes` / `Easel` 解析；`local:` 是调用方类型；历史 `v:` 是别名；`native:` 是内置前缀（不用写 `xmlns:native`，解析前补声明）并包成 `NativeElement<T>`：布局/附加属性写包装元素，CLR 属性与事件写原生控件。非 Easel 的非前缀类型报 `EASEL_XAML019`（Error）。
- 视觉根必须派生自 `VisualElement`（或 `Window`/`ResourceDictionary`）；单内容容器（`UserControl`/`ContentControl`/`ScrollViewer` 等有 `Content` 属性的容器）的子元素生成 `Content =`，其余 `Add`；有 `Items` 的父级写 `Items.Add`。`x:Name` 生成字段并写 `VisualElement.Name`，模板里注册进 `VisualNameScope`；显式 `Name="..."` 后写覆盖。
- 资源：标量、空元素对象（如 `<local:Selector x:Key="..." />`）、`<Style>`、`<ControlTemplate>`、`<DataTemplate>`、`<ItemsPanelTemplate>`；keyed `DataTemplate` 编成工厂存进 `Resources`，`<DataTemplate>` 也可直接作 `ItemsControl.ItemTemplate`。`{DynamicResource}` 用于视觉/附加属性，写进 Setter 值报诊断。`MergedDictionaries` 接受编译类型或内联字典，不支持文件 URI `Source`。
- 内联 `Trigger`：`<Trigger Property="IsHot" Value="True"><Trigger.Setters>…</Trigger.Setters></Trigger>`；样式触发器经 `<Style.Triggers>`。触发器可带 `<Trigger.EnterAction>` / `<Trigger.ExitAction>`，内容为 `TransitionAction`、`KeyFrameAnimation`、`TriggerActionGroup` 或派生 `VisualTriggerAction` 的自定义动作。
- 事件由生成代码原位订阅；绑定参数支持 `Path`/`Mode`/`Source`/`ElementName`/`RelativeSource`/`Converter`/`ConverterCulture`/`StringFormat`/`FallbackValue`/`TargetNullValue`/`UpdateSourceTrigger`/校验标志。诊断 ID 为 `EASEL_XAML001–024` 与 `EASEL_XAMLP001–006`；`EASEL_XAML002`（未知成员）是 Error。

## 三、能力边界与不变量

- 支持：视觉控件树、DP/附加属性、`DataContext` 继承、OneWay/TwoWay/OneTime/OneWayToSource 绑定与编译绑定、Converter/StringFormat/Fallback/TargetNull、资源与 `DynamicResource`/`StaticResource`、显式/隐式 `VisualStyle`、样式/模板触发器与 enter/exit 动作、`ControlTemplate` + `ContentPresenter`、`ContentTemplate`、`ItemsControl.ItemTemplate`、keyed `DataTemplate`、`ScrollViewer` 默认/自定义模板与 `ScrollBar` 模板部件、`VisualPopup`/`VisualMenu`、`NativeElement`（`native:`，窗区域圆角/弹层挖洞、`IsSnapshot` 快照）、`NativeControlHost`、`VirtualizingPanel`（回收式可见窗）及其 concrete 布局、`DataGridColumn.CellTemplate`/`CellFactory`、`SpatialGridHashMap`/`SpatialVirtualization`、DPI、`Theme`、3D 变换、不透明度遮罩、渐变笔刷与内置动画。模板化控件仍保留自绘兜底。
- 不支持：设计器/热重载、运行时 XAML 解析、`ValidationRule` 集合、可变行高虚拟化、树虚拟化、每条关键帧独立 `Ease`、`CommandBinding`/`InputBindings`、以原生 CLR 属性直接作绑定 DP 目标（需走 `NativePropertyBinding.For` 代理）。
- `VisualTemplateSelector` 是 item → 元素的视图池接缝（`ItemsControl` 项内容用 `DataTemplateSelector`）；`VisualStyle` 是描述不是活对象；静态资源属性懒解析、eager 读取在声明处解析；`EaselApplication` 资源/样式要在首个窗口前设置。
- 默认承载面：`ListBox`/`TreeView`/`DataGrid`/`Calendar` 与 `VisualMenu` 工具条的兜底样式不画承载背景/边框，`VisualContextMenu` 弹层保留 `SurfaceAlt`/`Border`；模板 chrome 从控件 `Chrome*` 属性取，部件角色色由控件 DP 供给；详见 [decoupling.md](decoupling.md)。

## 四、验证

```bash
dotnet test Src/Test/Unit/Easel.Test/Easel.Test.csproj
```

视觉测试多数只经 `VisualHost.RenderTo` 与 `ProcessPointer*`，不必 `Show()`。行为依据与回归坑见 [pitfalls.md](pitfalls.md)。
