<p align="center">
  <img src="icon.png" width="140" alt="Global Warehouse icon">
</p>

<h1 align="center">Global Warehouse（全局虚拟仓库）</h1>

<p align="center">
  <strong>为《Captain of Industry》打造的全局虚拟仓库模组</strong><br>
  产物自动入库 · 缺料自动补货 · 施工/码头/发电/仓库全面联动，告别传送带与卡车堵车
</p>

<p align="center">
  <a href="CHANGELOG.md">更新日志</a> ·
  <a href="docs/TECHNICAL.md">技术说明</a> ·
  <a href="INTRO.md">coigame 简介</a>
</p>

---

## 项目简介

**Global Warehouse（全局虚拟仓库）** 是一个受《戴森球计划》PackageLogistic 启发的实验性物流模组。它在后台维护一个按存档持久化的全局物品池：生产建筑、发电机、仓库、码头、施工工地和多种特殊建筑都可以直接与这个虚拟仓库交换物品。

你不再需要为每台机器铺设复杂的传送带或卡车线路：机器缺料时会自动从虚拟仓库取货，产物完成后会自动入库；正在建造的建筑也能直接获得施工材料。原版仓库、加油站、货运港和交易平台仍然保持各自职责，并可以在需要时与虚拟仓库配合使用。

> 适合喜欢规划工厂、但又不想被长距离传送带和物流线路拖慢节奏的玩家。对于希望保留原版物流挑战的存档，可以只启用部分开关，或直接关闭本模组。

## 亮点功能

### 生产与供应链

- **自动收集产物**：生产机器、燃油发电机、蒸汽涡轮机及多种特殊建筑的产物会自动进入虚拟仓库；机器完成配方时通过 Harmony 钩子立即入库，不必等待下一轮扫描。
- **自动补给原料**：缺料的机器、发电机、蒸汽涡轮机和额外建筑会按需从虚拟仓库取料，无需连接传送带或管道。
- **施工绕过物流**：正在建造的建筑可直接从虚拟仓库获得施工材料，不必等待卡车或传送带运送建材；拆除中、暂停和已完成的工地会被自动跳过。
- **全建筑覆盖**：除基础机器外，还支持仓库、船厂（Shipyard）、废弃建筑（Ruins）、核反应堆、数据中心、垃圾/矿石分拣厂、农场、养殖场、居民食物/服务模块、医院、火箭发射台、研究实验室、火车段、车辆段、货运站燃料、货运港模块等建筑。
- **码头集成**：码头的暂存物资会自动进入虚拟仓库；船厂施工、维修/升级、燃料和世界实体施工缓冲可以从虚拟仓库补货，避免升级/维修因暂存被抽空而卡住。
- **废弃建筑回收**：开局或地图上的废弃建筑拆除时，通过物流输出缓冲释放的铁废料、石砖等会逐步进入虚拟仓库，不破坏拆除进度。
- **发电链支持**：柴油/燃气发电机自动补充燃料；高低压蒸汽涡轮机可直接从虚拟仓库获得蒸汽输入，并把低压蒸汽等产物送回池中，蒸汽发电不再依赖管道。

### 仓库与特殊规则

- **仓库阈值平衡**：普通仓库默认将超过原版“最小存储”阈值的库存收入虚拟仓库；库存低于最小阈值时再从虚拟仓库补回。仓库的“高于该值时请求卡车清空”出口阈值一旦调低，虚拟仓库会完全跳过该仓库，交还给原版卡车清空逻辑。
- **混合材料识别**：仓库中的混合开采材料、混合可回收资源等混合材料会按成分自动收进虚拟仓库，并同样遵守仓库阈值。
- **单物品上限与溢出存储**：虚拟仓库每个物品的上限固定为 **10000**（可在配置中调整，默认为 0 表示不限制）。达到上限后，普通实体仓库的“仅在低于此值时接受传送带/管道输入”阈值会作为溢出容量，虚拟仓库会把多余库存转入实体仓库。
- **加油站**：只从虚拟仓库补充柴油，不会把自身柴油自动收进虚拟仓库。
- **货运港模块**：出口合同模式下从虚拟仓库补满货物以供货船装船；进口/未分配模块不会自动补货，但货船卸下的货物仍会被收集。
- **贸易码头/快速交易**：交易码头的货物会自动收进虚拟仓库；交易平台的快速交易会识别虚拟仓库库存并用池中物品支付。
- **原版优先级**：补货和收料顺序遵循游戏原版优先级系统（数值越小越优先，0 最高，9 默认，16 表示忽略）。优先级只在库存/容量竞争时起作用，不会让建筑突破上限。

