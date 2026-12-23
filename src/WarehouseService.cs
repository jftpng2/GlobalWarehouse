using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Mafi;
using Mafi.Base.Prototypes.Machines.PowerGenerators;
using Mafi.Base.Prototypes.Trains;
using Mafi.Collections;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo;
using Mafi.Core.Buildings.Cargo.Modules;
using Mafi.Core.Buildings.Farms;
using Mafi.Core.Buildings.FuelStations;
using Mafi.Core.Buildings.OreSorting;
using Mafi.Core.Buildings.ResearchLab;
using Mafi.Core.Buildings.RuinedBuildings;
using Mafi.Core.Buildings.Settlements;
using Mafi.Core.Buildings.Shipyard;
using Mafi.Core.Buildings.SpaceProgram;
using Mafi.Core.Buildings.Storages;
using Mafi.Core.Buildings.VehicleDepots;
using Mafi.Core.Buildings.Waste;
using Mafi.Core.Entities;
using Mafi.Core.Entities.Priorities;
using Mafi.Core.Entities.Static;
using Mafi.Core.Factory.Datacenters;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Factory.NuclearReactors;
using Mafi.Core.Trains;
using Mafi.Core.Mods;
using Mafi.Core.Products;
using Mafi.Core.Prototypes;
using Mafi.Core.Research;
using Mafi.Core.SaveGame;
using Mafi.Core.Simulation;

namespace GlobalWarehouse
{
    /// <summary>
    /// Global virtual warehouse: every machine's output buffers are drained
    /// into one shared product pool, machines are refilled from that pool, and
    /// ordinary storages act as balance buffers. A storage keeps the game's
    /// minimum threshold as its reserve: stock above the minimum is moved into
    /// the pool, and stock below the minimum is topped up from the pool. The
    /// maximum threshold is left to vanilla truck logistics, except that once
    /// the player lowers the storage's export threshold ("request truck to
    /// clear above this value") the storage is skipped by the mod entirely so
    /// only vanilla truck logistics touch it. The pool also
    /// supplies construction sites directly, skipping deconstruction and paused
    /// projects. Shipyard temporary cargo is drained into the pool and its
    /// repair/upgrade, fuel and world-construction buffers can be supplied from
    /// it; trade docks are not touched. Ruined buildings release their remaining
    /// stock through the vanilla logistics buffers, which are drained into the
    /// pool as if a truck had collected them, without touching deconstruction
    /// progress. Product-fueled generators and steam turbines are LayoutEntities
    /// rather than Machines, so their fuel/product buffers are wired explicitly:
    /// generators draw fuel and push their output, and turbines draw their
    /// consumed product and release their produced product into the pool.
    /// </summary>
    public sealed class WarehouseService
    {
        /// <summary>
        /// The currently attached service, used by the Harmony postfix to drain
        /// freshly produced outputs in the same simulation tick.
        /// </summary>
        public static WarehouseService Active { get; private set; }

        private const int MaxTransferPerCall = 1000;
        private const string PoolStateKey = "pool_state";

        /// <summary>
        /// Vanilla research nodes that unlock the four storage tiers. TradeDock
        /// unlocks the T1 storage unit (the empty "Storage" node with id
        /// StoragesT1 is disabled in vanilla data), Storage2 unlocks T2, and
        /// Storage3/Storage4 unlock the two large storage tiers. Each unlocked
        /// node adds the configured per-product bonus (1000 by default).
        /// </summary>
        private static readonly string[] StorageTechIds =
        {
            "ResearchTradeDock",
            "ResearchStorage2",
            "ResearchStorage3",
            "ResearchStorage4"
        };

        private readonly Dictionary<ProductProto, long> m_pool = new Dictionary<ProductProto, long>();
        // Portion of each product's StoredAvailableQuantity that is currently
        // represented by our virtual pool. Saved alongside the pool so a load
        // can rebuild the true physical baseline even after an older save's
        // stats went out of sync.
        private readonly Dictionary<ProductProto, long> m_statsVirtual = new Dictionary<ProductProto, long>();
        private readonly DependencyResolver m_resolver;
        private readonly ModJsonConfig m_config;
        private readonly Lyst<ProductQuantity> m_breakdown = new Lyst<ProductQuantity>();

        private EntitiesManager m_entities;
        private ISimLoopEvents m_sim;
        private SaveManager m_saveManager;
        private IProductsManager m_products;
        private ProtosDb m_protosDb;
        private bool m_statsAvailable;
        private bool m_attached;
        private int m_tickCounter;
        private bool m_poolLoaded;
        private bool m_firstScanLogged;
        private string m_gameNameAtLoad = string.Empty;
        private long m_poolRevision;

        /// <summary>
        /// Incremented whenever the shared pool changes; lets the UI know when to rebuild.
        /// </summary>
        public long PoolRevision
        {
            get { return m_poolRevision; }
        }

        public long TotalPooledQuantity
        {
            get
            {
                long total = 0;
                foreach (KeyValuePair<ProductProto, long> kv in m_pool)
                {
                    total += kv.Value;
                }

                return total;
            }
        }

        /// <summary>
        /// Returns a stable, quantity-sorted copy of the pooled products for the UI.
        /// </summary>
        public List<KeyValuePair<ProductProto, long>> GetPoolSnapshot()
        {
            var list = new List<KeyValuePair<ProductProto, long>>(m_pool.Count);
            foreach (KeyValuePair<ProductProto, long> kv in m_pool)
            {
                if (kv.Key != null && kv.Value > 0)
                {
                    list.Add(kv);
                }
            }

            list.Sort(delegate(KeyValuePair<ProductProto, long> a, KeyValuePair<ProductProto, long> b)
            {
                int byQty = b.Value.CompareTo(a.Value);
                if (byQty != 0)
                {
                    return byQty;
                }

                string idA = a.Key.Id.ToString();
                string idB = b.Key.Id.ToString();
                return string.CompareOrdinal(idA, idB);
            });

            return list;
        }

        private static readonly BufferFieldAccessor s_inputBuffers =
            BufferFieldAccessor.Create("m_inputBuffers");

        private static readonly BufferFieldAccessor s_outputBuffers =
            BufferFieldAccessor.Create("m_outputBuffers");

