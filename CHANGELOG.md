# 更新日志（Changelog）

> 按版本从新到旧排列。最新版本请结合 [README](README.md) 与 [coigame 简介](INTRO.md) 查看。

## 版本 1.0

- 正式版 1.0：移除 0.9.20 引入的生产建筑端口自动识别功能，所有建筑恢复照常与虚拟仓库交互。

- 移除了 0.9.20 引入的生产建筑端口自动识别功能：不再因为建筑接入传送带/管道端口而停止虚拟仓库补货或收货，所有建筑恢复照常与虚拟仓库交互。
- 删除相关端口检测逻辑及文档说明。

## 版本 0.9.20 新功能

- 生产建筑（`Machine`、燃油发电机、蒸汽涡轮机以及额外建筑列表）接入原版输入/输出端口检测：只要有一个输入端口连接了传送带或管道，整个建筑就不从虚拟仓库补货；只要有一个输出端口连接了传送带或管道，整个建筑就不向虚拟仓库送货；输入和输出都连接时两边都不处理。
- 检测按实体整体判断，包含传送带和管道（任何 `IoPort` 连接都算），不细分到单个端口或单个产品。
- 仓库（`StorageBase`）、船厂（`Shipyard`）、废墟（`Ruins`）和施工工地（`ConstructionProgress`）暂不适用该规则；尚未建成的建筑仍无条件从虚拟仓库获取施工材料。
- 生产建筑输出端口已连接时，即时产出/发送钩子同样不会抽走产物，也不会清除原版的“需要传输装置”提示状态。

## 版本 0.9.19 新功能

- 新增虚拟仓库溢出存储：当某物品的虚拟仓库库存达到单物品上限（默认 10000）后，普通实体仓库（`Storage`）的“仅在低于此值时接受传送带/管道输入：”（`Storage.TransportUntilPercent`）会作为该仓库的溢出容量。虚拟仓库会把该产品转入这类仓库直到达到按容量计算的阈值（默认 100% 即补满）。（0.9.18 曾误用“仅当高于此值时输出到传送带/管道”的 `TransportFromPercent`，0.9.19 已改为输入阈值并取消对该阈值的收集保护。）

## 版本 0.9.17 新功能

- 修复仓库中的混合材料不会进入虚拟仓库的问题：混合材料（如混合开采材料、混合可回收资源）在仓库的 `ProductBuffer` 中按混合成员存储，之前仓库收集逻辑会直接跳过带 `MixedCategory` 的产品。现在会读取 `GetMixedBreakdown()`，在保留仓库最小阈值的前提下逐个移除混合成员并加入虚拟仓库（受单物品/总库存上限约束）。

## 版本 0.9.16 新功能

- 修复货运港模块（`CargoDepotModule`）在出口合同模式下只被虚拟仓库收货、无法从虚拟仓库进货的问题：当模块所属货运港有合同，且模块的存储产品是合同出口产品（`IsForImport()` 为 false）时，该模块被视为出口模块，虚拟仓库会按容量给它补满货物并停止从它收集（供 `CargoShip` 持续装船）；进口/未分配模块不会被虚拟仓库补货，货船卸下的货物仍会被收进虚拟仓库。

## 版本 0.9.15 新功能

- 虚拟仓库单物品上限固定为 **10000**，不再随原版仓储科技解锁而增加；移除 per_product_tech_bonus 配置。旧存档中保存的旧上限值（2000/56000）会在首次读档时自动迁移为 10000。

## 版本 0.9.13 新功能

- 修复在游戏运行过程中通过模组管理器启用 Tweaks++ 后本 mod 兼容补丁不生效的问题：Harmony 补丁改为按补丁独立记录状态，每次游戏/存档初始化都会重新检查缺失的补丁，因此即使 Tweaks++ 比本 mod 更晚加载，也能在其 `PinnedProductsRefresh.RunOneShotOnSim` 上补打兼容补丁。
- 读档时的统计校准额外兼容“存档之后统计被外部清零”的情况：当存档记录的已镜像虚拟库存或虚拟池数量大于当前 `StoredAvailableQuantity` 时，说明统计值已被 Tweaks++ 等外部逻辑清空，此时不再按旧镜像扣减，而是直接把完整虚拟库存补回统计，避免旧存档再次出现数值偏少。

