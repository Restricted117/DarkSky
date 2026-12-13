using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using KSA;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using StarMap.API;

namespace DarkSky
{
    [StarMapMod]
    public sealed class DarkSky
    {
        private static Harmony? _harmony;
        private static float _occlusionAmount = 0f;

        internal static bool _occlusionOn = true;
        internal static int _rays = 32;
        public static bool _windowOpen = false;

        internal static float _maxStarBrightness = 1.0f;
        internal static float _maxMilkyWayBrightness = 0.2f;
        internal static float _ringRadius = 2.0f;

        internal static float _spriteScale = 0.2f;
        internal static float _spriteBrightness = 1.0f;
        internal static float _glintScale = 0.3f;
        internal static bool _distantGlintDisabled = false;

        // ── directional timings ──────────────────────────────────────────
        internal static float _hysteresisUp = 1.0f;   // hold before a rise is accepted
        internal static float _hysteresisDown = 0f;     // 0 = dim immediately
        internal static float _lerpUp = 8.0f;   // seconds for a full 0..1 brighten
        internal static float _lerpDown = 2.5f;   // 0 = snap down

        // One dwell pair: both channels are driven by the same normalized value.
        private static double _upDwell, _downDwell;

        internal static float _appliedStar = -1f;
        internal static float _appliedMilky = -1f;

        private static float _targetOcclusion;   // accepted target (post-hysteresis)
        private static float _smoothOcclusion;   // lerped driver

        // Lower-max channel: proportional while rising, peak-hold while falling.
        private static float _loSmooth;
        private static float _loPeak;

        private static double _sampleAccum;
        private const double SampleInterval = 0.1;
        private const float Step = 1f / 64f;

        private static float Quantize(float v) =>
            MathF.Round(Math.Clamp(v, 0f, 1f) / Step) * Step;

        [StarMapBeforeMain]
        public void Initialize()
        {
            try
            {
                DarkSkySettings.Load();

                // Start dark when occlusion is enabled, bright when disabled.
                _smoothOcclusion = _occlusionOn ? 0f : 1f;
                _targetOcclusion = _smoothOcclusion;
                _loSmooth = MathF.Min(_maxStarBrightness, _maxMilkyWayBrightness) * _smoothOcclusion;
                _loPeak = _loSmooth;

                ComputeBrightness(_smoothOcclusion, true, 0.0, out float s0, out float m0);
                SkyDimmer.StarBrightness = s0;
                SkyDimmer.MilkyWayBrightness = m0;
                _appliedStar = s0;
                _appliedMilky = m0;
                _sampleAccum = SampleInterval;   // sample on the first tick

                SkyDimmer.UpdateBlendConstants();   // before KSA builds the pipeline

                _harmony = new Harmony("DarkSky");
                _harmony.PatchAll();
                TickRunner.Register(typeof(DarkSky).Assembly, this);

                _harmony.Patch(
                    AccessTools.Method(typeof(InstancedStarTechnique),
                                       nameof(InstancedStarTechnique.UpdateInstanceBuffer)),
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(SkyDimmer), nameof(SkyDimmer.DimStarsPrefix))));

                _harmony.Patch(
                    AccessTools.Method(typeof(MilkyWayRenderer), "BuildPipeline"),
                    transpiler: new HarmonyMethod(AccessTools.Method(typeof(SkyDimmer), nameof(SkyDimmer.MilkyWayTranspiler))));

