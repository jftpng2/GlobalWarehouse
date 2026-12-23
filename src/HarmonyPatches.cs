using System;
using System.Reflection;
using HarmonyLib;
using Mafi;
using Mafi.Core;
using Mafi.Core.Economy;
using Mafi.Core.Factory.Machines;
using Mafi.Core.Products;

namespace GlobalWarehouse
{
    /// <summary>
    /// Event-driven output drain: runs immediately after a machine pushes a
    /// finished recipe into its output buffers, so the buffers are empty before
    /// the game's sendOutputs() checks for a transport connection.
    /// </summary>
    internal static class HarmonyPatches
    {
        private const string HarmonyId = "GlobalWarehouse.Harmony";

        private static Harmony s_harmony;
        private static bool s_recipePatched;
        private static bool s_outputsPatched;
        private static bool s_assetPatched;
        private static bool s_canRemovePatched;
        private static bool s_tryRemovePatched;
        private static bool s_removeAsMuchPatched;
        private static bool s_tweaksPatched;

        public static void Apply()
        {
            try
            {
                MethodInfo recipePostfix = typeof(HarmonyPatches).GetMethod(
                    "OnRecipePushed", BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo outputsPostfix = typeof(HarmonyPatches).GetMethod(
                    "OnOutputsSent", BindingFlags.Static | BindingFlags.NonPublic);
                if (recipePostfix == null || outputsPostfix == null)
                {
                    Log.Warning("[GlobalWarehouse] Harmony postfix not found");
                    return;
                }

                if (s_harmony == null)
                {
                    s_harmony = new Harmony(HarmonyId);
                }

                Harmony harmony = s_harmony;

                if (!s_recipePatched
                    && PatchMethod(harmony, "tryPushFinishedRecipeToBuffers", recipePostfix))
                {
                    s_recipePatched = true;
                    Log.Info("[GlobalWarehouse] Harmony patch applied: Machine.tryPushFinishedRecipeToBuffers");
                }

                if (!s_outputsPatched
                    && PatchMethod(harmony, "sendOutputs", outputsPostfix))
                {
                    s_outputsPatched = true;
                    Log.Info("[GlobalWarehouse] Harmony patch applied: Machine.sendOutputs");
                }

                if (!s_assetPatched && PatchAssetTransactionManager(harmony))
                {
                    s_assetPatched = true;
                }

                // Tweaks++ may be enabled after this mod has already run its first
                // Initialize (for example from the in-game mod manager). Keep retrying
                // this optional compatibility patch until Tweaks++ is actually visible.
                if (!s_tweaksPatched && PatchTweaksCompatibility(harmony))
                {
                    s_tweaksPatched = true;
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] Harmony patch failed: " + ex);
            }
        }

        private static bool PatchMethod(Harmony harmony, string methodName, MethodInfo postfix)
        {
            MethodInfo target = AccessTools.Method(typeof(Machine), methodName);
            if (target == null)
            {
                Log.Warning("[GlobalWarehouse] Harmony target not found: " + methodName);
                return false;
            }

            harmony.Patch(target, postfix: new HarmonyMethod(postfix));
            return true;
        }

        private static bool PatchAssetTransactionManager(Harmony harmony)
        {
            bool patchedAny = false;

            try
            {
                MethodInfo canRemove = AccessTools.Method(
                    typeof(AssetTransactionManager),
                    "CanRemoveProduct",
                    new[] { typeof(ProductQuantity) });
                MethodInfo tryRemove = AccessTools.Method(
                    typeof(AssetTransactionManager),
                    "TryRemoveProduct",
                    new[] { typeof(ProductQuantity), typeof(Nullable<DestroyReason>) });
                MethodInfo removeAsMuch = AccessTools.Method(
                    typeof(AssetTransactionManager),
                    "RemoveAsMuchAs",
                    new[] { typeof(ProductQuantity), typeof(Nullable<DestroyReason>) });

                MethodInfo canRemovePostfix = typeof(HarmonyPatches).GetMethod(
                    "OnCanRemoveProduct",
                    BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo tryRemovePrefix = typeof(HarmonyPatches).GetMethod(
                    "OnTryRemoveProduct",
                    BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo removeAsMuchPrefix = typeof(HarmonyPatches).GetMethod(
                    "OnRemoveAsMuchAs",
                    BindingFlags.Static | BindingFlags.NonPublic);

                if (!s_canRemovePatched && canRemove != null && canRemovePostfix != null)
                {
                    harmony.Patch(canRemove, postfix: new HarmonyMethod(canRemovePostfix));
                    s_canRemovePatched = true;
                    Log.Info("[GlobalWarehouse] Harmony patch applied: AssetTransactionManager.CanRemoveProduct");
                    patchedAny = true;
                }

                if (!s_tryRemovePatched && tryRemove != null && tryRemovePrefix != null)
                {
                    harmony.Patch(tryRemove, prefix: new HarmonyMethod(tryRemovePrefix));
                    s_tryRemovePatched = true;
                    Log.Info("[GlobalWarehouse] Harmony patch applied: AssetTransactionManager.TryRemoveProduct");
                    patchedAny = true;
                }

                if (!s_removeAsMuchPatched && removeAsMuch != null && removeAsMuchPrefix != null)
                {
                    harmony.Patch(removeAsMuch, prefix: new HarmonyMethod(removeAsMuchPrefix));
                    s_removeAsMuchPatched = true;
                    Log.Info("[GlobalWarehouse] Harmony patch applied: AssetTransactionManager.RemoveAsMuchAs");
                    patchedAny = true;
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] AssetTransactionManager patch failed: " + ex.Message);
            }

            return patchedAny;
        }

        private static bool PatchTweaksCompatibility(Harmony harmony)
        {
            try
            {
                Type tweaksType = AccessTools.TypeByName("TweaksPP.PinnedProductsRefresh");
                if (tweaksType == null)
                {
                    return false;
                }

                MethodInfo oneShot = AccessTools.Method(tweaksType, "RunOneShotOnSim", Type.EmptyTypes);
                MethodInfo postfix = typeof(HarmonyPatches).GetMethod(
                    "AfterTweaksPinnedRefresh", BindingFlags.Static | BindingFlags.NonPublic);
                if (oneShot == null || postfix == null)
                {
                    Log.Warning("[GlobalWarehouse] Tweaks++ PinnedProductsRefresh.RunOneShotOnSim not found");
                    return false;
                }

                harmony.Patch(oneShot, postfix: new HarmonyMethod(postfix));
                Log.Info("[GlobalWarehouse] compatibility patch applied: Tweaks++ PinnedProductsRefresh.RunOneShotOnSim");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] Tweaks++ compatibility patch failed: " + ex.Message);
                return false;
            }
        }

        private static void AfterTweaksPinnedRefresh()
        {
            try
            {
                WarehouseService service = WarehouseService.Active;
                if (service != null)
                {
                    service.ReapplyVirtualStockToStatistics();
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] AfterTweaksPinnedRefresh failed: " + ex.Message);
            }
        }

        private static void OnCanRemoveProduct(ProductQuantity pq, ref bool __result)
        {
            try
            {
                if (__result)
                {
                    return;
                }

                WarehouseService service = WarehouseService.Active;
                if (service != null && service.CanRemoveFromVirtualWarehouse(pq))
                {
                    __result = true;
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] OnCanRemoveProduct failed: " + ex.Message);
            }
        }

        private static bool OnTryRemoveProduct(
            ProductQuantity pq,
            Nullable<DestroyReason> reason,
            ref bool __result)
        {
            try
            {
                WarehouseService service = WarehouseService.Active;
                if (service != null && service.TryRemoveFromVirtualWarehouse(pq, reason))
                {
                    __result = true;
                    return false;
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] OnTryRemoveProduct failed: " + ex.Message);
            }

            return true;
        }

        private static bool OnRemoveAsMuchAs(
            ProductQuantity pq,
            Nullable<DestroyReason> reason,
            ref Quantity __result)
        {
            try
            {
                WarehouseService service = WarehouseService.Active;
                if (service != null && service.TryRemoveFromVirtualWarehouse(pq, reason))
                {
                    __result = Quantity.Zero;
                    return false;
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] OnRemoveAsMuchAs failed: " + ex.Message);
            }

            return true;
        }

        private static void OnRecipePushed(Machine __instance)
        {
            try
            {
                WarehouseService service = WarehouseService.Active;
                if (service != null)
                {
                    service.OnMachineProduced(__instance);
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] OnRecipePushed failed: " + ex.Message);
            }
        }

        private static void OnOutputsSent(Machine __instance)
        {
            try
            {
                WarehouseService service = WarehouseService.Active;
                if (service != null)
                {
                    service.OnMachineOutputsSent(__instance);
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[GlobalWarehouse] OnOutputsSent failed: " + ex.Message);
            }
        }
    }
}