## 版本 0.9.12 新功能

- 修复与 Tweaks++ 模组 `PinnedProductsRefresh` 的兼容性：Tweaks++ 在读档后的首次模拟步会清空所有产品的 `StoredAvailableQuantity`，再仅根据 `AssetTransactionManager` 的 provider 缓冲重建（其目的是修复原版固定栏对总存储量的统计）。虚拟仓库库存不在这些 provider 缓冲中，因此会被清零，导致右侧固定栏/统计窗口的存储量再次偏少。
- 新增可选的 Harmony 兼容补丁（仅检测到 `TweaksPP.PinnedProductsRefresh.RunOneShotOnSim` 时生效）：在 Tweaks++ 完成上述一次性清理和重建后，立即把虚拟仓库库存重新镜像进产品统计并同步 `m_statsVirtual`，日志输出 `re-applied virtual stock to statistics after external reset`。未安装 Tweaks++ 时不做任何额外操作。
- 读取旧存档时的统计迁移逻辑与 `stats=2|mirror=...` 持久化保持不变；移除 0.9.11 调试阶段的 trace 补丁和诊断日志。

## 版本 0.9.11 新功能

- 修复虚拟仓库初始库存未计入产品统计的问题：读档后统计列表（右侧常驻栏、产品统计窗口及 Web API 的 `stored` 值）现在会把虚拟仓库库存包含在内。此前 `pool_state` 的 `stats=1` 标记会让读档时跳过补计，导致初始池中已有物品在统计中偏少。
- `pool_state` 升级为 `stats=2|mirror=...|`：保存每种产品已镜像进 `StoredAvailableQuantity` 的虚拟库存量，读档时按“物理基线 + 恢复池”重新校准，避免读档/保存后重复计入或遗漏。
- 旧 `stats=1` 存档自动迁移：读档时若检测到任一物品的 `StoredAvailableQuantity` 小于虚拟池数量，说明历史统计确实缺计，会把虚拟库存补回统计并记录日志；否则视为原统计已包含池。0.2.x（无标记）旧存档仍按原逻辑补计一次。
- 首次加载修复后的存档时请让游戏完整读档一次；建议随后保存一次，使存档文件也更新为新格式。

## 版本 0.9.10 新功能

- 修复施工材料优先级读取：`GetPriority()` 位于运行时子类 `EntityConstructionProgress`，此前对 `ConstructionProgress` 基类反射不到该方法，导致施工供货实际都落在优先级 9；现在会正确按施工/拆除的原版优先级桶排序（优先级数值越小越先得到材料）。
- 新增贸易码头（`TradeDock`）货物缓冲 `m_cargo` 的自动收集；贸易码头只收集、不自动补货，避免其容量上限从虚拟仓库抽空物资。
- 加油站（`FuelStation`）不再把自身柴油收进虚拟仓库（它属于服务建筑），只从虚拟仓库补柴油：未设置导入阈值（默认 0%）时补到容量上限，设置了正导入阈值时补到该阈值；出口阈值被调低时仍遵循 0.9.6 的跳过规则。
- 0.9.9 的快速交易虚拟仓库支付、0.9.7 的优先级规则与其后的建筑接入保持不变。

## 版本 0.9.9 新功能

- 交易平台快速交易（`QuickTradeProvider`）支持虚拟仓库支付：原版 `AssetTransactionManager.CanRemoveProduct` / `TryRemoveProduct` / `RemoveAsMuchAs` 只检查注册的 provider 缓冲（码头货物、上游缓冲等），不会查看虚拟池，因此会出现“虚拟仓库有货但快速交易不可用”。本版为这三个方法增加 Harmony 前缀/后缀：虚拟池库存足够整笔支付时，直接从虚拟池扣除并调用原版 `ProductDestroyed` 结算统计；不足时保持原版行为不变，不会消耗池中零头。
- 快速交易的付款检查（`GetAvailableQuantityForRemoval`，读取 `ProductStats.StoredAvailableQuantity`）原本就已包含虚拟库存镜像，因此补丁后交易平台的“是否买得起”和实际扣货能保持一致。

