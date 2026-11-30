using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using KSA;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.Memory;

namespace DarkSky
{
    public static unsafe class SkyDimmer
    {
        public static float StarBrightness = 0.35f;
        public static float MilkyWayBrightness = 0.35f;

        private const double MetresToParsecs = 3.2407792887121616E-17;
        private const int MaxMasks = 64;

        private static readonly FieldInfo InstancesField =
            typeof(InstancedRenderTechnique<SpriteInstance>)
                .GetField("Instances", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly FieldInfo StarTechField =
            typeof(Program).GetField("_starStarTechnique", BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly FieldInfo MilkyWayField =
            typeof(Program).GetField("_milkyWayRenderer", BindingFlags.Static | BindingFlags.NonPublic)!;

        // ref accessor avoids boxing MappedMemory on every read
        private static readonly AccessTools.FieldRef<InstancedStarTechnique, MappedMemory> InstanceMemoryRef =
            AccessTools.FieldRefAccess<InstancedStarTechnique, MappedMemory>("_instanceMemory");

        // ── cached game objects ──────────────────────────────────────────────
        private static InstancedStarTechnique? _starTech;
        private static MilkyWayRenderer? _milkyWay;
        private static InstancedStarTechnique? _instancesOwner;
        private static SpriteInstance[][]? _instances;

        // ── cached masks (the game only re-masks on system load) ─────────────
        private static StarMask[] _masks = Array.Empty<StarMask>();
        private static int[] _counts = Array.Empty<int>();
        private static CelestialSystem? _maskSystem;
        private static bool _masksChanged = true;

        // ── pristine snapshot: lets us re-dim without re-filtering ───────────
        private static uint[] _pristine = Array.Empty<uint>();
        private static int _pristineCount = -1;

        private static float _lastBuiltFactor = float.NaN;

        // ── BRUTAL blend preset: out = src * blendConstant + dst ─────────────
        private static readonly PtrOwner<VkPipelineColorBlendAttachmentState> DimAttachment = new(
            new VkPipelineColorBlendAttachmentState
            {
                BlendEnable = true,
                SrcColorBlendFactor = VkBlendFactor.ConstantColor,
                DstColorBlendFactor = VkBlendFactor.One,
                ColorBlendOp = VkBlendOp.Add,
                SrcAlphaBlendFactor = VkBlendFactor.One,
                DstAlphaBlendFactor = VkBlendFactor.Zero,
                AlphaBlendOp = VkBlendOp.Add,
                ColorWriteMask = VkColorComponentFlags.RBit | VkColorComponentFlags.GBit
                               | VkColorComponentFlags.BBit | VkColorComponentFlags.ABit,
            });

        private static readonly PtrOwner<VkPipelineColorBlendStateCreateInfo> DimBlendState = new(
            new VkPipelineColorBlendStateCreateInfo
            {
                AttachmentCount = 1,
                Attachments = DimAttachment,
            });

        // ── helpers ──────────────────────────────────────────────────────────
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Dim(uint packed, float f)
        {
            uint c0 = (uint)(((packed >> 24) & 0xFF) * f);
            uint c1 = (uint)(((packed >> 16) & 0xFF) * f);
            uint c2 = (uint)(((packed >> 8) & 0xFF) * f);
            return (c0 << 24) | (c1 << 16) | (c2 << 8) | (packed & 0xFF);
        }

        private static InstancedStarTechnique? GetStarTech()
            => _starTech ??= StarTechField.GetValue(null) as InstancedStarTechnique;

        private static MilkyWayRenderer? GetMilkyWay()
            => _milkyWay ??= MilkyWayField.GetValue(null) as MilkyWayRenderer;

        private static SpriteInstance[][] GetInstances(InstancedStarTechnique tech)
        {
            if (!ReferenceEquals(tech, _instancesOwner) || _instances == null)
            {
                _instancesOwner = tech;
                _instances = (SpriteInstance[][])InstancesField.GetValue(tech)!;
            }
            return _instances;
        }

        private static void EnsureMasks()
        {
            var sys = Universe.CurrentSystem;
            if (sys == null)
            {
                _masks = Array.Empty<StarMask>();
                _counts = Array.Empty<int>();
                _maskSystem = null;
                _masksChanged = true;
                return;
            }
            if (ReferenceEquals(sys, _maskSystem)) return;

            _maskSystem = sys;
            _masksChanged = true;

            var stars = Universe.Stars;
            int n = Math.Min(stars.Length, MaxMasks);
            _masks = new StarMask[n];
            _counts = new int[n];
            for (int i = 0; i < n; i++)
                _masks[i] = new StarMask(
                    float3.Pack(stars[i].GetPositionEcl() * MetresToParsecs),
                    (float)(stars[i].StarMaskRadius * MetresToParsecs));
        }

        // ── stars ────────────────────────────────────────────────────────────
        public static void ReapplyStars()
        {
            if (!Program.IsLoaded) return;
            var tech = GetStarTech();
            if (tech == null) return;

            EnsureMasks();

            int slot = Program.MainViewport.ShaderSlot;
            int count = tech.InstanceCount[slot];

            // Fast path: masks unchanged and snapshot valid -> write only `count`
            // entries straight into the persistently-mapped buffer. No catalogue
            // re-filter, no full-array CopyTo.
            if (!_masksChanged && count > 0 && count == _pristineCount)
            {
                WriteDimmedToGpu(tech, slot, count);
                return;
            }

            _masksChanged = false;
            Array.Clear(_counts);
            tech.ApplyMasks(_masks, _counts);   // -> DimStarsPrefix -> game uploads
        }

        private static void WriteDimmedToGpu(InstancedStarTechnique tech, int slot, int count)
        {
            ref MappedMemory mem = ref InstanceMemoryRef(tech);
            Span<SpriteInstance> dst = mem.AsSpan<SpriteInstance>();
            float f = Math.Clamp(StarBrightness, 0f, 1f);
            for (int i = 0; i < count; i++)
                dst[i].PackedData = Dim(_pristine[i], f);
        }

        // Prefix on UpdateInstanceBuffer. The game's ApplyMasks is the only caller
        // and it always re-filters from _loaded first, so the incoming data is
        // pristine here — safe to re-snapshot unconditionally. We never call
        // UpdateInstanceBuffer ourselves (the fast path writes mapped memory).
        public static void DimStarsPrefix(InstancedStarTechnique __instance)
        {
            int slot = Program.MainViewport.ShaderSlot;
            int count = __instance.InstanceCount[slot];
            if (count == 0) { _pristineCount = 0; return; }

            var stars = GetInstances(__instance)[slot];

            if (_pristine.Length < count) _pristine = new uint[count];
            for (int i = 0; i < count; i++) _pristine[i] = stars[i].PackedData;
            _pristineCount = count;

            float f = Math.Clamp(StarBrightness, 0f, 1f);
            for (int i = 0; i < count; i++)
                stars[i].PackedData = Dim(_pristine[i], f);
            // original method then copies the dimmed array to the GPU
        }

        // ── milky way ────────────────────────────────────────────────────────
        public static void UpdateBlendConstants()
        {
            float f = Math.Clamp(MilkyWayBrightness, 0f, 1f);
            var p = (VkPipelineColorBlendStateCreateInfo*)DimBlendState;
            p->BlendConstants = new float4(new float3(f, f, f), f);
        }

        public static void RebuildMilkyWay()
        {
            if (!Program.IsLoaded) return;
            var mw = GetMilkyWay();
            if (mw == null) return;

            float f = Math.Clamp(MilkyWayBrightness, 0f, 1f);
            if (f == _lastBuiltFactor) return;   // pipeline already has this factor

            UpdateBlendConstants();
            Program.GetRenderer().Device.WaitIdle();
            mw.RebuildFrameResources();
            _lastBuiltFactor = f;
        }

        public static IEnumerable<CodeInstruction> MilkyWayTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var ours = AccessTools.Field(typeof(SkyDimmer), nameof(DimBlendState));
            int swapped = 0;
            foreach (var c in instructions)
            {
                if (c.opcode == OpCodes.Ldsfld && c.operand is FieldInfo fi && fi.Name == "BlendAdditive")
                {
                    yield return new CodeInstruction(OpCodes.Ldsfld, ours);
                    swapped++;
                    continue;
                }
                if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt)
                    && c.operand is MethodInfo mi && mi.Name == "get_BlendAdditive")
                {
                    yield return new CodeInstruction(OpCodes.Ldsfld, ours);
                    swapped++;
                    continue;
                }
                yield return c;
            }
            Console.WriteLine($"[DarkSky] milky way blend swap: {swapped}");
        }
    }
}