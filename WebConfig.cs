// TOR Host Tools (C) 2026 DaUnknown-0, GPL-3.0-or-later, based on The Other Roles (GPL-3.0). See LICENSE.

/*
 * WebConfig - local, host-only web page for every lobby setting (all CustomOptions plus the vanilla options).
 *   - HttpListener on 127.0.0.1 ONLY, one page (Resources/webconfig.html) + a small JSON API on a background thread.
 *   - Il2Cpp/Unity only on the main thread: requests enqueue a Job and block (timeout) until the HudManager.Update
 *     postfix runs it; without a lobby the page shows "waiting for a lobby".
 *   - HOST GATE: reads always, writes 403 unless AmHost, and only in the lobby.
 *   - Mod options: option.updateSelection(sel) (TOR's setter); its tail menu refresh can NRE when the menu was never
 *     opened, so it is wrapped and followed by PacedOptionSync.SendPaced(option) (full sync only for the preset switch).
 *   - Vanilla options: a curated table via the IGameOptions setters + LogicOptions.SyncOptions().
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using AmongUs.GameOptions;
using HarmonyLib;
using TheOtherRoles;
using UnityEngine;

namespace HostFixPlugin {
    public static class WebConfig {
        private static HttpListener listener;
        private static Thread thread;
        private static volatile bool running;
        private static int activePort;

        // Jobs marshalled from the HTTP thread onto the Unity main thread.
        private sealed class Job {
            public Func<(int status, string ctype, string body)> Work;
            public (int status, string ctype, string body) Result;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            // AUDIT-2026-08-15: set by Marshal() on the HTTP thread once it gives up waiting;
            // read by Pump() on the main thread before running Work(). A plain write-once/read-once
            // flag, so volatile (not Interlocked) is enough to make the write visible across threads.
            public volatile bool Cancelled;
        }
        private static readonly ConcurrentQueue<Job> queue = new ConcurrentQueue<Job>();
        private const int MaxQueueLength = 64;

        // Lifecycle
        public static void Start(int preferredPort) {
            try {
                if (!HttpListener.IsSupported) {
                    HostFixPlugin.Logger?.LogWarning("[WebConfig] HttpListener not supported on this platform - web config disabled.");
                    return;
                }
                for (int p = preferredPort; p < preferredPort + 5; p++) {
                    try {
                        var l = new HttpListener();
                        l.Prefixes.Add($"http://127.0.0.1:{p}/");
                        l.Prefixes.Add($"http://localhost:{p}/");
                        l.Start();
                        listener = l;
                        activePort = p;
                        break;
                    } catch (HttpListenerException) {
                        // Port busy (another instance / another app) - try the next one.
                    }
                }
                if (listener == null) {
                    HostFixPlugin.Logger?.LogWarning($"[WebConfig] no free port in {preferredPort}..{preferredPort + 4} - web config disabled.");
                    return;
                }

                BuildPage();
                HFLocalization.LanguageApplied += BuildPage;
                running = true;
                thread = new Thread(Listen) { IsBackground = true, Name = "UTS-WebConfig" };
                thread.Start();
                AppDomain.CurrentDomain.ProcessExit += (_, __) => Stop();
                HostFixPlugin.Logger?.LogInfo($"[WebConfig] settings editor live at http://127.0.0.1:{activePort}/ (host-only, loopback).");
            } catch (Exception e) {
                HostFixPlugin.Logger?.LogError($"[WebConfig] start failed: {e}");
            }
        }

        public static void Stop() {
            running = false;
            try { listener?.Stop(); } catch { }
            try { listener?.Close(); } catch { }
            listener = null;
        }

        public static int Port => activePort;

        // The page's address was only in the BepInEx log; with 32200 taken it silently moved to
        // 32201+ (audit 04.10.). The host is told once per session, in his first lobby.
        private static bool portToldThisSession;

        [HarmonyPatch(typeof(GameStartManager), nameof(GameStartManager.Start))]
        static class PortHintPatch {
            public static void Postfix() {
                try {
                    if (portToldThisSession || activePort <= 0) return;
                    if (AmongUsClient.Instance == null || !AmongUsClient.Instance.AmHost) return;
                    var hud = Fast.Hud;
                    if (hud == null || hud.Chat == null || PlayerControl.LocalPlayer == null) return;
                    portToldThisSession = true;
                    hud.Chat.AddChat(PlayerControl.LocalPlayer, HFLocalization.Tr("hostfix.webconfig.port_hint", $"http://127.0.0.1:{activePort}/"));
                } catch { }
            }
        }

        private static void Listen() {
            while (running) {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); }
                catch { break; } // Stop() disposes the listener -> GetContext throws -> exit loop
                try { Handle(ctx); }
                catch (Exception e) {
                    HostFixPlugin.Logger?.LogError($"[WebConfig] request failed: {e}");
                    try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
                }
            }
        }

        // Drained by the HudManager.Update postfix below (main thread).
        private static void Pump() {
            int n = 0;
            while (n++ < 64 && queue.TryDequeue(out var job)) {
                // AUDIT-2026-08-15: Marshal() may have already given up on this job (timeout) and
                // answered the browser itself - discard it here instead of applying a stale write
                // to whatever lobby happens to be ticking now.
                if (job.Cancelled) {
                    HostFixPlugin.Logger?.LogInfo("[WebConfig] dropping cancelled/timed-out job.");
                    continue;
                }
                try { job.Result = job.Work(); }
                catch (Exception e) {
                    job.Result = (500, "text/plain", "error: " + e.Message);
                    HostFixPlugin.Logger?.LogError($"[WebConfig] job failed: {e}");
                } finally { job.Done.Set(); }
            }
        }

        [HarmonyPatch(typeof(HudManager), nameof(HudManager.Update))]
        private static class PumpPatch {
            public static void Postfix() {
                if (running && !queue.IsEmpty) Pump();
            }
        }

        // Origin/Host validation (AUDIT-2026-08-23, M-8): loopback alone does not stop a form POST from any open site
        // (CORS simple request, no preflight) or DNS rebinding. So the Host header must match the active port, and on
        // POST a present Origin must be the same loopback origin (a missing one stays allowed for curl/tests).
        private static bool RequestAllowed(HttpListenerContext ctx) {
            if (!IsLoopbackHostHeader(ctx.Request.Headers["Host"])) return false;

            if (ctx.Request.HttpMethod == "POST") {
                string origin = ctx.Request.Headers["Origin"];
                if (!string.IsNullOrEmpty(origin) && !IsLoopbackOrigin(origin)) return false;
            }
            return true;
        }

        private static bool IsLoopbackHostHeader(string host) {
            if (string.IsNullOrEmpty(host)) return false;
            return host == $"127.0.0.1:{activePort}" || host == $"localhost:{activePort}";
        }

        private static bool IsLoopbackOrigin(string origin) {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme != "http") return false;
            if (uri.Host != "127.0.0.1" && uri.Host != "localhost") return false;
            return uri.Port == activePort;
        }

        // HTTP routing
        private static void Handle(HttpListenerContext ctx) {
            // Checked before any route branch, so no endpoint can accidentally bypass it.
            if (!RequestAllowed(ctx)) {
                Write(ctx, 403, "text/plain", "forbidden");
                return;
            }

            string path = ctx.Request.Url.AbsolutePath;
            string method = ctx.Request.HttpMethod;

            if (path == "/" || path == "/index.html") {
                Write(ctx, 200, "text/html; charset=utf-8", PageHtml());
                return;
            }
            if (path == "/api/state" && method == "GET") {
                string known = ctx.Request.QueryString["v"];
                var r = Marshal(() => BuildState(known));
                Write(ctx, r.status, r.ctype, r.body);
                return;
            }
            if (path == "/api/set" && method == "POST") {
                var form = ReadForm(ctx);
                var r = Marshal(() => ApplySet(form));
                Write(ctx, r.status, r.ctype, r.body);
                return;
            }
            Write(ctx, 404, "text/plain", "not found");
        }

        private static (int status, string ctype, string body) Marshal(Func<(int, string, string)> work) {
            var job = new Job { Work = work };
            queue.Enqueue(job);
            // In the main menu nobody drains the queue: the oldest jobs, long given up, make room.
            while (queue.Count > MaxQueueLength) queue.TryDequeue(out _);
            // Only resolves while HudManager.Update is ticking (a live lobby/game).
            if (!job.Done.Wait(4000)) {
                // AUDIT-2026-08-15: we're answering the browser now, but the job is still sitting in
                // the queue - a later Pump() (possibly in a different lobby) would otherwise run it
                // unconditionally. Mark it so Pump() drops it instead of applying a stale write.
                job.Cancelled = true;
                return (503, "text/plain", "Game not ready - open a lobby first.");
            }
            return job.Result;
        }

        private static void Write(HttpListenerContext ctx, int status, string ctype, string body) {
            var bytes = Encoding.UTF8.GetBytes(body ?? "");
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = ctype;
            try { ctx.Response.Headers["Cache-Control"] = "no-store"; } catch { }
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            ctx.Response.OutputStream.Close();
        }

        private static Dictionary<string, string> ReadForm(HttpListenerContext ctx) {
            var dict = new Dictionary<string, string>();
            try {
                string body;
                using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8))
                    body = reader.ReadToEnd();
                foreach (var pair in body.Split('&')) {
                    if (pair.Length == 0) continue;
                    int eq = pair.IndexOf('=');
                    string k = eq < 0 ? pair : pair.Substring(0, eq);
                    string v = eq < 0 ? "" : pair.Substring(eq + 1);
                    dict[Uri.UnescapeDataString(k.Replace('+', ' '))] = Uri.UnescapeDataString(v.Replace('+', ' '));
                }
            } catch { }
            return dict;
        }

        // State (main thread). Names, values and headings of all mod CustomOptions plus the vanilla options are prepared
        // once (listJson) and kept until one of them, or the language, changes; the page is then only sent the current
        // selections. Before, every poll ran each of some 10,000 texts through two regular expressions.
        private struct Prepared { public CustomOption Option, Parent; public string Name, Heading; public object[] Selections; }
        private static readonly List<Prepared> prepared = new List<Prepared>();
        private static readonly List<CustomOption> sent = new List<CustomOption>();   // in the order of the page
        private static string listJson, listLanguage;
        private static int listVersion;

        private static bool ListCurrent() {
            var options = CustomOption.options;
            if (listJson == null || listLanguage != HFLocalization.ActiveCode || prepared.Count != options.Count) return false;
            for (int i = 0; i < prepared.Count; i++) {
                var p = prepared[i];
                var o = options[i];
                if (!ReferenceEquals(p.Option, o) || !ReferenceEquals(p.Name, o.name) || !ReferenceEquals(p.Heading, o.heading)
                    || !ReferenceEquals(p.Selections, o.selections) || !ReferenceEquals(p.Parent, o.parent)) return false;
            }
            return true;
        }

        private static (int, string, string) BuildState(string known) {
            bool host = AmongUsClient.Instance != null && AmongUsClient.Instance.AmHost;
            bool round = ShipStatus.Instance != null;
            if (!ListCurrent()) PrepareList();

            var sb = new StringBuilder(8192);
            sb.Append("{\"host\":").Append(host ? "true" : "false");
            sb.Append(",\"round\":").Append(round ? "true" : "false");
            sb.Append(",\"lang\":\"").Append(Esc(HFLocalization.ActiveCode)).Append('"');
            sb.Append(",\"v\":").Append(listVersion);
            bool full = known != listVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (full) sb.Append(',').Append(listJson);
            // During a round nothing can be changed: a page that already has the list gets no more than this.
            if (full || !round) {
                sb.Append(",\"sel\":[");
                for (int i = 0; i < sent.Count; i++) {
                    if (i > 0) sb.Append(',');
                    sb.Append(Mathf.Clamp(sent[i].selection, 0, sent[i].selections.Length - 1));
                }
                sb.Append("],\"values\":{");
                IGameOptions opts = null;
                try { opts = GameManager.Instance?.LogicOptions?.currentGameOptions; } catch { }
                bool first = true;
                if (opts != null)
                    foreach (var v in VanillaTable) {
                        float value;
                        try { value = v.Get(opts); } catch { continue; }
                        if (!first) sb.Append(','); first = false;
                        sb.Append('"').Append(Esc(v.Key)).Append("\":").Append(Num(value));
                    }
                sb.Append('}');
            }
            sb.Append('}');
            return (200, "application/json; charset=utf-8", sb.ToString());
        }

        private static void PrepareList() {
            var sb = new StringBuilder(65536);
            prepared.Clear();
            sent.Clear();

            // --- Mod options, grouped by CustomOptionType in registration order ---
            sb.Append("\"tabs\":[");
            var options = CustomOption.options;
            var typesInOrder = new List<CustomOption.CustomOptionType>();
            foreach (var o in options) {
                prepared.Add(new Prepared { Option = o, Parent = o.parent, Name = o.name, Heading = o.heading, Selections = o.selections });
                if (!typesInOrder.Contains(o.type)) typesInOrder.Add(o.type);
            }

            bool firstTab = true;
            foreach (var type in typesInOrder) {
                if (!firstTab) sb.Append(','); firstTab = false;
                sb.Append("{\"type\":").Append((int)type);
                sb.Append(",\"name\":\"").Append(Esc(TypeName(type))).Append('"');
                sb.Append(",\"options\":[");
                bool firstOpt = true;
                foreach (var o in options) {
                    if (o.type != type) continue;
                    if (o.selections == null || o.selections.Length == 0) continue;
                    if (!firstOpt) sb.Append(','); firstOpt = false;
                    sent.Add(o);
                    // TOR/mods embed TMP rich-text (<color=#..>..</color>, <b>, ..) in the display name.
                    // Strip the tags for the browser and carry the first colour over as the row colour
                    // (visual parity with the in-game menu).
                    string nameColor;
                    string cleanName = StripTags(o.name, out nameColor);
                    sb.Append("{\"id\":").Append(o.id);
                    sb.Append(",\"name\":\"").Append(Esc(cleanName)).Append('"');
                    if (nameColor != null) sb.Append(",\"color\":\"").Append(nameColor).Append('"');
                    sb.Append(",\"heading\":\"").Append(Esc(StripTags(o.heading ?? "", out _))).Append('"');
                    sb.Append(",\"parent\":").Append(o.parent != null ? o.parent.id : -1);
                    sb.Append(",\"inverted\":").Append(o.invertedParent ? "true" : "false");
                    sb.Append(",\"selections\":[");
                    for (int i = 0; i < o.selections.Length; i++) {
                        if (i > 0) sb.Append(',');
                        sb.Append('"').Append(Esc(StripTags(o.selections[i]?.ToString() ?? "", out _))).Append('"');
                    }
                    sb.Append("]}");
                }
                sb.Append("]}");
            }
            sb.Append(']');

            // --- Vanilla options (their values come with every answer) ---
            sb.Append(",\"vanilla\":[");
            bool firstV = true;
            foreach (var v in VanillaTable) {
                if (!firstV) sb.Append(','); firstV = false;
                sb.Append("{\"key\":\"").Append(Esc(v.Key)).Append('"');
                sb.Append(",\"label\":\"").Append(Esc(Tr(v.Label))).Append('"');
                sb.Append(",\"section\":\"").Append(Esc(Tr(v.Section))).Append('"');
                sb.Append(",\"kind\":\"").Append(v.Kind).Append('"');
                if (v.Kind == "int" || v.Kind == "float") {
                    sb.Append(",\"min\":").Append(Num(v.Min));
                    sb.Append(",\"max\":").Append(Num(v.Max));
                    sb.Append(",\"step\":").Append(Num(v.Step));
                    sb.Append(",\"suffix\":\"").Append(Esc(v.Suffix ?? "")).Append('"');
                    if (v.ZeroInf) sb.Append(",\"zeroInf\":true");
                } else if (v.Kind == "enum") {
                    sb.Append(",\"labels\":[");
                    for (int i = 0; i < v.Labels.Length; i++) {
                        if (i > 0) sb.Append(',');
                        sb.Append('"').Append(Esc(Tr(v.Labels[i]))).Append('"');
                    }
                    sb.Append(']');
                }
                sb.Append('}');
            }
            sb.Append(']');

            listJson = sb.ToString();
            listLanguage = HFLocalization.ActiveCode;
            listVersion++;
        }

        private static string Tr(string key) => HFLocalization.Tr("hostfix.webconfig." + key);

        // Apply a single change (main thread, host-gated).
        private static (int, string, string) ApplySet(Dictionary<string, string> form) {
            if (AmongUsClient.Instance == null || !AmongUsClient.Instance.AmHost)
                return (403, "text/plain", "not host");
            // Lobby only: TOR's updateSelection does not block changes during a round, and a mid-round option
            // change would reach every client while the round runs on the old values.
            if (LobbyBehaviour.Instance == null || ShipStatus.Instance != null)
                return (409, "text/plain", "not in lobby");

            string scope = form.TryGetValue("scope", out var s) ? s : "";

            if (scope == "mod") {
                if (!int.TryParse(form.GetValueOrDefault("id"), out int id)) return (400, "text/plain", "bad id");
                if (!int.TryParse(form.GetValueOrDefault("sel"), out int sel)) return (400, "text/plain", "bad sel");
                var option = CustomOption.options.FirstOrDefault(x => x.id == id);
                if (option == null || option.selections == null || option.selections.Length == 0)
                    return (404, "text/plain", "unknown option");
                sel = Mathf.Clamp(sel, 0, option.selections.Length - 1);
                // Canonical setter (clamps, persists, fires onChange, refreshes an open menu). Its tail
                // NRE's when the in-game menu was never opened, so guard it and guarantee the sync below.
                try { option.updateSelection(sel); } catch (Exception e) {
                    // The only realistic throw is the tail menu refresh, AFTER selection/onChange/share; do not
                    // re-fire onChange, just make sure value and config entry are set.
                    HostFixPlugin.Logger?.LogWarning($"[WebConfig] updateSelection({id}) threw (harmless, menu closed): {e.Message}");
                    option.selection = sel;
                    if (option.entry != null) option.entry.Value = sel;
                }
                // Persisted in every path (audit 04.10.: only the exception path wrote the config
                // entry; updateSelection saves it only with the menu open). Idempotent.
                try { if (option.entry != null) option.entry.Value = option.selection; } catch { }
                // Covers the menu-closed path where updateSelection skips the share (no optionBehaviour). Only this option,
                // paced like a preset load; the preset switch (id 0) changes everything and keeps the full broadcast.
                if (id == 0) { try { CustomOption.ShareOptionSelections(); } catch { } }
                else { try { PacedOptionSync.SendPaced(new[] { option }); } catch { } }
                return (200, "text/plain", "ok");
            }

            if (scope == "vanilla") {
                string key = form.GetValueOrDefault("key");
                if (!float.TryParse(form.GetValueOrDefault("value"), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float value))
                    return (400, "text/plain", "bad value");
                var v = VanillaTable.FirstOrDefault(x => x.Key == key);
                if (v == null) return (404, "text/plain", "unknown vanilla option");
                IGameOptions opts = GameManager.Instance?.LogicOptions?.currentGameOptions;
                if (opts == null) return (503, "text/plain", "no game options");
                if (v.Kind == "int" || v.Kind == "float") {
                    float stepped = v.Step > 0 ? Mathf.Round(value / v.Step) * v.Step : value;
                    // A value set outside the table's range in the game stays where it is unless the
                    // step goes back towards the range (audit 04.10.: "+" on 180 s set it to 120).
                    float current = v.Get(opts);
                    if (current > v.Max && stepped >= v.Max) value = Mathf.Min(stepped, current);
                    else if (current < v.Min && stepped <= v.Min) value = Mathf.Max(stepped, current);
                    else value = Mathf.Clamp(stepped, v.Min, v.Max);
                }
                v.Set(opts, value);
                try { GameManager.Instance.LogicOptions.SyncOptions(); } catch (Exception e) {
                    HostFixPlugin.Logger?.LogWarning($"[WebConfig] SyncOptions failed: {e.Message}");
                }
                return (200, "text/plain", "ok");
            }

            return (400, "text/plain", "bad scope");
        }

        // Curated vanilla option table - mirrors the Among Us Normal settings menu. Label, section and labels are
        // translation keys ("hostfix.webconfig." + key).
        private sealed class VOpt {
            public string Key, Label, Section, Kind, Suffix;
            public float Min, Max, Step;
            public bool ZeroInf;
            public string[] Labels;
            public Func<IGameOptions, float> Get;
            public Action<IGameOptions, float> Set;
        }

        private static readonly VOpt[] VanillaTable = BuildVanillaTable();

        private static VOpt[] BuildVanillaTable() {
            VOpt B(string key, string label, string section, Func<IGameOptions, bool> g, Action<IGameOptions, bool> s) =>
                new VOpt { Key = key, Label = label, Section = section, Kind = "bool",
                           Get = o => g(o) ? 1f : 0f, Set = (o, v) => s(o, v > 0.5f) };
            VOpt I(string key, string label, string section, float min, float max, float step, string suffix,
                   Func<IGameOptions, int> g, Action<IGameOptions, int> s, bool zeroInf = false) =>
                new VOpt { Key = key, Label = label, Section = section, Kind = "int", Min = min, Max = max, Step = step,
                           Suffix = suffix, ZeroInf = zeroInf, Get = o => g(o), Set = (o, v) => s(o, (int)Mathf.Round(v)) };
            VOpt F(string key, string label, string section, float min, float max, float step, string suffix,
                   Func<IGameOptions, float> g, Action<IGameOptions, float> s) =>
                new VOpt { Key = key, Label = label, Section = section, Kind = "float", Min = min, Max = max, Step = step,
                           Suffix = suffix, Get = g, Set = s };
            VOpt E(string key, string label, string section, string[] labels,
                   Func<IGameOptions, int> g, Action<IGameOptions, int> s) =>
                new VOpt { Key = key, Label = label, Section = section, Kind = "enum", Labels = labels,
                           Get = o => g(o), Set = (o, v) => s(o, (int)Mathf.Round(v)) };

            return new[] {
                // --- Meetings & Voting ---
                B("ConfirmImpostor", "vanilla_confirm_ejects", "section_meetings_voting",
                    o => o.GetBool(BoolOptionNames.ConfirmImpostor), (o, v) => o.SetBool(BoolOptionNames.ConfirmImpostor, v)),
                I("NumEmergencyMeetings", "vanilla_emergency_meetings", "section_meetings_voting", 0, 9, 1, "",
                    o => o.GetInt(Int32OptionNames.NumEmergencyMeetings), (o, v) => o.SetInt(Int32OptionNames.NumEmergencyMeetings, v)),
                I("EmergencyCooldown", "vanilla_emergency_cooldown", "section_meetings_voting", 0, 60, 5, "s",
                    o => o.GetInt(Int32OptionNames.EmergencyCooldown), (o, v) => o.SetInt(Int32OptionNames.EmergencyCooldown, v)),
                I("DiscussionTime", "vanilla_discussion_time", "section_meetings_voting", 0, 300, 15, "s",
                    o => o.GetInt(Int32OptionNames.DiscussionTime), (o, v) => o.SetInt(Int32OptionNames.DiscussionTime, v)),
                I("VotingTime", "vanilla_voting_time", "section_meetings_voting", 0, 300, 15, "s",
                    o => o.GetInt(Int32OptionNames.VotingTime), (o, v) => o.SetInt(Int32OptionNames.VotingTime, v), zeroInf: true),
                B("AnonymousVotes", "vanilla_anonymous_votes", "section_meetings_voting",
                    o => o.GetBool(BoolOptionNames.AnonymousVotes), (o, v) => o.SetBool(BoolOptionNames.AnonymousVotes, v)),

                // --- Roles & Gameplay ---
                I("NumImpostors", "vanilla_impostors", "section_roles_gameplay", 1, 3, 1, "",
                    o => o.GetInt(Int32OptionNames.NumImpostors), (o, v) => o.SetInt(Int32OptionNames.NumImpostors, v)),
                F("KillCooldown", "vanilla_kill_cooldown", "section_roles_gameplay", 10, 60, 2.5f, "s",
                    o => o.GetFloat(FloatOptionNames.KillCooldown), (o, v) => o.SetFloat(FloatOptionNames.KillCooldown, v)),
                E("KillDistance", "vanilla_kill_distance", "section_roles_gameplay", new[] { "vanilla_kill_distance_short", "vanilla_kill_distance_medium", "vanilla_kill_distance_long" },
                    o => o.GetInt(Int32OptionNames.KillDistance), (o, v) => o.SetInt(Int32OptionNames.KillDistance, v)),
                F("PlayerSpeedMod", "vanilla_player_speed", "section_roles_gameplay", 0.5f, 3f, 0.25f, "x",
                    o => o.GetFloat(FloatOptionNames.PlayerSpeedMod), (o, v) => o.SetFloat(FloatOptionNames.PlayerSpeedMod, v)),
                F("CrewLightMod", "vanilla_crew_vision", "section_roles_gameplay", 0.25f, 5f, 0.25f, "x",
                    o => o.GetFloat(FloatOptionNames.CrewLightMod), (o, v) => o.SetFloat(FloatOptionNames.CrewLightMod, v)),
                F("ImpostorLightMod", "vanilla_impostor_vision", "section_roles_gameplay", 0.25f, 5f, 0.25f, "x",
                    o => o.GetFloat(FloatOptionNames.ImpostorLightMod), (o, v) => o.SetFloat(FloatOptionNames.ImpostorLightMod, v)),

                // --- Tasks ---
                E("TaskBarMode", "vanilla_task_bar_mode", "section_tasks", new[] { "vanilla_task_bar_always", "vanilla_task_bar_meetings", "vanilla_task_bar_never" },
                    o => o.GetInt(Int32OptionNames.TaskBarMode), (o, v) => o.SetInt(Int32OptionNames.TaskBarMode, v)),
                B("VisualTasks", "vanilla_visual_tasks", "section_tasks",
                    o => o.GetBool(BoolOptionNames.VisualTasks), (o, v) => o.SetBool(BoolOptionNames.VisualTasks, v)),
                B("GhostsDoTasks", "vanilla_ghosts_do_tasks", "section_tasks",
                    o => o.GetBool(BoolOptionNames.GhostsDoTasks), (o, v) => o.SetBool(BoolOptionNames.GhostsDoTasks, v)),
                I("NumCommonTasks", "vanilla_common_tasks", "section_tasks", 0, 2, 1, "",
                    o => o.GetInt(Int32OptionNames.NumCommonTasks), (o, v) => o.SetInt(Int32OptionNames.NumCommonTasks, v)),
                I("NumLongTasks", "vanilla_long_tasks", "section_tasks", 0, 15, 1, "",
                    o => o.GetInt(Int32OptionNames.NumLongTasks), (o, v) => o.SetInt(Int32OptionNames.NumLongTasks, v)),
                I("NumShortTasks", "vanilla_short_tasks", "section_tasks", 0, 23, 1, "",
                    o => o.GetInt(Int32OptionNames.NumShortTasks), (o, v) => o.SetInt(Int32OptionNames.NumShortTasks, v)),
            };
        }

        // Helpers
        private static string TypeName(CustomOption.CustomOptionType type) {
            switch (type) {
                case CustomOption.CustomOptionType.General: return Tr("tab_general");
                case CustomOption.CustomOptionType.Impostor: return Tr("tab_impostor");
                case CustomOption.CustomOptionType.Neutral: return Tr("tab_neutral");
                case CustomOption.CustomOptionType.Crewmate: return Tr("tab_crewmate");
                case CustomOption.CustomOptionType.Modifier: return Tr("tab_modifier");
                case CustomOption.CustomOptionType.Guesser: return Tr("tab_guesser");
                case CustomOption.CustomOptionType.HideNSeekMain: return Tr("tab_hns_main");
                case CustomOption.CustomOptionType.HideNSeekRoles: return Tr("tab_hns_roles");
                case CustomOption.CustomOptionType.PropHunt: return Tr("tab_prophunt");
                default: return type.ToString();
            }
        }

        private static string Num(float f) {
            // Invariant, trim trailing ".0" for whole numbers so the page shows "45" not "45.0".
            if (Mathf.Abs(f - Mathf.Round(f)) < 0.0001f)
                return ((int)Mathf.Round(f)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return f.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }

        // TMP rich-text: <color=#RRGGBB[AA]> / <#RRGGBB[AA]> / <b> / <size=..> etc. Removes every tag
        // and returns the plain text; the FIRST colour tag (if any) is handed back so the browser can
        // recolour the row the same way TMP would in the in-game menu.
        private static readonly Regex TagRe = new Regex("<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex ColorRe = new Regex("<(?:color=)?#([0-9A-Fa-f]{6}(?:[0-9A-Fa-f]{2})?)>", RegexOptions.Compiled);
        private static string StripTags(string s, out string color) {
            color = null;
            if (string.IsNullOrEmpty(s)) return s ?? "";
            if (s.IndexOf('<') < 0) return s.Trim();
            var m = ColorRe.Match(s);
            if (m.Success) color = "#" + m.Groups[1].Value;
            return TagRe.Replace(s, "").Trim();
        }

        private static string Esc(string s) {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s) {
                switch (c) {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        // Embedded page, in the language of the game. The texts are put together on the main thread whenever the language
        // changes (HFLocalization's tables belong to it), the HTTP thread only reads the finished page.
        private static volatile string pageHtml;

        private static readonly string[] PageTexts = {
            "page_title", "header_title", "sub_connecting", "search_placeholder", "footer", "sub_waiting", "sub_host",
            "sub_connected_not_host", "sub_connected", "banner_readonly", "tab_vanilla_label", "empty_no_match", "empty_none",
            "flash_not_host", "flash_change_failed", "flash_applied", "flash_change_failed_generic", "stepper_infinite_suffix",
        };

        private static void BuildPage() {
            try {
                string html = HFLocalization.ReadResource("webconfig.html") ?? throw new FileNotFoundException("webconfig.html");
                var sb = new StringBuilder(4096);
                sb.Append("{\"lang\":\"").Append(Esc(HFLocalization.ActiveCode)).Append('"');
                foreach (var key in PageTexts)
                    sb.Append(",\"").Append(key).Append("\":\"").Append(Esc(Tr(key)).Replace("<", "\\u003c")).Append('"');
                sb.Append('}');
                pageHtml = html.Replace("/*TEXTS*/{}", sb.ToString());
            } catch (Exception e) {
                pageHtml = "<!doctype html><meta charset=utf-8><body style='font-family:sans-serif;background:#111;color:#eee'>"
                         + "<h2>Web config page failed to load</h2><pre>" + e.Message + "</pre>";
            }
        }

        private static string PageHtml() => pageHtml;
    }
}
