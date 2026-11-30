using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using KSA;
using Brutal.Numerics;

namespace DarkSky
{
    /// <summary>
    /// Controls the distant celestial/craft sprites drawn by StaticCelestialDistanceRendering.
    /// All multipliers are clamped to [0,1]: 1 = vanilla, 0 = off.
    /// </summary>
    public static class SpriteDimmer
    {
        public static float SpriteScale = 1f;
        public static float SpriteBrightness = 1f;
        public static float GlintScale = 1f;
        public static bool SpritesDisabled = false;

        public static void SetSpriteScale(float scale) => SpriteScale = Math.Clamp(scale, 0f, 1f);
        public static void SetSpriteBrightness(float brightness) => SpriteBrightness = Math.Clamp(brightness, 0f, 1f);
        public static void SetGlintScale(float scale) => GlintScale = Math.Clamp(scale, 0f, 1f);
        public static void SetSpritesEnabled(bool enabled) => SpritesDisabled = !enabled;

        public static void Reset()
        {
            SpriteScale = 1f;
            SpriteBrightness = 1f;
            GlintScale = 1f;
            SpritesDisabled = false;
        }

        // Scales InstanceData.Color while preserving the sprite's alpha falloff.
        public static float3 ScaleColor(float3 color) => color * Math.Clamp(SpriteBrightness, 0f, 1f);

        private static IEnumerable<CodeInstruction> TranspileColor(IEnumerable<CodeInstruction> instructions)
        {
            var colorField = AccessTools.Field(
                typeof(StaticCelestialDistanceRendering.InstanceData),
                nameof(StaticCelestialDistanceRendering.InstanceData.Color));
            var scale = AccessTools.Method(typeof(SpriteDimmer), nameof(ScaleColor));

            foreach (var c in instructions)
            {
                // Stack immediately before stfld is [instanceRef, colorValue].
                // Calling ScaleColor consumes/replaces the top value only.
                if (c.opcode == OpCodes.Stfld && Equals(c.operand, colorField))
                    yield return new CodeInstruction(OpCodes.Call, scale);

                yield return c;
            }
        }

        // ── patches picked up by Harmony.PatchAll() ─────────────────────────

        [HarmonyPatch(typeof(StaticCelestialDistanceRendering), nameof(StaticCelestialDistanceRendering.Run))]
        private static class DisablePatch
        {
            [HarmonyPrefix]
            private static bool Prefix() => !SpritesDisabled && SpriteBrightness > 0f;
        }

        [HarmonyPatch(typeof(StaticCelestialDistanceRendering), "GetApparentSizeScale",
                      new[] { typeof(double), typeof(double) })]
        private static class SizePatch
        {
            [HarmonyPostfix]
            private static void Postfix(ref double __result)
                => __result *= Math.Clamp(SpriteScale, 0f, 1f);
        }

        [HarmonyPatch(typeof(StaticCelestialDistanceRendering), "ComputeGlintMultiplier")]
        private static class GlintPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ref double __result)
                => __result *= Math.Clamp(GlintScale, 0f, 1f);
        }

        [HarmonyPatch(typeof(StaticCelestialDistanceRendering), nameof(StaticCelestialDistanceRendering.UpdateRenderData))]
        private static class ColorPatch
        {
            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
                => TranspileColor(instructions);
        }

        [HarmonyPatch(typeof(StaticCelestialDistanceRendering), "AppendStars")]
        private static class StarColorPatch
        {
            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
                => TranspileColor(instructions);
        }
    }
}