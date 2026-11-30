using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using KSA;
using Brutal.Numerics;

namespace DarkSky
{
    public static class StarOcclusion
    {
        private const double Eps = 1e-3; // metres

        // Vehicle.MeanRadius comes from the collider compound, so mesh-only
        // geometry can poke outside it. Pad the broad-phase reject only.
        private const double VehicleBoundPad = 1.5;

        private struct Body
        {
            public double3 PosEgo;
            public double R;
        }

        private struct Probe
        {
            public Vehicle Vehicle;
            public double4x4 Asmb2Ego;
            public double3 PosEgo;
            public double Radius;
        }

        private static readonly List<Body> _bodyBuf = new();
        private static readonly List<Probe> _probeBuf = new();

        /// <summary>
        /// Fraction (0-1) of rays that hit something before reaching the star.
        /// ringRadius: metres. Each ray starts on a circle of this radius centred on
        /// the camera, in the plane perpendicular to the camera→star direction.
        /// discFraction: 1 = limb (edge), 0 = disc centre.
        /// Vehicles are tested against physics colliders, falling back to meshes
        /// only for parts that have no colliders.
        /// </summary>
        public static float AmountBlocked(
            int rayCount,
            float discFraction = 1f,
            bool mainViewport = false,
            double radiusScale = 1.0,
            bool countInsideAsBlocked = false,
            bool includeVehicles = true,
            double ringRadius = 0.0)
        {
            if (rayCount <= 0 || !Program.IsLoaded) return 0f;

            var system = Universe.CurrentSystem;
            if (system == null) return 0f;

            var star = Universe.WorldSun;
            if (star == null)
            {
                var stars = Universe.Stars;
                if (stars.Length == 0) return 0f;
                star = stars[0];
            }

            var camera = mainViewport
                ? Program.MainViewport.GetCamera()
                : Program.HoveredViewport.GetCamera();

            double3 origin = camera.PositionEcl;
            double3 toStar = star.GetPositionEcl() - origin;
            double d = toStar.Length();
            double R = star.MeanRadius;
            if (R <= 0.0 || d <= R) return 0f;

            double3 dir = toStar / d;
            BuildBasis(dir, out double3 right, out double3 up);

            float f = Math.Clamp(discFraction, 0f, 1f);
            double sinA = f * (R / d);
            double cosA = Math.Sqrt(Math.Max(0.0, 1.0 - sinA * sinA));
            double aimDist = d * cosA - R * Math.Sqrt(Math.Max(0.0, 1.0 - (double)f * f));
            double ring = Math.Max(0.0, ringRadius);

            // ── per-sample precompute: once, not once per ray ────────────────
            _bodyBuf.Clear();
            foreach (var b in system.All.AsSpan())
            {
                if (ReferenceEquals(b, star)) continue;
                if (b is not Celestial c) continue;
                double r = c.MeanRadius * radiusScale;
                if (r <= 0.0) continue;
                _bodyBuf.Add(new Body { PosEgo = c.GetPositionEcl() - origin, R = r });
            }

            _probeBuf.Clear();
            if (includeVehicles)
            {
                foreach (var v in Program.VehiclesInFrame)
                {
                    if (v.IsDisposed) continue;
                    var tree = v.Parts;
                    if (tree == null || tree.IsDisposed || tree.Count == 0) continue;
                    double3 pe = v.GetPositionEcl() - origin;
                    _probeBuf.Add(new Probe
                    {
                        Vehicle = v,
                        PosEgo = pe,
                        Asmb2Ego = v.GetMatrixAsmb2Ego(pe),
                        Radius = v.MeanRadius * VehicleBoundPad,
                    });
                }
            }

            ReadOnlySpan<Body> bodies = CollectionsMarshal.AsSpan(_bodyBuf);
            ReadOnlySpan<Probe> probes = CollectionsMarshal.AsSpan(_probeBuf);

            int blocked = 0, valid = 0;

            using (PartTree.ReadStructure())   // one lock for the whole sample
            {
                for (int i = 0; i < rayCount; i++)
                {
                    double phi = 2.0 * Math.PI * i / rayCount;
                    double3 u = right * Math.Cos(phi) + up * Math.Sin(phi);

                    double3 targetEgo = (dir * cosA + u * sinA) * aimDist;
                    double3 startEgo = u * ring;
                    double3 delta = targetEgo - startEgo;
                    double starDist = delta.Length();
                    if (starDist <= Eps) continue;

                    var ray = new Ray(startEgo, delta);   // ego frame, camera at 0
                    valid++;
                    bool hit = false;

                    for (int b = 0; b < bodies.Length && !hit; b++)
                    {
                        ref readonly Body bb = ref bodies[b];
                        if (!ray.Raycast(new BoundingSphere3D(bb.PosEgo, bb.R), out double t, out bool inside))
                            continue;
                        if (inside && !countInsideAsBlocked) continue;
                        if (t > Eps && t < starDist - Eps) hit = true;
                    }

                    for (int v = 0; v < probes.Length && !hit; v++)
                        hit = VehicleBlocks(in probes[v], ray, starDist);

                    if (hit) blocked++;
                }
            }

            return valid == 0 ? 0f : (float)blocked / valid;
        }

