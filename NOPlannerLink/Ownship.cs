using System.Collections.Generic;
using NOPlannerLink.Core;
using UnityEngine;

namespace NOPlannerLink
{
    /// <summary>
    /// mod 1.5: reads the local aircraft for the co-pilot's aircraft panel — the same values the cockpit shows
    /// (FuelGauge: GetFuelLevel; WeaponStationDisplay: station ammo; CountermeasureIndicator; StatusDisplay parts).
    /// Part health = hitPoints / 100, the scale the game's StatusDisplay uses (PartStatusDisplay.StatusDisplay_OnDamage).
    /// </summary>
    internal sealed class OwnshipReader
    {
        private Aircraft? current;
        private readonly HashSet<string> loggedTypes = new HashSet<string>();
        private float lastFuelKg = -1, lastFuelT;
        private double burn;
        private float lastAlt, lastAltT;
        private double vs;
        private readonly BepInEx.Logging.ManualLogSource log;

        public OwnshipReader(BepInEx.Logging.ManualLogSource log) { this.log = log; }

        private static readonly Dictionary<(System.Type, string), System.Reflection.FieldInfo?> fields = new Dictionary<(System.Type, string), System.Reflection.FieldInfo?>();

        /// <summary>A (possibly private) field by name, cached; default when the game renamed it.</summary>
        private static T? Field<T>(object o, string name)
        {
            var key = (o.GetType(), name);
            if (!fields.TryGetValue(key, out var f))
            {
                for (var t = o.GetType(); t != null && f == null; t = t.BaseType)
                    f = t.GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                fields[key] = f;
            }
            var v = f?.GetValue(o);
            return v is T tv ? tv : default;
        }

        public OwnshipState? Read()
        {
            if (!GameManager.GetLocalAircraft(out var ac) || ac == null || ac.disabled) { current = null; return null; }
            if (!ReferenceEquals(ac, current))
            {
                current = ac;
                lastFuelKg = -1;
                burn = 0;
                lastAltT = 0;
            }
            var now = Time.timeSinceLevelLoad;
            var type = ac.definition != null ? ac.definition.unitPrefab.name : ac.name;
            var o = new OwnshipState
            {
                Type = type,
                Name = ac.definition != null ? ac.definition.unitName : null,
                Tas = ac.speed,
                Alt = ac.GlobalPosition().y,
                Agl = ac.radarAlt,
                Heading = ac.transform.eulerAngles.y,
                G = ac.gForce,
                FuelFrac = ac.GetFuelLevel(),
                FuelKg = ac.GetFuelQuantity(),
            };
            // Indicated airspeed from the local air density (what the HUD speed tape reads).
            var rho = ac.airDensity;
            if (rho > 0) o.Ias = ac.speed * Mathf.Sqrt(rho / 1.225f);
            var ci = Field<ControlInputs>(ac, "controlInputs");
            if (ci != null) o.Throttle = ci.throttle;
            // Vertical speed and fuel burn, smoothed over ~1 s windows.
            if (lastAltT > 0 && now - lastAltT >= 0.5f) { vs = (o.Alt - lastAlt) / (now - lastAltT); lastAlt = (float)o.Alt; lastAltT = now; }
            else if (lastAltT <= 0) { lastAlt = (float)o.Alt; lastAltT = now; }
            o.Vs = vs;
            if (lastFuelKg < 0) { lastFuelKg = (float)o.FuelKg; lastFuelT = now; }
            else if (now - lastFuelT >= 2f)
            {
                var used = lastFuelKg - (float)o.FuelKg;
                if (used >= 0) burn = burn <= 0 ? used / (now - lastFuelT) : burn * 0.6 + 0.4 * used / (now - lastFuelT);
                lastFuelKg = (float)o.FuelKg;
                lastFuelT = now;
            }
            if (burn > 0) o.FuelBurn = burn;
            var gear = ac.gearState.ToString();
            o.Gear = gear == "LockedRetracted" ? "up" : gear == "LockedExtended" ? "down" : gear == "Uninitialized" ? null : "moving";
            var radar = Field<Radar>(ac, "defaultRadar");
            if (radar != null) o.Radar = radar.enabled && radar.gameObject.activeInHierarchy;

            for (var i = 0; i < ac.engines.Count; i++)
            {
                var e = ac.engines[i];
                if (e == null) continue;
                var ok = e is TurbineEngine te ? te.IsOperable() : !(e is Turbojet tj) || Field<bool?>(tj, "operable") != false;
                double? thrust = null;
                var max = e.GetMaxThrust();
                if (max > 0) thrust = Mathf.Clamp01(e.GetThrust() / max);
                o.Engines.Add((null, ok, thrust));
            }

            var wm = ac.weaponManager;
            foreach (var st in ac.weaponStations)
            {
                if (st == null || st.WeaponInfo == null || st.WeaponInfo.hideInDisplay) continue;
                var name = string.IsNullOrEmpty(st.WeaponInfo.shortName) ? st.WeaponInfo.weaponName : st.WeaponInfo.shortName;
                o.Weapons.Add((name, st.Ammo, st.FullAmmo, wm != null && ReferenceEquals(wm.currentWeaponStation, st), st.Reloading));
            }

            var cm = ac.countermeasureManager;
            var cmStations = cm != null ? Field<System.Collections.IList>(cm, "countermeasureStations") : null;
            if (cm != null && cmStations != null)
            {
                var active = Field<int?>(cm, "activeIndex") ?? -1;
                for (var i = 0; i < cmStations.Count; i++)
                {
                    var s = cmStations[i];
                    if (s == null) continue;
                    // CountermeasureManager.CountermeasureStation is a private nested class
                    o.Cms.Add((Field<string>(s, "displayName") ?? "Countermeasure", Field<int?>(s, "ammo") ?? 0, Field<int?>(s, "maxAmmo") ?? 0, i == active));
                }
            }

            var n = 0;
            foreach (var p in ac.partLookup)
            {
                if (p == null) continue;
                // hit points are on the game's 0–100 scale (the cockpit StatusDisplay colours them that way)
                var hp = Mathf.Clamp01(p.hitPoints / 100f);
                o.Parts.Add((n.ToString(System.Globalization.CultureInfo.InvariantCulture), p.name, hp, p.IsDetached()));
                n++;
            }
            if (loggedTypes.Add(type))
            {
                var names = new List<string>();
                foreach (var p in ac.partLookup) if (p != null) names.Add(p.name);
                log.LogInfo($"NOPlannerLink: {type} parts for the co-pilot damage diagram: {string.Join(", ", names)}");
            }
            return o;
        }
    }
}
