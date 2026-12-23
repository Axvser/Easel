# 控件解耦

## 机制

- 默认外观：`Src/Easel/Themes/Defaults/<Family>Defaults.xaml` 按族提供隐式 `Style`，由 `DefaultStyles` 合并；`VisualElement.ResolveImplicitStyle` 在元素/祖先 `Styles` 与 `Surface.Styles` 之后回退到 `Theme.FindDefaultStyle`。默认样式按**确切类型**匹配，派生类型要自己的样式或 `BasedOn`。
- 默认承载面：`ListBox`/`TreeView`/`DataGrid`/`Calendar` 与 `VisualMenu` 工具条的兜底样式不画承载背景/边框，宿主自备表面；状态行、焦点环、表头、单元格、菜单行与内容绘制保留，`ItemsControl` 与纯容器本就透明。`DataGrid` 是混合体（仅分区模板，外层无本地表面），`Calendar` 模板优先、自绘兜底且两条路径都透明；`ListBox`/`TreeView` 表面归模板。`VisualContextMenu` 弹层保留 `SurfaceAlt`/`Border`：浮层没有宿主可依托，子菜单是内部实例、只共享模板，不能靠父级 `Background` 透传。`SurfaceAlt` 仍是调色板角色。矩阵见 `skills/easel-build-winforms-xaml-ui/references/default-style-audit.md`。
- 模板取色：`VisualHost` 自带 `_themeResources` 并并入 `Resources`；`RefreshThemeResources` 调 `Theme.SyncResourceDictionary` 原地同步 `Theme.EffectiveMode` 的画笔颜色与非画笔值（共享画笔不改实例，只改颜色），装饰部件用 `DynamicResource` 取主题键。模板 chrome 例外，绑控件上的 `Chrome*`。
- **模板 chrome 从控件取**：`VisualElement.ChromeBackground`/`ChromeBorderBrush`/`ChromeBorderThickness`/`ChromeBorderWidth` 是有效属性，默认模板以 `TemplateBinding Chrome*` 绘制；`SetChromeTheme` 给调色板回退。`TemplatedControl.RenderContent` 有模板时不画基类 chrome，`ContentControl` 仍画，`DataGrid` 只按分区画。锚点 `Src/Easel/Visuals/VisualElement.cs`（`SetChromeTheme`）与 `Src/Easel/Visuals/Controls/ButtonBase.cs`（`TemplatedControl.RenderContent`）。
- **部件角色色在控件上**：Range/ScrollBar/TabItem/Headered 的轨道、填充、拇指、聚焦环与表头前景由控件 DP 供给（如 `TrackBrush`/`FillBrush`/`ThumbBrush`/`FocusRingBrush`/`HeaderForeground`/`SelectionLineBrush`），模板只对它们 `TemplateBinding`，不写调色板字面量。
- **元素级过渡**：`VisualElement.Transitions` 列出的 DP 在变更时从旧值插到新值，写到 `Animation` 层；收尾只摘层、不落 `Local`，触发/样式层的终值随后显出。动画层在跑时，底层写入由 `VisualElement.OnLayerValueChanged` 从当前帧改道；`TryStartImplicitTransition` 在 `AnimationScheduler.IsActive` 为真时跳过。锚点 `Src/Easel/Visuals/VisualElement.cs`（`Transitions`/`OnLayerValueChanged`）与 `Src/Easel/Visuals/VisualTriggerActions.cs`（`AnimateFrom`）。
- `TemplatedControl.DefaultTemplate` 是代码兜底，顺序 `Template` > 样式模板 > `DefaultTemplate`；`TemplatedControl.IsFocusVisible` 由 `VisualElement.OnFocusVisibleChanged` 同步。
- 部件：`GetTemplateChild<T>` + `PART_*`；装饰部件设 `IsHitTestVisible=False` 只跳过自己的内容命中，子元素仍可命中。
- **模板触发器**：Setter 必须放在 `<Trigger.Setters>`（或 `<Setters>`）下；触发器写 `Template` 层，低于本地值，部件不能同时写会被触发器驱动的本地 `Opacity`/`Visibility`。成对 True/False 触发器或 `Style.Setters` 提供初始态。
- **嵌套模板**：`InitializeTemplateContent`（普通控件模板）与 `SetTemplatedParentRecursive`（嵌套模板）只在 `TemplatedParent` 为空或相同时赋值，但继续递归；内层控件的模板部件保持自己的源，嵌在部件内容区里的外层部件仍拿到外层控件。简单的“遇到不同父级就返回”会漏掉 ScrollViewer 内容区里的部件（RichTextBox 不画）。
- `TemplateBinding` 读 `Color` 型 CLR 属性时，未设置的 DP 给出 `Color.Empty`；绑定层按无值清回目标默认。`DynamicResource` 不能用于 `VisualSetter.Value`，也不能写在 `TextBlock.Foreground` 这类 Color 访问器上；用 `TemplateBinding`、模板部件或 `Path.Fill`。
- 数据列表的项外观在容器：`ListBox.Items`/`VirtualizingListBox.Items` 暴露 `ListBoxItem` 容器；取 ItemTemplate 根用 `((ListBoxItem)Items[i]).Content`。

