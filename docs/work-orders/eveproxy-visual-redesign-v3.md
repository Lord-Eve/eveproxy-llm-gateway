# EveProxy 视觉改版施工单 · 天球仪（v3）

- 版本：v3 草案（2026-12-10），**在 v2 之上做加法**。v2（`eveproxy-visual-redesign-v2.md`，D 融合版 Baby Blue）已在 1.1.0 全部落地，本施工单不推翻它，也不取代它；v2 里的布局、令牌、交互规则继续有效，除非本文明确改写。
- 仓库：`Lord-Eve/eveproxy-llm-gateway`，基线为 `main` 上的 1.4.0（提交 `28b42be`）。下文的行号都以这个提交为准。
- 设计稿：https://claude.ai/artifact/TTB9nRGq94bV8Jk9ZuWgkd ，**以画板「A · 天球仪（推荐）」为准**。用户已于 2026-12-10 选定天球仪；画板 B、C 只作参考，不要实现。
- 设计稿是 HTML 原型，只用来定外观和节奏。目标是 WPF，按本文翻译成 XAML 和代码，不要照搬 HTML/CSS/SVG。

---

## 0. 给施工方（Claude Code）的话

1. 这是纯视觉改版：不改网关、协议、鉴权、进程生命周期、更新逻辑和设置结构（本版不新增任何设置字段）。
2. 遵守 `AGENTS.md`：界面和文档用中文，提交说明用英文；编译通过不等于完成；Win11 真实窗口验收由用户本人做，验收前不得在提交说明或 PR 里写「已完成」。
3. `MainWindow.xaml` 现有的每个 `x:Name` 保留、控件类型不变。测试按名字找的控件（`CoreCard`、`CoreOrb`、`CorePressRing`、`CoreStateLabel`、`ChannelLine`、`PulseLayer`、`ChannelTag`、`ChannelTitle`、`TotalCount`、`SuccessCount`、`FailedCount` 及其 `*Bar`、`ProviderBox` 等）尤其不能动名字和类型。
4. 新增的装饰元素一律 `IsHitTestVisible="False"`，不抢光球的单击和长按；不进入 UI 自动化树（装饰用 `Shape`/`Canvas`，不加 `AutomationProperties.Name`）。
5. 按第 9 章分 3 个 PR 交付，每个 PR 能独立运行、测试通过。会改到的测试断言见第 7 章，**改测试就在同一个 PR 里改，并在 PR 描述里写明行号和原因**。

---

## 1. 施工基线（现状，1.4.0）

| 项目 | 现状 |
| --- | --- |
| 核心卡 | `CoreCard` 380×200；左侧 `Canvas` 宽 180，光球中心在 (90, 100)。层次从下到上：`CoreHalo` / `CoreHaloFault`（170）、`CoreRing`（150 虚线圆，`StrokeDashArray="4 3"`）、`CorePressRing`（120）、`OrbBody`（100，含 `OrbOff` / `OrbFault` / `OrbDim`）、`CoreOrb`（透明按钮，接收单击和长按） |
| 持续动效 | `MotionHost`（`Motion/MotionHost.cs`，上限 30 帧）。`MainWindow.Core.cs` 第 30–33 行注册呼吸 ×2、转环 ×2；第 45 行注册丝绸光斑 ×2（5 帧）；`MainWindow.Channels.cs` 第 115、127 行注册示波器和状态灯 |
| 切页暂停 | `MainWindow.Channels.cs` 第 138 行的数组：离开第一页时这些循环 `Hold`，丝绸光斑不暂停 |
| 请求光点 | `MainWindow.Channels.cs` 约第 23–60 行，对象池复用，加到 `PulseLayer` |
| 通道色 | `ThemePalette.ChipBrush(provider)`（`ThemePalette.cs` 第 147 行），`ProviderChannelItem.ChipBrush` 绑定它 |
| 主题令牌 | `ThemePalette.cs` 第 24 行起的元组表 `("名字", 晴空 ARGB, 夜空 ARGB)` |
| 字号 | 1.2.0 定为 24、20、15、13、12、11 六档；Chakra Petch 只用于标志和计数 |
| 性能实测 | 窗口可见且服务运行时约一核 8%–11%；收进托盘或最小化后低于 1% |