## 版本 0.9.8 新功能

- 修复 `Mafi.Option<T>.Value` 是公共字段而不是属性导致枚举器静默跳过所有 `Option<ProductBuffer>` 槽位的问题；食品市场（`SettlementFoodModule`）、医院（`Hospital`）等使用 `Lyst<Option<ProductBuffer>>` 的住宅区附属建筑现在能正常从虚拟仓库补货；同时修复其他以 `Option<ProductBuffer>` 暴露缓冲的建筑（如研究实验室、火箭发射台等）的收集/补给。

## 版本 0.9.7 新功能

- 补货和收料顺序接入原版优先级系统：虚拟仓库补货时，数值更小的优先级先获得池中库存；收集产物时，数值更小的优先级先进入虚拟仓库。支持机器的 `GeneralPriority`、仓库的 `ImportPriority`/`ExportPriority`、施工的 `ConstructionProgress.GetPriority()`，以及发电机/涡轮机、码头、燃料站、货运站燃料、额外建筑类型的对应优先级。
- 优先级为 16（忽略）的对象不参与虚拟仓库补货/收料；优先级仅在库存/上限竞争时决定先后，不会让高优先级建筑突破单物品或总库存上限。

## 版本 0.9.6 新功能

- 仓库出口阈值让位：当玩家把仓库的“高于该值时请求卡车清空”滑块调离默认 100%（`LogisticsBuffer.ExportFromPercent` 不接近 100）时，虚拟仓库对该仓库不再做任何收集或补货操作，交由原版卡车清空逻辑处理；进口/出口阈值保持默认或只设置导入阈值时，仓库仍按原最小阈值逻辑与虚拟仓库交互。

## 版本 0.9.5 新功能

- 移除 0.9.4 的空气污染收集逻辑；`AirPollutionManager` 和车辆/轮船/火车污染缓冲不再被读取或清空，空气污染继续走原版污染与健康结算系统。
- 虚拟产品（`VirtualProductProto`，包括 `Product_Virtual_PollutedAir` 空气污染）在收集入口、补给入口和读档恢复时统一排除：不会从机器/建筑的输出缓冲中取走，也不会写入虚拟仓库或存档。
- 更新后的存档若仍带有旧的虚拟产品库存，读档时会自动跳过，不会进入新池子。

## 版本 0.9.3 新功能

- 全建筑审计后新增一批非 `Machine`/`StorageBase` 建筑的虚拟仓库接入：
  - 核反应堆 `NuclearReactor`：输入水/冷却剂/燃料/浓缩物，输出蒸汽/冷却剂/乏燃料/浓缩物。
  - 数据中心 `DataCenter`：冷却剂输入/输出。
  - 垃圾分拣厂 `WasteSortingPlant` 输入缓冲与输出缓冲；矿石分拣厂 `OreSortingPlant` 输出缓冲。
  - 农场 `Farm`：水/肥料输入与作物输出；养殖场 `AnimalFarm`：食物/水输入与产品/尸体输出。
  - 居民食物模块 `SettlementFoodModule`、居民服务模块 `SettlementServiceModule`、医院 `Hospital`。
  - 火箭发射台 `RocketLaunchPad`：水与货物缓冲；研究实验室 `ResearchLab` 输入/输出缓冲。
  - 火车段 `TrainDepot`、车辆段 `VehicleDepotBase` 的缓冲；货运站燃料 `TrainStationFuel` 的主/副燃料输入与废料输出。
  - 货运站 `CargoDepot` 的燃料缓冲（按 `ImportUntilPercent` 阈值补货/收集；其 `CargoDepotModule` 属于 `StorageBase`，由原仓库逻辑处理）。
