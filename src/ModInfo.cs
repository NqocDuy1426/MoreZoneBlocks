using System;
using System.Reflection;
using ICities;
using CitiesHarmony.API;
using HarmonyLib;

namespace MoreZoneBlocks
{
    public sealed class ModInfo : IUserMod
    {
        public const string HARMONY_ID = "com.ngocduy.morezoneblocks";
        public const string MOD_NAME = "More Zone Blocks v1.0.1 by NgocDuy";
        public const string MOD_DESCRIPTION = "Expands Zone Block capacity from 48K to 64K (65,535 blocks) with Two-Stream Vanilla Save Preservation, 64-block simulation pacing, and Simulation-thread safe GC. By NgocDuy.";

        public string Name => MOD_NAME;
        public string Description => MOD_DESCRIPTION;

        public void OnEnabled()
        {
            HarmonyHelper.DoOnHarmonyReady(() =>
            {
                Patcher.PatchAll();
            });
        }

        public void OnDisabled()
        {
            if (HarmonyHelper.IsHarmonyInstalled)
            {
                Patcher.UnpatchAll();
            }
        }
    }

    public sealed class LoadingExtension : LoadingExtensionBase
    {
        public override void OnLevelLoaded(LoadMode mode)
        {
            base.OnLevelLoaded(mode);

            if (mode != LoadMode.LoadGame && mode != LoadMode.NewGame && mode != LoadMode.NewGameFromScenario && mode != LoadMode.LoadScenario)
            {
                return;
            }

            Log.Info("Game level loaded. Verifying MoreZoneBlocks expansion state...");
            ZoneCustomizer.EnsureExpanded(ColossalFramework.Singleton<ZoneManager>.instance);

            if (mode == LoadMode.LoadGame)
            {
                SimulationManager sm = ColossalFramework.Singleton<SimulationManager>.instance;
                if (sm != null)
                {
                    sm.AddAction(SaveSanitizer.RepairMissingZoneBlocks);
                }
            }
        }
    }

    /// <summary>
    /// Runs during SimulationManager.Data.Serialize BEFORE m_serializableDataStorage is written
    /// (both in vanilla and under MoreNodesSegments' Priority.First SimulationManager prefix).
    /// Ensures MoreZoneBlocks_Extended and masked segment pointers are ready before serialization.
    /// </summary>
    public sealed class SaveSanitizerDataExtension : SerializableDataExtensionBase
    {
        public override void OnSaveData()
        {
            SaveSanitizer.EnsurePreparedForSave();
        }
    }

    internal static class Patcher
    {
        private static bool s_isPatched = false;

        public static void PatchAll()
        {
            if (s_isPatched) return;

            try
            {
                Log.Info("Applying MoreZoneBlocks Harmony patches...");
                Harmony harmony = new Harmony(ModInfo.HARMONY_ID);

                // 1. Áp dụng các patch mở rộng 64K ZoneBlocks và bảo vệ vòng lặp
                ZonePatches.Apply(harmony);
                LoopGuardPatches.Apply(harmony);

                // 2. Áp dụng StreamTagShield (manual patch cho 2-string overload)
                StreamTagShield.ApplyManual(harmony);

                // 3. DayNightDeadlockShield (nested [HarmonyPatch] classes)
                DayNightDeadlockShield.ApplyManual(harmony);

                s_isPatched = true;
                Log.Info("MoreZoneBlocks Harmony patches applied successfully.");
            }
            catch (Exception ex)
            {
                Log.Exception(ex, "Patcher.PatchAll");
            }
        }

        public static void UnpatchAll()
        {
            if (!s_isPatched) return;

            try
            {
                Harmony harmony = new Harmony(ModInfo.HARMONY_ID);
                harmony.UnpatchAll(ModInfo.HARMONY_ID);
                s_isPatched = false;
                Log.Info("MoreZoneBlocks unpatched successfully.");
            }
            catch (Exception ex)
            {
                Log.Exception(ex, "Patcher.UnpatchAll");
            }
        }
    }
}