---

## 2. v3 的设计原则

1. **招牌物件还是光球**，这次把它做成一台天球仪：表圈、三条轨道、六颗卫星。装饰集中在核心卡，操作区（顶栏、详情面板、表单）保持安静。
2. **加法**：新增元素叠在 v2 之上。v2 的光球渐变、光晕、呼吸、长按进度环、状态机全部保留。
3. **噪声预算从 6 个持续动效放宽到 9 个**（见第 6 章）。可点击的东西仍然一律不动。
4. **一次性仪式可以有**：启动时表圈刻度顺时针点亮一圈，只播一次。
5. 两套主题都要好看：夜空是主场，晴空用同一套结构、更低的不透明度。

---

## 3. 新增元素总览（设计尺寸）

| 元素 | 名字（新增 `x:Name`） | 位置 | 说明 |
| --- | --- | --- | --- |
| 表圈细刻度 | `BezelTicks` | 核心卡 Canvas，光球中心，刻度圈半径 78 | 60 道刻度 |
| 表圈主刻度 | `BezelMajor` | 同上 | 4 道主刻度（0、15、30、45） |
| 点亮刻度 | `BezelSweep` | 同上，叠在 `BezelTicks` 上 | 启动时一次性点亮一圈 |
| 表圈数字 | `BezelLabelTop`、`BezelLabelBottom` | 光球正上方、正下方 | `00`、`30`，等宽 11 号 |
| 外轨道 | `OrbitOuter` | 光球中心 | 椭圆 140×44，倾斜 −24°，140 秒一圈 |
| 中轨道 | 复用 `CoreRing` | 光球中心 | 由 150 正圆改为椭圆 128×60，倾斜 38°，虚线保留；继续由现有 `spinLoop` / `spinFastLoop` 驱动 |
| 内轨道 | `OrbitInner` | 光球中心 | 椭圆 116×24，倾斜 90°，24 秒一圈，反向 |
| 卫星 | `SatelliteLayer`（Canvas），子元素在代码里生成 | 各轨道上 | 每个通道一颗，颜色 = 通道色 |
| 雕刻角标 | `CoreCorners`、`ListCorners`、`DetailCorners` | 核心卡、通道列表、详情面板四角 | 自定义控件 `CornerOrnament` |
| 星野 | `StarLayer` | 窗口背景，`SilkLayer` 之上、所有面板之下 | 稀疏星点 + 3 条星座线 |
| 彗星光点 | 改造现有光点池 | `PulseLayer` | 光点下方加一段彗尾 |

**层次顺序（核心卡 Canvas，从下到上）**：`CoreHalo` → `CoreHaloFault` → `BezelTicks` → `BezelMajor` → `BezelSweep` → 表圈数字 → `OrbitOuter` → `CoreRing` → `OrbitInner` → `SatelliteLayer` 中位于光球后方的卫星 → `CorePressRing` → `OrbBody` → `SatelliteLayer` 中位于光球前方的卫星（见 5.3）→ `CoreOrb`。

---

## 4. 新增颜色令牌

加到 `ThemePalette.cs` 的元组表，`ThemePalette.Apply(bool dark)` 接口不变。

