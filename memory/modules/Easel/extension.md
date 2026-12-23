# Easel — 扩展路径

> 回答「加一个视觉控件 / 属性 / 样式能力，动哪几处，按什么顺序」。架构见 [architecture.md](architecture.md)，实测坑见 [pitfalls.md](pitfalls.md)。

## 一、新增一个视觉控件

1. 在 `Src/Easel/Visuals/Controls/` 新建类，继承 `VisualElement` 或合适的派生基类（单内容继承 `ContentControl`，列表继承 `ItemsControl`，需要模板继承 `TemplatedControl`）。
2. 布局/绘制属性用 `DependencyProperty.Register`，按需标记 `AffectsMeasure`/`AffectsArrange`/`AffectsRender`；纯配置属性把 `AffectsRender` 设 `false`。
3. 覆写 `MeasureOverride`/`ArrangeOverride`/`OnRender`；绘制走 GDI+（`VisualText.Draw`），不要用 `TextRenderer`。
4. 子元素用 `Add`/`Children`；原生控件写 `<native:…>`（`NativeElement`）或在代码里用 `NativeControlHost` / `AddNative`。
5. 生成器无需登记：不带前缀的类型按 `Easel.Visuals.Controls` → `Easel.Visuals.Controls.Shapes` → `Easel.Visuals` → `Easel.Controls` → `Easel.Controls.Shapes` → `Easel` 解析。
6. 默认样式：在 `Src/Easel/Themes/Defaults/<Family>Defaults.xaml` 加隐式 `<Style TargetType="T">`，需要新族时在 `Src/Easel/Themes/DefaultStyles.xaml` 合并该字典；默认样式按确切类型匹配，派生类型要自己的样式或 `BasedOn`。
7. 测试放 `Src/Test/Unit/Easel.Test/`；Gallery 卡片放 `Examples/XamlGallery/Demo/` 并在 `Catalog/Cards/` 登记；消费者文档在 `skills/easel-build-winforms-xaml-ui/references/controls.md`。

联动：`XamlRuntime.ConvertValue`（新字面量类型）、`ThemePalette`/`Theme` 默认指标与角色 DP、`Themes/Defaults/` 样式、`skills/` 文档、Gallery 卡片。

## 二、新增一个依赖属性

- 生成器路径：`[XamlProperty(DefaultValue = ...)] public partial T X { get; set; }`。非可空引用类型必须写 `DefaultValue` 或改成可空；缺省时报 `EASEL_XAMLP005`。需要回调时加 `ChangedCallback = nameof(...)`，指向声明类型上的静态 `(IWinformsObject, DependencyPropertyChangedEventArgs)` 方法（签名不对报 `EASEL_XAMLP006`）。
- 手写路径：`DependencyProperty.Register(nameof(X), typeof(T), typeof(Owner), new PropertyMetadata(default) { AffectsMeasure/AffectsArrange/AffectsRender = ... })` + CLR 包装，包装里 `GetValue`/`SetValue`。
- 附加属性：`DependencyProperty.RegisterAttached` + 静态 `GetX`/`SetX`（生成器用 `[XamlAttachedProperty]`）；框架 owner 在 XAML 里不写前缀（`Grid.Row`），自己的 owner 写 `local:Owner.X`。
- 视觉属性值存 `IWinformsObject` 的优先级层（Animation→LocalValue→StyleTrigger→Template→Style→Inherited）；写 `SetValue(..., BindingPriority.Animation)` 可让过渡帧不被本地值覆盖。

## 三、新增一个可插拔类型