- 反射枚举器递归处理 `ProductBuffer`、`Option<T>`、`KeyValuePair<,>` 与 `IEnumerable`，并跳过缺失/不支持的缓冲；扫描日志新增 `extras=` 计数。
- 已知不处理：火车装卸模块 `TrainStationModule`、蓄热设施 `ThermalStorage`、物流输送设备（传送带/管道/分拣机/升降机）和所有动态载具；这些不属于建筑存储缓冲或会破坏物流逻辑。贸易码头 `TradeDock` 在 0.9.10 起只收集货物、不补货；加油站 `FuelStation` 只补货、不收集。

## 版本 0.9.2 新功能

- 新增燃油发电机（`ElectricityGeneratorFromProduct`，如柴油发电机）支持：虚拟仓库中的对应燃料会自动补入其输入缓冲 `m_inputBuffer`；若其 `m_outputBuffer` 是普通产品缓冲，产物也会被收进虚拟仓库。
- 新增蒸汽涡轮机（`MechPowerGeneratorFromProduct`，高低压涡轮机）支持：从虚拟仓库补充 `ConsumedProduct` 输入（最多一个配方用量，与原版端口接收上限一致），并把 `ProducedProduct`（如低压蒸汽）从 `m_producedProductToOutput` 收进虚拟仓库。
- `MechPowerGeneratorFromProduct` 原本只能靠传送带/管道端口接收高温蒸汽；本 mod 直接给输入数量缓冲补料，因此蒸汽发电链不再需要连接管道。涡轮机产物收集依赖 `supply_inputs` 开启，避免单向抽空下游供给。
- 扫描日志新增 `generators=`、`turbines=` 计数。

## 版本 0.9.1 新功能

- 新增废弃建筑（`Ruins`）收集：开局废弃建筑中由拆除过程释放到物流输出缓冲（`m_logisticsBuffers`）的物资，包括铁废料（`Product_IronScrap`）和石砖（`Product_ConcreteSlab`）等，会自动进入虚拟仓库，不再需要卡车或玩家手动搬运。
- 只抽取物流输出缓冲，不直接动 `m_innerBuffers`；`ForLogisticsProductBuffer.OnQuantityChanged` 会同步扣减内部库存，等价于卡车取货，因此拆除进度、存档状态和产品统计都与原版一致。
- 扫描日志新增 `ruins=` 计数；废弃建筑收集受 `collect_outputs` 控制，无需开启码头才收集。
- 该收集同样受单物品上限和总库存上限限制；达到上限时物资会留在物流输出缓冲中，由原版逻辑处理。

## 版本 0.9.0 新功能

- 新增码头（`Shipyard`，中文界面“码头”）集成：探索获得的暂存物资和其他堆存在码头的产品会自动进入虚拟仓库，不再依赖“留空”按钮、卡车和实体仓库中转。
- 从全局池给码头补给：世界实体施工缓冲（`m_worldEntityConstructBuffers`）补到容量上限；燃料缓冲（`FuelBuffer`）在玩家设置了进口阈值时补到该阈值；船只维修（`m_repairProgress`）和升级（`m_modifPreparationProgress` / `m_modifApplicationProgress`）的 `ConstructionBuffers` 由虚拟仓库按施工供货规则补料。
- 升级/维修不会因码头暂存被抽空而卡住：这些需求走独立的 `ConstructionProgress` 临时缓冲，本 mod 会从虚拟池给它们补料；取消维修/升级时游戏会把临时缓冲里的余料退回 `m_cargo`，随后又被本 mod 收回虚拟仓库，不会丢失。
- 自动收集码头暂存需要 `collect_outputs`、`supply_inputs`、`supply_construction` 同时开启（默认均开启）。如果关闭了其中任一开关，码头暂存将保持原版行为，不会出现“物资被收走但升级/燃料拿不到料”的情况。
- 扫描日志新增 `shipyards=` 计数。

## 版本 0.8.2 新功能

