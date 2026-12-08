using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using ColossalFramework;
using ColossalFramework.IO;
using HarmonyLib;

namespace MoreZoneBlocks
{
    public static class ZonePatches
    {
        public static void Apply(Harmony harmony)
        {
            try
            {
                Log.Info("Applying core ZoneManager & Serialization patches...");

                // 1. Serialization lifecycle hooks
                // Hook outer DataSerializer.Serialize(Stream, Mode, uint, IDataContainer) so sidecar persistence
                // runs BEFORE SimulationManager.Data.Serialize writes m_serializableDataStorage to disk,
                // and RAM segment pointers are restored ONLY AFTER NetManager and ZoneManager finish serializing.
                MethodInfo dataSerialize = typeof(DataSerializer).GetMethod("Serialize",
                    BindingFlags.Public | BindingFlags.Static, null,
                    new Type[] { typeof(System.IO.Stream), typeof(DataSerializer.Mode), typeof(uint), typeof(IDataContainer) }, null);
                MethodInfo dataSerializePrefix = typeof(ZonePatches).GetMethod(nameof(DataSerializer_Serialize_Prefix), BindingFlags.Public | BindingFlags.Static);
                MethodInfo dataSerializeFinalizer = typeof(ZonePatches).GetMethod(nameof(DataSerializer_Serialize_Finalizer), BindingFlags.Public | BindingFlags.Static);
                if (dataSerialize != null)
                {
                    harmony.Patch(dataSerialize, prefix: new HarmonyMethod(dataSerializePrefix), finalizer: new HarmonyMethod(dataSerializeFinalizer));
                }
                else
                {
                    Log.Warning("Could not locate DataSerializer.Serialize for outer save wrapper.");
                }

                MethodInfo simSerialize = typeof(SimulationManager.Data).GetMethod("Serialize", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo simSerializePrefix = typeof(ZonePatches).GetMethod(nameof(SimulationManager_Data_Serialize_Prefix), BindingFlags.Public | BindingFlags.Static);
                MethodInfo simSerializeFinalizer = typeof(ZonePatches).GetMethod(nameof(SimulationManager_Data_Serialize_Finalizer), BindingFlags.Public | BindingFlags.Static);
                harmony.Patch(simSerialize, prefix: new HarmonyMethod(simSerializePrefix), finalizer: new HarmonyMethod(simSerializeFinalizer));

                MethodInfo netSerialize = typeof(NetManager.Data).GetMethod("Serialize", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo netSerializePrefix = typeof(ZonePatches).GetMethod(nameof(NetManager_Data_Serialize_Prefix), BindingFlags.Public | BindingFlags.Static);
                harmony.Patch(netSerialize, prefix: new HarmonyMethod(netSerializePrefix));

                MethodInfo zoneSerialize = typeof(ZoneManager.Data).GetMethod("Serialize", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo zoneSerializePostfix = typeof(ZonePatches).GetMethod(nameof(ZoneManager_Data_Serialize_Postfix), BindingFlags.Public | BindingFlags.Static);
                MethodInfo zoneSerializeTranspiler = typeof(ZonePatches).GetMethod(nameof(ZoneManager_Data_Serialize_Transpiler), BindingFlags.Public | BindingFlags.Static);
                harmony.Patch(zoneSerialize, postfix: new HarmonyMethod(zoneSerializePostfix), transpiler: new HarmonyMethod(zoneSerializeTranspiler));

                MethodInfo zoneDeserialize = typeof(ZoneManager.Data).GetMethod("Deserialize", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo zoneDeserializePrefix = typeof(ZonePatches).GetMethod(nameof(ZoneManager_Data_Deserialize_Prefix), BindingFlags.Public | BindingFlags.Static);
                MethodInfo zoneDeserializePostfix = typeof(ZonePatches).GetMethod(nameof(ZoneManager_Data_Deserialize_Postfix), BindingFlags.Public | BindingFlags.Static);
                MethodInfo zoneDeserializeTranspiler = typeof(ZonePatches).GetMethod(nameof(ZoneManager_Data_Deserialize_Transpiler), BindingFlags.Public | BindingFlags.Static);
                harmony.Patch(zoneDeserialize, prefix: new HarmonyMethod(zoneDeserializePrefix), postfix: new HarmonyMethod(zoneDeserializePostfix), transpiler: new HarmonyMethod(zoneDeserializeTranspiler));

                MethodInfo zoneAfterDeserialize = typeof(ZoneManager.Data).GetMethod("AfterDeserialize", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo zoneAfterDeserializePostfix = typeof(ZonePatches).GetMethod(nameof(ZoneManager_Data_AfterDeserialize_Postfix), BindingFlags.Public | BindingFlags.Static);
                harmony.Patch(zoneAfterDeserialize, postfix: new HarmonyMethod(zoneAfterDeserializePostfix));

                // 2. ZoneManager.Awake (Transpiler + Postfix defense-in-depth)
                MethodInfo zmAwake = typeof(ZoneManager).GetMethod("Awake", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo zmAwakeTranspiler = typeof(ZonePatches).GetMethod(nameof(ZoneManager_Awake_Transpiler), BindingFlags.Public | BindingFlags.Static);
                MethodInfo zmAwakePostfix = typeof(ZonePatches).GetMethod(nameof(ZoneManager_Awake_Postfix), BindingFlags.Public | BindingFlags.Static);
                harmony.Patch(zmAwake, transpiler: new HarmonyMethod(zmAwakeTranspiler), postfix: new HarmonyMethod(zmAwakePostfix));

                // 3. ZoneManager.CheckLimits (Transpiler)
                MethodInfo zmCheckLimits = typeof(ZoneManager).GetMethod("CheckLimits", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo zmCheckLimitsTranspiler = typeof(ZonePatches).GetMethod(nameof(ZoneManager_CheckLimits_Transpiler), BindingFlags.Public | BindingFlags.Static);
                harmony.Patch(zmCheckLimits, transpiler: new HarmonyMethod(zmCheckLimitsTranspiler));

                // 4. ZoneManager.SimulationStepImpl (Transpiler + Postfix for Auto-GC)
                MethodInfo zmSimStep = typeof(ZoneManager).GetMethod("SimulationStepImpl", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo zmSimStepTranspiler = typeof(ZonePatches).GetMethod(nameof(ZoneManager_SimulationStepImpl_Transpiler), BindingFlags.Public | BindingFlags.Static);
                MethodInfo zmSimStepPostfix = typeof(ZonePatches).GetMethod(nameof(ZoneManager_SimulationStepImpl_Postfix), BindingFlags.Public | BindingFlags.Static);
                harmony.Patch(zmSimStep, transpiler: new HarmonyMethod(zmSimStepTranspiler), postfix: new HarmonyMethod(zmSimStepPostfix));

                Log.Info("Core ZoneManager & Serialization patches applied successfully.");
            }
            catch (Exception ex)
            {
                Log.Exception(ex, "ZonePatches.Apply");
            }
        }

        // ====================================================================
        // SERIALIZATION HOOKS
        // ====================================================================

        [HarmonyPriority(Priority.First + 100)]
        public static void DataSerializer_Serialize_Prefix(IDataContainer data)
        {
            if (data is SimulationManager.Data)
            {
                SaveSanitizer.BeginDataSerializerSave();
            }
        }

        public static void DataSerializer_Serialize_Finalizer(IDataContainer data)
        {
            if (data is SimulationManager.Data)
            {
                SaveSanitizer.EndDataSerializerSave();
            }
        }

        [HarmonyPriority(Priority.First + 100)]
        public static void SimulationManager_Data_Serialize_Prefix()
        {
            // Fallback in case SimulationManager.Data.Serialize is invoked outside DataSerializer.Serialize.
            // Must sanitize pointers AND persist sidecar BEFORE m_serializableDataStorage is serialized.
            SaveSanitizer.EnsurePreparedForSave();
        }

        public static void SimulationManager_Data_Serialize_Finalizer()
        {
            // When inside DataSerializer.Serialize, keep pointers masked until NetManager.Data.Serialize completes!
            // DataSerializer_Serialize_Finalizer will restore RAM pointers once ALL managers finish serializing.
            if (!SaveSanitizer.IsInsideDataSerializerSave)
            {
                SaveSanitizer.EndStandaloneSave();
            }
        }

        public static void NetManager_Data_Serialize_Prefix()
        {
            SaveSanitizer.SanitizeHighSegmentBlockPointers();
        }

        public static void ZoneManager_Data_Serialize_Postfix()
        {
            // PersistSidecarDataOnly already runs pre-SimulationManager during DataSerializer.Serialize.
            // Keep fallback for standalone ZoneManager.Data.Serialize tests.
            if (!(SaveSanitizer.IsInsideDataSerializerSave && SaveSanitizer.IsSidecarPersistedThisSave))
            {
                SaveSanitizer.PersistSidecarDataOnly();
            }
        }

        public static void ZoneManager_Data_Deserialize_Prefix()
        {
            SaveSanitizer.PrepareEarlySidecarData();
        }

        public static void ZoneManager_Data_Deserialize_Postfix()
        {
            // Keep 64K buffer active and rebuild free list across [1..65535] so any unused high slots
            // (when a 48K main stream was loaded) are properly indexed before AfterDeserialize.
            ZoneManager zm = Singleton<ZoneManager>.instance;
            if (zm != null)
            {
                ZoneCustomizer.EnsureExpanded(zm);
                ZoneCustomizer.RebuildFreeList(zm.m_blocks);
                ZoneCustomizer.UpdateBlockCount(zm);
            }
        }

        public static void ZoneManager_Data_AfterDeserialize_Postfix()
        {
            // Restore sidecar blocks and NetSegment mappings after SimulationManager loads m_serializableDataStorage
            SaveSanitizer.RestoreSidecarData();
        }

        // ====================================================================
        // ZONEMANAGER.DATA.SERIALIZE TRANSPILER — Enforce Two-Stream 48K main stream
        // Vanilla serializes blocks.Length (65,536) blocks into the main stream.
        // Clamp loop bound to 49,152 so the vanilla stream always writes clean 48K
        // while [49152..65535] go cleanly into MoreZoneBlocks_Extended sidecar.
        // ====================================================================

        public static IEnumerable<CodeInstruction> ZoneManager_Data_Serialize_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo clampMethod = typeof(SaveSanitizer).GetMethod(
                nameof(SaveSanitizer.ClampSerializeBlockCount),
                BindingFlags.Public | BindingFlags.Static);

            bool patched = false;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Ldlen && clampMethod != null)
                {
                    int insertAt = (i + 1 < codes.Count && codes[i + 1].opcode == OpCodes.Conv_I4) ? i + 2 : i + 1;
                    codes.Insert(insertAt, new CodeInstruction(OpCodes.Call, clampMethod));
                    patched = true;
                    Log.Info("Transpiled ZoneManager.Data.Serialize: clamped blocks.Length -> <= 49152 (Two-Stream safe) ✓");
                    break;
                }
            }

            if (!patched)
            {
                Log.Warning("ZoneManager.Data.Serialize transpiler: could not find ldlen for blocks.Length!");
            }

            return codes;
        }

        // ====================================================================
        // ZONEMANAGER.DATA.DESERIALIZE TRANSPILER — Smart Stream Auto-Detection
        // Detects at runtime whether the main stream contains 49,151 (vanilla / Two-Stream)
        // or 65,535 (legacy unclamped 64K) block flags by verifying EndDeserialize("ZoneManager").
        // ====================================================================

        public static IEnumerable<CodeInstruction> ZoneManager_Data_Deserialize_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo resolveMethod = typeof(SaveSanitizer).GetMethod(
                nameof(SaveSanitizer.ResolveDeserializeBlockCount),
                BindingFlags.Public | BindingFlags.Static);

            bool patched = false;

            // Find the FIRST ldlen instruction — this is blocks.Length (V_3)
            // Original IL: ldloc.1 → ldlen → conv.i4 → stloc.3
            // Patched  IL: ldarg.1 (s) → ldloc.1 → ldlen → conv.i4 → call ResolveDeserializeBlockCount(s, len) → stloc.3
            for (int i = 1; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Ldlen && resolveMethod != null)
                {
                    var loadArg1 = new CodeInstruction(OpCodes.Ldarg_1);
                    if (codes[i - 1].labels != null && codes[i - 1].labels.Count > 0)
                    {
                        loadArg1.labels.AddRange(codes[i - 1].labels);
                        codes[i - 1].labels.Clear();
                    }
                    if (codes[i - 1].blocks != null && codes[i - 1].blocks.Count > 0)
                    {
                        loadArg1.blocks.AddRange(codes[i - 1].blocks);
                        codes[i - 1].blocks.Clear();
                    }

                    codes.Insert(i - 1, loadArg1);
                    // Shifted indices by +1: ldlen is now at i + 1, conv.i4 at i + 2
                    int callInsertAt = (i + 2 < codes.Count && codes[i + 2].opcode == OpCodes.Conv_I4) ? i + 3 : i + 2;
                    codes.Insert(callInsertAt, new CodeInstruction(OpCodes.Call, resolveMethod));
                    patched = true;
                    Log.Info("Transpiled ZoneManager.Data.Deserialize: Smart 48K/64K stream auto-detection active ✓");
                    break; // Only replace the FIRST ldlen (blocks), not the second (zoneGrid)
                }
            }

            if (!patched)
            {
                Log.Warning("ZoneManager.Data.Deserialize transpiler: could not find ldlen for blocks.Length!");
            }

            return codes;
        }

        // ====================================================================
        // ZONEMANAGER.AWAKE PATCHES
        // ====================================================================

        public static IEnumerable<CodeInstruction> ZoneManager_Awake_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int replacedCount = 0;
            foreach (CodeInstruction ins in instructions)
            {
                // Replace ldc.i4 49152 (0xC000) with 65536 (0x10000)
                if (ins.opcode == OpCodes.Ldc_I4 && Convert.ToInt32(ins.operand) == ZoneCustomizer.VANILLA_BLOCK_COUNT)
                {
                    ins.operand = ZoneCustomizer.EXPANDED_BLOCK_COUNT;
                    replacedCount++;
                    Log.Info("Transpiled ZoneManager.Awake: 49152 -> 65536");
                }
                // Replace ldc.i4 768 with 1024 (m_updatedBlocks array size)
                else if (ins.opcode == OpCodes.Ldc_I4 && Convert.ToInt32(ins.operand) == ZoneCustomizer.VANILLA_UPDATED_BLOCKS)
                {
                    ins.operand = ZoneCustomizer.EXPANDED_UPDATED_BLOCKS;
                    replacedCount++;
                    Log.Info("Transpiled ZoneManager.Awake: 768 -> 1024");
                }
                yield return ins;
            }

            if (replacedCount < 2)
            {
                Log.Warning(string.Format("ZoneManager.Awake transpiler expected 2 replacements but made {0}", replacedCount));
            }
        }

        public static void ZoneManager_Awake_Postfix(ZoneManager __instance)
        {
            ZoneCustomizer.EnsureExpanded(__instance);
        }

        // ====================================================================
        // ZONEMANAGER.CHECKLIMITS PATCH
        // ====================================================================

        public static IEnumerable<CodeInstruction> ZoneManager_CheckLimits_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int replacedCount = 0;
            foreach (CodeInstruction ins in instructions)
            {
                // Replace ldc.i4 48640 with 65024 (warning threshold)
                if (ins.opcode == OpCodes.Ldc_I4 && Convert.ToInt32(ins.operand) == 48640)
                {
                    ins.operand = ZoneCustomizer.WARNING_BLOCK_THRESHOLD;
                    replacedCount++;
                    Log.Info("Transpiled ZoneManager.CheckLimits: 48640 -> 65024");
                }
                yield return ins;
            }

            if (replacedCount < 1)
            {
                Log.Warning("ZoneManager.CheckLimits transpiler did not find 48640 threshold to replace.");
            }
        }

        // ====================================================================
        // ZONEMANAGER.SIMULATIONSTEPIMPL PATCH
        // ====================================================================

        public static IEnumerable<CodeInstruction> ZoneManager_SimulationStepImpl_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int replacedCount = 0;
            foreach (CodeInstruction ins in instructions)
            {
                // Replace ldc.i4.s 48 with ldc.i4.s 64
                // Critical: OpCodes.Ldc_I4_S boxed operand is signed sbyte, must cast to (sbyte)64!
                if (ins.opcode == OpCodes.Ldc_I4_S && Convert.ToInt32(ins.operand) == 48)
                {
                    ins.operand = (sbyte)64;
                    replacedCount++;
                    Log.Info("Transpiled ZoneManager.SimulationStepImpl: ldc.i4.s 48 -> 64");
                }
                yield return ins;
            }

            if (replacedCount < 2)
            {
                Log.Warning(string.Format("ZoneManager.SimulationStepImpl transpiler expected 2 replacements for 48, made {0}", replacedCount));
            }
        }

        public static void ZoneManager_SimulationStepImpl_Postfix(int subStep)
        {
            if (subStep == 0)
            {
                ZoneGarbageCollector.OnSimulationStep();
            }
        }
    }
}

