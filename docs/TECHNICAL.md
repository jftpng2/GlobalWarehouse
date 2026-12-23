# GlobalWarehouse 技术说明

> 本文档说明全局虚拟仓库在游戏内部的实现方式与各类型建筑的接入细节，面向进阶用户和开发者。

## 工作方式

- 每 `interval_ticks` 个模拟 tick 扫描一次全图 `Machine`、`StorageBase`、正在施工的建筑、码头 `Shipyard`、废弃建筑 `Ruins`、燃油发电机 `ElectricityGeneratorFromProduct`、蒸汽涡轮机 `MechPowerGeneratorFromProduct` 以及额外建筑列表（见 0.9.3）；跳过未建成/已摧毁的实体；施工供货跳过拆除中和已暂停的工地。
- **收集（机器）**：遍历机器的 `m_outputBuffers`，调用 `GetMixedBreakdown` + `RemoveAsMuchAs`，按**实际移出量**加入全局池；机器产物完成时另有 Harmony 钩子立即抽取。虚拟产品（`VirtualProductProto`，如空气污染）会被跳过，不会被取走。
- **收集（燃油发电机）**：`ElectricityGeneratorFromProduct` 的 `m_outputBuffer` 若是普通 `ProductBuffer`（不是虚拟输出缓冲），按产品移入全局池。
- **收集（蒸汽涡轮机）**：`MechPowerGeneratorFromProduct` 没有 `ProductBuffer`，产物放在原始数量字段 `m_producedProductToOutput`（对应 `Prototype.ProducedProduct`，如低压蒸汽）；开启 `supply_inputs` 时把这部分数量转入全局池，供下游涡轮机或机器使用。
- **供给（发电机/涡轮机）**：`ElectricityGeneratorFromProduct` 的 `m_inputBuffer` 按原版产品缓冲方式补料；`MechPowerGeneratorFromProduct` 的 `m_inputQuantityBuffer`（`Prototype.ConsumedProduct`）最多补到原版一个配方用量（与 `ReceiveAsMuchAsFromPort` 一致）。两者都受 `supply_inputs` 控制。
- **收集（普通仓库）**：默认把普通仓库中超过原版“最小存储”阈值（`LogisticsBuffer.ImportUntilPercent`）的库存全部收入全局池。只有当仓库库存低于该最小阈值时，才由虚拟仓库补货到最小阈值。混合材料（如混合开采材料、混合可回收资源）会按 `GetMixedBreakdown()` 的成分逐个收进虚拟仓库，并同样保留最小阈值。原版“最大存储”阈值（`LogisticsBuffer.ExportFromPercent`）不再作为收集门槛，仍由游戏自身的卡车交付逻辑使用。**但一旦玩家把仓库的“高于该值时请求卡车清空”出口阈值从默认 100% 调低，虚拟仓库会完全跳过该仓库，既不收集也不补货，全部交还给原版卡车清空逻辑。** 加油站（`FuelStation`）虽然是 `StorageBase` 子类，但不会把自身的柴油收进虚拟仓库，只保留从虚拟仓库补货的逻辑。
- **供给（机器）**：遍历机器的 `m_inputBuffers`（跳过当前配方不使用的缓冲区），对池中每种产品用 `CanStore` 判断后 `StoreAsMuchAs`，按**实际存入量**从池中扣除。
- **优先级**：按游戏原版优先级决定补货和收料顺序。每轮扫描把候选对象放入 0 到 16 的优先级桶：机器/发电机/涡轮机/废墟/多数额外建筑使用 `IEntityWithGeneralPriority.GeneralPriority`（默认 9），仓库使用 `ExportPriority`/`ImportPriority`，施工使用 `ConstructionProgress.GetPriority()`，码头用 `m_fuelImportPriority`/`m_worldCargoImportPriority` 中更优先（数值更小）者，燃料站/货运站燃料用各自的燃料导入/导出优先级。补货时数值更小者先拿池里的货，收料时数值更小者的产物先进入池中；优先级 16 表示“忽略”，本 mod 不会对其补货或收料。库存/总容量上限仍会截断低优先级对象的份额。
- **供给（普通仓库）**：只有当仓库库存低于原版“最小存储”阈值（`LogisticsBuffer.ImportUntilPercent`）时，才从全局池补货到最小阈值。当某物品在虚拟池中达到单物品上限时，普通仓库会按“仅在低于此值时接受传送带/管道输入”（`Storage.TransportUntilPercent`，容量×百分比）作为接收上限，从全局池补货到该阈值，作为溢出的实体容量。该阈值默认为 100%（即补满）；仓库库存高于平时仍可按原版最小阈值规则被收集回虚拟池。
- **供给（建造中建筑）**：遍历 `IStaticEntity.ConstructionProgress`（跳过已完成、拆除中、已暂停的工地），对 `ConstructionProgress.ConstructionBuffers` 中每种产品按 `UsableCapacity` 从全局池补货，使建筑无需等卡车/传送带运来施工材料即可推进。受 `supply_construction` 开关控制。
- **收集（码头）**：码头的暂存货（`Shipyard` 私有字典 `m_cargo` 中的 `CargoProductBuffer`）会被逐个转入全局池，受单物品/总库存上限限制；不再需要先用“留空”按钮让卡车运去实体仓库。为避免抽走船只维修/升级/燃料所需物资，只有在 `collect_outputs`、`supply_inputs`、`supply_construction` 都开启时才会自动收集码头暂存。
- **供给（码头）**：码头的世界实体施工缓冲（`m_worldEntityConstructBuffers`）和燃料缓冲（`FuelBuffer`，仅当燃料 `ImportUntilPercent` 大于 0 时补到该阈值）会从全局池补货；船只维修/升级的 `ConstructionProgress` 缓冲（`m_repairProgress`、`m_modifPreparationProgress`、`m_modifApplicationProgress`）纳入施工供货逻辑，`CargoInputPaused` 为真时跳过升级缓冲。
- **收集（废弃建筑）**：废弃建筑（`Ruins`，例如开局废墟中的铁废料和石砖）通过其物流输出缓冲 `m_logisticsBuffers` 逐步释放物资。本 mod 只从这些物流输出缓冲取料并加入全局池，效果等同于卡车运走；缓冲的 `OnQuantityChanged` 会同步从建筑内部库存 `m_innerBuffers` 扣减，拆除进度保持正常。不会直接清空内部库存，因此拆除逻辑、存档数据和游戏统计都保持一致。受 `collect_outputs` 控制，且不受单物品/总库存上限以外的额外条件限制。
- 贸易码头（`TradeDock`）的货物缓冲（`m_cargo`）会自动收进虚拟仓库，但不会从虚拟仓库自动补货；货运港模块（`CargoDepotModule`）在出口合同模式下（`IsForImport()` 为 false）从虚拟仓库补满货物且不被收集，进口/未分配模块不补货、船卸货后可被收集；火车装卸模块（`TrainStationModule`）和蓄热设施（`ThermalStorage`）不会被本 mod 自动收集或补给；加油站（`FuelStation`）只补货不收集；其它未列出的 `StorageBase` 子类仍走普通仓库逻辑。快速交易支付通过 0.9.9 的 `AssetTransactionManager` 补丁直接从虚拟池扣货。
- 池子以产品 ID 形式写入 mod 配置项 `pool_state`，在存档前（`ISimLoopEvents.BeforeSave`）刷新，读档时恢复。