### 规则与持久化

- **虚拟产品排除**：空气污染等虚拟产品不会进入虚拟仓库，继续由原版污染系统结算。
- **存档持久化**：虚拟仓库库存按存档名分别保存，读档自动恢复；旧版本的统计记录和上限配置会自动迁移。

### 其它体验

- **F8 库存窗口**：按 F8 打开/关闭“全局虚拟仓库”窗口，查看每种物品的图标、名称和数量。
- **统计联动**：虚拟库存会计入右侧常驻统计栏和产品统计窗口；兼容 Tweaks++ 的统计重置逻辑，避免读档后虚拟库存被清零。
- **可选改键**：安装 Keybind Framework 后，可在“设置 → 模组按键”中重新绑定打开窗口的快捷键。
- **中文本地化**：界面与说明以简体中文为主。

## 安装

1. 从 [Releases](../../releases) 下载最新的 `GlobalWarehouse-1.0.zip`（也可以手动构建）。
2. 解压到：

   ```text
   %APPDATA%\Captain of Industry\Mods\GlobalWarehouse\
   ```

   确保目录中包含：

   ```text
   GlobalWarehouse.dll
   0Harmony.dll
   manifest.json
   config.json
   README.md
   ```

3. 重启游戏，在模组列表中启用 **Global Warehouse (全局虚拟仓库)**。
4. 建议新开存档或使用已经启用本模组的存档；游戏可能不允许向已有存档中途添加新模组。更新已启用本模组的旧存档时，通常可直接读取并自动迁移数据。

> 首次加载带有旧统计数据的存档时，建议完整读档一次并保存一次，让新的 `pool_state` 格式写入存档。

## 使用

- **F8**：打开/关闭全局虚拟仓库窗口。
- 在模组管理界面或 `config.json` 中可以关闭自动收集、自动补给或施工供货。
- 如果只想让实体仓库参与溢出存储：保留默认出口阈值 100%，设置好“仅在低于此值时接受传送带/管道输入”的阈值即可。

## 配置

配置文件为 `config.json`，也可以通过游戏的模组配置界面修改。

| 键 | 默认值 | 说明 |
|---|---|---|
| `enabled` | `true` | 是否启用全局仓库逻辑 |
| `interval_ticks` | `30` | 扫描间隔（模拟 tick，范围 1–600）；越大越省性能，响应越慢 |
| `collect_outputs` | `true` | 是否自动收集建筑产物、仓库余量、码头暂存、废墟释放物及额外建筑产物 |
| `supply_inputs` | `true` | 是否自动给机器、发电机、涡轮机、仓库、码头和额外建筑补给 |
| `supply_construction` | `true` | 是否给建造中建筑和码头维修/升级缓冲提供材料 |
| `max_total_quantity` | `0` | 总库存上限，`0` 表示不限制 |
| `per_product_cap` | `10000` | 单个物品的固定上限；`0` 表示禁用单物品上限（不再随仓储科技变化） |
| `per_product_tech_bonus` | `0` | 已废弃，仅为兼容旧存档保留，不再生效 |
| `verbose_log` | `false` | 输出逐建筑调试日志（排查问题时开启） |
| `pool_state` | `""` | 内部库存状态，存档时自动写入，请勿手动修改 |

更详细的实现方式、建筑字段和性能说明见 [docs/TECHNICAL.md](docs/TECHNICAL.md)。

## 兼容性与已知限制

