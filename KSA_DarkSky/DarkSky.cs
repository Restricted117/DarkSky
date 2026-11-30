using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using KSA;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using StarMap.API;
using DarkSky;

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
        internal static float _appliedStar = -1f;
        internal static float _appliedMilky = -1f;
        private static double _sampleAccum;
        private const double SampleInterval = 0.1;   // seconds
        private const float Step = 1f / 64f;

        private static float Quantize(float v) => MathF.Round(Math.Clamp(v, 0f, 1f) / Step) * Step;


        [StarMapBeforeMain]
        public void Initialize()
        {
            try
            {
                DarkSkySettings.Load();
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
            if (!_occlusionOn) return;

            _sampleAccum += dt;
            if (_sampleAccum < SampleInterval) return;
            _sampleAccum = 0.0;

            _occlusionAmount = (float)Math.Pow(StarOcclusion.AmountBlocked(_rays, ringRadius: _ringRadius), 2.0);

            float star = Quantize(_maxStarBrightness * _occlusionAmount);
            float milky = Quantize(_maxMilkyWayBrightness * _occlusionAmount);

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
                SkyDimmer.RebuildMilkyWay();
            }
        }


        [StarMapBeforeGui]
        public void ImGuiWindow(double dt)
        {
            if (!_windowOpen)
                return;

            float2 WindowSize = new float2(400f, 450f);
            float2 size = WindowSize * ImGuiHelper.InterfaceScale;
            float2 screen = float2.Unpack(Program.GetWindow().Size);

            ImGui.SetNextWindowSize(size, ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowPos(ImGui.GetMainViewport().Pos + screen * 0.5f, ImGuiCond.FirstUseEver, new float2?(new float2(0.5f, 0.5f)));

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

                ImGui.InputInt("num rays", ref _rays, 1, 2);
                ImGui.Text($"current star occlusion: {_occlusionAmount * 100f:F1}%");

                string buttonToggleName = _occlusionOn ? "disable skybox dimmming" : "enable skybox dimming";
                if (ImGui.Button(buttonToggleName))
                {
                    if (_occlusionOn)
                    {
                        SkyDimmer.MilkyWayBrightness = _maxMilkyWayBrightness;
                        SkyDimmer.StarBrightness = _maxStarBrightness;

                        SkyDimmer.RebuildMilkyWay();
                        SkyDimmer.ReapplyStars();
                    }
                    else
                    {
                        _occlusionAmount = StarOcclusion.AmountBlocked(_rays, ringRadius: _ringRadius);

                        SkyDimmer.MilkyWayBrightness = _maxMilkyWayBrightness * _occlusionAmount;
                        SkyDimmer.StarBrightness = _maxStarBrightness * _occlusionAmount;

                        SkyDimmer.RebuildMilkyWay();
                        SkyDimmer.ReapplyStars();

                    }

                    _occlusionOn = !_occlusionOn;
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
                {
                    _distantGlintDisabled = SpriteDimmer.SpritesDisabled;
                }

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
            if (!ImGui.BeginMenu("DarkSky")) return;
            try
            {
                ((IGameViewportLifecycle)Program.HoveredViewport).SetMenuBarInUse(true);

                if (ImGui.MenuItem("Settings"))
                {
                    DarkSky._windowOpen = !DarkSky._windowOpen;
                }

            }
            finally
            {
                ImGui.EndMenu();
            }

        }
    }
}