- 新增施工供货：正在建造的建筑（包括施工中的机器和仓库）会直接从虚拟仓库补充施工缓冲所需的材料，不必等待传送带或卡车把建材运到工地。
- 施工供货只处理正向施工；拆除中的建筑、已暂停的工地和已完成的建筑会被跳过，避免把拆除产出或暂停状态误当成材料缺口。
- 新增 `supply_construction` 配置项（默认开启），可单独关闭施工供货而不影响机器/仓库的供给。
- 普通仓库的描述与日志修正为与 0.8.1 行为一致：高于最小阈值（`ImportUntilPercent`）的库存收进虚拟仓库，低于最小阈值时补回最小阈值；最大阈值仍交给原版卡车物流。扫描日志新增 `constructions=` 计数。

## 版本 0.8.1 新功能

- 普通仓库默认抽取规则改为：**库存高于最小阈值（`LogisticsBuffer.ImportUntilPercent`）的部分立即收进虚拟仓库**，不再等到高于最大阈值（`LogisticsBuffer.ExportFromPercent`）才收集。
- 只有库存低于最小阈值时才从虚拟仓库补货到最小阈值；仓库在正常情况下会维持最小阈值这一保留量，其余库存都在虚拟仓库中。
- 最大阈值仍保留给原版卡车/传送带等交付逻辑使用，mod 自身不再把最大阈值当作收集门槛。

## 版本 0.8.0 新功能

- 扩展 Harmony 补丁：在原有 `Machine.tryPushFinishedRecipeToBuffers` 后置补丁之外，新增 `Machine.sendOutputs` 后置补丁。
- 机器配方产物完成时（`tryPush` 路径）以及每 tick 游戏判定输出物流之后（`sendOutputs` 路径）都会尝试把输出缓冲抽入虚拟仓库。
- 抽干后若所有输出缓冲为空，立即把机器的 `m_productInNeedOfTransport` 置空、`m_allConnectedOutputsBuffersEmpty` 置 true，并调用 `Deactivate` 关闭对应通知，避免“需要传输装置才能输出 X”这类提示闪现（包括废气/熔融金属等各种产物）。
- 只有输出缓冲确实清空时才清除提示；如果因为收集被关闭、达到总库存/单产物上限、或其他原因仍有产物留在输出缓冲中，游戏原本的提示会保留，不会掩盖真实缺物流的情况。
- 性能：`sendOutputs` 后置补丁只在机器已被游戏标记为“有产物等待运输”时才做收集和清状态；普通 tick 只做一次字段判断。

## 版本 0.7.0 新功能

- 普通仓库改为“最小/最大阈值平衡缓冲”方案：高于最大阈值时把多余部分收进虚拟仓库；低于最小阈值时从虚拟仓库补到最小阈值；两者之间不操作。
- 修回 0.6.0 的“仓库单向抽干”行为，恢复正常使用仓库作为卡车/传送带中转、并让原版最小/最大存储滑块继续有效的玩法。
- 不收集港口/贸易码头等非 `StorageBase` 建筑的货物；船坞升级所需材料由游戏临时缓冲与卡车交付处理，不受本 mod 的仓库逻辑影响。

## 版本 0.6.0 新功能

- 全局虚拟仓库现在会收集普通仓库（`StorageBase`，包括原版各型号仓库/仓储单元）中的物品：无论物品是通过传送带、管道、卡车还是火车存入仓库，都会被自动抽入虚拟仓库。
- 普通仓库只作为单向输入源，虚拟仓库不会向普通仓库自动补货；卡车/传送带等仍按原版逻辑向仓库交货。
- 收集仍受 `per_product_cap` 和 `max_total_quantity` 限制；达到单物品上限时，超出部分会留在仓库里。
- 扫描日志新增 `storages=` 计数，方便确认仓库已被纳入处理。

## 版本 0.5.0 新功能