                Console.WriteLine("[DarkSky] patches installed");
            }
            catch (Exception e)
            {
                Console.WriteLine("[DarkSky] patch install FAILED: " + e);
            }
        }

        [StarMapUnload]
        public void Unload()
        {
            DarkSkySettings.Save();
            TickRunner.Clear();
            _harmony?.UnpatchAll("DarkSky");
        }

        [Tick]
        public void CastOcclusionRays(double dt)
        {
            // ── sample + directional hysteresis on the shared driver ───────
            if (_occlusionOn)
            {
                _sampleAccum += dt;
                if (_sampleAccum >= SampleInterval)
                {
                    double elapsed = _sampleAccum;
                    _sampleAccum = 0.0;

                    _occlusionAmount = (float)Math.Pow(
                        StarOcclusion.AmountBlocked(_rays, ringRadius: _ringRadius), 2.0);

                    AcceptTarget(ref _targetOcclusion, Quantize(_occlusionAmount),
                                 ref _upDwell, ref _downDwell, elapsed);
                }
            }
            else
            {
                // disabled: fade back to the user's max values
                _targetOcclusion = 1f;
                _upDwell = _downDwell = 0.0;
            }

            // ── lerp the driver, then map both channels from it ────────────
            bool rising = _targetOcclusion >= _smoothOcclusion;
            _smoothOcclusion = Advance(_smoothOcclusion, _targetOcclusion, dt);

            ComputeBrightness(_smoothOcclusion, rising, dt, out float star, out float milky);

            if (star != _appliedStar)
            {
                _appliedStar = star;
                SkyDimmer.StarBrightness = star;
                SkyDimmer.ReapplyStars();
            }

            if (milky != _appliedMilky)
            {
                _appliedMilky = milky;
                SkyDimmer.MilkyWayBrightness = milky;
                SkyDimmer.RebuildMilkyWay();   // dynamic: no WaitIdle / rebuild
            }
        }

        // Rising: both channels proportional to the driver -> they reach their maxes together.
        // Falling: the lower-max channel sits armed at its peak until the higher channel
        // drops to it, then follows it exactly — same absolute rate, no lag.
        private static void ComputeBrightness(float s, bool rising, double dt, out float star, out float milky)
        {
            float hiMax = MathF.Max(_maxStarBrightness, _maxMilkyWayBrightness);
            float loMax = MathF.Min(_maxStarBrightness, _maxMilkyWayBrightness);

            float hi = hiMax * s;
            float lo;

            if (loMax <= 0f)
            {
                _loSmooth = 0f;
                _loPeak = 0f;
                lo = 0f;
            }
            else if (rising)
            {
                // Arm the hold at wherever we've got to, so a fall can start immediately.
                _loPeak = _loSmooth;

                // Rate scaled by this channel's own range so it tracks loMax * s exactly.
                float target = loMax * s;
                float maxDelta = _lerpUp <= 0f ? 1f : loMax * (float)dt / _lerpUp;
                _loSmooth = MoveTowards(_loSmooth, target, maxDelta);
                lo = _loSmooth;
            }
            else
            {
                // Hold, then descend in lockstep with the higher channel. No rate limit:
                // hi is already smooth, and min(constant, smooth) is continuous.
                _loPeak = MathF.Min(_loPeak, loMax);   // in case the slider lowered the max
                _loSmooth = MathF.Min(_loPeak, hi);
                lo = _loSmooth;
            }

            if (_maxStarBrightness >= _maxMilkyWayBrightness)
            {
                star = hi;
                milky = lo;
            }
            else
            {
                milky = hi;
                star = lo;
            }
        }

        // Direction-aware hysteresis. Flipping direction cancels the opposite timer.
        private static void AcceptTarget(
            ref float accepted, float sample,
            ref double upAccum, ref double downAccum, double elapsed)
        {
            if (sample > accepted)
            {
                downAccum = 0.0;
                upAccum += elapsed;
                if (upAccum < _hysteresisUp) return;
                upAccum = 0.0;
                accepted = sample;
            }
            else if (sample < accepted)
            {
                upAccum = 0.0;
                downAccum += elapsed;
                if (downAccum < _hysteresisDown) return;
                downAccum = 0.0;
                accepted = sample;
            }
            else
            {
                upAccum = 0.0;
                downAccum = 0.0;
            }
        }


        // Picks the up or down duration from the direction of travel.
        private static float Advance(float current, float target, double dt)
        {
            float seconds = target > current ? _lerpUp : _lerpDown;
            float maxDelta = seconds <= 0f ? 1f : (float)dt / seconds;
            return MoveTowards(current, target, maxDelta);
        }

        private static float MoveTowards(float current, float target, float maxDelta)
        {
            float diff = target - current;
            if (MathF.Abs(diff) <= maxDelta) return target;
            return current + MathF.Sign(diff) * maxDelta;
        }

        [StarMapBeforeGui]
        public void ImGuiWindow(double dt)
        {
            if (!_windowOpen)
                return;

            float2 WindowSize = new float2(400f, 540f);
            float2 size = WindowSize * ImGuiHelper.InterfaceScale;
            float2 screen = float2.Unpack(Program.GetWindow().Size);
            ImGui.SetNextWindowSize(size, ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowPos(ImGui.GetMainViewport().Pos + screen * 0.5f,
                                   ImGuiCond.FirstUseEver,
                                   new float2?(new float2(0.5f, 0.5f)));

            if (ImGui.Begin("DarkSky Settings", ref _windowOpen))
            {
                ImGui.PushItemWidth(150f);
                ImGui.SeparatorText("Skybox");

                ImGui.InputFloat("max star brightness", ref _maxStarBrightness, 0.1f, 0.05f);
                if (ImGui.IsItemDeactivatedAfterEdit())
                    _maxStarBrightness = Math.Clamp(_maxStarBrightness, 0f, 1f);

                ImGui.InputFloat("max milky way brightness", ref _maxMilkyWayBrightness, 0.1f, 0.05f);
                if (ImGui.IsItemDeactivatedAfterEdit())
                    _maxMilkyWayBrightness = Math.Clamp(_maxMilkyWayBrightness, 0f, 1f);

                ImGui.InputFloat("camera ring radius [m]", ref _ringRadius, 0.5f, 2f);
                if (ImGui.IsItemDeactivatedAfterEdit())
                    _ringRadius = Math.Clamp(_ringRadius, 0f, 1000f);

                ImGui.InputFloat("rise hold [s]", ref _hysteresisUp, 0.1f, 0.05f);
                if (ImGui.IsItemDeactivatedAfterEdit())
                    _hysteresisUp = Math.Clamp(_hysteresisUp, 0f, 10f);

                ImGui.InputFloat("fall hold [s]", ref _hysteresisDown, 0.1f, 0.05f);
                if (ImGui.IsItemDeactivatedAfterEdit())
                    _hysteresisDown = Math.Clamp(_hysteresisDown, 0f, 10f);

                ImGui.InputFloat("rise fade [s]", ref _lerpUp, 0.1f, 0.05f);
                if (ImGui.IsItemDeactivatedAfterEdit())
                    _lerpUp = Math.Clamp(_lerpUp, 0f, 10f);

                ImGui.InputFloat("fall fade [s]", ref _lerpDown, 0.1f, 0.05f);
                if (ImGui.IsItemDeactivatedAfterEdit())
                    _lerpDown = Math.Clamp(_lerpDown, 0f, 10f);

                ImGui.InputInt("num rays", ref _rays, 1, 2);
                ImGui.Text($"current star occlusion: {_occlusionAmount * 100f:F1}%");

                string buttonToggleName = _occlusionOn ? "disable skybox dimming" : "enable skybox dimming";
                if (ImGui.Button(buttonToggleName))
                {
                    _occlusionOn = !_occlusionOn;
                    _sampleAccum = SampleInterval;   // force a sample next tick
                    _upDwell = _downDwell = 0.0;
                    if (!_occlusionOn)
                        _targetOcclusion = 1f;
                }

                ImGui.NewLine();
                ImGui.SeparatorText("Distant glint");

                ImGui.InputFloat("body scale", ref SpriteDimmer.SpriteScale, 0.1f, 0.05f);
                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    SpriteDimmer.SetSpriteScale(SpriteDimmer.SpriteScale);
                    _spriteScale = SpriteDimmer.SpriteScale;
                }

                ImGui.InputFloat("body brightness", ref SpriteDimmer.SpriteBrightness, 0.1f, 0.05f);
                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    SpriteDimmer.SetSpriteBrightness(SpriteDimmer.SpriteBrightness);
                    _spriteBrightness = SpriteDimmer.SpriteBrightness;
                }

                ImGui.InputFloat("craft glint scale", ref SpriteDimmer.GlintScale, 0.1f, 0.05f);
                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    SpriteDimmer.SetGlintScale(SpriteDimmer.GlintScale);
                    _glintScale = SpriteDimmer.GlintScale;
                }

                ImGui.Checkbox("disable distant glints", ref SpriteDimmer.SpritesDisabled);
                if (ImGui.IsItemDeactivatedAfterEdit())
                    _distantGlintDisabled = SpriteDimmer.SpritesDisabled;

                ImGui.PopItemWidth();
                ImGui.End();
            }
        }
    }

    //patch to draw a tab on the top menu bar
    [HarmonyPatch(typeof(Program), nameof(Program.DrawProgramMenusHook))]
    public static class ProgramMenuHook
    {
        static void Postfix()
        {
            if (Program.IsEditorOpen)
                return;

            if (!ImGui.BeginMenu("DarkSky")) return;
            try
            {
                ((IGameViewportLifecycle)Program.HoveredViewport).SetMenuBarInUse(true);
                if (ImGui.MenuItem("Settings"))
                    DarkSky._windowOpen = !DarkSky._windowOpen;
            }
            finally
            {
                ImGui.EndMenu();
            }
        }
    }
}