using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NOPlannerLink.Core
{
    /// <summary>A waypoint of the route I'm flying (my planner flight, or one built in game).</summary>
    public sealed class NavWp
    {
        public string Id = "";
        public double X, Z;
        /// <summary>Altitude (m) relative to AltRef, from the planner; in-game points get the flight default.</summary>
        public double Alt;
        public string AltRef = "MSL";
        /// <summary>Label on the map / in 3D (planner numbering, e.g. "S", "1", "IP").</summary>
        public string Label = "";
        /// <summary>Unit this waypoint sits on (moves with it), or null.</summary>
        public string? Anchor;
    }

    public sealed class NavRoute
    {
        public string FlightId = "";
        public string Name = "";
        public string Color = "#39e6ff";
        public List<NavWp> Wps = new List<NavWp>();
    }

    /// <summary>
    /// Navigation along my active route: which waypoint is next, and when it counts as reached
    /// (within <see cref="ReachM"/>, or passed with it still within <see cref="PassedM"/> behind).
    /// Only airborne updates count, so taxiing doesn't tick waypoints off.
    /// </summary>
    public sealed class NavState
    {
        public double ReachM = 2500, PassedM = 10000;

        public NavRoute? Route { get; private set; }
        public int Next { get; private set; }
        public bool Done => Route != null && Next >= Route.Wps.Count;
        /// <summary>A waypoint already behind me (after Restart / a new next) only counts as passed once it has been ahead.</summary>
        private bool armed;
        /// <summary>Bumped on every change, for "send nav state" decisions.</summary>
        public int Version { get; private set; }

        public void Set(NavRoute? r)
        {
            var same = Route != null && r != null && Route.FlightId == r.FlightId;
            Route = r;
            if (!same) { Next = 0; armed = false; }
            else if (r != null && Next > r.Wps.Count) Next = r.Wps.Count;
            Version++;
        }

        public void Skip()
        {
            if (Route == null || Done) return;
            Next++;
            armed = false;
            Version++;
        }

        public void Restart()
        {
            if (Route == null) return;
            Next = 0;
            armed = false;
            Version++;
        }

        /// <summary>Position of waypoint i (anchored ones follow their unit; null resolver result = last known spot).</summary>
        public (double x, double z) Pos(int i, Func<string, (double x, double z)?>? anchor)
        {
            var w = Route!.Wps[i];
            if (w.Anchor != null && anchor != null)
            {
                var p = anchor(w.Anchor);
                if (p.HasValue) { w.X = p.Value.x; w.Z = p.Value.z; }
            }
            return (w.X, w.Z);
        }

        /// <summary>
        /// Call with my aircraft's position and heading (degrees true). Returns true when the next waypoint changed.
        /// </summary>
        public bool Update(double x, double z, double headingDeg, bool airborne, Func<string, (double x, double z)?>? anchor = null)
        {
            if (Route == null || Done || !airborne) return false;
            var (wx, wz) = Pos(Next, anchor);
            var dx = wx - x;
            var dz = wz - z;
            var dist = Math.Sqrt(dx * dx + dz * dz);
            var h = headingDeg * Math.PI / 180;
            var ahead = Math.Sin(h) * dx + Math.Cos(h) * dz > 0;
            if (ahead) armed = true;
            if (dist <= ReachM || (armed && !ahead && dist <= PassedM))
            {
                Next++;
                armed = false;
                Version++;
                return true;
            }
            return false;
        }

        public static double Bearing(double fromX, double fromZ, double toX, double toZ)
        {
            var b = Math.Atan2(toX - fromX, toZ - fromZ) * 180 / Math.PI;
            return (b + 360) % 360;
        }

        /// <summary>"4.2nm" / "7.8km" (metric = km and metres, else nautical miles and feet).</summary>
        public static string Dist(double m, bool metric)
        {
            var v = metric ? m / 1000 : m / 1852;
            var s = v < 10 ? v.ToString("0.0", CultureInfo.InvariantCulture) : Math.Round(v).ToString(CultureInfo.InvariantCulture);
            return s + (metric ? "km" : "nm");
        }

        /// <summary>"18k ft" / "4.5k ft" / "5500 m" (altitude above sea level).</summary>
        public static string Alt(double m, bool metric)
        {
            if (metric) return (Math.Round(m / 100) * 100).ToString(CultureInfo.InvariantCulture) + " m";
            var ft = m * 3.28084;
            if (ft < 10000) return (Math.Round(ft / 100) / 10).ToString("0.#", CultureInfo.InvariantCulture) + "k ft";
            return Math.Round(ft / 1000).ToString(CultureInfo.InvariantCulture) + "k ft";
        }

        /// <summary>"WP2 4.2nm 045°".</summary>
        public static string WpLabel(string label, double distM, double bearing, bool metric) =>
            $"WP{label} {Dist(distM, metric)} {Math.Round(bearing) % 360:000}°";

        /// <summary>"045° 12nm 18k ft" (altitude only when the end sits on a unit).</summary>
        public static string BraLabel(double bearing, double rangeM, double? altM, bool metric) =>
            $"{Math.Round(bearing) % 360:000}° {Dist(rangeM, metric)}" + (altM.HasValue ? " " + Alt(altM.Value, metric) : "");

        /// <summary>Planner message: {"type":"nav","flightId":…,"next":n,"count":n,"state":"active|done|off"}.</summary>
        public string Message()
        {
            var w = new JsonWriter();
            w.BeginObject().Prop("type", "nav");
            if (Route == null) w.Prop("state", "off");
            else w.Prop("flightId", Route.FlightId).Prop("next", Next).Prop("count", Route.Wps.Count).Prop("state", Done ? "done" : "active");
            return w.EndObject().ToString();
        }

        /// <summary>Planner command {"type":"nav","op":"set","flight":{id,name,color,wps:[{id,x,z,alt,altRef,label,anchor}]}} → route.</summary>
        public static NavRoute ParseRoute(Dictionary<string, object?> f)
        {
            var r = new NavRoute
            {
                FlightId = Drawing.Str(f, "id") ?? throw new FormatException("nav: no flight id"),
                Name = Drawing.Clip(Drawing.Str(f, "name") ?? "", 40),
                Color = Drawing.Str(f, "color") is string c && c.Length == 7 && c[0] == '#' ? c : "#39e6ff",
            };
            if (f.TryGetValue("wps", out var wo) && wo is List<object?> wps)
                foreach (var o in wps.Take(100))
                {
                    if (!(o is Dictionary<string, object?> d)) continue;
                    r.Wps.Add(new NavWp
                    {
                        Id = Drawing.Str(d, "id") ?? "",
                        X = Drawing.Num(d, "x", 0),
                        Z = Drawing.Num(d, "z", 0),
                        Alt = Drawing.Num(d, "alt", 0),
                        AltRef = Drawing.Str(d, "altRef") == "AGL" ? "AGL" : "MSL",
                        Label = Drawing.Clip(Drawing.Str(d, "label") ?? (r.Wps.Count + 1).ToString(CultureInfo.InvariantCulture), 8),
                        Anchor = Drawing.Str(d, "anchor"),
                    });
                }
            return r;
        }

        /// <summary>In-game route edit for the planner: {"type":"routeEdit","flightId","name","color","wps":[{id,x,z,anchor}]}.</summary>
        public static string RouteEdit(NavRoute r)
        {
            var w = new JsonWriter();
            w.BeginObject().Prop("type", "routeEdit").Prop("flightId", r.FlightId).Prop("name", r.Name).Prop("color", r.Color).Key("wps").BeginArray();
            foreach (var p in r.Wps)
            {
                w.BeginObject().Prop("id", p.Id).Prop("x", Math.Round(p.X, 1)).Prop("z", Math.Round(p.Z, 1));
                if (p.Anchor != null) w.Prop("anchor", p.Anchor);
                w.EndObject();
            }
            return w.EndArray().EndObject().ToString();
        }
    }
}
