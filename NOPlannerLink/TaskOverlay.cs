using NOPlannerLink.Core;
using UnityEngine;

namespace NOPlannerLink
{
    /// <summary>
    /// mod 1.5: draws the co-pilot's task (top-centre) with the answer keys and a countdown, plus short
    /// "accepted / declined" and call messages. IMGUI, so it needs no game UI assets. Plays a short tone on arrival.
    /// </summary>
    internal sealed class TaskOverlay
    {
        private GUIStyle? box, title, body, hint;
        private Texture2D? bg, bar;
        private AudioSource? audio;
        private AudioClip? chime;

        public void Init(GameObject host, float volume)
        {
            audio = host.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.spatialBlend = 0;
            audio.volume = volume;
            // Two short rising tones, made in code (no sound assets).
            const int rate = 44100;
            var n = (int)(rate * 0.32f);
            var data = new float[n];
            for (var i = 0; i < n; i++)
            {
                var t = (float)i / rate;
                var f = t < 0.15f ? 880f : 1175f;
                var local = t < 0.15f ? t : t - 0.17f;
                var env = local < 0 ? 0 : Mathf.Exp(-local * 18f) * Mathf.Clamp01(local * 400f);
                data[i] = Mathf.Sin(2 * Mathf.PI * f * t) * env * 0.5f;
            }
            chime = AudioClip.Create("NOPlannerLinkTask", n, 1, rate, false);
            // Unity 6 (game 0.35) added a ReadOnlySpan overload the net472 compiler can't see: call the array one by name.
            typeof(AudioClip).GetMethod(nameof(AudioClip.SetData), new[] { typeof(float[]), typeof(int) })!.Invoke(chime, new object[] { data, 0 });
        }

        public void SetVolume(float v)
        {
            if (audio != null) audio.volume = v;
        }

        public void Chime()
        {
            if (audio != null && chime != null && audio.volume > 0) audio.PlayOneShot(chime);
        }

        private void Styles()
        {
            if (box != null) return;
            bg = new Texture2D(1, 1);
            bg.SetPixel(0, 0, new Color(0.04f, 0.07f, 0.10f, 0.88f));
            bg.Apply();
            bar = new Texture2D(1, 1);
            bar.SetPixel(0, 0, new Color(0.37f, 0.70f, 1f, 0.9f));
            bar.Apply();
            box = new GUIStyle(GUI.skin.box) { normal = { background = bg }, padding = new RectOffset(16, 16, 10, 10) };
            title = new GUIStyle(GUI.skin.label) { fontSize = 15, fontStyle = FontStyle.Bold, normal = { textColor = new Color(0.37f, 0.70f, 1f) } };
            body = new GUIStyle(GUI.skin.label) { fontSize = 20, fontStyle = FontStyle.Bold, wordWrap = true, normal = { textColor = Color.white } };
            hint = new GUIStyle(GUI.skin.label) { fontSize = 14, normal = { textColor = new Color(0.85f, 0.88f, 0.92f) } };
        }

        /// <summary>
        /// mod 1.8: "a planner wants to connect" — shown always (main menu too, and even with co-pilot tasks off),
        /// because nothing is sent to a planner until the player allows it here.
        /// </summary>
        public void DrawPairing(PairPrompt p, double now, string acceptKey, string declineKey)
        {
            Styles();
            var scale = Mathf.Clamp(Screen.height / 1080f, 0.8f, 2f);
            var w = 560f;
            var h = 136f;
            var matrix = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1));
            var x = (Screen.width / scale - w) / 2;
            var y = 90f;
            GUI.Box(new Rect(x, y, w, h), GUIContent.none, box);
            GUI.Label(new Rect(x + 16, y + 8, w - 32, 22), "NO PLANNER · CONNECT", title);
            GUI.Label(new Rect(x + 16, y + 30, w - 32, 30), "A planner wants to connect to your game", body);
            GUI.Label(new Rect(x + 16, y + 62, w - 32, 22), "From: " + (p.Origin ?? "a program on this PC (not a web page)"), hint);
            GUI.Label(new Rect(x + 16, y + 86, w - 32, 22), $"[{acceptKey}] Allow      [{declineKey}] Deny      (only allow it if you just opened the planner)", hint);
            if (bar != null)
            {
                var left = Mathf.Clamp01(1f - (float)((now - p.ShownAt) / LinkService.PairTimeoutS));
                GUI.DrawTexture(new Rect(x, y + h - 4, w * left, 4), bar);
            }
            GUI.matrix = matrix;
        }

        /// <summary>Call from OnGUI.</summary>
        public void Draw(TaskQueue q, double now, string acceptKey, string declineKey)
        {
            var cur = q.Current;
            var flash = q.Flash != null && now < q.FlashUntil ? q.Flash : null;
            if (cur == null && flash == null) return;
            Styles();
            var scale = Mathf.Clamp(Screen.height / 1080f, 0.8f, 2f);
            var w = 560f;
            var matrix = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1));
            var x = (Screen.width / scale - w) / 2;
            var y = 90f;
            if (cur != null)
            {
                var h = cur.Note != null ? 136f : 112f;
                GUI.Box(new Rect(x, y, w, h), GUIContent.none, box);
                GUI.Label(new Rect(x + 16, y + 8, w - 32, 22), $"CO-PILOT {cur.From.ToUpperInvariant()} · {cur.Title}" + (q.Count > 1 ? $"   (+{q.Count - 1} more)" : ""), title);
                GUI.Label(new Rect(x + 16, y + 30, w - 32, 30), cur.Text, body);
                var yy = y + 62;
                if (cur.Note != null) { GUI.Label(new Rect(x + 16, yy, w - 32, 22), cur.Note, hint); yy += 24; }
                GUI.Label(new Rect(x + 16, yy, w - 32, 22), $"[{acceptKey}] {(cur.Kind == "call" ? "Wilco" : "Accept")}      [{declineKey}] {(cur.Kind == "call" ? "Unable" : "Decline")}", hint);
                if (q.TimeoutS > 0 && bar != null)
                {
                    var left = Mathf.Clamp01(1f - (float)((now - cur.ShownAt) / q.TimeoutS));
                    GUI.DrawTexture(new Rect(x, y + h - 4, w * left, 4), bar);
                }
                y += h + 8;
            }
            if (flash != null)
                GUI.Box(new Rect(x, y, w, 40), GUIContent.none, box);
            if (flash != null)
                GUI.Label(new Rect(x + 16, y + 9, w - 32, 24), flash, q.FlashIsCall ? body : hint);
            GUI.matrix = matrix;
        }
    }
}