- 值转换器：实现 `IValueConverter`（或 `IParameterizedValueConverter`），在绑定上引用。
- 模板选择器：`VisualTemplateSelector` 的 `SelectTemplate(object?)` 直接返回 `VisualElement?`，用于 `ViewPool` 这类整元素接缝；`ItemsControl`/`ContentControl` 的项内容用 `DataTemplateSelector.SelectTemplate(object?, ContentControl?)` 返回 `DataTemplate`；XAML 里用空元素对象资源 `<local:Selector x:Key="..." />`。`DataTemplateSelectorAdapter` 把后者桥到前者。
- 触发器动作：内置 `TransitionAction`（单段）、`KeyFrameAnimation`（关键帧链）、`TriggerActionGroup`（按顺序）；自定义动作继承 `VisualTriggerAction` 并覆写 `Invoke(VisualElement)`，在 `<Trigger.EnterAction>`/`<Trigger.ExitAction>` 里引用。模板动作与 setter 共用 `TargetName` 部件。
- 命令：需要 `ICommand` 的交互控件继承 `ButtonBase`（`Button` 系已如此），在激活路径调用 `ExecuteCommand()`；`Command` 赋值后 `CanExecute` 驱动 `IsEnabled`（`UpdateCommandEnabled` 在拒绝时禁用、允许时恢复，作者显式设的禁用保留到命令至少拒绝一次）。
- 调度/动画：使用 `Src/Easel/Animation/` 的 `VisualTransition`、`TransitionAction`、`KeyFrameAnimation`、`TriggerActionGroup` 与 `VisualElement.Transitions`；不需要安装适配器或注册后端。`VeloxDev.Core` 的 `Transition<T>` 不加入 Easel 的动画层、触发器或绑定优先级。

## 四、视觉树与效果

- 静态装饰、大量图形/曲线用 `VisualHost` + `Visual` 树，不要给每个元素建控件。
- 新视觉类型继承 `Visual`，实现 `RenderContent`，按需覆写 `HitTestContent`；子项用 `ContainerVisual.Add`。`Bounds` 是父坐标，内容画在 `0..Width/Height`。
- 效果实现 `VisualEffect`：`Padding` 声明额外空间，`Render` 在源位图上合成；组透明度与效果由 `Visual` 统一走临时位图；`OpacityMask` 用 `OpacityMaskCompositor`。
- `Visual` 的子树挂在 `VisualPresenter.Content`（或直接作为 `VisualHost.Root`）；改 `Visual` 的绘制内容后调 `InvalidateCache()`，并让承载的 `VisualPresenter`/宿主 `InvalidateVisual()`；改 `VisualElement` 属性由 DP 自动失效。命中用 `HitTestVisual(PointF)`。
- **不要**把原生 `Control` 直接塞进 `Children`：它不参与布局且被视觉内容盖住。用 `<native:…>`/`NativeElement` 作矩形岛；原生元素里的视觉内容赋给 `Content`，由嵌套 `VisualHost` 绘制。代码里给任意元素挂原生子级用 `element.AddNative(control)`（返回包装元素，`NativeChildren` 负责删除/`Move` 排序）：`Panel` 按自己的布局摆，其它元素铺满 `Padding` 内容区。

## 五、样式、模板、资源与弹层