- **游戏版本**：基于 Captain of Industry **0.8.8d** 构建，`manifest.json` 标注支持 0.8.8 起并验证到 0.8.9。游戏小版本更新后若私有字段/方法改名，相关功能可能跳过并在日志中记录警告。
- **不处理的建筑/设备**：火车装卸模块（`TrainStationModule`）、蓄热设施（`ThermalStorage`）、物流输送设备（传送带/管道/分拣机/升降机）和动态载具不在处理范围内；未特别适配的其他模组建筑通常不会被自动识别。
- **特殊建筑行为**：贸易码头（`TradeDock`）只自动收集、不自动补货；加油站（`FuelStation`）只自动补货、不自动收油；空气质量等虚拟产品不进入虚拟仓库。
- **模组冲突**：已适配 Tweaks++ 的 `PinnedProductsRefresh` 读档统计重置；其他会直接改写产品统计的模组可能产生类似现象。
- **性能**：每轮扫描成本约为“建筑数量 × 池中产品种类数”。产品种类极多时，适当提高 `interval_ticks` 可降低开销。
- **Harmony 依赖**：产物即时入库、快速交易支付、提示清理和 Tweaks++ 兼容依赖游戏内部方法/字段名；更新游戏后若部分功能失效，日志会给出警告，其余功能仍可运行。
- **存档模组限制**：游戏可能不允许向已有存档中途添加未启用的模组；建议在创建存档时启用本模组，或只更新已启用本模组的存档。
- **首次统计迁移**：如果从旧版本升级后首次读档发现统计数值异常，请保存一次并重新读档；新旧存档迁移逻辑参见 [CHANGELOG.md](CHANGELOG.md)。

## 构建

运行环境需要游戏 `Managed` 程序集和随附的 Harmony 库（仓库中已包含 `lib/0Harmony.dll`）。

```powershell
# 使用随附的 csc（需要自行提供 csc.exe 路径）
powershell -ExecutionPolicy Bypass -File build.ps1 `
  -CoIRoot "C:\Program Files (x86)\Steam\steamapps\common\Captain of Industry" `
  -CscPath "<你的 csc.exe 路径>"

# 只编译，不部署到游戏目录
powershell -ExecutionPolicy Bypass -File build.ps1 `
  -CoIRoot "C:\Program Files (x86)\Steam\steamapps\common\Captain of Industry" `
  -CscPath "<你的 csc.exe 路径>" -NoDeploy
```

如果已安装 .NET SDK，也可以执行 `dotnet build GlobalWarehouse.csproj`。

## 项目结构

```text
GlobalWarehouse/
├─ src/                  C# 源码
├─ lib/                  0Harmony.dll
├─ docs/TECHNICAL.md     工作方式与接入细节
├─ icon.png / icon.svg   模组图标
├─ manifest.json         模组元数据（版本 1.0）
├─ config.json           默认配置
├─ README.md             本文件
├─ INTRO.md              coigame.com 发布简介
├─ CHANGELOG.md          版本历史
└─ build.ps1             构建/部署/打包脚本
```

## 更新日志

完整历史见 [CHANGELOG.md](CHANGELOG.md)。当前版本 **1.0** 移除了生产建筑端口自动识别功能，恢复对所有接入传送带/管道的建筑照常执行虚拟仓库补货与收货。

## 致谢与声明

- 设计灵感来自《戴森球计划》的 PackageLogistic 模组。
- 使用 [Harmony](https://github.com/pardeike/Harmony) 进行运行时补丁。
- 本模组为第三方爱好者作品，与 MaFi Games 或《Captain of Industry》官方无关。
- 欢迎在 coigame.com 或 GitHub 提交问题、建议与适配需求。

---

<details>
<summary>English summary</summary>

**Global Warehouse** is an experimental quality-of-life logistics mod for *Captain of Industry*. It keeps a persistent per-save virtual inventory pool that automatically collects production output, supplies missing inputs, feeds construction sites, shipyards, power generators and many special buildings, and balances storage thresholds. It features priority-aware ordering, F8 inventory window, statistics integration, mixed-material and overflow-storage handling, plus optional Harmony compatibility patches. See [CHANGELOG.md](CHANGELOG.md) for version history and [docs/TECHNICAL.md](docs/TECHNICAL.md) for implementation details.

</details>