## 性能边界

- Range 控件的值变化只重摆 `PART_Fill`/`PART_Thumb` 并 `InvalidateVisual`，不能再 `InvalidateArrange` 整页；回归 `LayoutRegressionTests`。
- ComboBox 在 Arrange 时把弹层子元素的 `MaxWidth` 收口到自身宽度；ListBox/ItemsControl 默认外壳会想要整块可用宽度。
- GridSplitter 尺寸没有实际变化时不触发布局。
- 主题切换原地修改共享画笔颜色，不清空/重建主题字典；`Theme.CreateResourceDictionary` 必须克隆画笔（共享会污染静态主题）。`ResourceBinding` 只订阅元素/链根/表面/命中来源的字典，但父链的 `ParentChanged` 仍要逐个监听（模板部件随后才挂到弹层/列表）。
- `ColorBrush` 链接源 `SolidColorBrush`：StaticResource 的 Foreground 被 DP 强转后仍跟随主题画笔变色；Dark/Light 的排版样式不写 `Foreground`（Body 用控件默认，Caption 用 `Opacity=0.65`），HighContrast 为保对比显式写 `Text`/`Muted`。模板排版样式不要依赖静态颜色；依赖静态颜色会让主题切换冻住旧画笔。
- Gallery 不重建 shell：每个视图克隆并跟踪主题字典，`GalleryTheme.RefreshPalette` 原地改色；inspector 的标签直接持有 shell 主题源画笔，不重建；只有构造期捕获 `Theme.Current` 的 `DynamicResourceCard`/`CompositionLabView` preview 重建；`GridSplitter` 按 `Theme.Current` 自绘底色；圆角/控件高度等度量由 `SetThemeMetric` 跟随主题。副屏实测 Dark→Light **0.8ms**。
- 基准 `Src/Test/Performance/Easel.Benchmarks`（严格 runner，JSON/budget）：1200×800、1× DPI，页面含 200 行 ListBox + 20 Button + 8 TextBox + 6 Slider + 5 ProgressBar + ComboBox + 30 属性行；场景 `slider-value` / `splitter-resize` / `full-frame` / `theme-toggle` / `build-page` / `theme-rebuild`，可 `--baseline` 比较并设 budget。
- `build-page` 的主要成本是模板实例化与 index-stable 列表容器：ListBox 保留 200 个容器，只 attach 视口窗口与可见行模板。快路径：全帧按 `Graphics.IsVisible` 剔除、恒等变换子树用托管偏移做脏区剔除、纯布局节点跳过 GDI+ 状态栈、主题画笔原地改色+直接整帧绘制、Range 默认模板单 chrome 一次绘制；行实例复用、BindingPath 缓存、DP 单层内联、Grid 轨道复用、模板单遍遍历、惰性行模板+视口窗口。

### 真机交互链路（副屏 SendInput 探针）