| 令牌 | 晴空浅色 | 夜空深色 | 用途 |
| --- | --- | --- | --- |
| `EpOrnament` | `0x732563EB`（600 @45%） | `0x8093C5FD`（300 @50%） | 角标线条与菱形铆点 |
| `EpTick` | `0x663B82F6`（500 @40%） | `0x80BFDBFE`（200 @50%） | 细刻度 |
| `EpTickMajor` | `0xCC1D4ED8`（700 @80%） | `0xE6DBEAFE`（100 @90%） | 主刻度、点亮刻度 |
| `EpOrbit` | `0x803B82F6`（500 @50%） | `0x8C93C5FD`（300 @55%） | 外轨道 |
| `EpOrbitSoft` | `0x5960A5FA`（400 @35%） | `0x59DBEAFE`（100 @35%） | 内轨道（中轨道继续用 `EpRing`） |
| `EpStar` | `0x5960A5FA`（400 @35%） | `0xFFDBEAFE`（100） | 星点 |
| `EpConstellation` | `0x1F3B82F6`（500 @12%） | `0x2493C5FD`（300 @14%） | 星座连线 |

- 表圈数字用现有 `EpTertiary`（已满足 4.5:1），其余新增元素都是装饰，不承载信息，不受正文对比度约束。
- 卫星颜色直接用 `ThemePalette.ChipBrush(provider)`；卫星光圈用同色 60% 不透明度，在代码里由通道色派生，不新增令牌。
- 彗尾的渐变从现有 `EpPulse` / `EpPulseFail` 派生（顶端 60% → 底端 0%），在代码里创建并 `Freeze()`。

---

## 5. 组件与 WPF 实现

### 5.1 表圈

- 三个 `Ellipse` 叠在光球中心，`Canvas.Left/Top` 让圆心落在 (90, 100)。
- **WPF 的 `Ellipse` 描边画在边界内侧**：描边中线半径 = (Width − StrokeThickness) / 2。要让刻度中线落在半径 78：
  - `BezelTicks`：`StrokeThickness="6"`，`Width = Height = 162`。
  - `BezelMajor`：`StrokeThickness="10"`，`Width = Height = 166`。
- **虚线长度以描边粗细为单位**（v2 已踩过）。周长 2π×78 ≈ 490.09 px：
  - 细刻度：490.09 / 6 ≈ 81.68 个单位，每道刻度占 81.68 / 60 ≈ 1.3614；`StrokeDashArray="0.1 1.2614"`（每道约 0.6 px 宽），`StrokeDashCap="Flat"`。
  - 主刻度：490.09 / 10 ≈ 49.01 个单位，每 15 道占 12.252；`StrokeDashArray="0.16 12.092"`（每道约 1.6 px 宽）。
  - 两圈都加 `RotateTransform Angle="-90"`，让第一道刻度落在正上方。上面的数值请在代码里按实际尺寸算一遍再写进 XAML，误差会让最后一道刻度和第一道挤在一起。
- `BezelSweep` 与 `BezelTicks` 尺寸、虚线相同，描边用 `EpTickMajor`，另设 `StrokeDashOffset` 做点亮动画：不能直接用刻度虚线做「画出来」的效果，做法是把它放进一个 `Grid`，用一个与之同心、`StrokeDashArray="{周长单位} {周长单位}"` 的扫描环作 `OpacityMask`（`VisualBrush`），动画扫描环的 `StrokeDashOffset` 从周长到 0。如果 `OpacityMask` 实测吃 CPU，退回方案：60 个短 `Line` 在代码里生成，按 13 ms 间隔依次把不透明度从 0 拉到 1（总长 800 ms）。两种做法都只在启动时播一次。
- 表圈数字：两个 `TextBlock`，`FontFamily=EpFontMono`，11 号，`EpTertiary`，`00` 的基线在光球中心上方 84 px，`30` 的顶部在中心下方 84 px，水平居中。左右两侧不放数字（会和计数区撞）。

### 5.2 三条轨道

