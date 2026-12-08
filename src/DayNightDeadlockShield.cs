using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ColossalFramework;
using ColossalFramework.IO;

namespace MoreZoneBlocks
{
    /// <summary>
    /// DayNightDeadlockShield:
    /// Protects the game loading pipeline from deadlocks and infinite freezes:
    /// 1. DayNightProperties.InitializeProperties: Replaces with safe coroutine wrapped in try-catch so MapTheme/asset faults never abandon the loading profiler.
    /// 2. LoadingManager.WaitUntilEssentialScenesLoaded: Replaces infinite Monitor.Wait on m_loadingLock with bounded timeout so simulation thread never hangs at EventManager.AfterDeserialize.
    /// 3. TerrainManager.LateUpdateData: Bounded timeout on m_lastUpdatedPatch spin-wait loop so terrain thread faults never deadlock the simulation thread.
    /// 4. TerrainManager.UpdateData: Finalizer armor suppressing crashes during terrain patch setup.
    /// 5. PathManager.WaitForAllPaths: Bounded timeout guard preventing pathfinder hangs.
    /// 6. LoadingManager.QuitApplication: Immediate wake-up pulse on all locks so process never hangs when quitting.
    /// </summary>
    public static class DayNightDeadlockShield
    {
        public static void ApplyManual(Harmony harmony)
        {
            Log.Info("[DayNightDeadlockShield] ApplyManual starting...");
            int patchCount = 0;
            Type outerType = typeof(DayNightDeadlockShield);
            Type[] nestedTypes = outerType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic);
            Log.Info("[DayNightDeadlockShield] Found " + nestedTypes.Length + " nested types");
            foreach (Type nested in nestedTypes)
            {
                try
                {
                    var attrs = nested.GetCustomAttributes(typeof(HarmonyPatch), false);
                    if (attrs != null && attrs.Length > 0)
                    {
                        Log.Info("[DayNightDeadlockShield] Patching " + nested.Name + "...");
                        harmony.CreateClassProcessor(nested).Patch();
                        patchCount++;
                        Log.Info("[DayNightDeadlockShield] Patched " + nested.Name + " ✓");
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning("[DayNightDeadlockShield] Failed to patch " + nested.Name + ": " + ex.Message);
                }
            }
            Log.Info("[DayNightDeadlockShield] Applied " + patchCount + " nested patches ✓");
        }

        // ====================================================================
        // 1. DayNightProperties.InitializeProperties
        // ====================================================================
        [HarmonyPatch(typeof(DayNightProperties), "InitializeProperties")]
        public static class DayNightProperties_InitializeProperties_Patch
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            public static bool Prefix(DayNightProperties __instance, ref IEnumerator __result)
            {
                __result = SafeInitializePropertiesCoroutine(__instance);
                return false;
            }

