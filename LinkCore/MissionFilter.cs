using System;
using System.Collections.Generic;
using System.Text;

namespace NOPlannerLink.Core
{
    /// <summary>
    /// Multiplayer: the planner may load the running mission from the game, but only what the player's own side
    /// would know. Enemy units (and their waypoints) are taken out, other factions' objectives and hidden objectives
    /// too, and other factions' settings are reduced to their name. Everything else (map, airbases, own and neutral
    /// units) is copied byte for byte, so the planner parses it like the original file.
    /// </summary>
    public static class MissionFilter
    {
        /// <summary>Top-level arrays of placed units, each element with a "faction" field.</summary>
        private static readonly HashSet<string> UnitArrays = new HashSet<string>(StringComparer.Ordinal)
        {
            "aircraft", "vehicles", "ships", "buildings", "scenery", "containers", "missiles", "pilots",
        };

        /// <summary>A faction field that means "no faction".</summary>
        public static bool IsNeutral(string? faction) => string.IsNullOrEmpty(faction) || faction == "None" || faction == "Neutral";

        /// <summary>
        /// The mission JSON without what <paramref name="localFaction"/> wouldn't know. With no local faction
        /// (not joined a side yet) every faction is treated as enemy.
        /// </summary>
        public static string WithoutEnemies(string json, string? localFaction)
        {
            bool Enemy(string? f) => !IsNeutral(f) && f != localFaction;
            int i = 0;
            Ws(json, ref i);
            if (i >= json.Length || json[i] != '{') throw new FormatException("mission is not a JSON object");
            var sb = new StringBuilder(json.Length);
            sb.Append('{');
            i++;
            var first = true;
            while (true)
            {
                Ws(json, ref i);
                if (i < json.Length && json[i] == '}') break;
                if (i >= json.Length || json[i] != '"') throw new FormatException("key expected at " + i);
                int ks = i;
                SkipString(json, ref i);
                var keyRaw = json.Substring(ks, i - ks);
                var key = (string)MiniJson.Parse(keyRaw)!;
                Ws(json, ref i);
                if (i >= json.Length || json[i] != ':') throw new FormatException(": expected at " + i);
                i++;
                Ws(json, ref i);
                int vs = i;
                SkipValue(json, ref i, 0);
                var raw = json.Substring(vs, i - vs);

                string value;
                if (UnitArrays.Contains(key) && raw.StartsWith("[", StringComparison.Ordinal))
                    value = FilterArray(raw, el => !Enemy(Field(el, "faction")));
                else if (key == "objectives" && raw.StartsWith("[", StringComparison.Ordinal))
                    value = FilterArray(raw, el => Field(el, "Faction") == localFaction && !(el.TryGetValue("Hidden", out var h) && h is bool hb && hb));
                else if (key == "factions" && raw.StartsWith("[", StringComparison.Ordinal))
                    value = MapArray(raw, (elRaw, el) => Enemy(Field(el, "factionName"))
                        ? new JsonWriter().BeginObject().Prop("factionName", Field(el, "factionName") ?? "").EndObject().ToString()
                        : elRaw);
                else value = raw;

                if (!first) sb.Append(',');
                first = false;
                sb.Append(keyRaw).Append(':').Append(value);

                Ws(json, ref i);
                if (i < json.Length && json[i] == ',') { i++; continue; }
                if (i < json.Length && json[i] == '}') break;
                throw new FormatException(", or } expected at " + i);
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static string? Field(Dictionary<string, object?> d, string key) => d.TryGetValue(key, out var v) ? v as string : null;

        private static string FilterArray(string raw, Func<Dictionary<string, object?>, bool> keep) =>
            MapArray(raw, (elRaw, el) => keep(el) ? elRaw : null);

        /// <summary>Rewrites each object element of a JSON array (null drops it); non-objects are kept as they are.</summary>
        private static string MapArray(string raw, Func<string, Dictionary<string, object?>, string?> map)
        {
            var sb = new StringBuilder(raw.Length);
            sb.Append('[');
            int i = 1;
            var first = true;
            while (true)
            {
                Ws(raw, ref i);
                if (i < raw.Length && raw[i] == ']') break;
                int es = i;
                SkipValue(raw, ref i, 0);
                var elRaw = raw.Substring(es, i - es);
                string? outEl = elRaw;
                if (elRaw.StartsWith("{", StringComparison.Ordinal) && MiniJson.Parse(elRaw) is Dictionary<string, object?> d) outEl = map(elRaw, d);
                if (outEl != null)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(outEl);
                }
                Ws(raw, ref i);
                if (i < raw.Length && raw[i] == ',') { i++; continue; }
                if (i < raw.Length && raw[i] == ']') break;
                throw new FormatException(", or ] expected at " + i);
            }
            sb.Append(']');
            return sb.ToString();
        }

        private static void Ws(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        private static void SkipString(string s, ref int i)
        {
            i++; // opening quote
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '\\') { i++; continue; }
                if (c == '"') return;
            }
            throw new FormatException("unterminated string");
        }

        /// <summary>Moves past one JSON value (object, array, string or literal) without building it.</summary>
        private static void SkipValue(string s, ref int i, int depth)
        {
            if (depth > 256) throw new FormatException("too deep");
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException("unexpected end");
            char c = s[i];
            if (c == '"') { SkipString(s, ref i); return; }
            if (c == '{' || c == '[')
            {
                char close = c == '{' ? '}' : ']';
                i++;
                while (true)
                {
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == close) { i++; return; }
                    if (c == '{')
                    {
                        if (i >= s.Length || s[i] != '"') throw new FormatException("key expected at " + i);
                        SkipString(s, ref i);
                        Ws(s, ref i);
                        if (i >= s.Length || s[i] != ':') throw new FormatException(": expected at " + i);
                        i++;
                    }
                    SkipValue(s, ref i, depth + 1);
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == close) { i++; return; }
                    throw new FormatException("bad container at " + i);
                }
            }
            int start = i;
            while (i < s.Length && ",}] \t\r\n".IndexOf(s[i]) < 0) i++;
            if (start == i) throw new FormatException("bad value at " + start);
        }
    }
}
