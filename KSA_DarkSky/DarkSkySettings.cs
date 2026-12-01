using System;
using System.IO;
using System.Reflection;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;

namespace DarkSky
{
    [XmlRoot("DarkSkySettings")]
    public sealed class DarkSkySettingsData
    {
        public float MaxStarBrightness { get; set; } = 1.0f;
        public float MaxMilkyWayBrightness { get; set; } = 0.2f;
        public float RingRadius { get; set; } = 2.0f;
        public int Rays { get; set; } = 32;
        public bool OcclusionOn { get; set; } = true;
        public float SpriteScale { get; set; } = 0.2f;
        public float SpriteBrightness { get; set; } = 1.0f;
        public float GlintScale { get; set; } = 0.3f;
        public bool DistantGlintDisabled { get; set; } = false;
        public float HysteresisUp { get; set; } = 1.0f;
        public float HysteresisDown { get; set; } = 0f;
        public float LerpUp { get; set; } = 8.0f;
        public float LerpDown { get; set; } = 2.5f;
    }

    internal static class DarkSkySettings
    {
        private const string RootName = "DarkSkySettings";

        private static readonly string SavePath = Path.Combine(
            Path.GetDirectoryName(typeof(DarkSky).Assembly.Location) ?? AppContext.BaseDirectory,
            "DarkSky.xml");

        private static readonly XmlSerializer Serializer = new(typeof(DarkSkySettingsData));

        private static readonly PropertyInfo[] Members =
            typeof(DarkSkySettingsData).GetProperties(BindingFlags.Public | BindingFlags.Instance);

        public static string FilePath => SavePath;

        public static void Load()
        {
            // ── no file: write a fresh one from the POCO defaults ────────────
            if (!File.Exists(SavePath))
            {
                Apply(new DarkSkySettingsData());
                Save();
                Console.WriteLine($"[DarkSky] no settings file — created defaults at {SavePath}");
                return;
            }

            DarkSkySettingsData data;
            bool needsRewrite = false;

            try
            {
                var doc = XDocument.Load(SavePath);
                var root = doc.Root;
                if (root == null || root.Name.LocalName != RootName)
                    throw new InvalidDataException($"expected root <{RootName}>");

                // ── drop elements this version no longer knows about ─────────
                foreach (var el in root.Elements().ToArray())
                {
                    if (!IsKnownMember(el.Name.LocalName))
                    {
                        el.Remove();
                        needsRewrite = true;
                    }
                }

                foreach (var p in Members)
                {
                    var el = root.Element(p.Name);

                    // ── missing: POCO default applies on deserialize ─────────
                    if (el == null)
                    {
                        needsRewrite = true;
                        continue;
                    }

                    // ── present but unparseable: drop so the default applies ──
                    if (!TryParseValue(el.Value, p.PropertyType))
                    {
                        Console.WriteLine($"[DarkSky] bad value for '{p.Name}' ('{el.Value}') — using default");
                        el.Remove();
                        needsRewrite = true;
                    }
                }

                data = Serializer.Deserialize(doc.CreateReader()) as DarkSkySettingsData
                       ?? throw new InvalidDataException("deserialised to null");
            }
            catch (Exception e)
            {
                Console.WriteLine($"[DarkSky] settings unreadable ({e.Message}) — rebuilding with defaults");
                Apply(new DarkSkySettingsData());
                Save();
                return;
            }

            Apply(data);

            if (needsRewrite)
            {
                Save();
                Console.WriteLine("[DarkSky] settings file repaired");
            }
            else
            {
                Console.WriteLine($"[DarkSky] settings loaded from {SavePath}");
            }
        }

        public static void Save()
        {
            try
            {
                var d = new DarkSkySettingsData
                {
                    MaxStarBrightness = DarkSky._maxStarBrightness,
                    MaxMilkyWayBrightness = DarkSky._maxMilkyWayBrightness,
                    RingRadius = DarkSky._ringRadius,
                    Rays = DarkSky._rays,
                    OcclusionOn = DarkSky._occlusionOn,
                    // SpriteDimmer is authoritative for these
                    SpriteScale = SpriteDimmer.SpriteScale,
                    SpriteBrightness = SpriteDimmer.SpriteBrightness,
                    GlintScale = SpriteDimmer.GlintScale,
                    DistantGlintDisabled = SpriteDimmer.SpritesDisabled,
                    HysteresisUp = DarkSky._hysteresisUp,
                    HysteresisDown = DarkSky._hysteresisDown,
                    LerpUp = DarkSky._lerpUp,
                    LerpDown = DarkSky._lerpDown,
                };

                string? dir = Path.GetDirectoryName(SavePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                // write-then-replace so a crash mid-write can't truncate the file
                string tmp = SavePath + ".tmp";
                using (var fs = File.Create(tmp)) Serializer.Serialize(fs, d);
                File.Move(tmp, SavePath, overwrite: true);
            }
            catch (Exception e)
            {
                Console.WriteLine("[DarkSky] settings save FAILED: " + e.Message);
            }
        }

        private static void Apply(DarkSkySettingsData d)
        {
            DarkSky._maxStarBrightness = Math.Clamp(d.MaxStarBrightness, 0f, 1f);
            DarkSky._maxMilkyWayBrightness = Math.Clamp(d.MaxMilkyWayBrightness, 0f, 1f);
            DarkSky._ringRadius = Math.Clamp(d.RingRadius, 0f, 1000f);
            DarkSky._rays = Math.Max(1, d.Rays);
            DarkSky._occlusionOn = d.OcclusionOn;

            // route through the setters so values are clamped, then read back
            SpriteDimmer.SetSpriteScale(d.SpriteScale);
            SpriteDimmer.SetSpriteBrightness(d.SpriteBrightness);
            SpriteDimmer.SetGlintScale(d.GlintScale);
            SpriteDimmer.SpritesDisabled = d.DistantGlintDisabled;

            DarkSky._spriteScale = SpriteDimmer.SpriteScale;
            DarkSky._spriteBrightness = SpriteDimmer.SpriteBrightness;
            DarkSky._glintScale = SpriteDimmer.GlintScale;
            DarkSky._distantGlintDisabled = SpriteDimmer.SpritesDisabled;

            DarkSky._hysteresisUp = Math.Clamp(d.HysteresisUp, 0f, 10f);
            DarkSky._hysteresisDown = Math.Clamp(d.HysteresisDown, 0f, 10f);
            DarkSky._lerpUp = Math.Clamp(d.LerpUp, 0f, 10f);
            DarkSky._lerpDown = Math.Clamp(d.LerpDown, 0f, 10f);

            // force the tick to re-apply on its first sample
            DarkSky._appliedStar = -1f;
            DarkSky._appliedMilky = -1f;

            // with occlusion off the tick fades to max, so seed the max values now
            // (Initialize re-seeds the targets right after Load returns)
            if (!DarkSky._occlusionOn)
            {
                SkyDimmer.StarBrightness = DarkSky._maxStarBrightness;
                SkyDimmer.MilkyWayBrightness = DarkSky._maxMilkyWayBrightness;
            }
        }

        private static bool IsKnownMember(string name)
        {
            foreach (var p in Members)
                if (p.Name == name) return true;
            return false;
        }

        private static bool TryParseValue(string text, Type type)
        {
            try
            {
                if (type == typeof(float)) { XmlConvert.ToSingle(text); return true; }
                if (type == typeof(int)) { XmlConvert.ToInt32(text); return true; }
                if (type == typeof(bool)) { XmlConvert.ToBoolean(text); return true; }
                return true;   // unknown type: let XmlSerializer judge it
            }
            catch { return false; }
        }
    }
}