- 资源：`<Root.Resources>`（无前缀）放标量、空元素对象、`<Style>`、`<ControlTemplate>`、`<DataTemplate>`、`<ItemsPanelTemplate>`。查找顺序是元素 → 祖先 → `VisualHost.Resources` → `EaselApplication.Resources`；视觉属性上的 `{StaticResource}` 在父链可达时懒解析，而 style setter / `BasedOn` / 触发动作属性 / 独立字典内部引用是 eager 读取，缺键即抛。
- 工作流 tree 的选择器：tree 资源里声明 `<local:CustomTemplateSelector x:Key="WorkflowTemplateSelector" NodeTemplate="{StaticResource NodeTemplate}" ... />`；`WorkflowSurfaceBehavior.VisualTemplateSelectorKey` 默认按这个键先从 tree 根、再从 `VisualHost.Resources` 解析，显式 `VisualTemplateSelector` 优先。
- 样式：`<Style TargetType="Button">` 用 `<Style.Setters>`/`<Style.Triggers>`；有 `x:Key` 走 `Style="{StaticResource}"`，无键按 `TargetType` 隐式。
- 模板：`<ControlTemplate TargetType="ContentControl">` 必须恰好一个视觉根；`x:Name` 是部件名，`ContentPresenter` 显示 `Content`。`TemplateBinding` 绑 `TemplatedParent`；模板触发器写 `Template` 层，`TargetName` 指部件。
- 节点模板行为：根挂 `behaviors:WorkflowSlotLayoutBehavior`（`IsEnabled` / `SlotNames` / `SlotEnumeratorNames` / `CoordinateHostName`），标题行挂 `behaviors:WorkflowNodeDragBehavior`（`IsEnabled` / `CoordinateHostName`），插槽根挂 `behaviors:WorkflowSlotConnectionBehavior.IsEnabled="True"`。槽名是逗号分隔的 `x:Name`；没挂行为或没写 `IsEnabled` 就不测量、不拖动、不连接（没有部件名回退）。
- 视图物化：`PART_Canvas` 上挂 `behaviors:ViewPool.ItemsSource="{Binding Helper.VisibleItems}"` 与 `behaviors:ViewPool.TemplateSelector`（`VisualTemplateSelector`）；池给每个 item 经 selector 建一个视觉元素并设 `DataContext`，定位与绘制全在模板里。`WorkflowSurfaceBehavior` 在两项尚未被绑定时替你把 `VisibleItems` 与 tree 的选择器接上。
- 控件解耦的默认样式、`DefaultTemplate` 与迁移顺序见 [decoupling.md](decoupling.md)；模板取色靠宿主合并的主题字典，`{DynamicResource}` 直接引用主题键；模板 chrome 绑控件上的 `Chrome*` 属性。
- 自定义输入框：`<ControlTemplate TargetType="TextBox">` 里放 `TextBoxContentHost x:Name="PART_ContentHost"`（或 `PART_EditorHost`）。输入框默认就走视觉层（DP、模板、绑定、选区、撤销都可用），不会出现 HWND airspace；选中与插入符外观设 `SelectionBrush`/`SelectionForeground`/`CaretBrush`/`CaretThickness`/`CaretBlinkInterval`（`0` 常亮）；Insert 切换 `IsOverwriteMode`，视觉路径会画半透明方块插入符（`CaretBlockOpacity`，默认 0.35，带 1px 实色边）并覆盖下一个字符；单行字段的文字与插入符自动垂直居中，多行保持顶部对齐。插入符默认色取主题的 `Caret`（缺省回退 `FocusRing`），要按字段覆盖就设 `CaretBrush`。需要 IME 组合或原生无障碍 peer 时设 `UseNativeEditor="True"`，原生岛是兜底，岛显示期间选区和插入符由系统绘制。
- 弹层：`ComboBox` 直接可用；自定义 `VisualPopup` 的 `PlacementTarget` 在 code-behind 赋值（弹层是独立实例，打开时由 `PlacementTarget` 决定位置与继承上下文）。弹层内容脱离根树，只能看到自己的资源、`VisualHost.Resources` 与 `EaselApplication.Resources`。
- XAML 视图按当前主题取色：在构造函数里先把调色板写进 `Resources`（例如 `Resources["Accent"] = Theme.Current.Accent`，或继承 `Themed*` 基类调用 `GalleryTheme.Fill(Resources)`），再调 `InitializeComponent()`；视图内的 style setter/`BasedOn`/触发动作等 eager 读取在构造期解析，此时宿主主题还不可达。`{StaticResource}` 共用这本字典。

## 六、官方做法 vs 看起来能编译的捷径

