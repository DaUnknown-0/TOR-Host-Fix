// TOR Host Fix (C) 2026 DaUnknown-0, GPL-3.0-or-later, based on The Other Roles (GPL-3.0). See LICENSE.

/*
 * HostFixPlugin - host-only fixes for TOR 4.8.0 bugs, TOR source untouched ("Fix N" below):
 *   1. RoleDraft.isRunning stuck at true (host cooldowns freeze): reset in resetVariables().
 *   2. Exceptions in host-only draft assignment (Guesser gamemode, Lawyer target, modifiers) are swallowed.
 *   3. HudManager.Update safety net: resets a draft stuck with an empty pick order, drops disconnected pickers.
 *   4. Snitch: the host re-sends its room after the meeting RPC (SnitchHostRoom.cs, config "Fixes / SnitchHostRoom").
 * Defensive guards only, so a TOR update turns them into no-ops at worst. Clients need nothing but TOR.
 */

global using Il2CppInterop.Runtime;
global using Il2CppInterop.Runtime.Attributes;
global using Il2CppInterop.Runtime.InteropTypes.Arrays;
global using Il2CppInterop.Runtime.Injection;

using System;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Hazel;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace HostFixPlugin;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
[BepInProcess("Among Us.exe")]
[BepInDependency("me.eisbison.theotherroles", BepInDependency.DependencyFlags.HardDependency)]
[BepInDependency("com.tormod.usefultorstuff", BepInDependency.DependencyFlags.SoftDependency)]
public class HostFixPlugin : BasePlugin {
    public const string PluginGuid = "com.trackerteam.hostfix";
    // The public name since 2026-11-11 (before: "TOR - Hostfix"). Guid, DLL name and repository stay: the updater,
    // the mod sync, the Mod Manager and every existing config hang on them.
    public const string PluginName = "TOR - Host Tools";
    public const string PluginVersion = "1.2.0.2";
    public static readonly System.Version Version = System.Version.Parse(PluginVersion);

    public static ManualLogSource Logger { get; private set; }

    // Cached reflection handles - resolved once at startup
    internal static FieldInfo RoleDraftIsRunningField;
    internal static FieldInfo RoleDraftPickOrderField;
    internal static Assembly TORAssembly;

