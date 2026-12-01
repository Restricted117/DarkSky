using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

        // ── reflection ───────────────────────────────────────────────────────
        private static readonly FieldInfo InstancesField =
            typeof(InstancedRenderTechnique<SpriteInstance>)
                .GetField("Instances", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly FieldInfo StarTechField =
            typeof(Program).GetField("_starStarTechnique", BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly FieldInfo MilkyWayField =
            typeof(Program).GetField("_milkyWayRenderer", BindingFlags.Static | BindingFlags.NonPublic)!;

        private static readonly AccessTools.FieldRef<InstancedStarTechnique, MappedMemory> InstanceMemoryRef =
            AccessTools.FieldRefAccess<InstancedStarTechnique, MappedMemory>("_instanceMemory");

        private static InstancedStarTechnique? _starTech;
        private static MilkyWayRenderer? _milkyWay;

        // ── cached masks ─────────────────────────────────────────────────────
        private static StarMask[] _masks = Array.Empty<StarMask>();
        private static int[] _counts = Array.Empty<int>();
        private static CelestialSystem? _maskSystem;
        private static bool _masksChanged = true;

        // ── pristine star snapshot ───────────────────────────────────────────
        private static uint[] _pristine = Array.Empty<uint>();
        private static int _pristineCount = -1;
        private static int _lastCapacity = -1;

        // ── Milky Way blend preset: out = src * blendConstant + dst ──────────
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

        // ── scoped dynamic state: renderer's states + BlendConstants ─────────
        private static GCHandle _dynStatesPin;
        private static PtrOwner<VkPipelineDynamicStateCreateInfo> _dynStateOwner;
        private static VkPipelineDynamicStateCreateInfo* _dynStatePtr;

        private static VkPipelineDynamicStateCreateInfo* GetMilkyWayDynamicState()
        {
            if (_dynStatePtr != null)
                return _dynStatePtr;

            var renderer = Program.GetRenderer();
            var src = (VkPipelineDynamicStateCreateInfo*)renderer.DynamicStateInfo;

            int count = src->DynamicStateCount;
            var states = new VkDynamicState[count + 1];
            bool hasBlendConstants = false;

            for (int i = 0; i < count; i++)
            {
                states[i] = src->DynamicStates[i];
                if (states[i] == VkDynamicState.BlendConstants)
                    hasBlendConstants = true;
            }

            if (!hasBlendConstants)
                states[count++] = VkDynamicState.BlendConstants;

            // Pin the array so the pointer stays valid for the pipeline lifetime.
            _dynStatesPin = GCHandle.Alloc(states, GCHandleType.Pinned);

            var info = new VkPipelineDynamicStateCreateInfo
            {
                DynamicStateCount = count,
                DynamicStates = (VkDynamicState*)_dynStatesPin.AddrOfPinnedObject(),
            };

            _dynStateOwner = new PtrOwner<VkPipelineDynamicStateCreateInfo>(info);
            _dynStatePtr = (VkPipelineDynamicStateCreateInfo*)_dynStateOwner;
            return _dynStatePtr;
        }

        // Injected after RenderPassInfo.SetupGraphicsPipeline(ref info).
        // Only touches the Milky Way pipeline create info.
        public static void PatchMilkyWayPipelineInfo(ref VkGraphicsPipelineCreateInfo info)
        {
            info.ColorBlendState = (VkPipelineColorBlendStateCreateInfo*)DimBlendState;
            info.DynamicState = GetMilkyWayDynamicState();
        }

        // ── helpers ──────────────────────────────────────────────────────────
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Dim(uint packed, float f)
        {
            uint c0 = (uint)Math.Min(255f, ((packed >> 24) & 0xFF) * f);
            uint c1 = (uint)Math.Min(255f, ((packed >> 16) & 0xFF) * f);
            uint c2 = (uint)Math.Min(255f, ((packed >> 8) & 0xFF) * f);
            return (c0 << 24) | (c1 << 16) | (c2 << 8) | (packed & 0xFF);
        }

        private static InstancedStarTechnique? GetStarTech()
            => _starTech ??= StarTechField.GetValue(null) as InstancedStarTechnique;

        private static MilkyWayRenderer? GetMilkyWay()
            => _milkyWay ??= MilkyWayField.GetValue(null) as MilkyWayRenderer;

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

        public static void InvalidateCache()
        {
            _pristineCount = -1;
            _lastCapacity = -1;
            _masksChanged = true;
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

            var instances = (SpriteInstance[][])InstancesField.GetValue(tech)!;
            int capacity = instances[slot]?.Length ?? 0;

            if (!_masksChanged && count > 0 && count == _pristineCount && capacity == _lastCapacity)
            {
                WriteDimmedToGpu(tech, count);
                return;
            }

            _masksChanged = false;
            _lastCapacity = capacity;
            Array.Clear(_counts);
            tech.ApplyMasks(_masks, _counts);
        }

        private static void WriteDimmedToGpu(InstancedStarTechnique tech, int count)
        {
            ref MappedMemory mem = ref InstanceMemoryRef(tech);
            Span<SpriteInstance> dst = mem.AsSpan<SpriteInstance>();
            float f = Math.Clamp(StarBrightness, 0f, 1f);
            for (int i = 0; i < count; i++)
                dst[i].PackedData = Dim(_pristine[i], f);
        }

        public static void DimStarsPrefix(InstancedStarTechnique __instance)
        {
            int slot = Program.MainViewport.ShaderSlot;
            int count = __instance.InstanceCount[slot];
            if (count == 0) { _pristineCount = 0; return; }

            var stars = ((SpriteInstance[][])InstancesField.GetValue(__instance)!)[slot];
            _lastCapacity = stars.Length;

            if (_pristine.Length < count) _pristine = new uint[count];
            for (int i = 0; i < count; i++) _pristine[i] = stars[i].PackedData;
            _pristineCount = count;

            float f = Math.Clamp(StarBrightness, 0f, 1f);
            for (int i = 0; i < count; i++)
                stars[i].PackedData = Dim(_pristine[i], f);
        }

        // ── milky way ────────────────────────────────────────────────────────
        public static void UpdateBlendConstants()
        {
            // Static fallback only. The dynamic prefix overrides this per draw.
            float f = Math.Clamp(MilkyWayBrightness, 0f, 1f);
            var p = (VkPipelineColorBlendStateCreateInfo*)DimBlendState;
            p->BlendConstants = new float4(new float3(f, f, f), f);
        }

        // Kept for API compatibility. No pipeline rebuild / WaitIdle anymore.
        public static void RebuildMilkyWay()
        {
            MilkyWayBrightness = Math.Clamp(MilkyWayBrightness, 0f, 1f);
            UpdateBlendConstants();
        }

        private static void SetBlendConstants(CommandBuffer cmd, float f)
        {
            float* p = stackalloc float[4] { f, f, f, f };
            cmd.SetBlendConstants<CommandBuffer>(p);
        }

        // Swap BlendAdditive for ours, and inject the scoped dynamic-state patch.
        public static IEnumerable<CodeInstruction> MilkyWayTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var ours = AccessTools.Field(typeof(SkyDimmer), nameof(DimBlendState));
            var patch = AccessTools.Method(typeof(SkyDimmer), nameof(PatchMilkyWayPipelineInfo));
            var codes = new List<CodeInstruction>(instructions);
            int swapped = 0;
            int injected = 0;

            for (int i = 0; i < codes.Count; i++)
            {
                var c = codes[i];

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

                // After SetupGraphicsPipeline(ref info), patch the same local.
                if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt)
                    && c.operand is MethodInfo setup && setup.Name == "SetupGraphicsPipeline"
                    && i > 0
                    && (codes[i - 1].opcode == OpCodes.Ldloca || codes[i - 1].opcode == OpCodes.Ldloca_S))
                {
                    yield return new CodeInstruction(OpCodes.Ldloca, codes[i - 1].operand);
                    yield return new CodeInstruction(OpCodes.Call, patch);
                    injected++;
                }
            }

            Console.WriteLine($"[DarkSky] milky way blend swap: {swapped}, dynamic inject: {injected}");
        }

        // ── patches picked up by PatchAll ────────────────────────────────────
        [HarmonyPatch(typeof(InstancedStarTechnique), "CreateInstanceBuffer")]
        private static class BufferRebuildPatch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                InvalidateCache();
                ReapplyStars();
            }
        }

        [HarmonyPatch(typeof(MilkyWayRenderer), nameof(MilkyWayRenderer.RenderMilkyWay))]
        private static class MilkyWayRenderPatch
        {
            [HarmonyPrefix]
            private static void Prefix(CommandBuffer inCommandBuffer)
            {
                SetBlendConstants(inCommandBuffer, Math.Clamp(MilkyWayBrightness, 0f, 1f));
            }

            [HarmonyPostfix]
            private static void Postfix(CommandBuffer inCommandBuffer)
            {
                // Restore so subsequent draws don't inherit the Milky Way factor.
                SetBlendConstants(inCommandBuffer, 1f);
            }
        }
    }
}