- **继承属性只能通知直接子级**：`NotifyDataContextDescendants` 里 `RaisePropertyChanged` 已让子级 `OnPropertyChanged` 继续下传；再显式递归会变成 2^n。`NotifyInheritedDescendants` 同样只遍历直接子级。回归 `InheritedPropertyPropagationTests`。
- **固定宽、不换行的 TextBlock 改文本只重画**：`ShouldInvalidateMeasure` 对这类 Text 变更返回 false；缺它时 Slider 的 readout 绑定每帧触发整窗 measure。
- **`IsLayoutBoundary`**：边界内部尺寸变化只重排边界子树；边界自身尺寸必须由父级固定。Gallery 的 `PreviewScroll` 已启用。
- **`TreeView.Reveal` 只在展开状态/可视行变化时 Rebuild**；Gallery 选中期间抑制 `SelectedItem` 回传，避免每页构建两次。
- **Shell splitter**：`ScrollContentPresenter` 的无界探针 100000 会让 TreeView 模板根在无界/有界之间来回测；`Grid.ArrangeOverride` 在内容尺寸变化时按 `RedistributeStars`/重跑 `ResolveTracks`；`DockPanel` measure/arrange 用同一剩余空间；布局期间 ScrollViewer 滚动条失效不排第二帧（`VisualHost.InvalidatePaint` 在 `_layoutInProgress && _paintingFullDamage` 时返回）。
- **Gallery 昂贵页面**：旧卡销毁延后一帧（`DeferDispose` + `surface.Post(FlushPendingDisposals)`）、inspector 行按 editor kind 复用、视频页在首帧后由 MF Source Reader 后台解码。
- **密码插入符**：单行密码按固定 `PasswordCellWidth` 逐点绘制掩码，插入符/选区/命中都用同一 cell；不要用整串 `MeasureString`/`DrawString` 定位，150% DPI 下会把 trailing bearing 算进前缀而差一格。
- **RadioButton 再次点击取消**：`ActivateFromInput` 在已选中时写 `false`；同组互斥仍只在写 `true` 时清理。回归 `RadioButton_ActivationTogglesOffOnASecondClick`。
- **快照输入代理**：`NativeSnapshotProxy` 必须 `WS_EX_NOACTIVATE` + `WM_MOUSEACTIVATE` 返回 `MA_NOACTIVATE`（缺它时代理激活会让宿主标题栏/边缘变白）；代理底色用原生控件 `BackColor`，不要用洋红，`PrintWindow` 会把它带进快照。

### 构建与依赖

- Gallery 的 MVVM 在 `Examples/XamlGallery/Demo/Mvvm/DemoMvvm.cs`，不引用 `VeloxDev.Core`/`VeloxDev.Core.Generator` 或任何 VeloxDev 包；Gallery 只保留对 Easel 源码与生成器项目的内部引用。
- Demo 的生成器 `ProjectReference` 只在 Debug 生效；Release 通过 Easel 传递的 `WinForms.Easel.Generator` 包解析，缺它 XAML 类会生成两份 `InitializeComponent`。
- `Directory.Build.props` 的 `NuGetAudit=false` 仅用于离线环境，不改变包解析。
- **GC 分析**：`Src/Test/GcAnalysis` 独立控制台（只引用运行时，不引用 Demo/单元测试/基准）；场景 `host-lifecycle`/`page-build`/`template-lifecycle`/`binding-lifecycle`/`theme-switch`/`list-window`。测量轮禁 tracker，泄漏轮用 WeakReference，强制全回收后存活即泄漏；输出 allocation median/min/max、Gen0/1/2、pause、retained 与 baseline 比较。命令与退出码见 README。
- **ListBox 内容延迟**：每源项仍有一个 index-stable `ListBoxItem`，但 `Content` 由工厂延迟到行进入视口/应用模板/读取 Content；ComboBox 弹出列表关闭该延迟（闭合测量与提交依赖内容）。

## 已接管的控件

默认模板/样式按族放在 `Src/Easel/Themes/Defaults/`（按钮、文本输入、ComboBox、容器、Range、Items、DataGrid、Calendar、Menu、Misc（ScrollBar/HeaderedContentControl/DropZone）、MediaSeekBar、MediaButton、VideoView）；由 `Themes/DefaultStyles.xaml` 合并。模板化控件仍保留自绘路径作为无模板兜底；`CaptionButton`/`DialogButton` 用显式空样式退出默认 Button 模板。

## 剩余边界

- `DataGrid`：行/表头仍由网格在几何部件内自绘；按键控单元格模板已接管 Badge/Check/Progress，文本列保留自绘。
- `VisualContextMenu` 自带模板引擎，不是 `TemplatedControl`（`VisualPopup` 派生）。
- `CalendarItem` 的 42 个日格是代码创建的 `CalendarDayCell`，不是逐格模板；导航箭头是装饰零件。`DatePicker.IsDropDownOpen` 仍是普通 CLR 属性，模板触发器读不到。
- `ComboBox` 可编辑态把 `Placeholder` 同步到编辑器占位属性，编辑提交/关闭行为在控件里；`ScrollBar` 默认样式故意不声明模板拇指/重复按钮（命中与保留角行为在引擎里）；`DropZoneChrome` 用代码画虚线。
- `DynamicResource` 仍不能写进 `VisualStyle`/`VisualTrigger` setter 值。