            private static IEnumerator SafeInitializePropertiesCoroutine(DayNightProperties dnp)
            {
                var lm = Singleton<LoadingManager>.instance;
                LoadingProfiler lp = (lm != null) ? lm.m_loadingProfilerMain : null;
                if (lp != null)
                {
                    try { lp.BeginLoading("Daynight Properties"); } catch { }
                }

                try
                {
                    if (dnp != null && Singleton<SimulationManager>.exists)
                    {
                        var meta = Singleton<SimulationManager>.instance.m_metaData;
                        var mtmd = (meta != null) ? meta.m_MapThemeMetaData : null;
                        if (mtmd != null)
                        {
                            try { dnp.m_Longitude = mtmd.longitude; } catch { }
                            try { dnp.m_Latitude = mtmd.latitude; } catch { }
                            try { dnp.m_SunSize = mtmd.sunSize; } catch { }
                            try { dnp.m_SunAnisotropyFactor = mtmd.sunAnisotropy; } catch { }
                            try
                            {
                                if (mtmd.moonTexture != null)
                                {
                                    dnp.m_MoonTexture = mtmd.moonTexture.Instantiate() as Texture;
                                    if (dnp.m_MoonTexture != null)
                                    {
                                        dnp.m_MoonTexture.wrapMode = TextureWrapMode.Clamp;
                                    }
                                }
                            }
                            catch { }
                            try { dnp.m_MoonSize = mtmd.moonSize; } catch { }
                            try { dnp.m_MoonInnerCorona = mtmd.moonInnerCorona; } catch { }
                            try { dnp.m_MoonOuterCorona = mtmd.moonOuterCorona; } catch { }
                            try { dnp.m_RayleighScattering = mtmd.rayleight; } catch { }
                            try { dnp.m_MieScattering = mtmd.mie; } catch { }
                            try { dnp.m_Exposure = mtmd.exposure; } catch { }
                            try { dnp.m_StarsIntensity = mtmd.starsIntensity; } catch { }
                            try { dnp.m_OuterSpaceIntensity = mtmd.outerSpaceIntensity; } catch { }
                            try { dnp.m_SkyTint = mtmd.skyTint; } catch { }
                            try { dnp.m_NightHorizonColor = mtmd.nightHorizonColor; } catch { }
                            try
                            {
                                if (dnp.m_NightZenithColor != null)
                                {
                                    var colorKeys = dnp.m_NightZenithColor.colorKeys;
                                    var alphaKeys = dnp.m_NightZenithColor.alphaKeys;
                                    if (colorKeys != null && colorKeys.Length >= 4)
                                    {
                                        colorKeys[0].color = colorKeys[3].color = mtmd.lateNightZenithColor;
                                        colorKeys[1].color = colorKeys[2].color = mtmd.earlyNightZenithColor;
                                        dnp.m_NightZenithColor.SetKeys(colorKeys, alphaKeys);
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                    Log.Info("[DayNightDeadlockShield] DayNightProperties initialized safely ✓");
                }
                catch (Exception ex)
                {
                    Log.Warning("[DayNightDeadlockShield] DayNightProperties exception caught and guarded: " + ex.Message);
                }
                finally
                {
                    if (lp != null)
                    {
                        try { lp.EndLoading(); } catch { }
                    }
                }
                yield return 0;
            }
        }

        // ====================================================================
        // 2. LoadingManager.WaitUntilEssentialScenesLoaded
        // ====================================================================
        [HarmonyPatch(typeof(LoadingManager), "WaitUntilEssentialScenesLoaded")]
        public static class LoadingManager_WaitUntilEssentialScenesLoaded_Patch
        {
            private static FieldInfo s_fLoadingLock;
            private static FieldInfo s_fTerminated;

            private static bool IsTerminated(LoadingManager lm)
            {
                if (lm == null) return false;
                if (s_fTerminated == null)
                {
                    s_fTerminated = typeof(LoadingManager).GetField("m_terminated", BindingFlags.NonPublic | BindingFlags.Instance);
                }
                return (bool)(s_fTerminated?.GetValue(lm) ?? false);
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            public static bool Prefix(LoadingManager __instance)
            {
                if (__instance == null) return true;
                try
                {
                    if (__instance.m_essentialScenesLoaded) return false;

                    int waited = 0;
                    const int maxWait = 300000; // 5 minutes — must wait for all 600+ assets to load
                    const int logInterval = 30000; // Log every 30 seconds
                    while (!__instance.m_essentialScenesLoaded && !IsTerminated(__instance) && waited < maxWait)
                    {
                        System.Threading.Thread.Sleep(100);
                        waited += 100;
                        if (waited % logInterval == 0)
                        {
                            Log.Info(string.Format("[DayNightDeadlockShield] Still waiting for essential scenes... ({0}s elapsed)", waited / 1000));
                        }
                    }

                    if (!__instance.m_essentialScenesLoaded)
                    {
                        Log.Warning(string.Format("[DayNightDeadlockShield] WaitUntilEssentialScenesLoaded timeout ({0}ms). Forcing m_essentialScenesLoaded=true to break deadlock ✓", waited));
                        __instance.m_essentialScenesLoaded = true;

                        if (s_fLoadingLock == null)
                        {
                            s_fLoadingLock = typeof(LoadingManager).GetField("m_loadingLock", BindingFlags.NonPublic | BindingFlags.Instance);
                        }
                        if (s_fLoadingLock != null)
                        {
                            object lockObj = s_fLoadingLock.GetValue(__instance);
                            if (lockObj != null)
                            {
                                lock (lockObj)
                                {
                                    System.Threading.Monitor.PulseAll(lockObj);
                                }
                            }
                        }
                    }
                    return false; // Skip the vanilla infinite while loop!
                }
                catch (Exception ex)
                {
                    Log.Warning("[DayNightDeadlockShield] Error in WaitUntilEssentialScenesLoaded_Prefix: " + ex.Message);
                    return true;
                }
            }
        }

        // ====================================================================
        // 3. TerrainManager.LateUpdateData
        // ====================================================================
        [HarmonyPatch(typeof(TerrainManager), "LateUpdateData", new Type[] { typeof(SimulationManager.UpdateMode) })]
        public static class TerrainManager_LateUpdateData_Patch
        {
            private static FieldInfo s_fLastUpdatedPatch;
            private static FieldInfo s_fUpdateLock;

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            public static bool Prefix(TerrainManager __instance, SimulationManager.UpdateMode mode)
            {
                if (__instance == null) return true;
                try
                {
                    if (s_fLastUpdatedPatch == null)
                    {
                        s_fLastUpdatedPatch = typeof(TerrainManager).GetField("m_lastUpdatedPatch", BindingFlags.NonPublic | BindingFlags.Instance);
                    }
                    if (s_fUpdateLock == null)
                    {
                        s_fUpdateLock = typeof(TerrainManager).GetField("m_updateLock", BindingFlags.NonPublic | BindingFlags.Instance)
                                     ?? typeof(TerrainManager).GetField("m_terrainLock", BindingFlags.NonPublic | BindingFlags.Instance);
                    }

                    if (s_fLastUpdatedPatch != null)
                    {
                        int lastPatch = (int)s_fLastUpdatedPatch.GetValue(__instance);
                        if (lastPatch != 80)
                        {
                            int waited = 0;
                            const int maxWait = 2500; // 2.5s bounded wait
                            while (waited < maxWait && (int)s_fLastUpdatedPatch.GetValue(__instance) != 80 && (Singleton<SimulationManager>.exists && !Singleton<SimulationManager>.instance.Terminated))
                            {
                                System.Threading.Thread.Sleep(20);
                                waited += 20;
                            }

                            lastPatch = (int)s_fLastUpdatedPatch.GetValue(__instance);
                            if (lastPatch != 80)
                            {
                                Log.Warning(string.Format("[DayNightDeadlockShield] TerrainManager.m_lastUpdatedPatch={0} timed out after {1}ms. Forcing m_lastUpdatedPatch=80 to eliminate spin deadlock ✓", lastPatch, waited));
                                s_fLastUpdatedPatch.SetValue(__instance, 80);

                                if (s_fUpdateLock != null)
                                {
                                    object lockObj = s_fUpdateLock.GetValue(__instance);
                                    if (lockObj != null)
                                    {
                                        lock (lockObj)
                                        {
                                            System.Threading.Monitor.PulseAll(lockObj);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning("[DayNightDeadlockShield] Error in TerrainManager_LateUpdateData_Prefix: " + ex.Message);
                    try
                    {
                        if (s_fLastUpdatedPatch != null) s_fLastUpdatedPatch.SetValue(__instance, 80);
                    }
                    catch { }
                }
                return true; // Let vanilla finish enabling water flow
            }
        }

        // ====================================================================
        // 4. TerrainManager.UpdateData Finalizer
        // ====================================================================
        [HarmonyPatch(typeof(TerrainManager), "UpdateData", new Type[] { typeof(SimulationManager.UpdateMode) })]
        public static class TerrainManager_UpdateData_Patch
        {
            [HarmonyFinalizer]
            public static Exception Finalizer(Exception __exception, TerrainManager __instance)
            {
                if (__exception != null)
                {
                    Log.Warning("[DayNightDeadlockShield] Handled TerrainManager.UpdateData exception safely: " + __exception.Message);
                }
                return null; // Suppress crash
            }
        }

        // ====================================================================
        // 5. PathManager.WaitForAllPaths
        // ====================================================================
        [HarmonyPatch(typeof(PathManager), "WaitForAllPaths")]
        public static class PathManager_WaitForAllPaths_Patch
        {
            private static FieldInfo s_fPathfinds;
            private static FieldInfo s_fQueuedPathCount;
            private static FieldInfo s_fBufferLock;
            private static FieldInfo s_fQueueFirst;
            private static FieldInfo s_fCalculating;
            private static FieldInfo s_fTerminated;

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            public static bool Prefix(PathManager __instance)
            {
                if (__instance == null) return true;
                try
                {
                    if (s_fPathfinds == null)
                    {
                        s_fPathfinds = typeof(PathManager).GetField("m_pathfinds", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    }
                    if (s_fPathfinds != null)
                    {
                        PathFind[] pathfinds = s_fPathfinds.GetValue(__instance) as PathFind[];
                        if (pathfinds != null)
                        {
                            for (int i = 0; i < pathfinds.Length; i++)
                            {
                                var pf = pathfinds[i];
                                if (pf == null) continue;

                                if (s_fQueuedPathCount == null)
                                {
                                    s_fQueuedPathCount = typeof(PathFind).GetField("m_queuedPathCount", BindingFlags.NonPublic | BindingFlags.Instance);
                                }
                                if (s_fBufferLock == null)
                                {
                                    s_fBufferLock = typeof(PathFind).GetField("m_bufferLock", BindingFlags.NonPublic | BindingFlags.Instance);
                                }

                                if (s_fQueuedPathCount != null && s_fBufferLock != null)
                                {
                                    int queued = (int)s_fQueuedPathCount.GetValue(pf);
                                    if (queued > 0)
                                    {
                                        if (s_fQueueFirst == null)
                                            s_fQueueFirst = typeof(PathFind).GetField("m_queueFirst", BindingFlags.NonPublic | BindingFlags.Instance);
                                        if (s_fCalculating == null)
                                            s_fCalculating = typeof(PathFind).GetField("m_calculating", BindingFlags.NonPublic | BindingFlags.Instance);
                                        if (s_fTerminated == null)
                                            s_fTerminated = typeof(PathFind).GetField("m_terminated", BindingFlags.NonPublic | BindingFlags.Instance);

                                        // Wait until pathfinding drains; only break on true zero-progress stall.
                                        // Never zero m_queuedPathCount while workers run (prevents PathUnit stream shift during Save).
                                        int totalWaited = 0;
                                        int stalledMs = 0;
                                        const int maxStallWait = 30000;
                                        const int maxTotalWait = 300000;
                                        int lastQueued = (int)s_fQueuedPathCount.GetValue(pf);
                                        uint lastFirst = s_fQueueFirst != null ? Convert.ToUInt32(s_fQueueFirst.GetValue(pf)) : 0u;
                                        uint lastCalc = s_fCalculating != null ? Convert.ToUInt32(s_fCalculating.GetValue(pf)) : 0u;

                                        while (totalWaited < maxTotalWait && stalledMs < maxStallWait)
                                        {
                                            bool terminated = s_fTerminated != null && (bool)s_fTerminated.GetValue(pf);
                                            int curQueued = (int)s_fQueuedPathCount.GetValue(pf);
                                            uint curFirst = s_fQueueFirst != null ? Convert.ToUInt32(s_fQueueFirst.GetValue(pf)) : 0u;
                                            uint curCalc = s_fCalculating != null ? Convert.ToUInt32(s_fCalculating.GetValue(pf)) : 0u;
                                            if (terminated || (curQueued <= 0 && curFirst == 0 && curCalc == 0))
                                            {
                                                break;
                                            }
                                            System.Threading.Thread.Sleep(20);
                                            totalWaited += 20;
                                            if (curQueued != lastQueued || curFirst != lastFirst || curCalc != lastCalc)
                                            {
                                                stalledMs = 0;
                                                lastQueued = curQueued;
                                                lastFirst = curFirst;
                                                lastCalc = curCalc;
                                            }
                                            else
                                            {
                                                stalledMs += 20;
                                            }
                                        }

                                        int remainQueued = (int)s_fQueuedPathCount.GetValue(pf);
                                        uint remainFirst = s_fQueueFirst != null ? Convert.ToUInt32(s_fQueueFirst.GetValue(pf)) : 0u;
                                        uint remainCalc = s_fCalculating != null ? Convert.ToUInt32(s_fCalculating.GetValue(pf)) : 0u;
                                        if (remainQueued > 0 || remainFirst != 0 || remainCalc != 0)
                                        {
                                            Log.Warning(string.Format("[DayNightDeadlockShield] PathFind #{0} stalled with no progress for {1}ms (total {2}ms; queued={3}, first={4}, calc={5}). Waking waiters without clearing queue.", i, stalledMs, totalWaited, remainQueued, remainFirst, remainCalc));
                                            FieldInfo fQueueLock = typeof(PathFind).GetField("m_queueLock", BindingFlags.NonPublic | BindingFlags.Instance);
                                            object qLock = fQueueLock != null ? fQueueLock.GetValue(pf) : null;
                                            if (qLock != null)
                                            {
                                                lock (qLock) { System.Threading.Monitor.PulseAll(qLock); }
                                            }
                                            object bLock = s_fBufferLock.GetValue(pf);
                                            if (bLock != null)
                                            {
                                                lock (bLock) { System.Threading.Monitor.PulseAll(bLock); }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning("[DayNightDeadlockShield] Error in PathManager_WaitForAllPaths_Prefix: " + ex.Message);
                }
                return true;
            }
        }

        // ====================================================================
        // 6. LoadingManager.QuitApplication Safety Armor
        // ====================================================================
        [HarmonyPatch(typeof(LoadingManager), "QuitApplication")]
        public static class LoadingManager_QuitApplication_Patch
        {
            private static FieldInfo s_fTerminated;
            private static FieldInfo s_fLoadingLock;

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            public static void Prefix(LoadingManager __instance)
            {
                try
                {
                    if (__instance != null)
                    {
                        if (s_fTerminated == null)
                        {
                            s_fTerminated = typeof(LoadingManager).GetField("m_terminated", BindingFlags.NonPublic | BindingFlags.Instance);
                        }
                        s_fTerminated?.SetValue(__instance, true);
                        __instance.m_essentialScenesLoaded = true;

                        if (s_fLoadingLock == null)
                        {
                            s_fLoadingLock = typeof(LoadingManager).GetField("m_loadingLock", BindingFlags.NonPublic | BindingFlags.Instance);
                        }
                        if (s_fLoadingLock != null)
                        {
                            object lockObj = s_fLoadingLock.GetValue(__instance);
                            if (lockObj != null)
                            {
                                lock (lockObj) { System.Threading.Monitor.PulseAll(lockObj); }
                            }
                        }
                    }

                    if (Singleton<TerrainManager>.exists && Singleton<TerrainManager>.instance != null)
                    {
                        var tm = Singleton<TerrainManager>.instance;
                        var fLock = typeof(TerrainManager).GetField("m_updateLock", BindingFlags.NonPublic | BindingFlags.Instance)
                                 ?? typeof(TerrainManager).GetField("m_terrainLock", BindingFlags.NonPublic | BindingFlags.Instance);
                        var fPatch = typeof(TerrainManager).GetField("m_lastUpdatedPatch", BindingFlags.NonPublic | BindingFlags.Instance);
                        if (fPatch != null) fPatch.SetValue(tm, 80);
                        if (fLock != null)
                        {
                            object lockObj = fLock.GetValue(tm);
                            if (lockObj != null)
                            {
                                lock (lockObj) { System.Threading.Monitor.PulseAll(lockObj); }
                            }
                        }
                    }
                }
                catch { }
            }
        }

        // ====================================================================
        // 7. MessageManager.Data.Deserialize EOF Guard (Prevents 16.7M Iteration Hang)
        // ====================================================================
        [HarmonyPatch(typeof(MessageManager.Data), "Deserialize")]
        public static class MessageManager_Data_Deserialize_Patch
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            public static bool Prefix(DataSerializer s)
            {
                try
                {
                    if (s != null)
                    {
                        var fiStream = typeof(DataSerializer).GetField("m_stream", BindingFlags.NonPublic | BindingFlags.Instance);
                        Stream st = fiStream != null ? (Stream)fiStream.GetValue(s) : null;
                        if (st != null && (st.Position >= st.Length - 16))
                        {
                            Log.Warning("[DayNightDeadlockShield] MessageManager.Data.Deserialize: Stream is at EOF. Initializing safe empty message queue to prevent 16.7M loop hang ✓");
                            var mm = Singleton<MessageManager>.instance;
                            if (mm != null)
                            {
                                var fQueue = typeof(MessageManager).GetField("m_messages", BindingFlags.NonPublic | BindingFlags.Instance);
                                if (fQueue != null && fQueue.GetValue(mm) == null)
                                {
                                    fQueue.SetValue(mm, new Queue<MessageBase>());
                                }
                            }
                            return false; // Skip execution to prevent s.ReadUInt24() returning 16777215 and hanging!
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning("[DayNightDeadlockShield] Guard error on MessageManager.Data.Deserialize: " + ex.Message);
                }
                return true;
            }
        }

        // ====================================================================
        // 8. StatisticsManager & StatisticsPanel NRE Safety Guards
        // ====================================================================
        [HarmonyPatch(typeof(StatisticsManager), "Get", new Type[] { typeof(StatisticType) })]
        public static class StatisticsManager_Get_Patch
        {
            private static FieldInfo s_fStats;

            [HarmonyPrefix]
            public static bool Prefix(StatisticsManager __instance, StatisticType type, ref StatisticBase __result)
            {
                if (__instance == null)
                {
                    __result = null;
                    return false;
                }
                if (s_fStats == null)
                {
                    s_fStats = typeof(StatisticsManager).GetField("m_statistics", BindingFlags.NonPublic | BindingFlags.Instance);
                }
                if (s_fStats != null && s_fStats.GetValue(__instance) == null)
                {
                    __result = null;
                    return false;
                }
                return true;
            }

            [HarmonyFinalizer]
            public static Exception Finalizer(Exception __exception, ref StatisticBase __result)
            {
                if (__exception != null)
                {
                    __result = null;
                }
                return null;
            }
        }

        [HarmonyPatch(typeof(StatisticsPanel), "Awake")]
        public static class StatisticsPanel_Awake_Patch
        {
            [HarmonyFinalizer]
            public static Exception Finalizer(Exception __exception)
            {
                if (__exception != null)
                {
                    Log.Warning("[DayNightDeadlockShield] Suppressed StatisticsPanel.Awake exception: " + __exception.Message);
                }
                return null;
            }
        }

        [HarmonyPatch(typeof(StatisticsPanel), "OnCheckboxChanged")]
        public static class StatisticsPanel_OnCheckboxChanged_Patch
        {
            [HarmonyFinalizer]
            public static Exception Finalizer(Exception __exception)
            {
                if (__exception != null)
                {
                    Log.Warning("[DayNightDeadlockShield] Suppressed StatisticsPanel.OnCheckboxChanged exception: " + __exception.Message);
                }
                return null;
            }
        }

        // ====================================================================
        // 11. BuildingManager.RefreshStyleBuildings — suppress NullRef from missing assets
        // ====================================================================
        [HarmonyPatch(typeof(BuildingManager), "RefreshStyleBuildings")]
        public static class BuildingManager_RefreshStyleBuildings_Patch
        {
            [HarmonyFinalizer]
            public static Exception Finalizer(Exception __exception)
            {
                if (__exception != null)
                {
                    Log.Warning("[DayNightDeadlockShield] Suppressed BuildingManager.RefreshStyleBuildings exception (missing asset): " + __exception.Message);
                }
                return null;
            }
        }

        // ====================================================================
        // 12. BuildingManager.Data.AfterDeserialize — armor against crash during building load
        // ====================================================================
        [HarmonyPatch(typeof(BuildingManager.Data), "AfterDeserialize")]
        public static class BuildingManager_Data_AfterDeserialize_Patch
        {
            [HarmonyFinalizer]
            public static Exception Finalizer(Exception __exception)
            {
                if (__exception != null)
                {
                    Log.Warning("[DayNightDeadlockShield] Suppressed BuildingManager.Data.AfterDeserialize exception: " + __exception.Message);
                }
                return null;
            }
        }
    }
}
