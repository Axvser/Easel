# Examples — 扩展路径

## 新增一张 Gallery 卡片

1. 选组：组名必须在 `Examples/XamlGallery/Demo/Catalog/GalleryTaxonomy.cs` 的 `Order` 里；新组或新分区先改这张表，再改 `CardCatalog.Create` 的工厂顺序。
2. 在 `Examples/XamlGallery/Demo/Catalog/Cards/` 的对应工厂里加卡片：多数工厂的 helper 是 `Card(id, group, title, summary, usage, factory)`，`ScenarioCards` 的 `group` 缺省 `"Applications"`，`IndustrialScenarioCards` 固定 `"Industrial"`；视图放 `Examples/XamlGallery/Demo/Views/Cards/`（应用页）或 `Examples/XamlGallery/Demo/Views/Industrial/`（工业页）。
3. 视图根用 `ThemedStackPanel`/`ThemedDockPanel`/`ThemedGrid`/`ThemedBorder`/`ThemedUserControl`/`ThemedWrapPanel`（基类先填主题与渐变 `Resources`）；需要绑定的页面先设 `DataContext` 再 `InitializeComponent`，绑定才能在首帧解析。
4. 实时页面由 view 持有 WinForms `Timer`，`Dispose` 里停表；图表几何用 `PointF[]` 或 SVG 字符串绑定，不要在 `OnRender` 里另存状态。

## 新增一个工业控件

1. 自绘：继承 `VisualElement`，DP 用 `DependencyProperty.Register(..., new PropertyMetadata(...) { AffectsRender = true })`；`OnRender(Graphics)` 只画自己，值变了只失效自身。
2. 复合：`XAML UserControl` + code-behind；DP 要能在 XAML 里赋值或被绑定。
3. 同步四处注册：`Examples/IndustrialWorkbench/Demo/Controls/<Name>.cs`、`Examples/IndustrialWorkbench/Demo/Views/Controls/<Name>View.xaml(.cs)`、`Examples/IndustrialWorkbench/Demo/ViewModels/ControlCatalog.cs` 的条目、`Examples/IndustrialWorkbench/Demo/Views/OverviewView.xaml` 的控件墙（若首页要展示）。
4. 可交互控件把值写回 ViewModel（`Mode=TwoWay` 或 `Toggled` / `Acknowledged` 事件）；写回后仿真才能看到用户输入。

## 新增一个可拆出/回坞的面板

1. 页面持有槽位（`Border`/`Grid`）与面板根；拖出时 `DockSlot.Child = null`，再设 `Window.Content = 面板`（`Window` 是 `VisualForm` 的 XAML 窗口基类）。
2. 拖动超过阈值时立即建窗：先按 `headerLocal` 把窗口放到指针下，调用 `source.CancelPointerGesture()` 取消旧宿主捕获，再 `window.Surface.AdoptPointerGesture(screenPoint, MouseButtons.Left)`；新宿主补一次按下并继续接收移动/抬起。
3. 回坞时先 `panel.ParentElement?.RemoveChild(panel)`（窗口的 `VisualBootRoot.Wrap` 包装），再 `window.Content = null`，最后 `DockSlot.Child = panel`。回坞发生在浮动窗口自己的 `PointerReleased` 里：先 `Hide()`，用 `BeginInvoke` 推迟 `Close/Dispose`，不在该宿主的事件里销毁宿主。
4. 新 `Window` 的 `DataContext` 在 `Content` 之前设成页面 VM；`Owner` 指向宿主窗口；卡片 `Dispose` 时关闭窗口。

## 原生控件场景

1. 老 WinForms 控件不改写：XAML 用 `<native:…>`（布局属性落在 `NativeElement` 包装上），代码创建用 `NativeControlHost.Child`。
2. 新 Easel 视觉内容放原生容器的 `Content`（如 `native:GroupBox` 里的 StackPanel/ProgressBar）；原生事件只写数据源/DataContext，视觉绑定照常刷新。
3. `IsSnapshot` 只用于确实需要 opacity/transform/clip 且能接受失去活体输入/IME 的原生岛；`ScrollViewer` 会自动重摆活体岛，自定义平移/相机宿主在移动内容后调用 `Surface.RefreshNativePlacements()`。

## 新增一个虚拟化布局

1. **先直接选 concrete**：一维固定步长用 `VirtualizingStackPanel`（`ItemExtent`/`Orientation`/`Spacing`），可选用 `VirtualizingListBox`；二维用 `VirtualizingWrapPanel` / `VirtualizingUniformGrid`。应用层自定义放置规则用 `VirtualizingLayoutPanel` + `IVirtualizingLayout`（或 `DelegateVirtualizingLayout`），不重写 `BuildLayout`；只有要发布一个新的可复用布局算法才继承 abstract `VirtualizingPanel`。
2. 继承时实现 `MeasureLayout(availableSize)` 与 `BuildLayout(VirtualizationLayoutRequest)`，返回 `VirtualizationLayoutContext`：`Items` 是 visible + overscan 的 `VirtualizationItemLayout`（文档坐标、row-major/自定义 `Order`），`Extent` 是完整尺寸，`OffsetX/Y` 是当前偏移。`ArrangeItem` 默认按 bounds 摆；own-scroll 时基类减 offset。
3. 1D 固定 extent 用除法算可见区间（O(1)）；二维/任意 bounds 用 `VirtualizationSpatialIndex`（grid hash，查询返回格级候选，需自己精确相交），或行带算术（Wrap/UniformGrid 当前做法，O(visible)）。
4. 源替换、模板/工厂替换、池和 `DataContext` 的生命周期由基类负责；不要在子类里缓存 index→visual 的旧 map。回收钩子 `RecycleItem` 默认清 DataContext，`BindRecycledItem` 重新写。
5. 选择/keyboard/hover 放在 `VirtualizingListBox` 这类子类，不要塞进布局基类；`Items` 语义是窗口，不是源 1:1。

## 官方做法 vs 看着能编译的捷径

- 卡片分组与顺序只改 `GalleryTaxonomy` / `CardCatalog`，不在 shell 里排序。
- 新组的卡片没登记 Taxonomy 不会报错，只会静默落到 Easel native 末尾 —— 新增组时最容易漏的一处。
- Gallery 的工业页是整页场景示例；可复用控件放 `Examples/IndustrialWorkbench/Demo/Controls`，两边不要互相引用。
- 两个示例项目都引用 `Src/Easel` 源码；Debug 另加生成器的 Analyzer `ProjectReference`，Release 经 Easel 的生成器包取得 analyzer。若把生成器 `ProjectReference` 设为无条件，Release 会同时从项目与 Easel 的包引用取得 analyzer，XAML 类生成两份 `InitializeComponent`。