    public override void Load() {
        Logger = Log;
        Logger.LogInfo($"{PluginName} v{PluginVersion} loading...");

        // Check if this mod is enabled.
        var enabled = Config.Bind("General", "Enabled", true, "Enable this mod");

        // Lokalisierung: lädt die hostfix.*-Tabellen und folgt der von UsefulTORStuff via
        // AppDomain publizierten Sprache (HFLocalization; Poll-Patches unten via PatchAll).
        HFLocalization.Initialize();

        // Im Mod-Manager registrieren - auch wenn deaktiviert, damit der Mod dort sichtbar bleibt
        // und wieder aktiviert werden kann. RuntimeEnabled spiegelt den echten Ladezustand.
        try {
            var modData = new System.Collections.Generic.Dictionary<string, object> {
                { "Guid", PluginGuid },
                { "Name", PluginName },
                { "Version", Version },
                { "RepositoryOwner", "DaUnknown-0" },
                { "RepositoryName", "TOR-Host-Fix" },
                { "ButtonColor", Color.cyan },
                { "Enabled", enabled },
                { "RuntimeEnabled", enabled.Value }
            };
            AppDomain.CurrentDomain.SetData($"ModManager.RegisteredMod.{PluginGuid}", modData);
            Logger.LogInfo($"Registered HostFixPlugin in Mod Manager registry (runtime={enabled.Value}).");
        } catch (System.Exception ex) {
            Logger.LogError($"Failed to register HostFixPlugin: {ex}");
        }

        // Early return wenn deaktiviert (Registrierung ist oben bereits erfolgt).
        if (!enabled.Value) {
            Logger.LogInfo($"{PluginName} is disabled in config — skipping load.");
            return;
        }

        if (!ResolveTORTypes()) {
            Logger.LogError("Failed to resolve TOR types — plugin disabled.");
            return;
        }

        var harmony = new Harmony(PluginGuid);

        // --- Fix 1: Reset RoleDraft.isRunning in resetVariables() ---
        PatchResetVariables(harmony);

        // --- Fix 2: Wrap host-only role-assignment calls in try-catch ---
        // All three run on the host-only path in RoleDraft.CoSelectRoles (lines 308-310).
        // Any uncaught exception kills the coroutine before isRunning = false (line 323).
        PatchHostOnlyAssignment(harmony, "TheOtherRoles.Patches.RoleManagerSelectRolesPatch", "assignRoleTargets");
        PatchHostOnlyAssignment(harmony, "TheOtherRoles.Patches.RoleManagerSelectRolesPatch", "assignGuesserGamemode");
        PatchHostOnlyAssignment(harmony, "TheOtherRoles.Patches.RoleManagerSelectRolesPatch", "assignModifiers");
        // Forced Jackal/Thief guesser not in TOR's neutral list -> FindIndex -1 crash (20.11.2026).
        GuesserForceGuard.Init(harmony, TORAssembly);

        // --- Fix 3: Safety net via HudManager.Update (attribute-based for IL2CPP) ---
        // Applied automatically via [HarmonyPatch] attribute below
        harmony.PatchAll(typeof(HudManagerSafetyNet));

        // --- Fix 4: Snitch list misses an evil host (host re-sends its room after the meeting RPC) ---
        SnitchHostRoom.Init(Config, harmony);

        // Version display in the top-corner PingTracker (host only).
        harmony.PatchAll(typeof(VersionDisplayPatch));

        // Localization change detection (HudManager.Update poll + MainMenuManager.Start). The patch
        // classes are nested, and PatchAll(Type) does not descend into nested classes.
        harmony.PatchAll(typeof(HFLocalization.PollPatch));
        harmony.PatchAll(typeof(HFLocalization.MenuPatch));

        // Self-updater: checks GitHub releases and offers an in-game update button.
        AddComponent<HostFixUpdater>();

        // The tools (presets, web settings page, panels): only with TOR - Forgotten Fixes loaded, see HostTools.
        HostTools.TryBoot(this, harmony);

        Logger.LogInfo($"{PluginName} v{PluginVersion} loaded — all patches applied.");
    }