- 每条轨道是一个 `Ellipse`（无填充），`RenderTransformOrigin="0.5,0.5"`，`RenderTransform` 是一个 `RotateTransform`，初值为倾斜角。转动就是把这个角从「倾斜角」动画到「倾斜角 + 360」（内轨道反向：到「倾斜角 − 360」）。椭圆刚性旋转即可，不需要 3D。
- `OrbitOuter`：140×44，`EpOrbit`，1 px，实线。
- `CoreRing`：改为 128×60，保留 `StrokeDashArray="4 3"` 和 `EpRing`，倾斜 38°。现有 `Spin(TimeSpan)`（`MainWindow.Core.cs` 第 90–96 行）写死了目标 `CoreRing` 和 `0 → 360`：改成 `Spin(TimeSpan turn, FrameworkElement target, double from, bool reverse = false)`，动画 `from → from ± 360`；`spinLoop` / `spinFastLoop` 的时长不变（60 秒 / 6 秒），目标见 5.3。`MainWindow.Core.cs` 里设置 `CoreRing` 不透明度和状态的代码不动。
- `OrbitInner`：116×24，`EpOrbitSoft`，0.8 px，实线，倾斜 90°。
- 新循环：`orbitOuterLoop = Motion.Register(Spin(140s, OrbitOuter, -24), OrbitOuter, frameRate: 15)`；`orbitInnerLoop = Motion.Register(Spin(24s, OrbitInner, 90, reverse: true), OrbitInner, frameRate: 20)`。两者都加进 `MainWindow.Channels.cs` 第 138 行的切页暂停数组。

### 5.3 卫星

- `SatelliteLayer` 是与轨道同心的 `Canvas`。六颗卫星分到三条轨道上，各两颗，位于椭圆长轴两端（外轨道、内轨道）或短轴两端（中轨道），跟着所在轨道一起转：实现上让每颗卫星成为对应轨道容器的子元素。也就是说，把每条轨道从单个 `Ellipse` 改成 `Canvas`（同尺寸）里放「椭圆 + 两颗卫星」，`RenderTransform` 挂在 `Canvas` 上。`CoreRing` 本身必须仍是 `Ellipse` 且保留名字，所以中轨道的结构是：外层 `Canvas x:Name="OrbitMid"`（新名字，承接转动）里放 `CoreRing` 和两颗卫星；`spinLoop` / `spinFastLoop` 的目标从 `CoreRing` 改为 `OrbitMid`。
- 分配：按 `ProviderTexts.OrderedProviders` 的默认顺序固定分配，不跟用户拖动后的顺序走（颜色跟着通道走，位置也跟着通道走）：DeepSeek、CodeBuddy → 外轨道；Grok、WorkBuddy → 中轨道；智谱清言、DeepAI Code → 内轨道。
- 外观：
  - 普通卫星：直径 6 的 `Ellipse`，填充通道色。
  - 没有账号的通道：直径 6，透明填充，1.2 px 通道色描边。
  - 当前通道：直径 9，外加一个直径 18、1 px、通道色 60% 的光圈。光圈只在服务启动中或运行中显示；已停止时当前通道只放大不加光圈。
- 前后遮挡：卫星转到光球后方时应被光球挡住。简单做法：每颗卫星按其当前角度判断在上半还是下半（椭圆上半段视为「后方」），后方的卫星放在 `OrbBody` 下面，前方的放在上面。不要每帧切换父容器；改用两份卫星（`SatelliteBack` 与 `SatelliteFront` 两个子 Canvas 各一份），用 `OpacityMask` 的上下半遮罩各显示一半。实现太重就省掉遮挡，所有卫星画在光球后面，效果可以接受。
- 更新时机：在重建 `ProviderBox` 项的同一处（`MainWindow.Channels.cs` 第 72 行附近创建 `ProviderChannelItem` 的地方）之后调用新方法 `UpdateSatellites()`，用同一份数据刷新颜色、空心与当前通道。

### 5.4 雕刻角标 `CornerOrnament`

- 新文件 `src/EveProxy/CornerOrnament.cs`：继承 `FrameworkElement`，`OnRender` 里画四个 L 形角标（每边长 12，1 px）和左上、右下两个菱形铆点（4×4 旋转 45°）。
- 依赖属性 `Brush`（`AffectsRender`），在 XAML 里绑 `{DynamicResource EpOrnament}`，切换主题自动重绘；`Inset` 默认 8。
- 放法：作为 `CoreCard`、通道列表 `Border`、详情面板 `Border` 内容的最上层（`Grid` 叠放），`IsHitTestVisible="False"`。详情面板里要放在 `ScrollViewer` 之外，角标不随内容滚动。
- 不加动画、不加 `Effect`。

