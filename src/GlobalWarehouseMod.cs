using System;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Game;
using Mafi.Core.Mods;
using Mafi.Core.Prototypes;

namespace GlobalWarehouse
{
    /// <summary>
    /// Mod entry point. Implements IMod directly; this mod adds no game content
    /// (no prototypes, no dependencies) and only registers runtime logic.
    /// Lifecycle order: RegisterPrototypes -> RegisterDependencies -> EarlyInit -> Initialize.
    /// </summary>
    public sealed class GlobalWarehouseMod : IMod
    {
        public ModManifest Manifest { get; }

        public bool IsUiOnly { get; }

        public Option<IConfig> ModConfig { get; }

        public ModJsonConfig JsonConfig { get; set; }

        private WarehouseService m_service;
        private GlobalWarehouseUiHost m_uiHost;

        public GlobalWarehouseMod(ModManifest manifest)
        {
            Manifest = manifest;
            IsUiOnly = false;
            ModConfig = Option<IConfig>.None;
            JsonConfig = new ModJsonConfig(this);
        }

        public void RegisterPrototypes(ProtoRegistrator registrator)
        {
        }

        public void RegisterDependencies(
            DependencyResolverBuilder depBuilder,
            ProtosDb protosDb,
            bool gameWasLoaded)
        {
        }

        public void EarlyInit(DependencyResolver resolver)
        {
        }

        public void Initialize(DependencyResolver resolver, bool gameWasLoaded)
        {
            try
            {
                if (m_uiHost != null)
                {
                    m_uiHost.DisposeHost();
                    m_uiHost = null;
                }

                if (m_service != null)
                {
                    m_service.Detach();
                }

                HarmonyPatches.Apply();

                m_service = new WarehouseService(resolver, JsonConfig);
                m_service.Attach();

                GlobalWarehouseKeybinds.Register();
                m_uiHost = GlobalWarehouseUiHost.Create(m_service, resolver);

                Log.Info("[GlobalWarehouse] initialized (gameWasLoaded=" + gameWasLoaded + ")");
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] Initialize failed: " + ex);
            }
        }

        public void MigrateJsonConfig(VersionSlim savedVersion, Dict<string, object> savedValues)
        {
        }

        public void Dispose()
        {
            try
            {
                if (m_uiHost != null)
                {
                    m_uiHost.DisposeHost();
                    m_uiHost = null;
                }

                if (m_service != null)
                {
                    m_service.Detach();
                    m_service = null;
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] Dispose failed: " + ex.Message);
            }
        }
    }
}