| 想做的事 | 官方做法 | 错的捷径 |
| --- | --- | --- |
| 用原生控件 | 写 `<native:Foo Margin="8">`（`native` 是内置前缀，不用 xmlns）：布局属性自动路由到包装元素；代码里用 `element.AddNative(control)` | 直接 `new Foo()` 塞进 `Children` —— 不参与布局且被盖住 |
| 原生容器里放视觉内容 | `<native:GroupBox><StackPanel>…</StackPanel></native:GroupBox>`；多个原生子级自动包纵向 `StackPanel` | 把视觉子级 `Add` 到原生控件 —— 它们仍在主树里，会被 HWND 盖住 |
| 原生控件的变换/透明 | 元素自身出现透明度/变换/效果/遮罩/3D，或祖先出现透明度/效果/遮罩/3D/旋转斜切时自动转位图（`IsSnapshot="True"` 可强制；纯轴对齐祖先平移/缩放不触发）；有 Form 时 1/255 输入代理保留真实鼠标/键盘/IME（缩放重排、旋转近似） | 期待活体 HWND 接受 `WS_EX_LAYERED`/仿射变换 —— 平台拒绝 |
| 原生控件的透明底色 | 托管期间自动换成最近祖先/宿主/主题的实色（`WS_EX_COMPOSITED` 下父窗口补画不可靠），摘下还原 | 让 Label 的 `BackColor=Transparent` 直接透出父窗口 —— 合成开启后变成系统控件色 |
| 原生控件的圆角/边框 | 快照 + `CornerRadius`：位图按圆角路径裁（抗锯齿），`BorderBrush`/`BorderThickness` 画在内侧 | 期待活体圆角平滑 —— 窗区域只有开/关，原生边框在角上被切断 |
| 原生属性绑定 | `Text="{Binding Name}"` 走 `NativePropertyBinding.For` 代理 DP；`Mode=TwoWay` 用 `TrackTwoWay` 订阅 INPC 或 `XxxChanged`，两者都没有时控件显式调用 `NativePropertyBinding.NotifyChanged`（不轮询）；`LostFocus` 靠 Enter/Leave 触发逻辑焦点事件 | 把原生 CLR 属性当 DP 目标 —— 它不是 DP |
| 新增会触发重排/重绘的属性 | `DependencyProperty.Register(..., PropertyMetadata { AffectsMeasure/AffectsArrange/AffectsRender = ... })` + CLR 包装 | 写成普通 auto-property —— 改了不失效，停在旧值 |
| 绑定视图模型属性 | `element.SetBinding(Element.PropProperty, new Binding("Name") { Source = vm })`；流式用 `Bind` | 直接 `PropertyChanged +=` 手写回调 —— 失去优先级/清除/多源语义 |
| 绑定 `DataContext` 路径 | `element.DataContext = vm;` + `new Binding("Name")`，源由父级上下文继承 | 在每个元素上重复 `Binding.Source = vm` —— 失去继承上下文，换 DataContext 不跟随 |
| 给子树加隐式样式 | `root.Styles.Add(new VisualStyle { TargetType = typeof(TextBlock), ... })`；本地值仍优先 | 把颜色写进每个元素 —— 改主题只能重建整棵树 |
| 写视觉 XAML | 根与子元素不带前缀；根派生视觉类型 | 根派生 HWND 控件 —— 子元素不会进视觉树 |
| 新建完整 Easel 应用 | 安装 `WinForms.Easel.Templates` 后 `dotnet new e-app -n MyApp [--easel-version x.y.z]`：生成 csproj + `App.xaml`/`App.xaml.cs`（应用资源 + `StartupTheme`）+ `MainForm.xaml`，并执行 restore | 手写 csproj 容易漏 `AdditionalFiles` 与生成器 analyzer 的 `OutputItemType` |
| 应用级资源 / 隐式样式 | `EaselApplication.Resources`（应用字典，可合并字典）与 `EaselApplication.Styles`（代码里的 `VisualStyle` 集合）；应用字典里无键 `<Style TargetType="T">` 按 `typeof(T)` 成为隐式样式；都在第一个窗口前设置 | 在每个窗口的 `Resources`/`Styles` 里重复一份；窗口建好后再改不会重解析 |
| 新建 Easel 视图/资源 | 安装 `WinForms.Easel.Templates`：`e-usercontrol` / `e-window` / `e-resource` / `e-theme` / `e-style` / `e-controltemplate` / `e-datatemplate`，都带 `--namespace` | 手写 XAML + `x:Class` + code-behind —— 容易漏 `InitializeComponent` |
| 视觉 XAML 里用资源/样式/模板 | `<Root.Resources>` 声明 `<Style>`/`<ControlTemplate>`/keyed `<DataTemplate>`，再 `{StaticResource}` | 写 `{DynamicResource}` —— style/trigger setter 值报诊断 |
| 视觉模板里取命名部件 | `x:Name` + `GetTemplateChild<T>`，`TemplateBinding` 取 `TemplatedParent` | 把模板部件当字段 —— 每实例作用域不同 |
| 列表项模板 | `ItemsControl`/`ListBox` 用 `ItemTemplate` 或 `ItemTemplateSelector`（`DataTemplateSelector`）；`ViewPool` 用 `VisualTemplateSelector` | 把 `VisualTemplateSelector`（直接返回元素）当作数据模板塞进 `ItemsControl` —— 不会为每项新建实例 |
| 下拉/菜单 | `ComboBox`，或 `VisualPopup` 挂进覆盖层 | 把弹层放进 `ScrollViewer`/`Border` 期待它浮起来 —— 会被祖先 `Clip` 裁掉 |
| 消息/确认/输入对话框 | `DialogService.MessageAsync/ConfirmAsync/PromptAsync`（遮罩 + 卡片 + 焦点锁 + 原生岛隐藏，返回 `Task<DialogResult>`） | 用原生 `MessageBox` —— 外观与视觉树脱节，遮罩下还会露出原生岛 |
| 自定义窗口标题栏 | `VisualTitleBar` + `WindowChrome`：空白区返回 `HTCAPTION`（保留系统拖动/吸附/拖回还原），按钮与可聚焦元素返回 `HTCLIENT`，8 DIP 边缘返回 `HT*` 缩放 | 自己接管拖动 —— Aero Snap 和从最大化拖回还原会丢失 |
| 主题切换后的原生岛 | 进程启动时 `Application.SetColorMode(...)`；双色截图用 `--light` 重启 | 运行期切 `SetColorMode` 期待已建句柄的岛全部重绘 |
| 大量不交互图形/连线 | `VisualHost` + `Visual` 树，一趟绘制 | 每个元素一个控件；HWND 数量和布局成本都上去 |
| 大列表/表格虚拟化 | `VirtualizingListBox` 继承 `VirtualizingStackPanel`：统一 `ItemExtent`、可见窗、滚动回收；`ScrollViewer.CanContentScroll` 可选 | 自己维护可见区间并每步重建行 —— 基类已回收 |
| 给 DataGrid 单元格换外观 | `DataGridColumn.CellTemplate` / `CellFactory`（行 item 是 DataContext，只有可见单元格实现）；Badge/Check/Progress 列自带内置模板，文本列默认自绘 | 期待文本列所有单元格都变元素 —— 未设置的列仍自绘以保性能 |
| 大画布的视口/框选查询 | `SpatialGridHashMap<T>` + `SpatialVirtualization<T>`（`Easel.Visuals.Spatial`） | 每次全量遍历命中/框选 —— O(n) |

- 视频控件：`VideoView` 用 `Source`/`AutoPlay`；transport 外观走 `VideoView`/`MediaSeekBar`/`MediaButton`/`MediaBigPlayButton` 的隐式样式（部件可省）。拖动暂停、预览目标帧、释放保持暂停是控件行为，模板换不掉；省略 `PART_Transport` 失去自动收起，省略 `PART_Rewind`/`PART_Forward` 失去 ±10s 按钮。暂停时 transport 保持可见；`MediaSeekBar` 自带 `SeekStarted`/`SeekCompleted`，不要在外层轮询 `IsDragging`。
