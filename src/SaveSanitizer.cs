using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using ColossalFramework;
using ColossalFramework.IO;
using UnityEngine;

namespace MoreZoneBlocks
{
    public static class SaveSanitizer
    {
        public const string SIDECAR_DATA_KEY = "MoreZoneBlocks_Extended";
        public const uint SIDECAR_MAGIC = 0x4D5A4231; // "MZB1"
        public const uint SIDECAR_VERSION = 1;

        public const string SIDECAR_DATA_KEY_128K = "MoreZoneBlocks_Extended_128K";
        public const uint SIDECAR_MAGIC_128K = 0x4D5A4232; // "MZB2"

        private delegate void InitializeBlockInvoker(ZoneManager instance, ushort block, ref ZoneBlock data);
        private static InitializeBlockInvoker s_initializeBlock;

        private static readonly FieldInfo s_serializerStreamField =
            typeof(DataSerializer).GetField("m_stream", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo s_serializerStringListField =
            typeof(DataSerializer).GetField("m_stringList", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        static SaveSanitizer()
        {
            try
            {
                MethodInfo target = typeof(ZoneManager).GetMethod("InitializeBlock", BindingFlags.NonPublic | BindingFlags.Instance);
                if (target != null)
                {
                    DynamicMethod dm = new DynamicMethod("MZB_FastInitializeBlock", null,
                        new Type[] { typeof(ZoneManager), typeof(ushort), typeof(ZoneBlock).MakeByRefType() },
                        typeof(SaveSanitizer).Module, true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Callvirt, target);
                    il.Emit(OpCodes.Ret);
                    s_initializeBlock = (InitializeBlockInvoker)dm.CreateDelegate(typeof(InitializeBlockInvoker));
                }
            }
            catch (Exception ex)
            {
                Log.Exception(ex, "SaveSanitizer.cctor InitializeBlockInvoker");
            }
        }

        public struct SegmentBlockMapping
        {
            public ushort SegmentID;
            public byte Slot; // 0 = StartLeft, 1 = StartRight, 2 = EndLeft, 3 = EndRight
            public ushort HighBlockID;

            public SegmentBlockMapping(ushort segmentID, byte slot, ushort highBlockID)
            {
                SegmentID = segmentID;
                Slot = slot;
                HighBlockID = highBlockID;
            }
        }

        private static List<SegmentBlockMapping> s_maskedSegmentPointers = new List<SegmentBlockMapping>();
        private static bool s_isMasked = false;
        private static int s_saveNestingDepth = 0;
        private static bool s_sidecarPersistedThisSave = false;

        public static bool IsInsideDataSerializerSave
        {
            get { return s_saveNestingDepth > 0; }
        }

        public static bool IsSidecarPersistedThisSave
        {
            get { return s_sidecarPersistedThisSave; }
        }

        // Pending state during Deserialize
        public static byte[] s_pendingSidecarBytes = null;
        private static bool s_loadedLegacy64KFromMainStream = false;

        // ====================================================================
        // SAVE WORKFLOW (Sanitization during Save)
        // ====================================================================

        public static void BeginDataSerializerSave()
        {
            s_saveNestingDepth++;
            if (s_saveNestingDepth == 1)
            {
                s_sidecarPersistedThisSave = false;
                EnsurePreparedForSave();
            }
        }

        public static void EnsurePreparedForSave()
        {
            SanitizeHighSegmentBlockPointers();
            if (!s_sidecarPersistedThisSave)
            {
                PersistSidecarDataOnly();
            }
        }

        public static void EndDataSerializerSave()
        {
            if (s_saveNestingDepth > 0)
            {
                s_saveNestingDepth--;
            }
            if (s_saveNestingDepth == 0)
            {
                RestoreSegmentPointersInRam();
                s_sidecarPersistedThisSave = false;
            }
        }

        public static void EndStandaloneSave()
        {
            RestoreSegmentPointersInRam();
            s_sidecarPersistedThisSave = false;
        }

        /// <summary>
        /// Called at DataSerializer.Serialize / SimulationManager.Data.Serialize Prefix (and NetManager.Data.Serialize Prefix):
        /// Masks any NetSegment block pointer >= 49152 to 0 and records it in memory.
        /// Guarantees the vanilla save stream only sees block IDs < 49152 regardless of manager order.
        /// </summary>
        public static void SanitizeHighSegmentBlockPointers()
        {
            try
            {
                bool wasAlreadyMasked = s_isMasked;
                if (!wasAlreadyMasked)
                {
                    s_maskedSegmentPointers.Clear();
                }

                NetManager nm = Singleton<NetManager>.instance;
                if (nm == null || nm.m_segments.m_buffer == null)
                    return;

                NetSegment[] segments = nm.m_segments.m_buffer;
                int maxSegments = segments.Length;
                int newlyMasked = 0;

                for (int i = 1; i < maxSegments; i++)
                {
                    if ((segments[i].m_flags & NetSegment.Flags.Created) == 0)
                        continue;

                    ushort segID = (ushort)i;

                    if (segments[i].m_blockStartLeft >= ZoneCustomizer.VANILLA_BLOCK_COUNT)
                    {
                        s_maskedSegmentPointers.Add(new SegmentBlockMapping(segID, 0, segments[i].m_blockStartLeft));
                        segments[i].m_blockStartLeft = 0;
                        newlyMasked++;
                    }
                    if (segments[i].m_blockStartRight >= ZoneCustomizer.VANILLA_BLOCK_COUNT)
                    {
                        s_maskedSegmentPointers.Add(new SegmentBlockMapping(segID, 1, segments[i].m_blockStartRight));
                        segments[i].m_blockStartRight = 0;
                        newlyMasked++;
                    }
                    if (segments[i].m_blockEndLeft >= ZoneCustomizer.VANILLA_BLOCK_COUNT)
                    {
                        s_maskedSegmentPointers.Add(new SegmentBlockMapping(segID, 2, segments[i].m_blockEndLeft));
                        segments[i].m_blockEndLeft = 0;
                        newlyMasked++;
                    }
                    if (segments[i].m_blockEndRight >= ZoneCustomizer.VANILLA_BLOCK_COUNT)
                    {
                        s_maskedSegmentPointers.Add(new SegmentBlockMapping(segID, 3, segments[i].m_blockEndRight));
                        segments[i].m_blockEndRight = 0;
                        newlyMasked++;
                    }
                }

                s_isMasked = true;
                if (newlyMasked > 0)
                {
                    Log.Info(string.Format("Sanitized {0} high segment block pointers before Vanilla serialize (total masked: {1}).",
                        newlyMasked, s_maskedSegmentPointers.Count));
                }
            }
            catch (Exception ex)
            {
                Log.Exception(ex, "SanitizeHighSegmentBlockPointers");
            }
        }

        /// <summary>
        /// Called BEFORE SimulationManager.Data.Serialize writes m_serializableDataStorage:
        /// Packages extended blocks (>= 49152) and masked segment mappings into sidecar stream.
        /// Note: RAM pointers stay masked until DataSerializer.Serialize Finalizer restores them
        /// so NetManager.Data.Serialize (which runs after SimulationManager.Data.Serialize) writes masked 0 pointers.
        /// </summary>
        public static void PersistSidecarDataOnly()
        {
            try
            {
                byte[] sidecarBytes = SerializeSidecarData();
                SimulationManager sm = Singleton<SimulationManager>.instance;
                if (sm == null || sm.m_serializableDataStorage == null)
                    return;

                if (sidecarBytes != null && sidecarBytes.Length > 0)
                {
                    sm.m_serializableDataStorage[SIDECAR_DATA_KEY] = sidecarBytes;
                    if (sm.m_serializableDataStorage.ContainsKey(SIDECAR_DATA_KEY_128K))
                    {
                        sm.m_serializableDataStorage.Remove(SIDECAR_DATA_KEY_128K);
                    }
                    Log.Info(string.Format("Saved {0} bytes of MoreZoneBlocks sidecar data into savegame storage.",
                        sidecarBytes.Length));
                }
                else
                {
                    if (sm.m_serializableDataStorage.ContainsKey(SIDECAR_DATA_KEY))
                    {
                        sm.m_serializableDataStorage.Remove(SIDECAR_DATA_KEY);
                    }
                    if (sm.m_serializableDataStorage.ContainsKey(SIDECAR_DATA_KEY_128K))
                    {
                        sm.m_serializableDataStorage.Remove(SIDECAR_DATA_KEY_128K);
                    }
                }

                s_sidecarPersistedThisSave = true;
            }
            catch (Exception ex)
            {
                Log.Exception(ex, "PersistSidecarDataOnly");
            }
        }

        public static void PersistSidecarDataAndRestorePointers()
        {
            try
            {
                PersistSidecarDataOnly();
            }
            finally
            {
                RestoreSegmentPointersInRam();
            }
        }

        public static void RestoreSegmentPointersInRam()
        {
            try
            {
                if (!s_isMasked) return;

                NetManager nm = Singleton<NetManager>.instance;
                if (nm != null && nm.m_segments.m_buffer != null)
                {
                    NetSegment[] segments = nm.m_segments.m_buffer;
                    for (int i = 0; i < s_maskedSegmentPointers.Count; i++)
                    {
                        SegmentBlockMapping mapping = s_maskedSegmentPointers[i];
                        if (mapping.SegmentID < segments.Length)
                        {
                            switch (mapping.Slot)
                            {
                                case 0: segments[mapping.SegmentID].m_blockStartLeft = mapping.HighBlockID; break;
                                case 1: segments[mapping.SegmentID].m_blockStartRight = mapping.HighBlockID; break;
                                case 2: segments[mapping.SegmentID].m_blockEndLeft = mapping.HighBlockID; break;
                                case 3: segments[mapping.SegmentID].m_blockEndRight = mapping.HighBlockID; break;
                            }
                        }
                    }
                }

                s_maskedSegmentPointers.Clear();
                s_isMasked = false;
            }
            catch (Exception ex)
            {
                Log.Exception(ex, "RestoreSegmentPointersInRam");
            }
        }

        private static byte[] SerializeSidecarData()
        {
            ZoneManager zm = Singleton<ZoneManager>.instance;
            if (zm == null || zm.m_blocks.m_buffer == null)
                return null;

            ZoneBlock[] blocks = zm.m_blocks.m_buffer;
            List<ushort> activeHighBlocks = new List<ushort>();

            int maxBlocks = Math.Min(blocks.Length, ZoneCustomizer.EXPANDED_BLOCK_COUNT);
            for (int i = ZoneCustomizer.VANILLA_BLOCK_COUNT; i < maxBlocks; i++)
            {
                if ((blocks[i].m_flags & ZoneBlock.FLAG_CREATED) != 0)
                {
                    activeHighBlocks.Add((ushort)i);
                }
            }

            if (activeHighBlocks.Count == 0 && s_maskedSegmentPointers.Count == 0)
            {
                return null; // Clean vanilla state, no extended data to save
            }

            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write(SIDECAR_MAGIC);
                w.Write(SIDECAR_VERSION);

                // Write Extended Blocks
                w.Write(activeHighBlocks.Count);
                for (int i = 0; i < activeHighBlocks.Count; i++)
                {
                    ushort id = activeHighBlocks[i];
                    ZoneBlock b = blocks[id];

                    w.Write(id);
                    w.Write(b.m_flags);
                    w.Write(b.m_buildIndex);
                    w.Write(b.m_position.x);
                    w.Write(b.m_position.y);
                    w.Write(b.m_position.z);
                    w.Write(b.m_angle);
                    w.Write(b.m_valid);
                    w.Write(b.m_shared);
                    w.Write(b.m_occupied1);
                    w.Write(b.m_occupied2);
                    w.Write(b.m_zone1);
                    w.Write(b.m_zone2);
                    w.Write(b.m_segment);
                }

                // Write Masked Segment Mappings
                w.Write(s_maskedSegmentPointers.Count);
                for (int i = 0; i < s_maskedSegmentPointers.Count; i++)
                {
                    SegmentBlockMapping m = s_maskedSegmentPointers[i];
                    w.Write(m.SegmentID);
                    w.Write(m.Slot);
                    w.Write(m.HighBlockID);
                }

                return ms.ToArray();
            }
        }

        // ====================================================================
        // STREAM BOUNDARY & AUTO-DETECTION HELPERS (48K vs Legacy 64K)
        // ====================================================================

        public static int ClampSerializeBlockCount(int bufferLen)
        {
            return bufferLen < ZoneCustomizer.VANILLA_BLOCK_COUNT ? bufferLen : ZoneCustomizer.VANILLA_BLOCK_COUNT;
        }

        public static int ResolveDeserializeBlockCount(DataSerializer s, int bufferLen)
        {
            s_loadedLegacy64KFromMainStream = false;

            if (s == null || bufferLen <= ZoneCustomizer.VANILLA_BLOCK_COUNT)
            {
                return Math.Min(bufferLen, ZoneCustomizer.VANILLA_BLOCK_COUNT);
            }

            if (s.version < 222u)
            {
                return Math.Min(bufferLen, ZoneCustomizer.VANILLA_BLOCK_COUNT);
            }

            try
            {
                Stream stream = s_serializerStreamField != null ? s_serializerStreamField.GetValue(s) as Stream : null;
                if (stream == null || !stream.CanSeek)
                {
                    Log.Warning("ResolveDeserializeBlockCount: Stream is null or non-seekable; defaulting to 49,152.");
                    return ZoneCustomizer.VANILLA_BLOCK_COUNT;
                }

                List<string> stringList = s_serializerStringListField != null
                    ? s_serializerStringListField.GetValue(s) as List<string>
                    : null;

                int zoneMgrStrIdx = stringList != null ? stringList.LastIndexOf("ZoneManager") : -1;
                int strCount = stringList != null ? stringList.Count : 0;

                long savedPos = stream.Position;
                try
                {
                    int detected = DetectBlockStreamCount(stream, s.version, zoneMgrStrIdx, strCount, ZoneCustomizer.VANILLA_BLOCK_COUNT);
                    if (detected > ZoneCustomizer.VANILLA_BLOCK_COUNT && bufferLen >= detected)
                    {
                        s_loadedLegacy64KFromMainStream = true;
                        Log.Info(string.Format(
                            "Detected unclamped 64K ZoneManager main stream ({0} blocks); reading full 64K stream without truncation.",
                            detected));
                        return detected;
                    }
                    return Math.Min(detected, bufferLen);
                }
                finally
                {
                    stream.Position = savedPos;
                }
            }
            catch (Exception ex)
            {
                Log.Exception(ex, "ResolveDeserializeBlockCount");
                return Math.Min(ZoneCustomizer.VANILLA_BLOCK_COUNT, bufferLen);
            }
        }

        private struct StreamProbeResult
        {
            public bool ReachedEndTag;
            public bool ExactZoneTagMatch;
            public bool PlausibleNextBeginTag;
            public long EndTagOffset;
            public int EndTag;
        }

        public static int DetectBlockStreamCount(Stream stream, uint version, int zoneMgrStrIdx, int stringListCount, int defaultCount)
        {
            if (stream == null || !stream.CanSeek || version < 222u)
            {
                return defaultCount;
            }

            long startPos = stream.Position;
            int payloadSize = 44 + (version >= 138u ? 8 : 0) + (version >= 4u ? 16 : 8) + (version >= 115020u ? 2 : 0);

            StreamProbeResult p48 = ProbeZoneStreamEnd(stream, startPos, version, ZoneCustomizer.VANILLA_BLOCK_COUNT, payloadSize, zoneMgrStrIdx, stringListCount);
            StreamProbeResult p64 = ProbeZoneStreamEnd(stream, startPos, version, ZoneCustomizer.EXPANDED_BLOCK_COUNT, payloadSize, zoneMgrStrIdx, stringListCount);

            if (zoneMgrStrIdx >= 0)
            {
                bool strict48 = p48.ExactZoneTagMatch && p48.PlausibleNextBeginTag;
                bool strict64 = p64.ExactZoneTagMatch && p64.PlausibleNextBeginTag;

                if (strict64 && !strict48)
                {
                    return ZoneCustomizer.EXPANDED_BLOCK_COUNT;
                }
                if (strict48)
                {
                    return ZoneCustomizer.VANILLA_BLOCK_COUNT;
                }
                if (p64.ExactZoneTagMatch && !p48.ExactZoneTagMatch)
                {
                    return ZoneCustomizer.EXPANDED_BLOCK_COUNT;
                }
                if (p48.ExactZoneTagMatch && !p64.ExactZoneTagMatch)
                {
                    return ZoneCustomizer.VANILLA_BLOCK_COUNT;
                }
            }
            else
            {
                bool plaus48 = p48.ReachedEndTag && p48.EndTag >= 0 && p48.EndTag < 256 && p48.PlausibleNextBeginTag;
                bool plaus64 = p64.ReachedEndTag && p64.EndTag >= 0 && p64.EndTag < 256 && p64.PlausibleNextBeginTag;
                if (plaus64 && !plaus48)
                {
                    return ZoneCustomizer.EXPANDED_BLOCK_COUNT;
                }
                if (plaus48)
                {
                    return ZoneCustomizer.VANILLA_BLOCK_COUNT;
                }
            }

            return defaultCount;
        }

        private static StreamProbeResult ProbeZoneStreamEnd(
            Stream stream,
            long startPos,
            uint version,
            int candidateBlockCount,
            int payloadSize,
            int zoneMgrStrIdx,
            int stringListCount)
        {
            StreamProbeResult result = new StreamProbeResult();
            stream.Position = startPos;

            int nonzeroCount;
            if (!TryScanEncodedUIntFlags(stream, candidateBlockCount - 1, out nonzeroCount))
            {
                return result;
            }

            long blocksEndPos = stream.Position + (long)nonzeroCount * payloadSize;
            long fixedTrailerBytes = 0;
            if (version >= 74u) fixedTrailerBytes += 3;
            if (version >= 168u) fixedTrailerBytes += 3;
            if (version >= 194u) fixedTrailerBytes += 16;

            if (blocksEndPos < 0 || blocksEndPos + fixedTrailerBytes >= stream.Length)
            {
                return result;
            }

            stream.Position = blocksEndPos + fixedTrailerBytes;

            if (version >= 82u)
            {
                for (int i = 0; i < 11; i++)
                {
                    if (!TrySkipSerializedObject(stream))
                        return result;
                }
            }
            if (version >= 134u)
            {
                if (!TrySkipSerializedObject(stream))
                    return result;
            }
            if (version >= 160u)
            {
                if (!TrySkipSerializedObject(stream))
                    return result;
            }

            if (stream.Position + 2 > stream.Length)
            {
                return result;
            }

            result.EndTagOffset = stream.Position;
            int b0 = stream.ReadByte();
            int b1 = stream.ReadByte();
            if (b0 < 0 || b1 < 0)
            {
                return result;
            }

            result.ReachedEndTag = true;
            result.EndTag = (b0 << 8) | b1;
            result.ExactZoneTagMatch = (zoneMgrStrIdx >= 0 && result.EndTag == zoneMgrStrIdx);

            // Verify what immediately follows EndDeserialize("ZoneManager"):
            // typically PropManager's BeginDeserialize (0xFE + unique string) or shared string index.
            if (stream.Position + 2 <= stream.Length)
            {
                int n0 = stream.ReadByte();
                if (n0 == 0xFE)
                {
                    int strLen;
                    if (TrySkipUniqueString(stream, out strLen) && strLen >= 3 && strLen <= 128)
                    {
                        result.PlausibleNextBeginTag = true;
                    }
                }
                else if (n0 >= 0 && n0 < 0xFE)
                {
                    int n1 = stream.ReadByte();
                    if (n1 >= 0)
                    {
                        int nextIdx = (n0 << 8) | n1;
                        if (stringListCount > 0 ? nextIdx < stringListCount + 16 : nextIdx < 256)
                        {
                            result.PlausibleNextBeginTag = true;
                        }
                    }
                }
            }

            return result;
        }

        private static bool TryScanEncodedUIntFlags(Stream stream, int count, out int nonzeroCount)
        {
            nonzeroCount = 0;
            int same = 0;
            int close = 0;
            int full = 0;
            uint prevVal = 0;
            int prevDelta = 0;

            for (int i = 0; i < count; i++)
            {
                while (true)
                {
                    if (same > 0)
                    {
                        prevVal = (uint)(prevVal + prevDelta);
                        same--;
                        break;
                    }
                    if (close > 0)
                    {
                        int hi = stream.ReadByte();
                        int lo = stream.ReadByte();
                        if (hi < 0 || lo < 0) return false;
                        short d = (short)((hi << 8) | lo);
                        prevDelta += d;
                        prevVal = (uint)(prevVal + prevDelta);
                        close--;
                        break;
                    }
                    if (full > 0)
                    {
                        int a = stream.ReadByte();
                        int b = stream.ReadByte();
                        int c = stream.ReadByte();
                        int d = stream.ReadByte();
                        if (a < 0 || b < 0 || c < 0 || d < 0) return false;
                        uint v = (uint)((a << 24) | (b << 16) | (c << 8) | d);
                        prevDelta = unchecked((int)(v - prevVal));
                        prevVal = v;
                        full--;
                        break;
                    }

                    int tag = stream.ReadByte();
                    if (tag < 0) return false;
                    if (tag >= 128) same = tag - 127;
                    else if (tag >= 64) close = tag - 63;
                    else full = tag + 1;
                }

                if (prevVal != 0)
                {
                    nonzeroCount++;
                }
            }

            return true;
        }

        private static bool TrySkipSerializedObject(Stream stream)
        {
            int b0 = stream.ReadByte();
            if (b0 < 0) return false;
            if (b0 == 0xFF) return true; // null object reference
            if (b0 == 0xFE)
            {
                // New object: ReadSharedType()
                int t0 = stream.ReadByte();
                if (t0 < 0) return false;
                if (t0 == 0xFF) return true;
                if (t0 == 0xFE)
                {
                    int strLen;
                    return TrySkipUniqueString(stream, out strLen);
                }
                return stream.ReadByte() >= 0;
            }
            // Existing object index: 24-bit big-endian (b0 already read)
            return stream.ReadByte() >= 0 && stream.ReadByte() >= 0;
        }

        private static bool TrySkipUniqueString(Stream stream, out int charCount)
        {
            charCount = 0;
            int b0 = stream.ReadByte();
            if (b0 < 0) return false;
            if (b0 == 0xFF) return true;
            int b1 = stream.ReadByte();
            int b2 = stream.ReadByte();
            if (b1 < 0 || b2 < 0) return false;

            int val = (b0 << 16) | (b1 << 8) | b2;
            bool isOneByte = (val & 0x800000) != 0;
            charCount = val & 0x7FFFFF;
            if (charCount > 4096) return false;

            long byteLen = isOneByte ? (long)charCount : (long)charCount * 2L;
            if (stream.Position + byteLen > stream.Length) return false;
            stream.Position += byteLen;
            return true;
        }

        // ====================================================================
        // LOAD WORKFLOW (Restoration during Load)
        // ====================================================================

        /// <summary>
        /// Called at ZoneManager.Data.Deserialize Prefix:
        /// Allocates a clean 64K buffer so both 48K vanilla/sidecar streams and legacy unclamped 64K streams
        /// can deserialize without stale high blocks or Array index overflow.
        /// </summary>
        public static void PrepareEarlySidecarData()
        {
            try
            {
                s_pendingSidecarBytes = null;
                s_loadedLegacy64KFromMainStream = false;

                ZoneManager zm = Singleton<ZoneManager>.instance;
                if (zm != null)
                {
                    zm.m_blocks = new Array16<ZoneBlock>((uint)ZoneCustomizer.EXPANDED_BLOCK_COUNT);
                    zm.m_updatedBlocks = new ulong[ZoneCustomizer.EXPANDED_UPDATED_BLOCKS];
                    Log.Info("ZoneManager.Data.Deserialize Prefix: Prepared clean 64K buffer (65,536) for auto-detected stream deserialization.");
                }
            }
            catch (Exception ex)
            {
                Log.Exception(ex, "PrepareEarlySidecarData");
            }
        }

        /// <summary>
        /// Called at ZoneManager.Data.AfterDeserialize Postfix (AFTER SimulationManager has populated m_serializableDataStorage):
        /// Ensures 64K memory capacity, reads any sidecar data fresh from SimulationManager,
        /// restores extended blocks and segment pointers safely without double-initializing legacy 64K blocks,
        /// rebuilds the free list, and updates m_blockCount.
        /// </summary>
        public static void RestoreSidecarData()
        {
            try
            {
                ZoneManager zm = Singleton<ZoneManager>.instance;
                if (zm == null) return;

                // 1. Ensure buffer & m_updatedBlocks are 64K
                ZoneCustomizer.EnsureExpanded(zm);

                // Read sidecar storage NOW (AfterDeserialize runs after SimulationManager.Data.Deserialize loads m_serializableDataStorage)
                byte[] sidecarBytes = s_pendingSidecarBytes;
                SimulationManager sm = Singleton<SimulationManager>.instance;
                if (sm != null && sm.m_serializableDataStorage != null)
                {
                    byte[] freshBytes;
                    if (sm.m_serializableDataStorage.TryGetValue(SIDECAR_DATA_KEY, out freshBytes))
                    {
                        sidecarBytes = freshBytes;
                        Log.Info(string.Format("Found MoreZoneBlocks sidecar data ({0} bytes) in savegame storage.", freshBytes.Length));
                    }
                    else if (sm.m_serializableDataStorage.TryGetValue(SIDECAR_DATA_KEY_128K, out freshBytes))
                    {
                        sidecarBytes = freshBytes;
                        Log.Info(string.Format("Found MoreZoneBlocks 128K sidecar data ({0} bytes) in savegame storage. Backward compatible restore.", freshBytes.Length));
                    }
                }

                if (sidecarBytes == null || sidecarBytes.Length == 0)
                {
                    ZoneCustomizer.RebuildFreeList(zm.m_blocks);
                    ZoneCustomizer.UpdateBlockCount(zm);
                    Log.Info(s_loadedLegacy64KFromMainStream
                        ? string.Format("Legacy unclamped 64K blocks preserved from main stream! Active block count: {0}", zm.m_blockCount)
                        : string.Format("No extended sidecar data to restore (vanilla save format). Active block count: {0}", zm.m_blockCount));
                    return;
                }

                int loadedBlocksCount = 0;
                int loadedMappingsCount = 0;
                bool skipBlockOverwrite = s_loadedLegacy64KFromMainStream;

                using (MemoryStream ms = new MemoryStream(sidecarBytes))
                using (BinaryReader r = new BinaryReader(ms))
                {
                    uint magic = r.ReadUInt32();
                    uint version = r.ReadUInt32();

                    if (magic == SIDECAR_MAGIC && version <= SIDECAR_VERSION)
                    {
                        // Restore Extended Blocks (v1 64K format)
                        loadedBlocksCount = r.ReadInt32();
                        ZoneBlock[] blocks = zm.m_blocks.m_buffer;

                        for (int i = 0; i < loadedBlocksCount; i++)
                        {
                            ushort id = r.ReadUInt16();
                            if (!skipBlockOverwrite && id < blocks.Length)
                            {
                                blocks[id].m_flags = r.ReadUInt32();
                                blocks[id].m_buildIndex = r.ReadUInt32();
                                blocks[id].m_position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                                blocks[id].m_angle = r.ReadSingle();
                                blocks[id].m_valid = r.ReadUInt64();
                                blocks[id].m_shared = r.ReadUInt64();
                                blocks[id].m_occupied1 = r.ReadUInt64();
                                blocks[id].m_occupied2 = r.ReadUInt64();
                                blocks[id].m_zone1 = r.ReadUInt64();
                                blocks[id].m_zone2 = r.ReadUInt64();
                                blocks[id].m_segment = r.ReadUInt16();
                            }
                            else
                            {
                                r.ReadBytes(4 + 4 + 12 + 4 + 8 + 8 + 8 + 8 + 8 + 8 + 2);
                            }
                        }

                        // Restore Segment Mappings
                        loadedMappingsCount = r.ReadInt32();
                        NetManager nm = Singleton<NetManager>.instance;
                        NetSegment[] segments = nm != null ? nm.m_segments.m_buffer : null;

                        for (int i = 0; i < loadedMappingsCount; i++)
                        {
                            ushort segID = r.ReadUInt16();
                            byte slot = r.ReadByte();
                            ushort highID = r.ReadUInt16();

                            if (segments != null && segID < segments.Length)
                            {
                                switch (slot)
                                {
                                    case 0: segments[segID].m_blockStartLeft = highID; break;
                                    case 1: segments[segID].m_blockStartRight = highID; break;
                                    case 2: segments[segID].m_blockEndLeft = highID; break;
                                    case 3: segments[segID].m_blockEndRight = highID; break;
                                }
                            }
                        }
                    }
                    else if (magic == SIDECAR_MAGIC_128K)
                    {
                        // Restore Extended Blocks from 128K format
                        loadedBlocksCount = r.ReadInt32();
                        ZoneBlock[] blocks = zm.m_blocks.m_buffer;

                        for (int i = 0; i < loadedBlocksCount; i++)
                        {
                            uint id32 = r.ReadUInt32();
                            uint flags = r.ReadUInt32();
                            uint buildIndex = r.ReadUInt32();
                            float px = r.ReadSingle();
                            float py = r.ReadSingle();
                            float pz = r.ReadSingle();
                            float angle = r.ReadSingle();
                            ushort segment = r.ReadUInt16();
                            ulong zone1 = r.ReadUInt64();
                            ulong zone2 = r.ReadUInt64();
                            ulong occupied1 = r.ReadUInt64();
                            ulong occupied2 = r.ReadUInt64();
                            ulong valid = r.ReadUInt64();
                            ulong shared = r.ReadUInt64();

                            if (!skipBlockOverwrite && id32 < (uint)blocks.Length)
                            {
                                ushort id = (ushort)id32;
                                blocks[id].m_flags = flags | ZoneBlock.FLAG_CREATED;
                                blocks[id].m_buildIndex = buildIndex;
                                blocks[id].m_position = new Vector3(px, py, pz);
                                blocks[id].m_angle = angle;
                                blocks[id].m_valid = valid;
                                blocks[id].m_shared = shared;
                                blocks[id].m_occupied1 = occupied1;
                                blocks[id].m_occupied2 = occupied2;
                                blocks[id].m_zone1 = zone1;
                                blocks[id].m_zone2 = zone2;
                                blocks[id].m_segment = segment;
                            }
                        }

                        loadedMappingsCount = r.ReadInt32();
                        NetManager nm = Singleton<NetManager>.instance;
                        NetSegment[] segments = nm != null ? nm.m_segments.m_buffer : null;

                        for (int i = 0; i < loadedMappingsCount; i++)
                        {
                            ushort segID = r.ReadUInt16();
                            byte slot = r.ReadByte();
                            uint highID32 = r.ReadUInt32();

                            if (segments != null && segID < segments.Length && highID32 < (uint)blocks.Length)
                            {
                                ushort highID = (ushort)highID32;
                                switch (slot)
                                {
                                    case 0: segments[segID].m_blockStartLeft = highID; break;
                                    case 1: segments[segID].m_blockStartRight = highID; break;
                                    case 2: segments[segID].m_blockEndLeft = highID; break;
                                    case 3: segments[segID].m_blockEndRight = highID; break;
                                }
                            }
                        }
                    }
                    else
                    {
                        Log.Error(string.Format("Unsupported sidecar magic: 0x{0:X8}, version: {1}", magic, version));
                        return;
                    }
                }

                // 2. Rebuild Free List for new expanded items
                ZoneCustomizer.RebuildFreeList(zm.m_blocks);

                // 3. Re-insert extended blocks into spatial hash grid m_zoneGrid & m_nextGridBlock
                // ONLY when blocks were restored from sidecar (not already initialized in Deserialize)
                if (!skipBlockOverwrite)
                {
                    if (s_initializeBlock != null)
                    {
                        for (int blockID = ZoneCustomizer.VANILLA_BLOCK_COUNT; blockID < ZoneCustomizer.EXPANDED_BLOCK_COUNT; blockID++)
                        {
                            if ((zm.m_blocks.m_buffer[blockID].m_flags & ZoneBlock.FLAG_CREATED) != 0)
                            {
                                s_initializeBlock(zm, (ushort)blockID, ref zm.m_blocks.m_buffer[blockID]);
                            }
                        }
                    }
                    else
                    {
                        Log.Error("s_initializeBlock is null! Cannot re-insert extended blocks into spatial grid.");
                    }
                }

                // 4. Update m_blockCount accurately
                ZoneCustomizer.UpdateBlockCount(zm);

                Log.Info(string.Format("Restored {0} extended ZoneBlocks and {1} segment mappings successfully! Total block count: {2}",
                    loadedBlocksCount, loadedMappingsCount, zm.m_blockCount));
            }
            catch (Exception ex)
            {
                Log.Exception(ex, "RestoreSidecarData");
            }
            finally
            {
                s_pendingSidecarBytes = null;
                s_loadedLegacy64KFromMainStream = false;
            }
        }

        // ====================================================================
        // ZONE BLOCK RECOVERY FOR INTACT ZONABLE ROADS MISSING BLOCKS
        // ====================================================================

        /// <summary>
        /// Safely recreates missing ZoneBlock slots on intact zonable RoadAI segments loaded from
        /// previously affected saves, without overwriting existing blocks or touching unzoned roads.
        /// Must run on the Simulation thread (scheduled via SimulationManager.AddAction or directly in tests).
        /// </summary>
        public static void RepairMissingZoneBlocks()
        {
            NetSegment.Flags2 prevZoneGridFlags = NetTool.m_zoneGridFlags;
            bool flagsOverridden = false;

            try
            {
                NetManager nm = Singleton<NetManager>.instance;
                ZoneManager zm = Singleton<ZoneManager>.instance;
                if (nm == null || zm == null || nm.m_segments.m_buffer == null || nm.m_nodes.m_buffer == null || zm.m_blocks.m_buffer == null)
                    return;

                ZoneCustomizer.EnsureExpanded(zm);

                NetSegment[] segments = nm.m_segments.m_buffer;
                NetNode[] nodes = nm.m_nodes.m_buffer;
                ZoneBlock[] blocks = zm.m_blocks.m_buffer;
                List<ushort> newlyCreatedBlocks = new List<ushort>();
                int repairedSegments = 0;

                for (int i = 1; i < segments.Length; i++)
                {
                    if ((int)zm.m_blocks.ItemCount() >= ZoneCustomizer.EXPANDED_LIMIT - 8)
                    {
                        Log.Warning("RepairMissingZoneBlocks: Approaching 64K ZoneBlock pool limit; stopping early.");
                        break;
                    }

                    NetSegment.Flags flags = segments[i].m_flags;
                    if ((flags & NetSegment.Flags.Created) == 0)
                        continue;
                    if ((flags & (NetSegment.Flags.Deleted | NetSegment.Flags.Collapsed | NetSegment.Flags.Untouchable)) != 0)
                        continue;

                    NetInfo info = segments[i].Info;
                    RoadAI roadAI = info != null ? info.m_netAI as RoadAI : null;
                    if (roadAI == null || !roadAI.m_enableZoning)
                        continue;

                    NetSegment.Flags2 zoneFlags = segments[i].m_flags2 & NetSegment.Flags2.ZoneBoth;
                    if (zoneFlags == NetSegment.Flags2.None)
                        continue;

                    ushort sl = SanitizeExistingBlockPtr(blocks, segments[i].m_blockStartLeft);
                    ushort sr = SanitizeExistingBlockPtr(blocks, segments[i].m_blockStartRight);
                    ushort el = SanitizeExistingBlockPtr(blocks, segments[i].m_blockEndLeft);
                    ushort er = SanitizeExistingBlockPtr(blocks, segments[i].m_blockEndRight);

                    if (sl != segments[i].m_blockStartLeft) segments[i].m_blockStartLeft = sl;
                    if (sr != segments[i].m_blockStartRight) segments[i].m_blockStartRight = sr;
                    if (el != segments[i].m_blockEndLeft) segments[i].m_blockEndLeft = el;
                    if (er != segments[i].m_blockEndRight) segments[i].m_blockEndRight = er;

                    if (sl != 0 && sr != 0 && el != 0 && er != 0)
                        continue;

                    // Fast path: skip standard short straight segments (<= ~64m) that already have both start blocks
                    if (sl != 0 && sr != 0 && el == 0 && er == 0)
                    {
                        Vector3 p0 = nodes[segments[i].m_startNode].m_position;
                        Vector3 p1 = nodes[segments[i].m_endNode].m_position;
                        Vector3 dXZ = p1 - p0;
                        float sqrLenXZ = dXZ.x * dXZ.x + dXZ.z * dXZ.z;
                        if (sqrLenXZ <= 63.5f * 63.5f &&
                            NetSegment.IsStraight(p0, segments[i].m_startDirection, p1, segments[i].m_endDirection))
                        {
                            continue;
                        }
                    }

                    flagsOverridden = true;
                    NetTool.m_zoneGridFlags = zoneFlags;

                    if (sl == 0 && sr == 0 && el == 0 && er == 0)
                    {
                        roadAI.CreateZoneBlocks((ushort)i, ref segments[i]);
                        int added = 0;
                        added += CollectBlock(newlyCreatedBlocks, segments[i].m_blockStartLeft);
                        added += CollectBlock(newlyCreatedBlocks, segments[i].m_blockStartRight);
                        added += CollectBlock(newlyCreatedBlocks, segments[i].m_blockEndLeft);
                        added += CollectBlock(newlyCreatedBlocks, segments[i].m_blockEndRight);
                        if (added > 0) repairedSegments++;
                    }
                    else
                    {
                        NetSegment tempSeg = segments[i];
                        tempSeg.m_blockStartLeft = 0;
                        tempSeg.m_blockStartRight = 0;
                        tempSeg.m_blockEndLeft = 0;
                        tempSeg.m_blockEndRight = 0;
                        roadAI.CreateZoneBlocks((ushort)i, ref tempSeg);

                        int added = 0;
                        added += MergeRecoveredSlot(zm, newlyCreatedBlocks, ref segments[i].m_blockStartLeft, tempSeg.m_blockStartLeft);
                        added += MergeRecoveredSlot(zm, newlyCreatedBlocks, ref segments[i].m_blockStartRight, tempSeg.m_blockStartRight);
                        added += MergeRecoveredSlot(zm, newlyCreatedBlocks, ref segments[i].m_blockEndLeft, tempSeg.m_blockEndLeft);
                        added += MergeRecoveredSlot(zm, newlyCreatedBlocks, ref segments[i].m_blockEndRight, tempSeg.m_blockEndRight);
                        if (added > 0) repairedSegments++;
                    }
                }

                if (newlyCreatedBlocks.Count > 0)
                {
                    blocks = zm.m_blocks.m_buffer;
                    for (int k = 0; k < newlyCreatedBlocks.Count; k++)
                    {
                        ushort blockID = newlyCreatedBlocks[k];
                        blocks[blockID].CalculateBlock1(blockID);
                    }
                    for (int k = 0; k < newlyCreatedBlocks.Count; k++)
                    {
                        ushort blockID = newlyCreatedBlocks[k];
                        blocks[blockID].CalculateBlock2(blockID);
                    }
                    for (int k = 0; k < newlyCreatedBlocks.Count; k++)
                    {
                        ushort blockID = newlyCreatedBlocks[k];
                        blocks[blockID].CalculateBlock3(blockID);
                        zm.UpdateBlock(blockID);
                    }
                    ZoneCustomizer.UpdateBlockCount(zm);
                    Log.Info(string.Format("Recovered {0} missing ZoneBlocks across {1} intact zonable road segments. Active block count: {2}",
                        newlyCreatedBlocks.Count, repairedSegments, zm.m_blockCount));
                }
            }
            catch (Exception ex)
            {
                Log.Exception(ex, "RepairMissingZoneBlocks");
            }
            finally
            {
                if (flagsOverridden)
                {
                    NetTool.m_zoneGridFlags = prevZoneGridFlags;
                }
            }
        }

        private static ushort SanitizeExistingBlockPtr(ZoneBlock[] blocks, ushort blockID)
        {
            if (blockID == 0 || blockID >= blocks.Length)
                return 0;
            return (blocks[blockID].m_flags & ZoneBlock.FLAG_CREATED) != 0 ? blockID : (ushort)0;
        }

        private static int CollectBlock(List<ushort> created, ushort blockID)
        {
            if (blockID != 0)
            {
                created.Add(blockID);
                return 1;
            }
            return 0;
        }

        private static int MergeRecoveredSlot(ZoneManager zm, List<ushort> created, ref ushort targetSlot, ushort candidateBlock)
        {
            if (candidateBlock == 0)
                return 0;

            if (targetSlot == 0)
            {
                targetSlot = candidateBlock;
                created.Add(candidateBlock);
                return 1;
            }

            zm.ReleaseBlock(candidateBlock);
            return 0;
        }
    }
}