        // Shipyard keeps explored loot in m_cargo and uses separate temporary
        // ConstructionProgress buffers for ship repair/modification. Reflecting
        // these private members is enough to collect the loot and keep ship
        // upgrades/repairs supplied from the virtual pool.
        private static readonly FieldInfo s_shipyardCargoField =
            typeof(Shipyard).GetField(
                "m_cargo", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly PropertyInfo s_shipyardCargoValuesProperty =
            s_shipyardCargoField == null
                ? null
                : s_shipyardCargoField.FieldType.GetProperty(
                    "Values", BindingFlags.Instance | BindingFlags.Public);

        private static readonly FieldInfo s_shipyardWorldConstructBuffersField =
            typeof(Shipyard).GetField(
                "m_worldEntityConstructBuffers", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo s_shipyardRepairProgressField =
            typeof(Shipyard).GetField(
                "m_repairProgress", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo s_shipyardModifPreparationField =
            typeof(Shipyard).GetField(
                "m_modifPreparationProgress", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo s_shipyardModifApplicationField =
            typeof(Shipyard).GetField(
                "m_modifApplicationProgress", BindingFlags.Instance | BindingFlags.NonPublic);

        // Ruined buildings keep remaining stock in m_innerBuffers and release it
        // through m_logisticsBuffers. Draining the logistics buffers mirrors a
        // truck pickup (their OnQuantityChanged also subtracts from the inner
        // buffer), so deconstruction progress and Save data stay consistent.
        private static readonly FieldInfo s_ruinsLogisticsBuffersField =
            typeof(Ruins).GetField(
                "m_logisticsBuffers", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly PropertyInfo s_ruinsLogisticsBuffersValuesProperty =
            s_ruinsLogisticsBuffersField == null
                ? null
                : s_ruinsLogisticsBuffersField.FieldType.GetProperty(
                    "Values", BindingFlags.Instance | BindingFlags.Public);

        // Power generators are LayoutEntities, not Machines: product-fueled
        // generators keep a regular ProductBuffer input and an optional output
        // buffer, while steam turbines expose their input and produced product
        // as raw Quantity fields and never use ProductBuffer.
        private static readonly FieldInfo s_generatorInputBufferField =
            typeof(ElectricityGeneratorFromProduct).GetField(
                "m_inputBuffer", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo s_generatorOutputBufferField =
            typeof(ElectricityGeneratorFromProduct).GetField(
                "m_outputBuffer", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo s_turbineInputQuantityField =
            typeof(MechPowerGeneratorFromProduct).GetField(
                "m_inputQuantityBuffer", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo s_turbineOutputQuantityField =
            typeof(MechPowerGeneratorFromProduct).GetField(
                "m_producedProductToOutput", BindingFlags.Instance | BindingFlags.NonPublic);

        // Farm stores fertilizer as an item counter instead of a ProductBuffer.
        // It is topped up from the pool as a best effort; water is handled by
        // the ordinary buffer enumerator.
        private static readonly FieldInfo s_farmFertilizerCountField =
            typeof(Farm).GetField(
                "<StoredFertilizerCount>k__BackingField",
                BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo s_cargoDepotFuelField =
            typeof(CargoDepot).GetField(
                "m_fuelBuffer", BindingFlags.Instance | BindingFlags.NonPublic);

        // The "needs transport connected" notification state that the game
        // keeps on each Machine. When our collector has emptied every output
        // buffer, these fields are reset in the same tick so a notification
        // that was already shown for this product disappears immediately
        // instead of lingering until the next sendOutputs() pass.
        private static readonly FieldInfo s_productInNeedField =
            typeof(Machine).GetField(
                "m_productInNeedOfTransport", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo s_allOutputsEmptyField =
            typeof(Machine).GetField(
                "m_allConnectedOutputsBuffersEmpty", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo s_needsTransportNotifField =
            typeof(Machine).GetField(
                "m_needsTransportNotif", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly MethodInfo s_deactivateNotificationMethod =
            ResolveDeactivateMethod();

        private static readonly object s_noProductOption = ResolveNoProductOption();

        private static readonly AccessTools.FieldRef<Machine, Option<ProductProto>> s_productInNeedRef =
            ResolveProductInNeedRef();

        public WarehouseService(DependencyResolver resolver, ModJsonConfig config)
        {
            m_resolver = resolver;
            m_config = config;
        }

        public void Attach()
        {
            if (m_attached)
            {
                return;
            }

            try
            {
                m_entities = m_resolver.Resolve<EntitiesManager>();
                m_sim = m_resolver.Resolve<ISimLoopEvents>();
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] resolve dependencies failed: " + ex.Message);
                return;
            }

            if (m_entities == null || m_sim == null)
            {
                Log.Warning("[GlobalWarehouse] entities manager or sim loop is null");
                return;
            }

            try
            {
                m_saveManager = m_resolver.TryResolve<SaveManager>().ValueOrNull;
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] resolve SaveManager failed: " + ex.Message);
                m_saveManager = null;
            }

            try
            {
                m_products = m_resolver.TryResolve<IProductsManager>().ValueOrNull;
                m_statsAvailable = m_products != null;
                if (!m_statsAvailable)
                {
                    Log.Warning("[GlobalWarehouse] IProductsManager unavailable; virtual stock will not be reflected in game statistics");
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] resolve IProductsManager failed: " + ex.Message);
                m_products = null;
                m_statsAvailable = false;
            }

            try
            {
                m_protosDb = m_resolver.TryResolve<ProtosDb>().ValueOrNull;
                if (m_protosDb == null)
                {
                    Log.Warning("[GlobalWarehouse] ProtosDb unavailable; storage-tech bonus disabled");
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] resolve ProtosDb failed: " + ex.Message);
                m_protosDb = null;
            }

            m_gameNameAtLoad = GetGameName();

            try
            {
                // Must be non-saveable: saveable events serialize their callback
                // target (this service), which fails with "Failed to create generic
                // serializer for 'WarehouseService'" when a save is written.
                m_sim.Update.AddNonSaveable(this, OnUpdate);
                m_sim.BeforeSave.AddNonSaveable(this, OnBeforeSave);
                m_attached = true;
                Active = this;
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] subscribe failed: " + ex.Message);
                return;
            }

            MigrateCapSettingIfNeeded();
            LoadPoolState();

            string attached = "[GlobalWarehouse] attached. enabled=" + m_config.GetBool("enabled", true)
                              + " interval=" + GetInterval()
                              + " collect=" + m_config.GetBool("collect_outputs", true)
                              + " supply=" + m_config.GetBool("supply_inputs", true)
                              + " perProductLimit=" + GetMaxPerProduct()
                              + " storageTechs=" + GetUnlockedStorageTechCount() + "/" + StorageTechIds.Length
                              + " game=" + m_gameNameAtLoad;
            Log.Info(attached);
        }

        /// <summary>
        /// Migrate saves that persisted an earlier default per-product cap
        /// (2000 base, or 56000 base with the removed storage-tech bonus) to the
        /// fixed default of 10000. Other custom values are preserved.
        /// </summary>
        private void MigrateCapSettingIfNeeded()
        {
            try
            {
                int cap = m_config.GetInt("per_product_cap", 10000);
                if (cap == 2000 || cap == 56000)
                {
                    string error;
                    if (!m_config.TrySetValue("per_product_cap", 10000, out error))
                    {
                        Log.Warning("[GlobalWarehouse] migrate per_product_cap failed: " + error);
                    }
                    else
                    {
                        Log.Info("[GlobalWarehouse] migrated per_product_cap from " + cap + " to 10000 (fixed cap)");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] cap migration exception: " + ex.Message);
            }
        }

        private string GetGameName()
        {
            try
            {
                if (m_saveManager != null)
                {
                    string name = m_saveManager.GameName;
                    if (!string.IsNullOrEmpty(name))
                    {
                        return name;
                    }
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        private string CurrentGameName()
        {
            string name = GetGameName();
            return name.Length > 0 ? name : m_gameNameAtLoad;
        }

        private static string EncodeGameName(string name)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(name ?? string.Empty));
        }

        private static string DecodeGameName(string encoded)
        {
            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            }
            catch
            {
                return string.Empty;
            }
        }

        public void Detach()
        {
            if (!m_attached)
            {
                return;
            }

            try
            {
                m_sim.Update.RemoveNonSaveable(this, OnUpdate);
                m_sim.BeforeSave.RemoveNonSaveable(this, OnBeforeSave);
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] unsubscribe failed: " + ex.Message);
            }

            m_attached = false;
            if (ReferenceEquals(Active, this))
            {
                Active = null;
            }
        }

        private int GetInterval()
        {
            int interval = m_config.GetInt("interval_ticks", 30);
            if (interval < 1)
            {
                return 1;
            }

            if (interval > 600)
            {
                return 600;
            }

            return interval;
        }

        private void OnUpdate()
        {
            if (!m_attached)
            {
                return;
            }

            if (!m_config.GetBool("enabled", true))
            {
                m_tickCounter = 0;
                return;
            }

            if (++m_tickCounter < GetInterval())
            {
                return;
            }

            m_tickCounter = 0;

            try
            {
                ScanAndBalance();
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] scan failed: " + ex);
            }
        }

        private void ScanAndBalance()
        {
            bool collectOutputs = m_config.GetBool("collect_outputs", true);
            bool supplyInputs = m_config.GetBool("supply_inputs", true);
            bool supplyConstruction = m_config.GetBool("supply_construction", true);
            if (!collectOutputs && !supplyInputs && !supplyConstruction)
            {
                return;
            }

            var machines = new List<Machine>();
            var storages = new List<StorageBase>();
            var constructions = new List<ConstructionProgress>();
            var shipyards = new List<Shipyard>();
            var ruins = new List<Ruins>();
            var generators = new List<ElectricityGeneratorFromProduct>();
            var turbines = new List<MechPowerGeneratorFromProduct>();
            var extraBuildings = new List<IStaticEntity>();
            foreach (IEntity entity in m_entities.Entities)
            {
                if (entity == null || entity.IsDestroyed)
                {
                    continue;
                }

                IStaticEntity staticEntity = entity as IStaticEntity;
                if (staticEntity != null)
                {
                    Option<IEntityConstructionProgress> progressOption = staticEntity.ConstructionProgress;
                    if (progressOption.HasValue)
                    {
                        ConstructionProgress progress = progressOption.Value as ConstructionProgress;
                        if (progress != null
                            && !progress.IsDone
                            && !progress.IsDeconstruction
                            && !progress.IsPaused)
                        {
                            constructions.Add(progress);
                        }
                    }
                }

                Machine machine = entity as Machine;
                if (machine != null)
                {
                    if (!machine.IsConstructed)
                    {
                        continue;
                    }

                    machines.Add(machine);
                    continue;
                }

                StorageBase storage = entity as StorageBase;
                if (storage != null)
                {
                    if (!storage.IsConstructed)
                    {
                        continue;
                    }

                    storages.Add(storage);
                    continue;
                }

                Shipyard shipyard = entity as Shipyard;
                if (shipyard != null)
                {
                    if (!shipyard.IsConstructed)
                    {
                        continue;
                    }

                    shipyards.Add(shipyard);
                    AddShipyardConstructions(shipyard, constructions);
                    continue;
                }

                Ruins ruin = entity as Ruins;
                if (ruin != null)
                {
                    if (!ruin.IsConstructed)
                    {
                        continue;
                    }

                    ruins.Add(ruin);
                    continue;
                }

                ElectricityGeneratorFromProduct generator =
                    entity as ElectricityGeneratorFromProduct;
                if (generator != null)
                {
                    if (generator.IsConstructed)
                    {
                        generators.Add(generator);
                    }

                    continue;
                }

                MechPowerGeneratorFromProduct turbine =
                    entity as MechPowerGeneratorFromProduct;
                if (turbine != null)
                {
                    if (turbine.IsConstructed)
                    {
                        turbines.Add(turbine);
                    }

                    continue;
                }

                if (staticEntity != null
                    && staticEntity.IsConstructed
                    && (entity is NuclearReactor
                        || entity is DataCenter
                        || entity is WasteSortingPlant
                        || entity is OreSortingPlant
                        || entity is Farm
                        || entity is AnimalFarm
                        || entity is SettlementFoodModule
                        || entity is SettlementServiceModule
                        || entity is Hospital
                        || entity is RocketLaunchPad
                        || entity is ResearchLab
                        || entity is TrainDepot
                        || entity is VehicleDepotBase
                        || entity is CargoDepot
                        || entity is TradeDock
                        || entity is TrainStationFuel))
                {
                    extraBuildings.Add(staticEntity);
                }
            }

            bool firstScan = !m_firstScanLogged;
            if (firstScan)
            {
                m_firstScanLogged = true;
            }

            long collected = collectOutputs
                ? CollectAll(machines, storages, ruins, shipyards, generators, turbines, extraBuildings)
                : 0;
            long supplied = (supplyInputs || supplyConstruction)
                ? SupplyAll(machines, storages, shipyards, generators, turbines,
                    extraBuildings, constructions, supplyInputs, supplyConstruction)
                : 0;

            if (firstScan)
            {
                Log.Info("[GlobalWarehouse] first scan: machines=" + machines.Count
                         + " storages=" + storages.Count
                         + " constructions=" + constructions.Count
                         + " shipyards=" + shipyards.Count
                         + " ruins=" + ruins.Count
                         + " generators=" + generators.Count
                         + " turbines=" + turbines.Count
                         + " extras=" + extraBuildings.Count
                         + " collected=" + collected + " supplied=" + supplied
                         + " poolTypes=" + m_pool.Count);
            }

            if (collected > 0 || supplied > 0 || firstScan || m_config.GetBool("verbose_log", false))
            {
                string summary = "[GlobalWarehouse] scan: machines=" + machines.Count
                                 + " storages=" + storages.Count
                                 + " constructions=" + constructions.Count
                                 + " shipyards=" + shipyards.Count
                                 + " ruins=" + ruins.Count
                                 + " generators=" + generators.Count
                                 + " turbines=" + turbines.Count
                                 + " extras=" + extraBuildings.Count
                                 + " collected=" + collected + " supplied=" + supplied
                                 + " poolTypes=" + m_pool.Count
                                 + " pool=" + FormatPool();
                Log.Info(summary);
            }
        }

        private string FormatPool()
        {
            var sb = new StringBuilder();
            foreach (KeyValuePair<ProductProto, long> kv in m_pool)
            {
                if (kv.Key == null || kv.Value <= 0)
                {
                    continue;
                }

                if (sb.Length > 0)
                {
                    sb.Append(';');
                }

                sb.Append(kv.Key.Id.ToString());
                sb.Append('=');
                sb.Append(kv.Value);
            }

            return sb.Length == 0 ? "<empty>" : sb.ToString();
        }

        private static void AddShipyardConstructions(
            Shipyard shipyard, List<ConstructionProgress> constructions)
        {
            // Repair always runs while its ConstructionProgress exists; ship
            // modification progress is only supplied when the player has not
            // paused cargo input at the shipyard.
            AddShipyardConstructionProgress(shipyard, s_shipyardRepairProgressField, constructions);
            if (shipyard.CargoInputPaused)
            {
                return;
            }

            AddShipyardConstructionProgress(
                shipyard, s_shipyardModifPreparationField, constructions);
            AddShipyardConstructionProgress(
                shipyard, s_shipyardModifApplicationField, constructions);
        }

        private static void AddShipyardConstructionProgress(
            Shipyard shipyard, FieldInfo field, List<ConstructionProgress> constructions)
        {
            if (field == null)
            {
                return;
            }

            object value = field.GetValue(shipyard);
            if (!(value is Option<ConstructionProgress>))
            {
                return;
            }

            Option<ConstructionProgress> option = (Option<ConstructionProgress>)value;
            if (!option.HasValue)
            {
                return;
            }

            ConstructionProgress progress = option.Value;
            if (progress != null
                && !progress.IsDone
                && !progress.IsDeconstruction
                && !progress.IsPaused)
            {
                constructions.Add(progress);
            }
        }

        private long CollectAll(
            List<Machine> machines, List<StorageBase> storages, List<Ruins> ruins,
            List<Shipyard> shipyards, List<ElectricityGeneratorFromProduct> generators,
            List<MechPowerGeneratorFromProduct> turbines, List<IStaticEntity> extraBuildings)
        {
            long maxTotal = GetMaxTotalQuantity();
            long maxPerProduct = GetMaxPerProduct();
            long collected = 0;

            List<Machine>[] machineBuckets = CreatePriorityBuckets<Machine>();
            List<StorageBase>[] storageBuckets = CreatePriorityBuckets<StorageBase>();
            List<Ruins>[] ruinBuckets = CreatePriorityBuckets<Ruins>();
            List<Shipyard>[] shipyardBuckets = CreatePriorityBuckets<Shipyard>();
            List<ElectricityGeneratorFromProduct>[] generatorBuckets =
                CreatePriorityBuckets<ElectricityGeneratorFromProduct>();
            List<MechPowerGeneratorFromProduct>[] turbineBuckets =
                CreatePriorityBuckets<MechPowerGeneratorFromProduct>();
            List<IStaticEntity>[] extraBuckets = CreatePriorityBuckets<IStaticEntity>();

            if (s_outputBuffers != null && machines != null)
            {
                for (int i = 0; i < machines.Count; i++)
                {
                    Machine machine = machines[i];
                    if (machine != null)
                    {
                        AddToPriorityBucket(
                            machineBuckets, GetGeneralPriority(machine), machine);
                    }
                }
            }

            if (generators != null)
            {
                for (int i = 0; i < generators.Count; i++)
                {
                    ElectricityGeneratorFromProduct generator = generators[i];
                    if (generator != null)
                    {
                        AddToPriorityBucket(
                            generatorBuckets, GetGeneralPriority(generator), generator);
                    }
                }
            }

            // Turbines release their produced product (typically low-pressure
            // steam) into a raw Quantity buffer. Only drain it when inputs are
            // also supplied, so the next turbine in the chain can be fed from
            // the pool instead of being starved by a one-way drain.
            if (m_config.GetBool("supply_inputs", true) && turbines != null)
            {
                for (int i = 0; i < turbines.Count; i++)
                {
                    MechPowerGeneratorFromProduct turbine = turbines[i];
                    if (turbine != null)
                    {
                        AddToPriorityBucket(
                            turbineBuckets, GetGeneralPriority(turbine), turbine);
                    }
                }
            }

            // Ordinary storages keep their minimum threshold as a reserve; only
            // the stock above that minimum is moved into the virtual pool.
            if (storages != null)
            {
                for (int i = 0; i < storages.Count; i++)
                {
                    StorageBase storage = storages[i];
                    if (storage != null)
                    {
                        AddToPriorityBucket(
                            storageBuckets, GetStorageExportPriority(storage), storage);
                    }
                }
            }

            // Ruined buildings expose their remaining stock through vanilla
            // logistics output buffers. Draining those buffers is equivalent to
            // a truck pickup and needs no supply cooperation.
            if (ruins != null)
            {
                for (int i = 0; i < ruins.Count; i++)
                {
                    Ruins ruin = ruins[i];
                    if (ruin != null)
                    {
                        AddToPriorityBucket(
                            ruinBuckets, GetGeneralPriority(ruin), ruin);
                    }
                }
            }

            // Shipyard loot is drained too, but only when the corresponding
            // supply switches are enabled as well: ship repair/modification and
            // fuel use temporary buffers fed from this cargo, so draining cargo
            // without supplying those buffers could starve the shipyard.
            bool shipyardSupplyReady =
                m_config.GetBool("supply_inputs", true)
                && m_config.GetBool("supply_construction", true);
            if (shipyardSupplyReady && shipyards != null)
            {
                for (int i = 0; i < shipyards.Count; i++)
                {
                    Shipyard shipyard = shipyards[i];
                    if (shipyard != null)
                    {
                        AddToPriorityBucket(
                            shipyardBuckets,
                            GetShipyardCargoExportPriority(shipyard), shipyard);
                    }
                }
            }

            if (extraBuildings != null)
            {
                for (int i = 0; i < extraBuildings.Count; i++)
                {
                    IStaticEntity entity = extraBuildings[i];
                    if (entity != null)
                    {
                        AddToPriorityBucket(
                            extraBuckets, GetExtraCollectPriority(entity), entity);
                    }
                }
            }

            // Collect higher export-priority sources first (0 = highest).
            for (int level = 0; level < 16; level++)
            {
                if (machineBuckets[level] != null)
                {
                    foreach (Machine machine in machineBuckets[level])
                    {
                        collected += CollectFromMachine(machine, maxTotal, maxPerProduct);
                    }
                }

                if (generatorBuckets[level] != null)
                {
                    foreach (ElectricityGeneratorFromProduct generator in generatorBuckets[level])
                    {
                        collected += CollectFromGenerator(generator, maxTotal, maxPerProduct);
                    }
                }

                if (turbineBuckets[level] != null)
                {
                    foreach (MechPowerGeneratorFromProduct turbine in turbineBuckets[level])
                    {
                        collected += CollectFromTurbine(turbine, maxTotal, maxPerProduct);
                    }
                }

                if (storageBuckets[level] != null)
                {
                    foreach (StorageBase storage in storageBuckets[level])
                    {
                        collected += CollectFromStorage(storage, maxTotal, maxPerProduct);
                    }
                }

                if (ruinBuckets[level] != null)
                {
                    foreach (Ruins ruin in ruinBuckets[level])
                    {
                        collected += CollectFromRuins(ruin, maxTotal, maxPerProduct);
                    }
                }

                if (shipyardBuckets[level] != null)
                {
                    foreach (Shipyard shipyard in shipyardBuckets[level])
                    {
                        collected += CollectFromShipyard(shipyard, maxTotal, maxPerProduct);
                    }
                }

                if (extraBuckets[level] != null)
                {
                    foreach (IStaticEntity entity in extraBuckets[level])
                    {
                        collected += CollectFromExtraBuilding(
                            entity, maxTotal, maxPerProduct);
                    }
                }
            }

            return collected;
        }

        /// <summary>
        /// Moves a shipyard's temporary cargo (exploration loot, overflow items)
        /// into the virtual pool. Cargo buffers are plain global output buffers
        /// and update both the game's product statistics and the shipyard's
        /// TotalStoredQuantity when their quantity changes.
        /// </summary>
        private long CollectFromShipyard(
            Shipyard shipyard, long maxTotal, long maxPerProduct)
        {
            if (shipyard == null
                || s_shipyardCargoField == null
                || s_shipyardCargoValuesProperty == null)
            {
                return 0;
            }

            bool verbose = m_config.GetBool("verbose_log", false);
            long collected = 0;
            try
            {
                object cargo = s_shipyardCargoField.GetValue(shipyard);
                if (cargo == null)
                {
                    return 0;
                }

                object values = s_shipyardCargoValuesProperty.GetValue(cargo, null);
                System.Collections.IEnumerable buffers = values as System.Collections.IEnumerable;
                if (buffers == null)
                {
                    return 0;
                }

                foreach (object item in buffers)
                {
                    ProductBuffer buffer = item as ProductBuffer;
                    if (buffer == null)
                    {
                        continue;
                    }

                    collected += CollectFromBuffer(
                        buffer, maxTotal, maxPerProduct, "shipyard cargo");
                }
            }
            catch (Exception ex)
            {
                if (verbose)
                {
                    Log.Warning("[GlobalWarehouse] collect on shipyard "
                                + shipyard.GetType().Name + ": " + ex.Message);
                }
            }

            return collected;
        }

        /// <summary>
        /// Drains a ruined building's logistics output buffers into the pool.
        /// This mirrors a truck pickup: the buffers' OnQuantityChanged hook
        /// subtracts the removed amount from the building's inner buffer, so the
        /// deconstruction progress (which reads the inner buffer) continues to
        /// work normally instead of being skipped or corrupted.
        /// </summary>
        private long CollectFromRuins(
            Ruins ruin, long maxTotal, long maxPerProduct)
        {
            if (ruin == null
                || s_ruinsLogisticsBuffersField == null
                || s_ruinsLogisticsBuffersValuesProperty == null)
            {
                return 0;
            }

            bool verbose = m_config.GetBool("verbose_log", false);
            long collected = 0;
            try
            {
                object logistics = s_ruinsLogisticsBuffersField.GetValue(ruin);
                if (logistics == null)
                {
                    return 0;
                }

                object values = s_ruinsLogisticsBuffersValuesProperty.GetValue(logistics, null);
                System.Collections.IEnumerable buffers = values as System.Collections.IEnumerable;
                if (buffers == null)
                {
                    return 0;
                }

                foreach (object item in buffers)
                {
                    ProductBuffer buffer = item as ProductBuffer;
                    if (buffer == null)
                    {
                        continue;
                    }

                    collected += CollectFromBuffer(
                        buffer, maxTotal, maxPerProduct, "ruins");
                }
            }
            catch (Exception ex)
            {
                if (verbose)
                {
                    Log.Warning("[GlobalWarehouse] collect on ruins "
                                + ruin.GetType().Name + ": " + ex.Message);
                }
            }

            return collected;
        }

        /// <summary>
        /// Called by the Harmony postfix right after a machine pushes a finished
        /// recipe into its output buffers. Draining here (before the game's
        /// sendOutputs) keeps the buffers empty, so the "needs transport
        /// connected" notification is cleared in the same tick.
        /// </summary>
        public void OnMachineProduced(Machine machine)
        {
            if (!m_attached || machine == null)
            {
                return;
            }

            if (!m_config.GetBool("enabled", true) || !m_config.GetBool("collect_outputs", true))
            {
                return;
            }

            try
            {
                if (!machine.IsConstructed || machine.IsDestroyed)
                {
                    return;
                }

                CollectFromMachine(machine, GetMaxTotalQuantity(), GetMaxPerProduct());
                TryClearTransportNotification(machine);
            }
            catch (Exception ex)
            {
                if (m_config.GetBool("verbose_log", false))
                {
                    Log.Warning("[GlobalWarehouse] immediate collect failed: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Called by the Harmony postfix after Machine.sendOutputs(). The game
        /// has just decided whether the machine still needs a transport
        /// connection; if our collector empties every output buffer, clear
        /// that state and deactivate the notification right away so it never
        /// flashes for output that has already moved to the virtual warehouse.
        /// </summary>
        public void OnMachineOutputsSent(Machine machine)
        {
            if (!m_attached || machine == null || s_productInNeedRef == null)
            {
                return;
            }

            try
            {
                // sendOutputs() runs for every machine every tick. Do nothing
                // unless the game actually flagged this machine as needing an
                // output transport; that keeps the common path cheap.
                if (!s_productInNeedRef(machine).HasValue)
                {
                    return;
                }

                if (!m_config.GetBool("enabled", true) || !m_config.GetBool("collect_outputs", true))
                {
                    return;
                }

                if (!machine.IsConstructed || machine.IsDestroyed)
                {
                    return;
                }

                // The flag can also be set by an output path that does not go
                // through tryPushFinishedRecipeToBuffers. Drain once here, then
                // clear the warning state if nothing is left.
                CollectFromMachine(machine, GetMaxTotalQuantity(), GetMaxPerProduct());
                TryClearTransportNotification(machine);
            }
            catch (Exception ex)
            {
                if (m_config.GetBool("verbose_log", false))
                {
                    Log.Warning("[GlobalWarehouse] sendOutputs collect failed: " + ex.Message);
                }
            }
        }

        private static AccessTools.FieldRef<Machine, Option<ProductProto>> ResolveProductInNeedRef()
        {
            try
            {
                if (typeof(Machine).GetField(
                        "m_productInNeedOfTransport", BindingFlags.Instance | BindingFlags.NonPublic) == null)
                {
                    return null;
                }

                return AccessTools.FieldRefAccess<Machine, Option<ProductProto>>(
                    "m_productInNeedOfTransport");
            }
            catch
            {
                return null;
            }
        }

        private static MethodInfo ResolveDeactivateMethod()
        {
            if (s_needsTransportNotifField == null)
            {
                return null;
            }

            MethodInfo[] methods = s_needsTransportNotifField.FieldType.GetMethods(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i].Name == "Deactivate" && methods[i].GetParameters().Length == 1)
                {
                    return methods[i];
                }
            }

            return null;
        }

        private static object ResolveNoProductOption()
        {
            FieldInfo noneField = typeof(Option<ProductProto>).GetField(
                "None", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            return noneField != null ? noneField.GetValue(null) : null;
        }

        private void TryClearTransportNotification(Machine machine)
        {
            if (!AllOutputBuffersEmpty(machine))
            {
                // Real leftovers (pool caps, disabled collection, missing
                // removal support) keep the game's normal warning.
                return;
            }

            try
            {
                if (s_allOutputsEmptyField != null)
                {
                    s_allOutputsEmptyField.SetValue(machine, true);
                }

                if (s_productInNeedField != null && s_noProductOption != null)
                {
                    s_productInNeedField.SetValue(machine, s_noProductOption);
                }

                if (s_needsTransportNotifField != null && s_deactivateNotificationMethod != null)
                {
                    object notifier = s_needsTransportNotifField.GetValue(machine);
                    if (notifier != null)
                    {
                        s_deactivateNotificationMethod.Invoke(notifier, new object[] { machine });
                        s_needsTransportNotifField.SetValue(machine, notifier);
                    }
                }
            }
            catch (Exception ex)
            {
                if (m_config.GetBool("verbose_log", false))
                {
                    Log.Warning("[GlobalWarehouse] clear transport notification failed: " + ex.Message);
                }
            }
        }

        private bool AllOutputBuffersEmpty(Machine machine)
        {
            if (s_outputBuffers == null || machine == null)
            {
                return false;
            }

            try
            {
                foreach (ProductBuffer buffer in s_outputBuffers.Enumerate(machine))
                {
                    if (buffer != null && !buffer.IsEmpty)
                    {
                        return false;
                    }
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private long CollectFromMachine(Machine machine, long maxTotal, long maxPerProduct)
        {
            if (s_outputBuffers == null || machine == null)
            {
                return 0;
            }

            long collected = 0;

            try
            {
                foreach (ProductBuffer buffer in s_outputBuffers.Enumerate(machine))
                {
                    collected += CollectFromBuffer(
                        buffer, maxTotal, maxPerProduct, machine.GetType().Name);
                }
            }
            catch (Exception ex)
            {
                if (m_config.GetBool("verbose_log", false))
                {
                    Log.Warning("[GlobalWarehouse] collect on " + machine.GetType().Name
                                + ": " + ex.Message);
                }
            }

            return collected;
        }

        /// <summary>
        /// Moves all stock above the storage's own minimum threshold into the
        /// virtual pool, so the physical storage normally holds at most its
        /// minimum threshold. The maximum threshold is only left to vanilla
        /// truck logistics; the mod no longer waits for the maximum threshold.
        /// </summary>
        private long CollectFromStorage(StorageBase storage, long maxTotal, long maxPerProduct)
        {
            if (storage == null)
            {
                return 0;
            }

            // A fuel station is a service building, not a production building:
            // it should only receive diesel from the virtual warehouse, never
            // have its diesel collected back into the pool.
            if (storage is FuelStation)
            {
                return 0;
            }

            // A cargo depot module attached to an export contract is the source
            // buffer for the cargo ship. Collecting from it would immediately
            // cancel the ship loading; keep it supplied from the pool instead.
            if (storage is CargoDepotModule cargoModule
                && IsCargoDepotExportModule(cargoModule))
            {
                return 0;
            }

            try
            {
                Option<LogisticsBuffer> bufferOption = storage.Buffer;
                if (!bufferOption.HasValue)
                {
                    return 0;
                }

                LogisticsBuffer buffer = bufferOption.Value;
                if (buffer == null || buffer.CleaningMode)
                {
                    return 0;
                }

                // When the player has set the storage's "request truck to clear
                // above this value" export threshold (not the default 100%),
                // the virtual warehouse must not take anything from it.
                if (IsStorageExportThresholdActive(buffer))
                {
                    return 0;
                }

                ProductProto product = buffer.Product;
                if (product == null || product is VirtualProductProto)
                {
                    return 0;
                }

                Quantity quantity = buffer.Quantity;
                if (quantity.Value <= 0)
                {
                    return 0;
                }

                Quantity minKeep = buffer.Capacity.ScaledBy(buffer.ImportUntilPercent);

                long excess = (long)quantity.Value - (long)minKeep.Value;
                if (excess <= 0)
                {
                    return 0;
                }

                // Mixed materials (e.g. mixed mining material or mixed recyclable
                // material) are stored as a mixed ProductBuffer whose members are
                // the individual products. Drain members individually so they
                // enter the virtual pool as usable components, while keeping the
                // storage's minimum threshold intact.
                if (product.MixedCategory.HasValue)
                {
                    return CollectMixedFromStorage(
                        storage, buffer, excess, maxTotal, maxPerProduct, minKeep);
                }

                long capacity = GetRemainingCollectCapacity(product, maxTotal, maxPerProduct);
                long take = Math.Min(Math.Min(excess, capacity), (long)MaxTransferPerCall);
                if (take <= 0)
                {
                    return 0;
                }

                Quantity removed = buffer.RemoveAsMuchAs(product, new Quantity((int)take), false);
                if (removed.Value <= 0)
                {
                    return 0;
                }

                AddToPool(product, removed.Value);
                if (m_config.GetBool("verbose_log", false))
                {
                    Log.Info("[GlobalWarehouse] collect storage " + storage.GetType().Name
                             + " product=" + product.Id
                             + " removed=" + removed.Value
                             + " qty=" + buffer.Quantity.Value
                             + " min=" + minKeep.Value);
                }

                return removed.Value;
            }
            catch (Exception ex)
            {
                if (m_config.GetBool("verbose_log", false))
                {
                    Log.Warning("[GlobalWarehouse] collect on storage " + storage.GetType().Name
                                + ": " + ex.Message);
                }

                return 0;
            }
        }

        /// <summary>
        /// Drains up to excess total quantity from a mixed storage buffer,
        /// moving each mixed member into the virtual pool as its real product.
        /// </summary>
        private long CollectMixedFromStorage(
            StorageBase storage,
            ProductBuffer buffer,
            long excess,
            long maxTotal,
            long maxPerProduct,
            Quantity minKeep)
        {
            if (buffer == null || excess <= 0)
            {
                return 0;
            }

            long collected = 0;
            long remainingExcess = excess;
            m_breakdown.Clear();
            buffer.GetMixedBreakdown(m_breakdown);
            foreach (ProductQuantity pq in m_breakdown)
            {
                ProductProto member = pq.Product;
                if (member == null
                    || member is VirtualProductProto
                    || pq.Quantity.Value <= 0
                    || remainingExcess <= 0)
                {
                    continue;
                }

                long capacity = GetRemainingCollectCapacity(member, maxTotal, maxPerProduct);
                int take = pq.Quantity.Value;
                if (take > remainingExcess)
                {
                    take = (int)remainingExcess;
                }

                if (capacity < take)
                {
                    take = (int)capacity;
                }

                if (take > MaxTransferPerCall)
                {
                    take = MaxTransferPerCall;
                }

                if (take <= 0)
                {
                    continue;
                }

                Quantity removed = buffer.RemoveAsMuchAs(
                    member, new Quantity(take), false);
                if (removed.Value <= 0)
                {
                    continue;
                }

                AddToPool(member, removed.Value);
                collected += removed.Value;
                remainingExcess -= removed.Value;
                if (m_config.GetBool("verbose_log", false))
                {
                    Log.Info("[GlobalWarehouse] collect storage " + storage.GetType().Name
                             + " mixed member=" + member.Id
                             + " removed=" + removed.Value
                             + " qty=" + buffer.Quantity.Value
                             + " min=" + minKeep.Value);
                }
            }

            return collected;
        }

        /// <summary>
        /// True when the player has lowered the storage's export threshold
        /// ("request truck to clear above this value"). The vanilla default is
        /// 100%, meaning vanilla truck clearing is not requested.
        /// </summary>
        private static bool IsStorageExportThresholdActive(LogisticsBuffer buffer)
        {
            return buffer != null && !buffer.ExportFromPercent.IsNearHundred;
        }

        /// <summary>
        /// A cargo depot module can act as either an import receiver (ship
        /// unloads into it) or an export source (ship loads from it). When its
        /// depot has an assigned contract and the module's stored product is the
        /// contract's export product, the module is an export source for the
        /// cargo ship; it must be filled from the virtual pool, not drained.
        /// </summary>
        private static bool IsCargoDepotExportModule(CargoDepotModule module)
        {
            if (module == null || !module.StoredProduct.HasValue)
            {
                return false;
            }

            try
            {
                Option<CargoDepot> depot = module.Depot;
                if (!depot.HasValue || !depot.Value.ContractAssigned.HasValue)
                {
                    return false;
                }

                return !module.IsForImport();
            }
            catch
            {
                return false;
            }
        }

        private long CollectFromBuffer(
            ProductBuffer buffer, long maxTotal, long maxPerProduct, string sourceName)
        {
            if (buffer == null)
            {
                return 0;
            }

            long collected = 0;

            // Single-product buffers keep their amount in Product + Quantity.
            // GetMixedBreakdown() only lists mixed members, so non-mixed
            // outputs (e.g. a blast furnace's molten iron) must be handled
            // explicitly; otherwise they are never collected.
            ProductProto primary = buffer.Product;
            Quantity primaryQty = buffer.Quantity;
            if (primary != null
                && !(primary is VirtualProductProto)
                && primaryQty.Value > 0
                && !primary.MixedCategory.HasValue)
            {
                long capacity = GetRemainingCollectCapacity(primary, maxTotal, maxPerProduct);
                int take = primaryQty.Value;
                if (capacity < take)
                {
                    take = (int)capacity;
                }

                if (take > 0)
                {
                    Quantity removedPrimary = buffer.RemoveAsMuchAs(
                        primary, new Quantity(take), false);
                    if (removedPrimary.Value > 0)
                    {
                        AddToPool(primary, removedPrimary.Value);
                        collected += removedPrimary.Value;
                        if (m_config.GetBool("verbose_log", false))
                        {
                            Log.Info("[GlobalWarehouse] collect " + sourceName
                                     + " product=" + primary.Id
                                     + " removed=" + removedPrimary.Value);
                        }
                    }
                }
            }

            m_breakdown.Clear();
            buffer.GetMixedBreakdown(m_breakdown);

            foreach (ProductQuantity pq in m_breakdown)
            {
                ProductProto product = pq.Product;
                if (product == null
                    || product is VirtualProductProto
                    || pq.Quantity.Value <= 0)
                {
                    continue;
                }

                long capacity = GetRemainingCollectCapacity(product, maxTotal, maxPerProduct);
                int take = pq.Quantity.Value;
                if (capacity < take)
                {
                    take = (int)capacity;
                }

                if (take <= 0)
                {
                    continue;
                }

                Quantity removed = buffer.RemoveAsMuchAs(
                    product, new Quantity(take), false);
                if (removed.Value > 0)
                {
                    AddToPool(product, removed.Value);
                    collected += removed.Value;
                    if (m_config.GetBool("verbose_log", false))
                    {
                        Log.Info("[GlobalWarehouse] collect " + sourceName
                                 + " product=" + product.Id
                                 + " removed=" + removed.Value);
                    }
                }
            }

            return collected;
        }

        /// <summary>
        /// Fuel-burning generators are LayoutEntities with a regular
        /// ProductBuffer input and an optional output buffer. Their output is
        /// never a Machine output, so drain it here when it is a real
        /// ProductBuffer (virtual outputs are skipped).
        /// </summary>
        private long CollectFromGenerator(
            ElectricityGeneratorFromProduct generator, long maxTotal, long maxPerProduct)
        {
            if (generator == null || s_generatorOutputBufferField == null)
            {
                return 0;
            }

            try
            {
                object raw = s_generatorOutputBufferField.GetValue(generator);
                if (!(raw is Option<IPlainProductBuffer>))
                {
                    return 0;
                }

                Option<IPlainProductBuffer> option = (Option<IPlainProductBuffer>)raw;
                if (!option.HasValue)
                {
                    return 0;
                }

                ProductBuffer buffer = option.Value as ProductBuffer;
                if (buffer == null)
                {
                    return 0;
                }

                return CollectFromBuffer(
                    buffer, maxTotal, maxPerProduct,
                    generator.GetType().Name + " output");
            }
            catch (Exception ex)
            {
                if (m_config.GetBool("verbose_log", false))
                {
                    Log.Warning("[GlobalWarehouse] collect on generator "
                                + generator.GetType().Name + ": " + ex.Message);
                }

                return 0;
            }
        }

        /// <summary>
        /// Steam turbines keep their produced product in
        /// m_producedProductToOutput (a raw Quantity, not a ProductBuffer). The
        /// game already reports ProductCreated when that quantity is produced,
        /// so moving it into the pool only needs the pool's stored-stat mirror.
        /// </summary>
        private long CollectFromTurbine(
            MechPowerGeneratorFromProduct turbine, long maxTotal, long maxPerProduct)
        {
            if (turbine == null || s_turbineOutputQuantityField == null)
            {
                return 0;
            }

            try
            {
                MechPowerGeneratorFromProductProto proto = turbine.Prototype;
                if (proto == null || !proto.ProducedProduct.HasValue)
                {
                    return 0;
                }

                ProductQuantity produced = proto.ProducedProduct.Value;
                ProductProto product = produced.Product;
                if (product == null || product is VirtualProductProto)
                {
                    return 0;
                }

                Quantity current = (Quantity)s_turbineOutputQuantityField.GetValue(turbine);
                if (current.Value <= 0)
                {
                    return 0;
                }

                long capacity = GetRemainingCollectCapacity(product, maxTotal, maxPerProduct);
                int take = current.Value;
                if (capacity < take)
                {
                    take = (int)capacity;
                }

                if (take <= 0)
                {
                    return 0;
                }

                AddToPool(product, take);
                s_turbineOutputQuantityField.SetValue(
                    turbine, new Quantity(current.Value - take));
                if (m_config.GetBool("verbose_log", false))
                {
                    Log.Info("[GlobalWarehouse] collect turbine output product="
                             + product.Id + " removed=" + take);
                }

                return take;
            }
            catch (Exception ex)
            {
                if (m_config.GetBool("verbose_log", false))
                {
                    Log.Warning("[GlobalWarehouse] collect on turbine "
                                + turbine.GetType().Name + ": " + ex.Message);
                }

                return 0;
            }
        }

        /// <summary>
        /// Supplies product-fueled generators from their ProductBuffer input
        /// and steam turbines by filling the raw input quantity up to one
        /// vanilla recipe worth (ReceiveAsMuchAsFromPort uses the same limit).
        /// </summary>
        private long SupplyGenerators(
            List<ElectricityGeneratorFromProduct> generators,
            List<MechPowerGeneratorFromProduct> turbines, ref int logBudget)
        {
            bool verbose = m_config.GetBool("verbose_log", false);
            long supplied = 0;

            if (generators != null && s_generatorInputBufferField != null)
            {
                for (int i = 0; i < generators.Count; i++)
                {
                    ElectricityGeneratorFromProduct generator = generators[i];
                    if (generator == null)
                    {
                        continue;
                    }

                    try
                    {
                        ProductBuffer inputBuffer =
                            s_generatorInputBufferField.GetValue(generator) as ProductBuffer;
                        if (inputBuffer == null)
                        {
                            continue;
                        }

                        ProductProto product = inputBuffer.Product;
                        long pooled;
                        if (product == null
                            || !m_pool.TryGetValue(product, out pooled)
                            || pooled <= 0)
                        {
                            continue;
                        }

                        int usable = inputBuffer.UsableCapacity.Value;
                        if (usable <= 0 || !inputBuffer.CanStore(product, new Quantity(1)))
                        {
                            continue;
                        }

                        long want = Math.Min(
                            Math.Min(pooled, (long)usable), (long)MaxTransferPerCall);
                        if (want <= 0)
                        {
                            continue;
                        }

                        Quantity leftover = inputBuffer.StoreAsMuchAs(
                            product, new Quantity((int)want), false);
                        int stored = (int)want - leftover.Value;
                        if (stored <= 0)
                        {
                            continue;
                        }

                        AddToPool(product, -stored);
                        supplied += stored;
                        if (logBudget > 0)
                        {
                            logBudget--;
                            Log.Info("[GlobalWarehouse] supply generator "
                                     + generator.GetType().Name
                                     + " product=" + product.Id + " stored=" + stored);
                        }
                    }
                    catch (Exception ex)
                    {
                        if (verbose)
                        {
                            Log.Warning("[GlobalWarehouse] supply on generator "
                                        + generator.GetType().Name + ": " + ex.Message);
                        }
                    }
                }
            }

            if (turbines != null && s_turbineInputQuantityField != null)
            {
                for (int i = 0; i < turbines.Count; i++)
                {
                    MechPowerGeneratorFromProduct turbine = turbines[i];
                    if (turbine == null)
                    {
                        continue;
                    }

                    try
                    {
                        MechPowerGeneratorFromProductProto proto = turbine.Prototype;
                        if (proto == null)
                        {
                            continue;
                        }

                        ProductQuantity consumed = proto.ConsumedProduct;
                        ProductProto product = consumed.Product;
                        int need = consumed.Quantity.Value;
                        long pooled;
                        if (product == null
                            || need <= 0
                            || !m_pool.TryGetValue(product, out pooled)
                            || pooled <= 0)
                        {
                            continue;
                        }

                        Quantity current = (Quantity)s_turbineInputQuantityField.GetValue(turbine);
                        int space = need - current.Value;
                        if (space <= 0)
                        {
                            continue;
                        }

                        long want = Math.Min(
                            Math.Min(pooled, (long)space), (long)MaxTransferPerCall);
                        if (want <= 0)
                        {
                            continue;
                        }

                        AddToPool(product, -want);
                        s_turbineInputQuantityField.SetValue(
                            turbine, new Quantity(current.Value + (int)want));
                        supplied += want;
                        if (logBudget > 0)
                        {
                            logBudget--;
                            Log.Info("[GlobalWarehouse] supply turbine "
                                     + turbine.GetType().Name
                                     + " product=" + product.Id + " stored=" + want);
                        }
                    }
                    catch (Exception ex)
                    {
                        if (verbose)
                        {
                            Log.Warning("[GlobalWarehouse] supply on turbine "
                                        + turbine.GetType().Name + ": " + ex.Message);
                        }
                    }
                }
            }

            return supplied;
        }

        private long GetMaxTotalQuantity()
        {
            int max = m_config.GetInt("max_total_quantity", 0);
            return max > 0 ? (long)max : 0L;
        }

        /// <summary>
        /// Per-product capacity is a fixed value (default 10000) and does not
        /// grow with storage research. Base 0 disables the per-product limit entirely.
        /// </summary>
        public long GetMaxPerProduct()
        {
            int baseLimit = m_config.GetInt("per_product_cap", 10000);
            return baseLimit <= 0 ? 0L : (long)baseLimit;
        }

        /// <summary>
        /// Counts how many of the four vanilla storage research nodes are unlocked.
        /// </summary>
        public int GetUnlockedStorageTechCount()
        {
            if (m_protosDb == null)
            {
                return 0;
            }

            int count = 0;
            for (int i = 0; i < StorageTechIds.Length; i++)
            {
                try
                {
                    ResearchNodeProto node;
                    if (m_protosDb.TryGetProto<ResearchNodeProto>(
                            new ResearchNodeProto.ID(StorageTechIds[i]), out node)
                        && node != null
                        && node.IsUnlockedAndAvailable)
                    {
                        count++;
                    }
                }
                catch
                {
                }
            }

            return count;
        }

        /// <summary>
        /// Quick trade and other asset-manager operations ask the vanilla
        /// provider buffers whether a product can be removed. The virtual pool
        /// is not registered as a provider buffer, so expose it explicitly for
        /// the Harmony patches on AssetTransactionManager.
        /// </summary>
        public bool CanRemoveFromVirtualWarehouse(ProductQuantity pq)
        {
            if (!m_attached || !m_config.GetBool("enabled", true))
            {
                return false;
            }

            if (pq.IsEmpty || pq.Product == null || pq.Product.MixedCategory.HasValue)
            {
                return false;
            }

            long available;
            if (!m_pool.TryGetValue(pq.Product, out available))
            {
                return false;
            }

            return available >= (long)pq.Quantity.Value;
        }

        /// <summary>
        /// Removes the full requested quantity from the virtual pool for
        /// asset-manager consumers such as quick trade. Returns false if the
        /// pool cannot cover the whole request, leaving the vanilla path intact.
        /// </summary>
        public bool TryRemoveFromVirtualWarehouse(
            ProductQuantity pq, Nullable<DestroyReason> reason)
        {
            if (!CanRemoveFromVirtualWarehouse(pq))
            {
                return false;
            }

            long amount = (long)pq.Quantity.Value;
            AddToPool(pq.Product, -amount);

            if (reason.HasValue)
            {
                try
                {
                    m_products.ProductDestroyed(Option<Proto>.None, pq, reason.Value);
                }
                catch (Exception ex)
                {
                    Log.Warning("[GlobalWarehouse] quick trade destroy stats failed: " + ex.Message);
                }
            }

            return true;
        }

        private long GetRemainingCollectCapacity(
            ProductProto product, long maxTotal, long maxPerProduct)
        {
            long remaining = long.MaxValue;

            if (maxTotal > 0)
            {
                long byTotal = maxTotal - TotalPooledQuantity;
                if (byTotal < remaining)
                {
                    remaining = byTotal;
                }
            }

            if (maxPerProduct > 0)
            {
                long current;
                m_pool.TryGetValue(product, out current);
                long byProduct = maxPerProduct - current;
                if (byProduct < remaining)
                {
                    remaining = byProduct;
                }
            }

            return remaining > 0 ? remaining : 0;
        }

        private static List<T>[] CreatePriorityBuckets<T>()
        {
            return new List<T>[17];
        }

        private static int ClampPriority(int priority)
        {
            if (priority < 0)
            {
                return 0;
            }

            if (priority > 16)
            {
                return 16;
            }

            return priority;
        }

        private static void AddToPriorityBucket<T>(
            List<T>[] buckets, int priority, T item)
        {
            if (buckets == null || item == null)
            {
                return;
            }

            int p = ClampPriority(priority);
            if (buckets[p] == null)
            {
                buckets[p] = new List<T>();
            }

            buckets[p].Add(item);
        }

        private static int GetGeneralPriority(object entity)
        {
            if (entity == null)
            {
                return 9;
            }

            IEntityWithGeneralPriority priorityEntity = entity as IEntityWithGeneralPriority;
            if (priorityEntity != null)
            {
                return priorityEntity.GeneralPriority;
            }

            try
            {
                PropertyInfo prop = entity.GetType().GetProperty(
                    "GeneralPriority", BindingFlags.Public | BindingFlags.Instance);
                if (prop != null && prop.CanRead && prop.PropertyType == typeof(int))
                {
                    object value = prop.GetValue(entity, null);
                    if (value is int)
                    {
                        return (int)value;
                    }
                }
            }
            catch
            {
            }

            return 9;
        }

        private static int GetIntPropertyValue(
            object instance, string propertyName, int fallback)
        {
            if (instance == null || string.IsNullOrEmpty(propertyName))
            {
                return fallback;
            }

            try
            {
                PropertyInfo prop = instance.GetType().GetProperty(
                    propertyName, BindingFlags.Public | BindingFlags.Instance);
                if (prop != null && prop.CanRead && prop.PropertyType == typeof(int))
                {
                    object value = prop.GetValue(instance, null);
                    if (value is int)
                    {
                        return (int)value;
                    }
                }
            }
            catch
            {
            }

            return fallback;
        }

        private static int GetIntFieldValue(
            object instance, string fieldName, int fallback)
        {
            if (instance == null || string.IsNullOrEmpty(fieldName))
            {
                return fallback;
            }

            try
            {
                FieldInfo field = instance.GetType().GetField(
                    fieldName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (field != null && field.FieldType == typeof(int))
                {
                    object value = field.GetValue(instance);
                    if (value is int)
                    {
                        return (int)value;
                    }
                }
            }
            catch
            {
            }

            return fallback;
        }

        private static int GetStorageImportPriority(StorageBase storage)
        {
            Storage typedStorage = storage as Storage;
            if (typedStorage != null)
            {
                return typedStorage.ImportPriority;
            }

            return GetIntPropertyValue(
                storage, "ImportPriority", GetGeneralPriority(storage));
        }

        private static int GetStorageExportPriority(StorageBase storage)
        {
            Storage typedStorage = storage as Storage;
            if (typedStorage != null)
            {
                return typedStorage.ExportPriority;
            }

            return GetIntPropertyValue(
                storage, "ExportPriority", GetGeneralPriority(storage));
        }

        private static int GetConstructionPriority(ConstructionProgress construction)
        {
            if (construction == null)
            {
                return 9;
            }

            try
            {
                // GetPriority lives on the runtime subclass (EntityConstructionProgress),
                // not on the abstract ConstructionProgress base type.
                MethodInfo getPriority = construction.GetType().GetMethod(
                    "GetPriority",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (getPriority != null)
                {
                    object value = getPriority.Invoke(construction, null);
                    if (value is int)
                    {
                        return (int)value;
                    }
                }
            }
            catch
            {
            }

            return GetGeneralPriority(construction);
        }

        private static int GetShipyardSupplyPriority(Shipyard shipyard)
        {
            int general = GetGeneralPriority(shipyard);
            int fuel = GetIntFieldValue(shipyard, "m_fuelImportPriority", general);
            int worldCargo = GetIntFieldValue(
                shipyard, "m_worldCargoImportPriority", general);
            return Math.Min(fuel, worldCargo);
        }

        private static int GetShipyardCargoExportPriority(Shipyard shipyard)
        {
            return GetIntFieldValue(
                shipyard, "m_cargoExportPriority", GetGeneralPriority(shipyard));
        }

        private static int GetExtraSupplyPriority(IStaticEntity entity)
        {
            int general = GetGeneralPriority(entity);
            if (entity is CargoDepot)
            {
                return GetIntFieldValue(entity, "m_fuelImportPriority", general);
            }

            return general;
        }

        private static int GetExtraCollectPriority(IStaticEntity entity)
        {
            int general = GetGeneralPriority(entity);
            if (entity is CargoDepot)
            {
                return GetIntFieldValue(entity, "m_fuelExportPriority", general);
            }

            return general;
        }

        private long SupplyAll(
            List<Machine> machines, List<StorageBase> storages, List<Shipyard> shipyards,
            List<ElectricityGeneratorFromProduct> generators,
            List<MechPowerGeneratorFromProduct> turbines, List<IStaticEntity> extraBuildings,
            List<ConstructionProgress> constructions,
            bool supplyInputs, bool supplyConstruction)
        {
            if (m_pool.Count == 0)
            {
                return 0;
            }

            var products = new List<ProductProto>(m_pool.Keys);
            bool verbose = m_config.GetBool("verbose_log", false);
            int logBudget = verbose ? 40 : 0;
            long supplied = 0;

            List<Machine>[] machineBuckets = CreatePriorityBuckets<Machine>();
            List<StorageBase>[] storageBuckets = CreatePriorityBuckets<StorageBase>();
            List<Shipyard>[] shipyardBuckets = CreatePriorityBuckets<Shipyard>();
            List<ElectricityGeneratorFromProduct>[] generatorBuckets =
                CreatePriorityBuckets<ElectricityGeneratorFromProduct>();
            List<MechPowerGeneratorFromProduct>[] turbineBuckets =
                CreatePriorityBuckets<MechPowerGeneratorFromProduct>();
            List<IStaticEntity>[] extraBuckets = CreatePriorityBuckets<IStaticEntity>();
            List<ConstructionProgress>[] constructionBuckets =
                CreatePriorityBuckets<ConstructionProgress>();

            if (supplyInputs)
            {
                if (machines != null)
                {
                    for (int i = 0; i < machines.Count; i++)
                    {
                        Machine machine = machines[i];
                        if (machine != null)
                        {
                            AddToPriorityBucket(
                                machineBuckets, GetGeneralPriority(machine), machine);
                        }
                    }
                }

                if (generators != null)
                {
                    for (int i = 0; i < generators.Count; i++)
                    {
                        ElectricityGeneratorFromProduct generator = generators[i];
                        if (generator != null)
                        {
                            AddToPriorityBucket(
                                generatorBuckets, GetGeneralPriority(generator), generator);
                        }
                    }
                }

                if (turbines != null)
                {
                    for (int i = 0; i < turbines.Count; i++)
                    {
                        MechPowerGeneratorFromProduct turbine = turbines[i];
                        if (turbine != null)
                        {
                            AddToPriorityBucket(
                                turbineBuckets, GetGeneralPriority(turbine), turbine);
                        }
                    }
                }

                if (storages != null)
                {
                    for (int i = 0; i < storages.Count; i++)
                    {
                        StorageBase storage = storages[i];
                        if (storage != null)
                        {
                            AddToPriorityBucket(
                                storageBuckets, GetStorageImportPriority(storage), storage);
                        }
                    }
                }

                if (shipyards != null)
                {
                    for (int i = 0; i < shipyards.Count; i++)
                    {
                        Shipyard shipyard = shipyards[i];
                        if (shipyard != null)
                        {
                            AddToPriorityBucket(
                                shipyardBuckets, GetShipyardSupplyPriority(shipyard), shipyard);
                        }
                    }
                }

                if (extraBuildings != null)
                {
                    for (int i = 0; i < extraBuildings.Count; i++)
                    {
                        IStaticEntity entity = extraBuildings[i];
                        if (entity != null)
                        {
                            AddToPriorityBucket(
                                extraBuckets, GetExtraSupplyPriority(entity), entity);
                        }
                    }
                }
            }

            if (supplyConstruction && constructions != null)
            {
                for (int i = 0; i < constructions.Count; i++)
                {
                    ConstructionProgress construction = constructions[i];
                    if (construction != null)
                    {
                        AddToPriorityBucket(
                            constructionBuckets,
                            GetConstructionPriority(construction), construction);
                    }
                }
            }

            // Vanilla priorities are 0 (highest) .. 15 (lowest actionable);
            // 16 means "ignore". Supply higher-priority consumers first so
            // they receive the pool's stock first.
            for (int level = 0; level < 16; level++)
            {
                if (machineBuckets[level] != null)
                {
                    supplied += SupplyMachineList(
                        machineBuckets[level], products, ref logBudget);
                }

                supplied += SupplyGenerators(
                    generatorBuckets[level], turbineBuckets[level], ref logBudget);
                supplied += SupplyStorages(storageBuckets[level], ref logBudget);
                supplied += SupplyShipyards(shipyardBuckets[level], ref logBudget);
                supplied += SupplyExtraBuildings(extraBuckets[level], ref logBudget);

                if (supplyConstruction)
                {
                    supplied += SupplyConstructions(
                        constructionBuckets[level], ref logBudget);
                }
            }

            return supplied;
        }

        private long SupplyMachineList(
            List<Machine> machines, List<ProductProto> products, ref int logBudget)
        {
            long supplied = 0;
            bool verbose = m_config.GetBool("verbose_log", false);
            if (machines == null || s_inputBuffers == null)
            {
                return 0;
            }

            for (int i = 0; i < machines.Count; i++)
            {
                Machine machine = machines[i];
                if (machine == null)
                {
                    continue;
                }

                try
                {
                    foreach (ProductBuffer buffer in s_inputBuffers.Enumerate(machine))
                    {
                        Machine.MachineInputBuffer inputBuffer = buffer as Machine.MachineInputBuffer;
                        if (inputBuffer == null || inputBuffer.IsNotUsedByCurrentRecipes)
                        {
                            continue;
                        }

                        for (int p = 0; p < products.Count; p++)
                        {
                            ProductProto product = products[p];
                            long pooled;
                            if (!m_pool.TryGetValue(product, out pooled) || pooled <= 0)
                            {
                                continue;
                            }

                            bool canStore = inputBuffer.CanStore(product, new Quantity(1));
                            if (!canStore)
                            {
                                if (logBudget > 0)
                                {
                                    logBudget--;
                                    Log.Info("[GlobalWarehouse] supply-skip " + machine.GetType().Name
                                             + " inputProduct=" + (buffer.Product == null ? "<null>" : buffer.Product.Id)
                                             + " want=" + product.Id
                                             + " bufferQty=" + buffer.Quantity.Value
                                             + " capacity=" + buffer.UsableCapacity.Value);
                                }

                                continue;
                            }

                            int capacity = inputBuffer.UsableCapacity.Value;
                            if (capacity <= 0)
                            {
                                continue;
                            }

                            long wantLong = Math.Min(Math.Min(pooled, (long)capacity), (long)MaxTransferPerCall);
                            if (wantLong <= 0)
                            {
                                continue;
                            }

                            // StoreAsMuchAs returns the amount that did NOT fit, not the
                            // amount stored. Derive the stored amount from the request.
                            Quantity leftover = inputBuffer.StoreAsMuchAs(
                                product, new Quantity((int)wantLong), false);
                            int stored = (int)wantLong - leftover.Value;
                            if (stored <= 0)
                            {
                                continue;
                            }

                            AddToPool(product, -stored);
                            supplied += stored;
                            long remaining;
                            m_pool.TryGetValue(product, out remaining);
                            if (logBudget > 0)
                            {
                                logBudget--;
                                Log.Info("[GlobalWarehouse] supply " + machine.GetType().Name
                                         + " product=" + product.Id + " stored=" + stored
                                         + " remaining=" + remaining);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (verbose)
                    {
                        Log.Warning("[GlobalWarehouse] supply on " + machine.GetType().Name
                                    + ": " + ex.Message);
                    }
                }
            }

            return supplied;
        }

        /// <summary>
        /// Tops up ordinary storages from the virtual pool only while they are
        /// below their own minimum threshold. In vanilla the storage minimum is
        /// LogisticsBuffer.ImportUntilPercent (trucks stop taking stock below it).
        /// Stock between minimum and maximum is left untouched.
        /// </summary>
        private long SupplyStorages(List<StorageBase> storages, ref int logBudget)
        {
            if (storages == null || storages.Count == 0 || m_pool.Count == 0)
            {
                return 0;
            }

            bool verbose = m_config.GetBool("verbose_log", false);
            long supplied = 0;

            for (int i = 0; i < storages.Count; i++)
            {
                StorageBase storage = storages[i];
                if (storage == null)
                {
                    continue;
                }

                try
                {
                    Option<LogisticsBuffer> bufferOption = storage.Buffer;
                    if (!bufferOption.HasValue)
                    {
                        continue;
                    }

                    LogisticsBuffer buffer = bufferOption.Value;
                    if (buffer == null || buffer.CleaningMode)
                    {
                        continue;
                    }

                    // Cargo depot modules: only export modules (contract product
                    // assigned, module not in import mode) take goods from the
                    // virtual pool. Import/unassigned modules are filled by the
                    // ship and their contents are collected into the pool instead.
                    CargoDepotModule cargoModule = storage as CargoDepotModule;
                    bool cargoExportModule = cargoModule != null
                        && IsCargoDepotExportModule(cargoModule);
                    if (cargoModule != null && !cargoExportModule)
                    {
                        continue;
                    }

                    // Player-managed export threshold: no virtual warehouse
                    // replenishment either; vanilla truck clearing owns this storage.
                    if (!cargoExportModule && IsStorageExportThresholdActive(buffer))
                    {
                        continue;
                    }

                    ProductProto product = buffer.Product;
                    if (product == null || product.MixedCategory.HasValue)
                    {
                        continue;
                    }

                    long pooled;
                    if (!m_pool.TryGetValue(product, out pooled) || pooled <= 0)
                    {
                        continue;
                    }

                    Quantity quantity = buffer.Quantity;
                    Quantity minKeep = buffer.Capacity.ScaledBy(buffer.ImportUntilPercent);

                    // A fuel station only receives fuel from the virtual warehouse.
                    // Its default import threshold is 0%, which would otherwise mean
                    // "never refill"; treat that default as a request to keep the
                    // station topped up. An explicitly raised threshold is honored.
                    if (storage is FuelStation && minKeep.Value <= 0)
                    {
                        minKeep = buffer.Capacity;
                    }

                    // Export cargo depot modules must stay topped up so the
                    // contract ship can load continuously; their native import
                    // threshold is not used as a virtual warehouse limit.
                    if (cargoExportModule)
                    {
                        minKeep = buffer.Capacity;
                    }

                    // Overflow storage: once the virtual pool for this product
                    // is full, use a regular storage's "only accept belt/pipe
                    // input below this value" transport threshold as the
                    // maximum level the virtual warehouse may fill it to.
                    if (storage is Storage regularStorage)
                    {
                        long perProductCap = GetMaxPerProduct();
                        if (perProductCap > 0 && pooled >= perProductCap)
                        {
                            Quantity transportFill = buffer.Capacity.ScaledBy(
                                regularStorage.TransportUntilPercent);
                            if (transportFill.Value > minKeep.Value)
                            {
                                minKeep = transportFill;
                            }
                        }
                    }

                    long want = (long)minKeep.Value - (long)quantity.Value;
                    if (want <= 0)
                    {
                        continue;
                    }

                    if (want > pooled)
                    {
                        want = pooled;
                    }

                    int usable = buffer.UsableCapacity.Value;
                    if (usable <= 0)
                    {
                        continue;
                    }

                    if (want > (long)usable)
                    {
                        want = usable;
                    }

                    if (want > (long)MaxTransferPerCall)
                    {
                        want = MaxTransferPerCall;
                    }

                    if (want <= 0 || !buffer.CanStore(product, new Quantity(1)))
                    {
                        continue;
                    }

                    // StoreAsMuchAs returns the amount that did NOT fit, not the
                    // amount stored. Derive the stored amount from the request.
                    Quantity leftover = buffer.StoreAsMuchAs(
                        product, new Quantity((int)want), false);
                    int stored = (int)want - leftover.Value;
                    if (stored <= 0)
                    {
                        continue;
                    }

                    AddToPool(product, -stored);
                    supplied += stored;
                    long remaining;
                    m_pool.TryGetValue(product, out remaining);
                    if (logBudget > 0)
                    {
                        logBudget--;
                        Log.Info("[GlobalWarehouse] supply storage " + storage.GetType().Name
                                 + " product=" + product.Id + " stored=" + stored
                                 + " qty=" + buffer.Quantity.Value
                                 + " min=" + minKeep.Value
                                 + " remaining=" + remaining);
                    }
                }
                catch (Exception ex)
                {
                    if (verbose)
                    {
                        Log.Warning("[GlobalWarehouse] supply on storage " + storage.GetType().Name
                                    + ": " + ex.Message);
                    }
                }
            }

            return supplied;
        }

        /// <summary>
        /// Supplies products from the virtual pool directly into the input
        /// buffers of buildings that are currently under construction. Only
        /// positive construction progress is handled; deconstruction projects
        /// and paused sites are skipped.
        /// </summary>
        private long SupplyConstructions(List<ConstructionProgress> constructions, ref int logBudget)
        {
            if (constructions == null || constructions.Count == 0 || m_pool.Count == 0)
            {
                return 0;
            }

            bool verbose = m_config.GetBool("verbose_log", false);
            long supplied = 0;

            for (int i = 0; i < constructions.Count; i++)
            {
                ConstructionProgress construction = constructions[i];
                if (construction == null
                    || construction.IsDone
                    || construction.IsDeconstruction
                    || construction.IsPaused)
                {
                    continue;
                }

                try
                {
                    ImmutableArray<ProductBuffer> buffers = construction.ConstructionBuffers;
                    for (int b = 0; b < buffers.Length; b++)
                    {
                        ProductBuffer buffer = buffers[b];
                        if (buffer == null)
                        {
                            continue;
                        }

                        ProductProto product = buffer.Product;
                        if (product == null || product.MixedCategory.HasValue)
                        {
                            continue;
                        }

                        long pooled;
                        if (!m_pool.TryGetValue(product, out pooled) || pooled <= 0)
                        {
                            continue;
                        }

                        int usable = buffer.UsableCapacity.Value;
                        if (usable <= 0 || !buffer.CanStore(product, new Quantity(1)))
                        {
                            continue;
                        }

                        long want = Math.Min(Math.Min(pooled, (long)usable), (long)MaxTransferPerCall);
                        if (want <= 0)
                        {
                            continue;
                        }

                        // StoreAsMuchAs returns the amount that did NOT fit, not the
                        // amount stored. Derive the stored amount from the request.
                        Quantity leftover = buffer.StoreAsMuchAs(
                            product, new Quantity((int)want), false);
                        int stored = (int)want - leftover.Value;
                        if (stored <= 0)
                        {
                            continue;
                        }

                        AddToPool(product, -stored);
                        supplied += stored;
                        long remaining;
                        m_pool.TryGetValue(product, out remaining);
                        if (logBudget > 0)
                        {
                            logBudget--;
                            Log.Info("[GlobalWarehouse] supply construction "
                                     + construction.GetType().Name
                                     + " product=" + product.Id + " stored=" + stored
                                     + " remaining=" + remaining);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (verbose)
                    {
                        Log.Warning("[GlobalWarehouse] supply on construction "
                                    + construction.GetType().Name + ": " + ex.Message);
                    }
                }
            }

            return supplied;
        }

        /// <summary>
        /// Supplies the shipyard's world-entity construction buffers (fuel for
        /// ships is only topped up when its import threshold is configured).
        /// Ship repair/modification progress buffers are handled through
        /// SupplyConstructions because they are regular ConstructionProgress
        /// buffers registered by the shipyard.
        /// </summary>
        private long SupplyShipyards(List<Shipyard> shipyards, ref int logBudget)
        {
            if (shipyards == null || shipyards.Count == 0 || m_pool.Count == 0)
            {
                return 0;
            }

            bool verbose = m_config.GetBool("verbose_log", false);
            long supplied = 0;

            for (int i = 0; i < shipyards.Count; i++)
            {
                Shipyard shipyard = shipyards[i];
                if (shipyard == null)
                {
                    continue;
                }

                try
                {
                    if (s_shipyardWorldConstructBuffersField != null)
                    {
                        System.Collections.IEnumerable buffers =
                            s_shipyardWorldConstructBuffersField.GetValue(shipyard)
                                as System.Collections.IEnumerable;
                        if (buffers != null)
                        {
                            foreach (object item in buffers)
                            {
                                ProductBuffer buffer = item as ProductBuffer;
                                if (buffer == null)
                                {
                                    continue;
                                }

                                supplied += SupplyShipyardBuffer(
                                    buffer, buffer.Capacity, "shipyard construct buffer",
                                    ref logBudget);
                            }
                        }
                    }

                    LogisticsBuffer fuel = shipyard.FuelBuffer as LogisticsBuffer;
                    if (fuel != null && !fuel.CleaningMode)
                    {
                        Quantity minKeep = fuel.Capacity.ScaledBy(fuel.ImportUntilPercent);
                        supplied += SupplyShipyardBuffer(
                            fuel, minKeep, "shipyard fuel", ref logBudget);
                    }
                }
                catch (Exception ex)
                {
                    if (verbose)
                    {
                        Log.Warning("[GlobalWarehouse] supply on shipyard "
                                    + shipyard.GetType().Name + ": " + ex.Message);
                    }
                }
            }

            return supplied;
        }

        private long CollectFromExtraBuilding(
            IStaticEntity entity, long maxTotal, long maxPerProduct)
        {
            if (entity == null)
            {
                return 0;
            }

            bool verbose = m_config.GetBool("verbose_log", false);
            long collected = 0;
            try
            {
                NuclearReactor reactor = entity as NuclearReactor;
                if (reactor != null)
                {
                    collected += CollectExtraBuffers(
                        reactor,
                        new[] { "m_steamOutBufferConcrete", "m_coolantOutBufferConcrete",
                                "m_spentFuelBuffers", "m_enrichmentOutputBuffer" },
                        maxTotal, maxPerProduct, "nuclear reactor");
                    return collected;
                }

                DataCenter dataCenter = entity as DataCenter;
                if (dataCenter != null)
                {
                    collected += CollectExtraBuffers(
                        dataCenter,
                        new[] { "m_coolantOutBufferConcrete" },
                        maxTotal, maxPerProduct, "data center");
                    return collected;
                }

                WasteSortingPlant wasteSorting = entity as WasteSortingPlant;
                if (wasteSorting != null)
                {
                    collected += CollectExtraBuffers(
                        wasteSorting, new[] { "m_outputBuffers" },
                        maxTotal, maxPerProduct, "waste sorting plant");
                    return collected;
                }

                OreSortingPlant oreSorting = entity as OreSortingPlant;
                if (oreSorting != null)
                {
                    collected += CollectExtraBuffers(
                        oreSorting, new[] { "m_outputBuffers" },
                        maxTotal, maxPerProduct, "ore sorting plant");
                    return collected;
                }

                Farm farm = entity as Farm;
                if (farm != null)
                {
                    collected += CollectExtraBuffers(
                        farm, new[] { "m_outputBuffers" },
                        maxTotal, maxPerProduct, "farm");
                    return collected;
                }

                AnimalFarm animalFarm = entity as AnimalFarm;
                if (animalFarm != null)
                {
                    collected += CollectExtraBuffers(
                        animalFarm, new[] { "m_productProducedBuffer", "m_carcassBuffer" },
                        maxTotal, maxPerProduct, "animal farm");
                    return collected;
                }

                SettlementServiceModule serviceModule = entity as SettlementServiceModule;
                if (serviceModule != null)
                {
                    collected += CollectExtraBuffers(
                        serviceModule, new[] { "m_outputBufferConcrete" },
                        maxTotal, maxPerProduct, "settlement service module");
                    return collected;
                }

                ResearchLab researchLab = entity as ResearchLab;
                if (researchLab != null)
                {
                    collected += CollectExtraBuffers(
                        researchLab, new[] { "m_outputBuffer" },
                        maxTotal, maxPerProduct, "research lab");
                    return collected;
                }

                TrainStationFuel stationFuel = entity as TrainStationFuel;
                if (stationFuel != null)
                {
                    collected += CollectExtraBuffers(
                        stationFuel, new[] { "m_wasteBuffer" },
                        maxTotal, maxPerProduct, "train station fuel");
                    return collected;
                }

                TradeDock tradeDock = entity as TradeDock;
                if (tradeDock != null)
                {
                    // Trade dock cargo consists of products bought through quick
                    // trade (or moved by its own logistics) and is held in
                    // m_cargo. Collect those cargo buffers into the virtual
                    // warehouse; never supply this building from the pool.
                    collected += CollectExtraBuffers(
                        tradeDock, new[] { "m_cargo" },
                        maxTotal, maxPerProduct, "trade dock");
                    return collected;
                }

                CargoDepot cargoDepot = entity as CargoDepot;
                if (cargoDepot != null)
                {
                    collected += CollectCargoDepotFuel(cargoDepot, maxTotal, maxPerProduct);
                    return collected;
                }
            }
            catch (Exception ex)
            {
                if (verbose)
                {
                    Log.Warning("[GlobalWarehouse] collect on " + entity.GetType().Name
                                + ": " + ex.Message);
                }
            }

            return collected;
        }

        private long CollectExtraBuffers(
            object building, string[] fieldNames, long maxTotal, long maxPerProduct,
            string sourceName)
        {
            long collected = 0;
            if (building == null || fieldNames == null)
            {
                return 0;
            }

            for (int i = 0; i < fieldNames.Length; i++)
            {
                foreach (ProductBuffer buffer in EnumerateFieldBuffers(building, fieldNames[i]))
                {
                    collected += CollectFromBuffer(
                        buffer, maxTotal, maxPerProduct, sourceName);
                }
            }

            return collected;
        }

        private long SupplyExtraBuildings(List<IStaticEntity> extras, ref int logBudget)
        {
            if (extras == null || extras.Count == 0 || m_pool.Count == 0)
            {
                return 0;
            }

            bool verbose = m_config.GetBool("verbose_log", false);
            long supplied = 0;
            for (int i = 0; i < extras.Count; i++)
            {
                IStaticEntity entity = extras[i];
                if (entity == null)
                {
                    continue;
                }

                try
                {
                    NuclearReactor reactor = entity as NuclearReactor;
                    if (reactor != null)
                    {
                        supplied += SupplyExtraBuffers(
                            reactor,
                            new[] { "m_waterInBufferConcrete", "m_coolantInBufferConcrete",
                                    "m_fuelInBuffers", "m_enrichmentInputBuffer" },
                            ref logBudget, "nuclear reactor");
                        continue;
                    }

                    DataCenter dataCenter = entity as DataCenter;
                    if (dataCenter != null)
                    {
                        supplied += SupplyExtraBuffers(
                            dataCenter, new[] { "m_coolantInBufferConcrete" },
                            ref logBudget, "data center");
                        continue;
                    }

                    WasteSortingPlant wasteSorting = entity as WasteSortingPlant;
                    if (wasteSorting != null)
                    {
                        supplied += SupplyExtraBuffers(
                            wasteSorting, new[] { "m_inputBuffers" },
                            ref logBudget, "waste sorting plant");
                        continue;
                    }

                    Farm farm = entity as Farm;
                    if (farm != null)
                    {
                        supplied += SupplyExtraBuffers(
                            farm,
                            new[] { "m_soilWaterBufferConcrete", "m_importedWaterBuffer" },
                            ref logBudget, "farm");
                        supplied += SupplyFarmFertilizer(farm, ref logBudget);
                        continue;
                    }

                    AnimalFarm animalFarm = entity as AnimalFarm;
                    if (animalFarm != null)
                    {
                        supplied += SupplyExtraBuffers(
                            animalFarm,
                            new[] { "m_foodInputBufferConcrete", "m_waterInputBufferConcrete" },
                            ref logBudget, "animal farm");
                        continue;
                    }

                    SettlementFoodModule foodModule = entity as SettlementFoodModule;
                    if (foodModule != null)
                    {
                        supplied += SupplyExtraBuffers(
                            foodModule, new[] { "m_buffersPerSlot" },
                            ref logBudget, "settlement food module");
                        continue;
                    }

                    SettlementServiceModule serviceModule = entity as SettlementServiceModule;
                    if (serviceModule != null)
                    {
                        supplied += SupplyExtraBuffers(
                            serviceModule, new[] { "m_inputBufferConcrete" },
                            ref logBudget, "settlement service module");
                        continue;
                    }

                    Hospital hospital = entity as Hospital;
                    if (hospital != null)
                    {
                        supplied += SupplyExtraBuffers(
                            hospital, new[] { "m_buffersPerSlot" },
                            ref logBudget, "hospital");
                        continue;
                    }

                    RocketLaunchPad rocketPad = entity as RocketLaunchPad;
                    if (rocketPad != null)
                    {
                        supplied += SupplyExtraBuffers(
                            rocketPad,
                            new[] { "m_waterBufferConcrete", "m_cargoBuffers" },
                            ref logBudget, "rocket launch pad");
                        continue;
                    }

                    ResearchLab researchLab = entity as ResearchLab;
                    if (researchLab != null)
                    {
                        supplied += SupplyExtraBuffers(
                            researchLab, new[] { "m_inputBuffer" },
                            ref logBudget, "research lab");
                        continue;
                    }

                    TrainDepot trainDepot = entity as TrainDepot;
                    if (trainDepot != null)
                    {
                        supplied += SupplyExtraBuffers(
                            trainDepot, new[] { "m_buffers" },
                            ref logBudget, "train depot");
                        continue;
                    }

                    VehicleDepotBase vehicleDepot = entity as VehicleDepotBase;
                    if (vehicleDepot != null)
                    {
                        supplied += SupplyExtraBuffers(
                            vehicleDepot, new[] { "m_buffers" },
                            ref logBudget, "vehicle depot");
                        continue;
                    }

                    CargoDepot cargoDepot = entity as CargoDepot;
                    if (cargoDepot != null)
                    {
                        supplied += SupplyCargoDepotFuel(cargoDepot, ref logBudget);
                        continue;
                    }

                    TrainStationFuel stationFuel = entity as TrainStationFuel;
                    if (stationFuel != null)
                    {
                        supplied += SupplyExtraBuffers(
                            stationFuel,
                            new[] { "m_primaryBuffer", "m_secondaryBuffer" },
                            ref logBudget, "train station fuel");
                    }
                }
                catch (Exception ex)
                {
                    if (verbose)
                    {
                        Log.Warning("[GlobalWarehouse] supply on " + entity.GetType().Name
                                    + ": " + ex.Message);
                    }
                }
            }

            return supplied;
        }

        private long SupplyExtraBuffers(
            object building, string[] fieldNames, ref int logBudget, string sourceName)
        {
            long supplied = 0;
            if (building == null || fieldNames == null)
            {
                return 0;
            }

            for (int i = 0; i < fieldNames.Length; i++)
            {
                foreach (ProductBuffer buffer in EnumerateFieldBuffers(building, fieldNames[i]))
                {
                    supplied += SupplyShipyardBuffer(
                        buffer, buffer.Capacity, sourceName, ref logBudget);
                }
            }

            return supplied;
        }

        private long SupplyFarmFertilizer(Farm farm, ref int logBudget)
        {
            if (farm == null || s_farmFertilizerCountField == null)
            {
                return 0;
            }

            ProductProto fertilizer = FindPoolProductByName("Fertilizer");
            if (fertilizer == null)
            {
                return 0;
            }

            long pooled;
            if (!m_pool.TryGetValue(fertilizer, out pooled) || pooled <= 0)
            {
                return 0;
            }

            int current = ((Quantity)s_farmFertilizerCountField.GetValue(farm)).Value;
            int capacity = farm.StoredFertilizerCapacity.Value;
            long want = (long)capacity - current;
            if (want <= 0)
            {
                return 0;
            }

            if (want > pooled)
            {
                want = pooled;
            }

            if (want > MaxTransferPerCall)
            {
                want = MaxTransferPerCall;
            }

            if (want <= 0)
            {
                return 0;
            }

            s_farmFertilizerCountField.SetValue(
                farm, new Quantity(current + (int)want));
            AddToPool(fertilizer, -want);
            if (logBudget > 0)
            {
                logBudget--;
                Log.Info("[GlobalWarehouse] supply farm fertilizer product=" + fertilizer.Id
                         + " stored=" + want + " qty=" + (current + (int)want));
            }

            return want;
        }

        private long CollectCargoDepotFuel(
            CargoDepot depot, long maxTotal, long maxPerProduct)
        {
            LogisticsBuffer fuel = GetCargoDepotFuel(depot);
            if (fuel == null || fuel.CleaningMode)
            {
                return 0;
            }

            ProductProto product = fuel.Product;
            if (product == null
                || product.MixedCategory.HasValue
                || product is VirtualProductProto)
            {
                return 0;
            }

            Quantity keep = fuel.Capacity.ScaledBy(fuel.ImportUntilPercent);
            long over = (long)fuel.Quantity.Value - (long)keep.Value;
            if (over <= 0)
            {
                return 0;
            }

            long capacity = GetRemainingCollectCapacity(product, maxTotal, maxPerProduct);
            long takeLong = Math.Min(Math.Min(over, capacity), (long)MaxTransferPerCall);
            if (takeLong <= 0 || !fuel.CanRemove(product, new Quantity(1)))
            {
                return 0;
            }

            Quantity removed = fuel.RemoveAsMuchAs(
                product, new Quantity((int)takeLong), false);
            if (removed.Value <= 0)
            {
                return 0;
            }

            AddToPool(product, removed.Value);
            if (m_config.GetBool("verbose_log", false))
            {
                Log.Info("[GlobalWarehouse] collect cargo depot fuel product=" + product.Id
                         + " removed=" + removed.Value);
            }

            return removed.Value;
        }

        private long SupplyCargoDepotFuel(CargoDepot depot, ref int logBudget)
        {
            LogisticsBuffer fuel = GetCargoDepotFuel(depot);
            if (fuel == null || fuel.CleaningMode)
            {
                return 0;
            }

            Quantity minKeep = fuel.Capacity.ScaledBy(fuel.ImportUntilPercent);
            return SupplyShipyardBuffer(fuel, minKeep, "cargo depot fuel", ref logBudget);
        }

        private static LogisticsBuffer GetCargoDepotFuel(CargoDepot depot)
        {
            if (depot == null || s_cargoDepotFuelField == null)
            {
                return null;
            }

            return s_cargoDepotFuelField.GetValue(depot) as LogisticsBuffer;
        }

        private ProductProto FindPoolProductByName(string keyword)
        {
            foreach (KeyValuePair<ProductProto, long> kv in m_pool)
            {
                if (kv.Key != null
                    && kv.Value > 0
                    && kv.Key.Id.ToString().IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return kv.Key;
                }
            }

            return null;
        }

        private static IEnumerable<ProductBuffer> EnumerateFieldBuffers(
            object building, string fieldName)
        {
            if (building == null || string.IsNullOrEmpty(fieldName))
            {
                yield break;
            }

            FieldInfo field = null;
            for (Type type = building.GetType(); type != null && field == null; type = type.BaseType)
            {
                field = type.GetField(
                    fieldName,
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public
                    | BindingFlags.DeclaredOnly);
            }

            if (field == null)
            {
                yield break;
            }

            object value = field.GetValue(building);
            foreach (ProductBuffer buffer in EnumerateBufferValue(value))
            {
                yield return buffer;
            }
        }

        private static IEnumerable<ProductBuffer> EnumerateBufferValue(object value)
        {
            if (value == null)
            {
                yield break;
            }

            ProductBuffer direct = value as ProductBuffer;
            if (direct != null)
            {
                yield return direct;
                yield break;
            }

            Type type = value.GetType();
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Option<>))
            {
                PropertyInfo hasValue = type.GetProperty("HasValue");
                if (hasValue != null && hasValue.GetValue(value, null) is bool
                    && (bool)hasValue.GetValue(value, null))
                {
                    object optionInner = null;
                    bool hasInner = false;
                    PropertyInfo optionValue = type.GetProperty("Value");
                    if (optionValue != null)
                    {
                        optionInner = optionValue.GetValue(value, null);
                        hasInner = true;
                    }
                    else
                    {
                        FieldInfo optionValueField = type.GetField("Value");
                        if (optionValueField != null)
                        {
                            optionInner = optionValueField.GetValue(value);
                            hasInner = true;
                        }
                    }

                    if (hasInner)
                    {
                        foreach (ProductBuffer buffer in EnumerateBufferValue(optionInner))
                        {
                            yield return buffer;
                        }
                    }
                }

                yield break;
            }

            if (type.IsGenericType
                && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            {
                PropertyInfo kvValue = type.GetProperty("Value");
                if (kvValue != null)
                {
                    foreach (ProductBuffer buffer in EnumerateBufferValue(
                                 kvValue.GetValue(value, null)))
                    {
                        yield return buffer;
                    }
                }

                yield break;
            }

            System.Collections.IEnumerable enumerable = value as System.Collections.IEnumerable;
            if (enumerable != null && !(value is string))
            {
                foreach (object item in enumerable)
                {
                    foreach (ProductBuffer buffer in EnumerateBufferValue(item))
                    {
                        yield return buffer;
                    }
                }
            }
        }

        private long SupplyShipyardBuffer(
            ProductBuffer buffer, Quantity target, string sourceName, ref int logBudget)
        {
            if (buffer == null)
            {
                return 0;
            }

            ProductProto product = buffer.Product;
            if (product == null || product.MixedCategory.HasValue)
            {
                return 0;
            }

            long pooled;
            if (!m_pool.TryGetValue(product, out pooled) || pooled <= 0)
            {
                return 0;
            }

            long want = (long)target.Value - (long)buffer.Quantity.Value;
            if (want <= 0)
            {
                return 0;
            }

            if (want > pooled)
            {
                want = pooled;
            }

            int usable = buffer.UsableCapacity.Value;
            if (usable <= 0)
            {
                return 0;
            }

            if (want > (long)usable)
            {
                want = usable;
            }

            if (want > (long)MaxTransferPerCall)
            {
                want = MaxTransferPerCall;
            }

            if (want <= 0 || !buffer.CanStore(product, new Quantity(1)))
            {
                return 0;
            }

            Quantity leftover = buffer.StoreAsMuchAs(
                product, new Quantity((int)want), false);
            int stored = (int)want - leftover.Value;
            if (stored <= 0)
            {
                return 0;
            }

            AddToPool(product, -stored);
            if (logBudget > 0)
            {
                logBudget--;
                long remaining;
                m_pool.TryGetValue(product, out remaining);
                Log.Info("[GlobalWarehouse] supply " + sourceName
                         + " product=" + product.Id + " stored=" + stored
                         + " remaining=" + remaining);
            }

            return stored;
        }

        private void OnBeforeSave()
        {
            SavePoolState();
        }

        private void LoadPoolState()
        {
            if (m_poolLoaded)
            {
                return;
            }

            m_poolLoaded = true;

            try
            {
                string state = m_config.GetString(PoolStateKey, string.Empty);
                if (string.IsNullOrEmpty(state))
                {
                    return;
                }

                string entriesPart = state;
                bool legacyStatsMarker = false;
                bool hasMirror = false;
                string mirrorPart = null;
                int headerSep = state.IndexOf('|');
                if (headerSep >= 0)
                {
                    string header = state.Substring(0, headerSep);
                    if (header.StartsWith("game=", StringComparison.Ordinal))
                    {
                        string savedGame = DecodeGameName(header.Substring(5));
                        string currentGame = CurrentGameName();
                        if (!string.Equals(savedGame, currentGame, StringComparison.Ordinal))
                        {
                            Log.Info("[GlobalWarehouse] saved pool belongs to another game ('"
                                     + savedGame + "', current='" + currentGame + "'); not restored");
                            return;
                        }

                        entriesPart = state.Substring(headerSep + 1);
                        if (entriesPart.StartsWith("stats=2|", StringComparison.Ordinal))
                        {
                            // Version 0.9.11 format: saves how much of each product's
                            // StoredAvailableQuantity was the virtual pool, so a load can
                            // rebuild the physical baseline without trusting a marker.
                            entriesPart = entriesPart.Substring(8);
                            int mirrorSep = entriesPart.IndexOf('|');
                            if (!entriesPart.StartsWith("mirror=", StringComparison.Ordinal)
                                || mirrorSep < 7)
                            {
                                Log.Warning("[GlobalWarehouse] malformed v2 pool state header; pool not restored");
                                return;
                            }

                            mirrorPart = entriesPart.Substring(7, mirrorSep - 7);
                            entriesPart = entriesPart.Substring(mirrorSep + 1);
                            hasMirror = true;
                        }
                        else if (entriesPart.StartsWith("stats=1|", StringComparison.Ordinal))
                        {
                            // Version 0.3.0 format. Some upgraded saves carry this marker
                            // while their statistics were never actually given the virtual
                            // stock; that legacy case is detected below.
                            legacyStatsMarker = true;
                            entriesPart = entriesPart.Substring(8);
                        }
                    }
                }

                var protoOpt = m_resolver.TryResolve<ProtosDb>();
                if (protoOpt.IsNone)
                {
                    Log.Warning("[GlobalWarehouse] ProtosDb unavailable, saved pool not restored");
                    return;
                }

                ProtosDb protosDb = protoOpt.ValueOrThrow("ProtosDb");
                var savedMirror = new Dictionary<ProductProto, long>();
                if (hasMirror && !string.IsNullOrEmpty(mirrorPart))
                {
                    ParseProductAmounts(protosDb, mirrorPart, savedMirror);
                }

                string[] entries = entriesPart.Split(';');
                int restoredTypes = 0;
                long restoredTotal = 0;

                foreach (string entry in entries)
                {
                    if (string.IsNullOrEmpty(entry))
                    {
                        continue;
                    }

                    int sep = entry.LastIndexOf('=');
                    if (sep <= 0 || sep >= entry.Length - 1)
                    {
                        continue;
                    }

                    string id = entry.Substring(0, sep).Trim();
                    long amount;
                    if (id.Length == 0
                        || !long.TryParse(entry.Substring(sep + 1).Trim(), out amount)
                        || amount <= 0)
                    {
                        continue;
                    }

                    ProductProto product;
                    if (!protosDb.TryGetProto<ProductProto>(new Proto.ID(id), out product)
                        || product == null
                        || product is VirtualProductProto)
                    {
                        continue;
                    }

                    AddToPool(product, amount, false);
                    restoredTypes++;
                    restoredTotal += amount;
                }

                if (restoredTypes > 0 || savedMirror.Count > 0)
                {
                    string statsLog = "statistics unavailable";
                    if (m_statsAvailable)
                    {
                        if (hasMirror)
                        {
                            ReconcileStatsWithSavedMirror(savedMirror);
                            statsLog = "statistics reconciled";
                        }
                        else if (legacyStatsMarker)
                        {
                            if (LegacyStatsLookMissing())
                            {
                                m_statsVirtual.Clear();
                                ApplyStatsForWholePool();
                                SetStatsMirrorToPool();
                                statsLog = "legacy statistics repaired";
                            }
                            else
                            {
                                SetStatsMirrorToPool();
                                statsLog = "statistics already included";
                            }
                        }
                        else
                        {
                            // Older (0.2.x) saves never reported the virtual stock
                            // to the game's ProductStats.
                            m_statsVirtual.Clear();
                            ApplyStatsForWholePool();
                            SetStatsMirrorToPool();
                            statsLog = "statistics updated";
                        }
                    }

                    Log.Info("[GlobalWarehouse] restored pool: types=" + restoredTypes
                             + " total=" + restoredTotal
                             + " (" + statsLog + ")");
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] load pool state failed: " + ex.Message);
            }
        }

        private void SavePoolState()
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append("game=");
                sb.Append(EncodeGameName(CurrentGameName()));
                sb.Append("|stats=2|mirror=");
                bool firstMirrorEntry = true;
                foreach (KeyValuePair<ProductProto, long> kv in m_statsVirtual)
                {
                    if (kv.Key == null || kv.Value <= 0)
                    {
                        continue;
                    }

                    if (!firstMirrorEntry)
                    {
                        sb.Append(';');
                    }

                    firstMirrorEntry = false;
                    sb.Append(kv.Key.Id.ToString());
                    sb.Append('=');
                    sb.Append(kv.Value);
                }

                sb.Append('|');
                bool firstEntry = true;
                foreach (KeyValuePair<ProductProto, long> kv in m_pool)
                {
                    if (kv.Key == null || kv.Value <= 0)
                    {
                        continue;
                    }

                    if (!firstEntry)
                    {
                        sb.Append(';');
                    }

                    firstEntry = false;
                    sb.Append(kv.Key.Id.ToString());
                    sb.Append('=');
                    sb.Append(kv.Value);
                }

                string error;
                if (!m_config.TrySetValue(PoolStateKey, sb.ToString(), out error))
                {
                    Log.Warning("[GlobalWarehouse] save pool state failed: " + error);
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] save pool state failed: " + ex.Message);
            }
        }

        private void AddToPool(ProductProto product, long amount, bool updateGameStats = true)
        {
            if (product == null || amount == 0)
            {
                return;
            }

            // Virtual products such as air pollution are not real goods and
            // must never enter the virtual warehouse. Keep them in the vanilla
            // system so pollution production/health calculations work normally.
            if (product is VirtualProductProto)
            {
                return;
            }

            long current;
            m_pool.TryGetValue(product, out current);
            long next = current + amount;
            if (next < 0)
            {
                next = 0;
            }

            long actualDelta = next - current;
            if (next <= 0)
            {
                m_pool.Remove(product);
            }
            else
            {
                m_pool[product] = next;
            }

            if (actualDelta == 0)
            {
                return;
            }

            m_poolRevision++;

            // Mirror the virtual stock into the game's product statistics so the
            // right-hand pinned-products HUD and the statistics window include it.
            if (updateGameStats)
            {
                AdjustGameStats(product, actualDelta);
            }
        }

        private void ApplyStatsForWholePool()
        {
            if (!m_statsAvailable)
            {
                return;
            }

            foreach (KeyValuePair<ProductProto, long> kv in m_pool)
            {
                AdjustGameStats(kv.Key, kv.Value);
            }
        }

        internal void ReapplyVirtualStockToStatistics()
        {
            if (!m_attached || !m_statsAvailable)
            {
                return;
            }

            try
            {
                m_statsVirtual.Clear();
                ApplyStatsForWholePool();
                SetStatsMirrorToPool();
                Log.Info("[GlobalWarehouse] re-applied virtual stock to statistics after external reset");
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] re-apply virtual stock failed: " + ex.Message);
            }
        }

        private static void ParseProductAmounts(
            ProtosDb protosDb, string text, Dictionary<ProductProto, long> target)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            foreach (string entry in text.Split(';'))
            {
                if (string.IsNullOrEmpty(entry))
                {
                    continue;
                }

                int sep = entry.LastIndexOf('=');
                if (sep <= 0 || sep >= entry.Length - 1)
                {
                    continue;
                }

                string id = entry.Substring(0, sep).Trim();
                long amount;
                if (id.Length == 0
                    || !long.TryParse(entry.Substring(sep + 1).Trim(), out amount)
                    || amount <= 0)
                {
                    continue;
                }

                ProductProto product;
                if (!protosDb.TryGetProto<ProductProto>(new Proto.ID(id), out product)
                    || product == null
                    || product is VirtualProductProto)
                {
                    continue;
                }

                target[product] = amount;
            }
        }

        private void ReconcileStatsWithSavedMirror(Dictionary<ProductProto, long> savedMirror)
        {
            if (!m_statsAvailable)
            {
                return;
            }

            var products = new HashSet<ProductProto>();
            foreach (KeyValuePair<ProductProto, long> kv in m_pool)
            {
                if (kv.Key != null)
                {
                    products.Add(kv.Key);
                }
            }
            foreach (KeyValuePair<ProductProto, long> kv in savedMirror)
            {
                if (kv.Key != null)
                {
                    products.Add(kv.Key);
                }
            }

            m_statsVirtual.Clear();
            foreach (ProductProto product in products)
            {
                if (product == null || product.IsExcludedFromStats || product is VirtualProductProto)
                {
                    continue;
                }

                long poolAmount;
                long mirrorAmount;
                m_pool.TryGetValue(product, out poolAmount);
                savedMirror.TryGetValue(product, out mirrorAmount);
                if (poolAmount <= 0 && mirrorAmount <= 0)
                {
                    continue;
                }

                try
                {
                    ProductStats stats = m_products.GetStatsFor(product);
                    if (stats == null)
                    {
                        continue;
                    }

                    long current = (long)stats.StoredAvailableQuantity.Value;
                    long includedVirtual = mirrorAmount;

                    // Some other mods (for example Tweaks++'s pinned-products refresh)
                    // can reset StoredAvailableQuantity after a save was made. In that
                    // case the saved mirror is stale: the stat no longer contains the
                    // virtual stock, so treat the included amount as zero and add the
                    // whole pool back instead of subtracting the stale mirror.
                    if (current < mirrorAmount || current < poolAmount)
                    {
                        includedVirtual = 0;
                        Log.Warning("[GlobalWarehouse] statistics reset detected for "
                                    + product.Id + " (stored=" + current
                                    + ", saved mirror=" + mirrorAmount
                                    + ", pool=" + poolAmount + "); re-adding virtual stock");
                    }

                    long target = current - includedVirtual + poolAmount;
                    if (target < 0)
                    {
                        target = 0;
                    }

                    long delta = target - current;
                    if (delta != 0)
                    {
                        AdjustGameStats(product, delta);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning("[GlobalWarehouse] reconcile stats for " + product.Id + " failed: " + ex.Message);
                }
            }

            SetStatsMirrorToPool();
        }

        private bool LegacyStatsLookMissing()
        {
            if (!m_statsAvailable)
            {
                return false;
            }

            int missingCount = 0;
            string sample = string.Empty;
            try
            {
                foreach (KeyValuePair<ProductProto, long> kv in m_pool)
                {
                    if (kv.Key == null || kv.Value <= 0
                        || kv.Key.IsExcludedFromStats || kv.Key is VirtualProductProto)
                    {
                        continue;
                    }

                    ProductStats stats = m_products.GetStatsFor(kv.Key);
                    if (stats == null)
                    {
                        continue;
                    }

                    long stored = (long)stats.StoredAvailableQuantity.Value;
                    if (stored < kv.Value)
                    {
                        missingCount++;
                        if (sample.Length < 160)
                        {
                            if (sample.Length > 0)
                            {
                                sample += ", ";
                            }
                            sample += kv.Key.Id + "=" + stored + "/pool=" + kv.Value;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] legacy stats check failed: " + ex.Message);
                return false;
            }

            if (missingCount > 0)
            {
                Log.Warning("[GlobalWarehouse] legacy stats missing virtual stock for "
                            + missingCount + " product(s): " + sample);
                return true;
            }

            return false;
        }

        private void SetStatsMirrorToPool()
        {
            m_statsVirtual.Clear();
            foreach (KeyValuePair<ProductProto, long> kv in m_pool)
            {
                if (kv.Key == null || kv.Value <= 0
                    || kv.Key.IsExcludedFromStats || kv.Key is VirtualProductProto)
                {
                    continue;
                }

                m_statsVirtual[kv.Key] = kv.Value;
            }
        }

        private void AdjustGameStats(ProductProto product, long delta)
        {
            if (!m_statsAvailable || product == null || delta == 0)
            {
                return;
            }

            // Virtual products are never collected into the warehouse, but keep
            // this guard as a safety net: they are not part of the normal
            // ProductStats table and mirroring them would spam warnings.
            if (product.IsExcludedFromStats || product is VirtualProductProto)
            {
                return;
            }

            try
            {
                ProductStats stats = m_products.GetStatsFor(product);
                if (stats == null)
                {
                    return;
                }

                long before = (long)stats.StoredAvailableQuantity.Value;
                if (delta > 0)
                {
                    while (delta > 0)
                    {
                        int step = delta > int.MaxValue ? int.MaxValue : (int)delta;
                        stats.StoredAvailableQuantityChange(new Quantity(step), false);
                        delta -= step;
                    }
                }
                else
                {
                    long decrease = Math.Min(-delta, (long)stats.StoredAvailableQuantity.Value);
                    while (decrease > 0)
                    {
                        int step = decrease > int.MaxValue ? int.MaxValue : (int)decrease;
                        stats.StoredAvailableQuantityChange(new Quantity(-step), false);
                        decrease -= step;
                    }
                }

                long applied = (long)stats.StoredAvailableQuantity.Value - before;
                if (applied != 0)
                {
                    long currentVirtual;
                    m_statsVirtual.TryGetValue(product, out currentVirtual);
                    currentVirtual += applied;
                    if (currentVirtual <= 0)
                    {
                        m_statsVirtual.Remove(product);
                    }
                    else
                    {
                        m_statsVirtual[product] = currentVirtual;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] update product stats failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Machine input/output buffers live in private LystStruct fields
        /// (m_inputBuffers / m_outputBuffers), which are structs that do not
        /// implement IEnumerable. Cache the field and its Count/indexer.
        /// </summary>
        private sealed class BufferFieldAccessor
        {
            private readonly FieldInfo m_field;
            private readonly PropertyInfo m_count;
            private readonly PropertyInfo m_item;

            private BufferFieldAccessor(FieldInfo field, PropertyInfo count, PropertyInfo item)
            {
                m_field = field;
                m_count = count;
                m_item = item;
            }

            public static BufferFieldAccessor Create(string fieldName)
            {
                FieldInfo field = typeof(Machine).GetField(
                    fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
                if (field == null)
                {
                    Log.Warning("[GlobalWarehouse] field not found: " + fieldName);
                    return null;
                }

                PropertyInfo count = field.FieldType.GetProperty(
                    "Count", BindingFlags.Instance | BindingFlags.Public);
                PropertyInfo item = field.FieldType.GetProperty(
                    "Item", BindingFlags.Instance | BindingFlags.Public);

                if (count == null || item == null)
                {
                    Log.Warning("[GlobalWarehouse] buffer collection has no Count/Item: "
                                + field.FieldType.FullName);
                    return null;
                }

                return new BufferFieldAccessor(field, count, item);
            }

            public IEnumerable<ProductBuffer> Enumerate(Machine machine)
            {
                object collection = m_field.GetValue(machine);
                if (collection == null)
                {
                    yield break;
                }

                int count = (int)m_count.GetValue(collection, null);
                for (int index = 0; index < count; index++)
                {
                    object entry = m_item.GetValue(collection, new object[] { index });
                    ProductBuffer buffer = entry as ProductBuffer;
                    if (buffer != null)
                    {
                        yield return buffer;
                    }
                }
            }
        }
    }
}