        private static bool VehicleBlocks(in Probe p, Ray ray, double maxDist)
        {
            if (!ray.Raycast(new BoundingSphere3D(p.PosEgo, p.Radius), out double vt, out _) || vt >= maxDist)
                return false;

            double4x4 m = p.Asmb2Ego;          // local copy so we can pass by ref
            var parts = p.Vehicle.Parts.Parts; // flat: SubParts handled inside

            for (int i = 0; i < parts.Length; i++)
            {
                Part part = parts[i];

                // Parts that have colliders are described by them; the watertight
                // mesh sweep only adds cost and disagreement. Mesh is the fallback
                // for collider-less parts.
                if (part.SubtreeModules.Get<ColliderModule>().Length > 0)
                {
                    if (part.RayCastEgoColliders(ref m, ray, out double dist, out _, out _)
                        && dist > Eps && dist < maxDist)
                        return true;
                }
                else
                {
                    if (part.RayCastEgo(ref m, ray,
                            out double near, out _, out _, out _, out _, out _, out _, out _)
                        && near > Eps && near < maxDist)
                        return true;
                }
            }
            return false;
        }

        private static void BuildBasis(double3 dir, out double3 right, out double3 up)
        {
            double3 seed = Math.Abs(dir.Y) < 0.99 ? double3.UnitY : new double3(1, 0, 0);
            right = double3.Cross(dir, seed).Normalized();
            up = double3.Cross(dir, right).Normalized();
        }

        public static void DumpDiagnostics(double ringRadius = 0.0)
        {
            if (!Program.IsLoaded) { Console.WriteLine("[DarkSky] not loaded"); return; }
            var system = Universe.CurrentSystem;
            if (system == null) { Console.WriteLine("[DarkSky] no system"); return; }

            var star = Universe.WorldSun;
            if (star == null)
            {
                var s = Universe.Stars;
                if (s.Length == 0) { Console.WriteLine("[DarkSky] no star"); return; }
                star = s[0];
            }

            var camera = Program.MainViewport.GetCamera();
            double3 origin = camera.PositionEcl;
            double3 toStar = star.GetPositionEcl() - origin;
            double d = toStar.Length();
            double3 dir = toStar / d;

            BuildBasis(dir, out double3 right, out double3 up);
            double3 startEgo = right * Math.Max(0.0, ringRadius);   // phi = 0
            var ray = new Ray(startEgo, toStar - startEgo);

            Console.WriteLine($"[DarkSky] star='{star.Id}' d={d:E3}m R={star.MeanRadius:E3}m  ring={ringRadius:F3}m  bodies={system.All.Count}  vehicles={Program.VehiclesInFrame.Length}");

            foreach (var body in system.All.AsSpan())
            {
                if (ReferenceEquals(body, star)) continue;
                if (body is not Celestial c) continue;
                double3 rel = c.GetPositionEcl() - origin - startEgo;
                double along = double3.Dot(rel, ray.Direction);
                double perp = (rel - ray.Direction * along).Length();
                bool hit = ray.Raycast(new BoundingSphere3D(rel + startEgo, c.MeanRadius), out double t, out bool inside);
                Console.WriteLine($"[DarkSky]   {c.Id}: perp={perp:E3} r={c.MeanRadius:E3} along={along:E3} hit={hit} t={t:E3} inside={inside}");
            }

            foreach (var v in Program.VehiclesInFrame)
            {
                if (v.IsDisposed) continue;
                double3 rel = v.GetPositionEcl() - origin - startEgo;
                double along = double3.Dot(rel, ray.Direction);
                double perp = (rel - ray.Direction * along).Length();
                bool hit = ray.Raycast(new BoundingSphere3D(rel + startEgo, v.MeanRadius), out double t, out bool inside);
                Console.WriteLine($"[DarkSky]   vehicle {v.Id}: perp={perp:E3} r={v.MeanRadius:E3} along={along:E3} hit={hit} t={t:E3} inside={inside}");
            }
        }
    }
}