### 5.5 星野 `StarLayer`

- `ShellRoot` 里紧跟 `SilkLayer` 之后的 `Canvas`，`Grid.RowSpan="4"`，`ClipToBounds="True"`，`IsHitTestVisible="False"`。
- 约 40 颗星，直径 1.6–2.4，用固定种子的伪随机在代码里生成（每次启动位置一样），`SizeChanged` 时按比例重排；避开核心卡和详情面板的中心区域，主要落在面板之间的缝隙和窗口边缘，让它们从玻璃面板背后隐约透出。
- 3 条星座线：各连 3–4 颗星的 `Polyline`，`EpConstellation`，0.8 px。
- 闪烁：只让其中 5 颗闪，共用一个故事板（不透明度 0.25 ↔ 0.9，4 秒，错开起点），`Motion.Register(..., StarLayer, frameRate: 5)`。它和丝绸光斑一样属于窗口背景，**不加入切页暂停数组**。
- 晴空浅色下整层不透明度 0.6（星点本身已是 400 @35%）。

### 5.6 彗星光点

- 现有光点池（`MainWindow.Channels.cs` 第 54–61 行）里每个光点已经是一个 14×14 的 `Grid`，内含光晕和光点两个 `Ellipse`。在这两个之后再加第三个子元素：光点下方一段长 14、宽 2、圆角 1 的 `Rectangle`（彗尾，`VerticalAlignment=Top`，向下伸出 `Grid` 之外，`Grid` 的 `ClipToBounds` 保持 false），填充是从光点颜色 60% 到 0% 的竖向渐变（失败的光点用 `EpPulseFail` 派生），在给光点上色的同一处一起换色。前两个子元素的顺序不变，测试里按下标取色的代码不受影响。
- 光点池容量、发射节奏、`min(delta, 6)`、上行时长 1.1 秒都不变。
- UiChecks 第 880–891 行按 `Grid` 取光点、按子元素读颜色；加彗尾后应仍然通过，若不通过再改断言并在 PR 描述里写明。

---

## 6. 状态与动效参数

| 状态 | 表圈 | 三条轨道 | 卫星 | 星野 |
| --- | --- | --- | --- | --- |
| 已停止 | 刻度不透明度 0.35，`BezelSweep` 隐藏 | 静止在各自倾斜角，不透明度 0.35 | 不透明度 0.45，当前通道放大、无光圈 | 正常闪烁 |
| 启动中 | `BezelSweep` 800 ms 顺时针点亮一圈（`Ease.Standard`，2026-12-13 由 `Ease.Enter` 改定，见第 11 章第 5 条），之后保持 0.5 | 中轨道 6 秒一圈（现有 `spinFastLoop`）；外、内轨道按正常速度 | 不透明度 1，当前通道光圈出现 | 同上 |
| 运行中 | 刻度 0.6，`BezelSweep` 0.5 | 外 140 秒、中 60 秒、内 24 秒（反向） | 不透明度 1，当前通道光圈 | 同上 |
| 停止中 | 800 ms 回到 0.35 | 停止转动，800 ms 淡到 0.35 | 800 ms 淡到 0.45，光圈淡出 | 同上 |
| 启动失败 | 刻度改用 `EpErrDot` @50% | 静止，描边改用 `EpErrDot` @50% | 当前通道光圈改玫红 | 同上 |

**持续动效清单**（`motion.Loops.Count(l => l.IsWanted)`）：

| 状态 | v2（现状） | v3 |
| --- | --- | --- |
| 运行中 | 6：呼吸、中环、丝绸 ×2、示波器、状态灯 | 9：+ 外轨道、内轨道、星点闪烁 |
| 已停止 | 2：丝绸 ×2（5 帧） | 3：丝绸 ×2 + 星点闪烁（都是 5 帧） |