- 单个物品库存上限固定为 `per_product_cap` 默认 **10000**，不再随仓储科技提高。
- 原版仓储科技解锁不再增加虚拟仓库的单物品上限；早期版本的 `per_product_tech_bonus` 配置已移除。
- 总库存上限 `max_total_quantity` 默认仍为 0（无限制），与单物品上限互不冲突。
- “全局虚拟仓库”窗口标题栏下方会显示当前物品种数、总量和单种上限（固定 10000）。
- 从 0.4.0 等无限上限版本升级时，旧存档中已经超过新上限的库存不会被强制扣除；只会停止继续收取该物品，待消耗到上限以下后恢复收取。

## 版本 0.4.0 新功能

- 通过 Harmony 补丁挂接 `Machine.tryPushFinishedRecipeToBuffers`：机器配方完成、产物写入输出缓冲后立即抽入全局池（而不是等下一个扫描周期）。0.8.0 起还额外挂接 `Machine.sendOutputs` 后置补丁，并在输出缓冲抽空后重置机器的提示状态，覆盖不经 `tryPush` 的输出路径，避免“需要传输装置”提示闪现或残留。`sendOutputs` 后置补丁先快速判断 `m_productInNeedOfTransport` 是否置位，未置位时直接返回，不会每 tick 扫描全图。
- 新增库存上限配置：`max_total_quantity`（总库存上限）和 `max_per_product`（每种物品上限，0.5.0 起改由 `per_product_cap` 控制），默认 0 表示不限制。达到上限时多余产物留在机器输出缓冲中，从而自然限制生产。
- 发布包内自带 `0Harmony.dll`（manifest 的 `primary_dlls` 已加入）。

## 版本 0.3.0 新功能

- 按 **F8** 打开/关闭“全局虚拟仓库”窗口：列出池中每种物品的图标、名称与数量，窗口可拖动并记忆位置。
- 可选集成 Keybind Framework：自动注册 `GlobalWarehouse_ToggleWindow` 按键描述符（默认 F8），可在“设置 → 模组按键”中改键或添加备用键；未安装时仍使用内置 F8 轮询。
- 虚拟库存计入游戏产品统计（通过 `ProductStats` 的储量/容量接口），右侧常驻统计栏和产品统计窗口都会显示池中数量。
- 读档时用 `pool_state` 中的 `stats=2|mirror=...|` 记录并校准已镜像进统计的虚拟库存；旧 `stats=1` 存档若检测到统计缺失会补回（历史缺计迁移），0.2.x 旧存档会补计一次。

## 版本 0.2.2 修复内容

- 修正 `ProductBuffer.StoreAsMuchAs` 返回值理解：该方法返回的是**未存入的剩余量**，而不是实际存入量。之前把剩余量当成存入量，导致成功补给后不扣减库存（表现为高炉铁水进入全局池后没有被铸造机正常消耗）。现在按 `请求量 - 剩余量` 计算实际存入量，库存与 `supplied` 统计正确。
- 修正补给成功后读取 `m_pool[product]` 在库存清零时抛出 `KeyNotFoundException` 的问题（改用 `TryGetValue`）。
- 移除了调试用的临时文件日志和 `debug_seed_pool` 配置项，保留 `verbose_log`。
- 已在游戏内验证：高炉产出铁水 → 全局池 → 金属铸造机生产铁；存档成功写入且不再出现 `Failed to create generic serializer for 'WarehouseService'`；读档后全局库存恢复（`restored pool`）。

## 版本 0.2.0 修复内容

- 不再继承 `DataOnlyMod`（其方法不是 virtual），直接实现 `IMod`。
- 事件订阅改用非存档事件 `AddNonSaveable/RemoveNonSaveable`，避免保存时序列化 mod 服务对象触发错误。
- `RemoveAsMuchAs` 返回实际移出量；`StoreAsMuchAs` 返回未存入的剩余量（0.2.2 修正了记账方式）。
- 机器缓冲区实际存放在 `LystStruct<MachineInputBuffer>` / `LystStruct<MachineOutputBuffer>` 私有字段中，改为反射读取 `Count` + `Item` 索引器并缓存反射信息。
- 全局池支持随存档保存/恢复。
- `csproj` 增加 `netstandard.dll` 引用。