    /// <summary>Locate TOR types and fields via reflection.</summary>
    private bool ResolveTORTypes() {
        try {
            TORAssembly = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "TheOtherRoles");

            if (TORAssembly == null) {
                Logger.LogError("TheOtherRoles assembly not found.");
                return false;
            }

            var roleDraftType = TORAssembly.GetType("TheOtherRoles.Modules.RoleDraft");
            if (roleDraftType == null) {
                Logger.LogError("RoleDraft type not found.");
                return false;
            }

            RoleDraftIsRunningField = roleDraftType.GetField("isRunning",
                BindingFlags.Public | BindingFlags.Static);
            RoleDraftPickOrderField = roleDraftType.GetField("pickOrder",
                BindingFlags.Public | BindingFlags.Static);

            if (RoleDraftIsRunningField == null) {
                Logger.LogError("RoleDraft.isRunning field not found.");
                return false;
            }

            Logger.LogInfo("TOR types resolved successfully.");
            return true;
        } catch (Exception ex) {
            Logger.LogError($"Error resolving TOR types: {ex}");
            return false;
        }
    }

    // Fix 1: postfix on RPCProcedure.resetVariables forces isRunning = false (breaks the cross-round persistence).

    private void PatchResetVariables(Harmony harmony) {
        try {
            var rpcProcedureType = TORAssembly.GetType("TheOtherRoles.RPCProcedure");
            var resetMethod = rpcProcedureType?.GetMethod("resetVariables",
                BindingFlags.Public | BindingFlags.Static);

            if (resetMethod == null) {
                Logger.LogWarning("RPCProcedure.resetVariables not found — skipping patch.");
                return;
            }

            harmony.Patch(resetMethod,
                postfix: new HarmonyMethod(typeof(ResetVariablesPatch),
                    nameof(ResetVariablesPatch.Postfix)));

            Logger.LogInfo("Patched resetVariables() — isRunning will be reset each round.");
        } catch (Exception ex) {
            Logger.LogError($"Failed to patch resetVariables: {ex}");
        }
    }

    public static class ResetVariablesPatch {
        public static void Postfix() {
            try {
                bool was = (bool)RoleDraftIsRunningField.GetValue(null);
                RoleDraftIsRunningField.SetValue(null, false);
                if (was)
                    Logger.LogWarning("[Fix1] isRunning was stuck — reset to false.");
            } catch (Exception ex) {
                Logger.LogError($"[Fix1] Error: {ex.Message}");
            }
        }
    }

    // Fix 2: Harmony finalizer on the host-only assignRoleTargets / assignGuesserGamemode / assignModifiers
    // (RoleDraft.cs 308-310): a throw (NullRef from a leaver, FindIndex == -1) is logged and swallowed instead of
    // killing the RoleDraft coroutine, which would leave isRunning = true forever.

    private void PatchHostOnlyAssignment(Harmony harmony, string typeName, string methodName) {
        try {
            var patchType = TORAssembly.GetType(typeName);
            var method = patchType?.GetMethod(methodName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

            if (method == null) {
                Logger.LogWarning($"{methodName} not found — skipping patch.");
                return;
            }

            harmony.Patch(method,
                finalizer: new HarmonyMethod(typeof(HostOnlyAssignmentFinalizer),
                    nameof(HostOnlyAssignmentFinalizer.Finalizer)));

            Logger.LogInfo($"Patched {methodName}() — exceptions will be caught.");
        } catch (Exception ex) {
            Logger.LogError($"Failed to patch {methodName}: {ex}");
        }
    }

    public static class HostOnlyAssignmentFinalizer {
        /// <summary>Returning null swallows the exception; __originalMethod tells which of the three threw.</summary>
        public static Exception Finalizer(Exception __exception, MethodBase __originalMethod) {
            if (__exception != null) {
                string name = __originalMethod?.Name ?? "unknown";
                Logger.LogError($"[Fix2] {name} crashed: {__exception.Message}");
                Logger.LogWarning("[Fix2] Exception swallowed to protect RoleDraft coroutine.");
                // The host saw nothing of it (audit 2026-10-04): a Lawyer without a target or a half
                // modifier assignment went unnoticed. A line in the corner notifier says so.
                try {
                    var hud = Fast.Hud;
                    if (hud != null && hud.Notifier != null)
                        hud.Notifier.AddDisconnectMessage(string.Format(HFLocalization.Tr("hostfix.hud.assignment_failed"), name));
                } catch { }
            }
            return null; // Swallow exception
        }
    }

    // Fix 3: attribute patch on HudManager.Update (reliable under IL2CPP). Empty pickOrder with isRunning = true is
    // reset; every disconnected/missing picker anywhere in pickOrder is removed (not just the head, or a leaver
    // further down would sit there forever).

    [HarmonyPatch(typeof(HudManager), nameof(HudManager.Update))]
    public static class HudManagerSafetyNet {
        private static float _stuckTimer;
        private static float _disconnectCheckTimer;
        private static bool _loggedReset;

        // AUDIT-2026-08-16: the RoleDraft reflection poll runs all round, so it is throttled to 0.2 s; the real
        // elapsed time feeds _stuckTimer/_disconnectCheckTimer, so the 15 s/3 s thresholds fire as before.
        private static float _pollTimer;
        private const float PollInterval = 0.2f;

        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)] // Run after TOR's own HudManager patch
        public static void Postfix() {
            try {
                if (RoleDraftIsRunningField == null) return;

                // Only check on the host, only during active games
                if (!Fast.AmHost) return;
                if (!Fast.GameStarted) {
                    _stuckTimer = 0f;
                    _pollTimer = 0f;
                    _loggedReset = false;
                    // TOR clears isRunning only when the draft ends normally. After a round that broke off mid-draft the
                    // same first picker would keep his waiting time and get a forced pick in the next round.
                    _disconnectCheckTimer = 0f;
                    DraftStallGuard.Reset();
                    return;
                }

                // AUDIT-2026-08-16: only actually poll the reflected TOR fields every PollInterval
                // seconds instead of every frame - see field comment above.
                _pollTimer += Time.deltaTime;
                if (_pollTimer < PollInterval) return;
                float elapsed = _pollTimer;
                _pollTimer = 0f;

                bool isRunning = (bool)RoleDraftIsRunningField.GetValue(null);
                if (!isRunning) {
                    DraftStallGuard.Reset();
                    _stuckTimer = 0f;
                    _loggedReset = false;
                    return;
                }

                // isRunning is true during gameplay - is the draft actually still going?
                var pickOrder = RoleDraftPickOrderField?.GetValue(null) as List<byte>;
                if (pickOrder == null) return;

                if (pickOrder.Count == 0) {
                    // Draft should be done (no more picks), but isRunning is still true.
                    // Give a grace period for the post-draft fade + assignment code.
                    _stuckTimer += elapsed;

                    if (_stuckTimer > 15f) {
                        RoleDraftIsRunningField.SetValue(null, false);
                        if (!_loggedReset) {
                            Logger.LogWarning(
                                $"[Fix3] Safety net: isRunning stuck for {_stuckTimer:F0}s " +
                                "with empty pickOrder — forced reset.");
                            _loggedReset = true;
                        }
                        _stuckTimer = 0f;
                    }
                } else {
                    // Draft has picks remaining - check for disconnected current picker
                    _stuckTimer = 0f;
                    // Connected picker whose pick never arrives (20.11.2026): host picks a stand-in role.
                    DraftStallGuard.Check(pickOrder, elapsed);
                    _disconnectCheckTimer += elapsed;
                    if (_disconnectCheckTimer >= 3f) {
                        _disconnectCheckTimer = 0f;
                        RemoveDisconnectedPicker(pickOrder);
                    }
                }
            } catch {
                // Never let the safety net crash the game
            }
        }

        private static void RemoveDisconnectedPicker(List<byte> pickOrder) {
            if (pickOrder.Count == 0) return;
            bool removed = false;

            // Every position, not just the head: a picker who disconnects further down the
            // queue leaves the same stale id sitting there forever if only pickOrder[0] is ever
            // checked. Walk backwards so RemoveAt doesn't shift not-yet-checked indices under us.
            for (int i = pickOrder.Count - 1; i >= 0; i--) {
                byte pickerId = pickOrder[i];
                PlayerControl picker = null;

                foreach (var pc in PlayerControl.AllPlayerControls) {
                    if (pc != null && pc.PlayerId == pickerId) {
                        picker = pc;
                        break;
                    }
                }

                if (picker == null || picker.Data == null || picker.Data.Disconnected) {
                    pickOrder.RemoveAt(i);
                    removed = true;
                    Logger.LogWarning(
                        $"[Fix3] Removed disconnected picker (ID {pickerId}) from draft (position {i}).");
                }
            }

            // Only the HOST's copy changed; clients replace pickOrder only via TOR's DraftModePickOrder RPC, so without
            // a resend they waited for the stale id or sat on the black draft screen (audit 2026-10-02).
            if (removed) BroadcastPickOrder(pickOrder);
        }

        private static byte pickOrderRpc = 255;
        private static bool pickOrderRpcResolved;

        // receivePickOrder swaps only the list; the pick timer kept running, so the next picker inherited the leaver's
        // time (audit 2026-10-04). Reset the host's timer and ask UTS clients: [240 UTSRpc][237 DraftTimerReset].
        private static FieldInfo draftTimerField;
        private static bool draftTimerResolved;

        private static void ResetPickTimer() {
            try {
                if (!draftTimerResolved) {
                    draftTimerResolved = true;
                    var t = AccessTools.TypeByName("TheOtherRoles.Modules.RoleDraft");
                    draftTimerField = t != null ? AccessTools.Field(t, "timer") : null;
                }
                draftTimerField?.SetValue(null, 0f);
                var writer = AmongUsClient.Instance.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, 240, SendOption.Reliable, -1);
                writer.Write((byte)237);
                AmongUsClient.Instance.FinishRpcImmediately(writer);
            } catch (Exception e) {
                Logger.LogWarning($"[Fix3] pick timer reset failed: {e.Message}");
            }
        }

        private static void BroadcastPickOrder(List<byte> pickOrder) {
            try {
                if (!pickOrderRpcResolved) {
                    pickOrderRpcResolved = true;
                    var enumType = AccessTools.TypeByName("TheOtherRoles.CustomRPC");
                    if (enumType != null && Enum.IsDefined(enumType, "DraftModePickOrder"))
                        pickOrderRpc = Convert.ToByte(Enum.Parse(enumType, "DraftModePickOrder"));
                    else Logger.LogWarning("[Fix3] CustomRPC.DraftModePickOrder not found - clients are not updated.");
                }
                if (pickOrderRpc == 255 || PlayerControl.LocalPlayer == null || AmongUsClient.Instance == null) return;
                var writer = AmongUsClient.Instance.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, pickOrderRpc, SendOption.Reliable, -1);
                writer.Write((byte)pickOrder.Count);
                foreach (var id in pickOrder) writer.Write(id);
                AmongUsClient.Instance.FinishRpcImmediately(writer);
                Logger.LogInfo($"[Fix3] cleaned pick order sent to every client ({pickOrder.Count} left).");
                ResetPickTimer();
            } catch (Exception e) {
                Logger.LogError($"[Fix3] pick order resend failed: {e}");
            }
        }
    }

    // Version display: show "Host Fix vX.Y.Z" in the top-corner PingTracker,
    // but ONLY for the host (this plugin only needs to run on the host, so the
    // version line is just for the host to confirm it's loaded).

    [HarmonyPatch(typeof(PingTracker), nameof(PingTracker.Update))]
    public static class VersionDisplayPatch {
        private static string cachedLine;
        private static string cachedTemplate;
        private static bool cachedShowTest;

        [HarmonyPriority(Priority.Low)]  // run after TOR's own PingTracker postfix
        public static void Postfix(PingTracker __instance) {
            var label = __instance is null ? null : __instance.text;
            if (!Fast.Alive(label)) return;
            // Host only; when not (or no longer) host, drop the line from the shared block too (audit 2026-10-04).
            if (!Fast.AmHost) { UnknownsCollective.Withdraw(PluginGuid); return; }

            if (PingMemo.Serve(label)) return;
            string text = label.text;
            if (string.IsNullOrEmpty(text)) return;
            string before = text;

            // PERF: the line only changes with the language tables (stable dictionary instance, reference compare)
            // or the test-version toggle, so no per-frame formatting.
            string template = HFLocalization.Tr("hostfix.hud.credit_line");
            bool showTest = VersionDisplay.ShowTestVersions();
            if (cachedLine == null || !ReferenceEquals(template, cachedTemplate) || showTest != cachedShowTest) {
                cachedTemplate = template;
                cachedShowTest = showTest;
                // The locale strings still carry the old own <link> wrapper; UnknownsCollective.Render supplies its
                // own now, so strip it here instead of editing every hostfix.hud.credit_line entry.
                string rawLine = HFLocalization.Tr("hostfix.hud.credit_line", VersionDisplay.Format(Version));
                const string linkOpen = "<link=\"hostFixCredits\">";
                const string linkClose = "</link>";
                string line = rawLine;
                if (line.StartsWith(linkOpen) && line.EndsWith(linkClose))
                    line = line.Substring(linkOpen.Length, line.Length - linkOpen.Length - linkClose.Length);
                cachedLine = line;
            }

            UnknownsCollective.Contribute(PluginGuid, cachedLine);
            text = UnknownsCollective.Render(label, text);

            // PERF: TMP rebuilds its mesh on every .text assignment; six mods write this field per frame and
            // Render is idempotent, so only assign on change (same guard in the other plugins).
            if (!string.Equals(before, text, StringComparison.Ordinal)) label.text = text;
            PingMemo.Remember(before, text);
        }
    }
}