**性能预算**

- 窗口可见、服务运行时：进程 CPU 不超过一核的 14%（现状 8%–11%），按 1.1.0 更新记录里的同一种方法测三次取平均，写进 PR 描述。
- 收进托盘或最小化：仍低于 1%（所有循环由 `MotionHost` 停掉）。
- 不新增任何 `Effect`；所有发光、光圈都用 `Ellipse` 或渐变。新增的静态几何（刻度、星点、星座线、角标）一律冻结画刷，能 `CacheMode="BitmapCache"` 的静态层（`StarLayer` 的星座线和不闪的星、表圈两圈）加上缓存。
- `SystemParameters.ClientAreaAnimation` 为 false 时：所有新循环停在静止帧（轨道停在倾斜角、刻度可见、`BezelSweep` 直接显示为终态）。

---

## 7. 必须同步修改的测试（同一 PR 内）

| 位置（`tests/EveProxy.UiChecks/Program.cs`，提交 `28b42be`） | 现断言 | v3 修改 |
| --- | --- | --- |
| 第 305–306 行 | `FrameRate == 5` 的循环正好 2 个（丝绸） | 星点闪烁也是 5 帧：改为按目标元素区分，丝绸 2 个 + 星点 1 个，三者都在窗口隐藏时等待 |
| 第 851 行 | 运行中想要的循环 `== 6` | 改为 `== 9` |
| 第 891–893 行 | 切到其他页时，非 5 帧循环全部 `Hold`，5 帧循环继续 | 逻辑不变；确认外、内轨道在 `Hold` 之列，星点闪烁不在 |
| 第 926 行 | 已停止时想要的循环 `== 2` 且都是 5 帧 | 改为 `== 3`，仍都是 5 帧 |
| 光点相关（第 880–891 行） | 按 `Grid` 和子元素下标取色 | 预计不用改；彗尾放在第三个子元素即可 |

另外新增 UiChecks 断言：

- `BezelTicks`、`BezelMajor`、`BezelSweep`、`OrbitOuter`、`OrbitMid`、`OrbitInner`、`SatelliteLayer`、`StarLayer` 都存在且 `IsHitTestVisible == false`。
- `SatelliteLayer` 里正好 6 颗卫星；切换当前通道后，放大的那颗颜色等于新通道的 `ChipBrush`。
- 光球的单击和长按命中仍然落在 `CoreOrb` 上（在光球中心和卫星经过的位置各做一次命中测试）。

E2E（`tests/EveProxy.E2E`）不按这些装饰元素查找，预计不用改；如果改了，同样写进 PR 描述。

---

## 8. 不在本版范围

- 详情面板、顶栏、导航、另外三页的布局不动，只加角标。
- 标题栏小光球、托盘图标不改（方向 C 才会动它们）。
- 不新增设置项，不做「关闭装饰」开关（系统关闭动画时已经自动静止）。

---

## 9. 分期交付

| PR | 内容 | 合并条件 |
| --- | --- | --- |
| PR1 表圈与角标 | 第 4 章令牌、`CornerOrnament` 与三处角标、表圈两圈与数字、`BezelSweep` 一次性点亮；状态表中「表圈」一列 | 功能不变，`Checks`、`UiChecks`、`python verification/run.py` 通过；用户看过夜空、晴空两张截图 |
| PR2 轨道与卫星 | 三条轨道（`CoreRing` 改椭圆并挂到 `OrbitMid`）、两个新循环、切页暂停、卫星与 `UpdateSatellites()`；第 7 章第 851、891、926 行与新增断言 | 测试通过；用户看过运行中录屏（含启动、运行、停止、启动失败） |
| PR3 星野与彗星、打磨 | `StarLayer`、星点闪烁、彗星光点；第 7 章第 305 行与光点断言；性能实测；DPI 与最小尺寸检查 | 第 10 章验收清单全部通过，等待用户真实窗口验收 |

