using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using KSA;

namespace DarkSky
{
    /// <summary>
    /// Calls this method every frame from Program.OnPreRender — runs with the UI on or off,
    /// and while Program.VehiclesInFrame is still populated.
    /// Signatures: void M() or void M(double dt). Instance methods must be on the mod class.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class TickAttribute : Attribute
    {
        /// <summary>Minimum seconds between calls. 0 = every frame.</summary>
        public double Interval { get; set; } = 0.0;

        /// <summary>Lower runs first. Ties keep registration order.</summary>
        public int Order { get; set; } = 0;
    }

    internal static class TickRunner
    {
        private sealed class Entry
        {
            public string Name = "";
            public Action<double> Invoke = _ => { };
            public double Interval;
            public double Accum;
            public int Order;
            public int Seq;
            public bool Faulted;
        }

        private static readonly List<Entry> _entries = new();

        public static void Clear() => _entries.Clear();

        public static void Register(Assembly assembly, object modInstance)
        {
            _entries.Clear();
            int seq = 0;

            foreach (var type in assembly.GetTypes())
            {
                MethodInfo[] methods;
                try
                {
                    methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic
                                            | BindingFlags.Static | BindingFlags.Instance
                                            | BindingFlags.DeclaredOnly);
                }
                catch { continue; }   // type-load failures in unrelated types

                foreach (var m in methods)
                {
                    var attr = m.GetCustomAttribute<TickAttribute>();
                    if (attr == null) continue;

                    string name = $"{type.Name}.{m.Name}";

                    if (m.ReturnType != typeof(void))
                    {
                        Console.WriteLine($"[DarkSkyTick] {name}: must return void — skipped");
                        continue;
                    }

                    var ps = m.GetParameters();
                    if (ps.Length > 1 || (ps.Length == 1 && ps[0].ParameterType != typeof(double)))
                    {
                        Console.WriteLine($"[DarkSkyTick] {name}: expected () or (double dt) — skipped");
                        continue;
                    }

                    object? target = null;
                    if (!m.IsStatic)
                    {
                        if (!type.IsInstanceOfType(modInstance))
                        {
                            Console.WriteLine($"[DarkSkyTick] {name}: instance methods must be on the mod class — skipped");
                            continue;
                        }
                        target = modInstance;
                    }

                    // Compile to a delegate once: no reflection or boxing per frame.
                    Action<double> invoke;
                    if (ps.Length == 0)
                    {
                        Action a = m.IsStatic
                            ? m.CreateDelegate<Action>()
                            : m.CreateDelegate<Action>(target!);
                        invoke = _ => a();
                    }
                    else
                    {
                        invoke = m.IsStatic
                            ? m.CreateDelegate<Action<double>>()
                            : m.CreateDelegate<Action<double>>(target!);
                    }

                    _entries.Add(new Entry
                    {
                        Name = name,
                        Invoke = invoke,
                        Interval = Math.Max(0.0, attr.Interval),
                        Order = attr.Order,
                        Seq = seq++,
                    });

                    Console.WriteLine($"[DarkSkyTick] registered {name}"
                        + (attr.Interval > 0 ? $" (every {attr.Interval:F3}s)" : " (every frame)"));
                }
            }

            // List.Sort is unstable, so break ties on registration sequence
            // to keep same-Order methods in a deterministic order.
            _entries.Sort((x, y) =>
            {
                int c = x.Order.CompareTo(y.Order);
                return c != 0 ? c : x.Seq.CompareTo(y.Seq);
            });
        }

        public static void Run(double dt)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (e.Faulted) continue;

                if (e.Interval > 0.0)
                {
                    e.Accum += dt;
                    if (e.Accum < e.Interval) continue;
                    e.Accum = 0.0;
                }

                try { e.Invoke(dt); }
                catch (Exception ex)
                {
                    e.Faulted = true;   // don't spam the console every frame
                    Console.WriteLine($"[DarkSkyTick] {e.Name} threw — disabled:\n{ex}");
                }
            }
        }

        [HarmonyPatch(typeof(Program), "OnPreRender")]
        private static class Patch
        {
            [HarmonyPostfix]
            private static void Postfix(double dtPlayer) => Run(dtPlayer);
        }
    }
}