---

## 10. 验收清单

- [ ] v2 验收清单仍全部成立（`x:Name`、类型、测试、运行锁、拖动排序、主题切换、托盘暂停等）。
- [ ] 表圈 60 道刻度均匀，第一道在正上方，最后一道不和第一道挤在一起；主刻度落在 0、15、30、45。
- [ ] 启动时刻度顺时针点亮一圈，约 0.8 秒，只播一次；停止后回到暗态。
- [ ] 三条轨道各按 140 / 60 / 24 秒转动，内轨道反向；已停止时静止在倾斜角。
- [ ] 六颗卫星颜色与通道色块一致；没有账号的通道是空心；当前通道放大，运行中有光圈；切换通道后立即更新。拖动排序不改变卫星位置。
- [ ] 单击光球启动、长按 0.6 秒停止，在卫星正好经过光球前方时也能正常触发。
- [ ] 三处面板四角有角标，详情面板滚动时角标不动；主题切换后角标、刻度、轨道、星点颜色同步切换，没有旧色残留。
- [ ] 星点在面板缝隙间隐约可见，5 颗在闪；切到其他页时星点继续闪，轨道暂停；回到第一页恢复。
- [ ] 有请求时光点带彗尾上行，失败的是玫红彗星。
- [ ] 收进托盘、最小化后所有动效停止，恢复后继续；系统关闭动画时停在静止帧。
- [ ] 运行时 CPU 不超过一核 14%（三次实测写进 PR），隐藏后低于 1%。
- [ ] 1080×740 与 920×560、100% / 150% / 200% 缩放下刻度清晰、不糊、不裁切。
- [ ] PR 描述附改版前后对比截图（同一状态、同一尺寸），晴空、夜空各一组。

---

## 11. 待用户确认的决策

1. **选哪个方向**。已定：A 天球仪（用户 2026-12-10 选定）。选 B（极光琉璃）或 C（Eve 纹章）时，第 3、5、6 章重写，第 0、1、4（结构）、7、9、10 章的写法沿用。
2. **卫星遮挡**（5.3）：默认做「前后遮挡」；实现成本过高时允许省掉，全部画在光球后方。
3. **通道行的度数标签**：原型里每行右侧有一个等宽的度数（如 `015°`），表示该通道卫星的位置。默认**不做**，避免列表变挤；想要就在 PR3 里加，11 号 `EpTertiary`。
4. **CPU 预算**：默认一核 14%。如果你更在意省电，可以收紧到 12%，届时外轨道降到 10 帧、星点闪烁减到 3 颗。
5. **点亮曲线**（2026-12-13 已定）：由 Ease.Enter 改为 Ease.Standard。实测 Ease.Enter 在头 80 ms 就点亮约 60% 的刻度，看起来是一闪；Ease.Standard 头 80 ms 约 16%、400 ms 约 88%，顺时针扫过的过程看得出来。

---

## 附：备选方向要点（只在决策 1 改选时使用）

**B · 极光琉璃**：丝绸光斑换成两条极光带（薄荷→薰衣草，48 秒 / 62 秒往返，大模糊，用预渲染的渐变椭圆而不是 `BlurEffect`）；核心卡与当前通道行一圈 1 px 流动彩虹描边（`LinearGradientBrush` 平移，14 秒一周）；光球内加四块缓慢旋转的切面，三道通道色光谱从光球射向列表；状态切换时一道斜向掠光扫过面板，只播一次。风险在模糊层和渐变平移的开销，晴空主题需要单独调色。

**C · Eve 纹章**：光球中心一枚单线 E 字纹章（字形需用户定稿），外围花饰冠环 90 秒一圈；启动仪式约 1.6 秒（冠环展开、纹章描出、计数从 0 滚动到当前值）；面板角和列表顶边用卷草花饰；请求光点到达光球时闪一颗四角星芒；纹章可同步到标题栏小光球和托盘图标。
