// TOR Host Tools (C) 2026 DaUnknown-0, GPL-3.0-or-later, based on The Other Roles (GPL-3.0). See LICENSE.

/*
 * LobbySizeLimit (from TOR - Forgotten Fixes since 2026-11-11; host only, joiners need nothing): the host raises the lobby
 * size above 15 (up to 25) with TOR's "/size". EXPERIMENTAL, option "Maximum Lobby Size (/size)" defaults to 15.
 * TOR's DynamicLobbies forces 15 and clamps "/size" to 4..15, as do Forgotten Fixes' TOR-M23 and the vanilla slider. On
 * Impostor servers the limit is Options.MaxPlayers from the host's synced options (LogicOptions.SyncOptions; TOR's
 * SyncSettings RPC is ignored there). Miniduikboot confirmed 20-25 players fine (2026-10-08), trouble only above ~40.
 *  1) SizeCommandPatch catches "/size N" before TOR clears the chat and applies N after TOR's clamp: LobbyLimit,
 *     MaxPlayers, LogicOptions sync.
 *  2) Forgotten Fixes' M23 clamp reads CurrentMax through the AppDomain entry MaxKey (published in CreateOptions).
 *  3) WatchPatch re-applies the size when something (vanilla settings screen) lowered MaxPlayers.
 * Not verified without a real session: vanilla settings screen/AreInvalid, meeting grid above 15, colour assignment.
 */

using System;
using HarmonyLib;
using TheOtherRoles;
using TheOtherRoles.Modules;
using UnityEngine;
using Types = TheOtherRoles.CustomOption.CustomOptionType;

namespace HostFixPlugin {
    public static class LobbySizeLimit {
        public const int VanillaMax = 15;
        public const int AbsoluteMax = 25;

        public static CustomOption OptionLimit; // 1378

        /// AppDomain key of a Func<int> returning CurrentMax, for TOR - Forgotten Fixes.
        public const string MaxKey = "HostTools.LobbySize.Max";

        /// The host's allowed ceiling for /size: 15 (vanilla behaviour) unless the option is raised.
        public static int CurrentMax {
            get {
                try {
                    if (OptionLimit == null) return VanillaMax;
                    return Mathf.Clamp(Mathf.RoundToInt(OptionLimit.getFloat()), VanillaMax, AbsoluteMax);
                } catch {
                    return VanillaMax;
                }
            }
        }

        public static void CreateOptions() {
            try {
                // ID 1378 (free per ID-Registry.md; keep unique across all our plugins).
                OptionLimit = CustomOption.Create(
                    1378, Types.General, "Maximum Lobby Size (/size)", 15f, 15f, 25f, 1f);
                // The option's title stays in the tables of Forgotten Fixes: its engine translates option titles.
                OptionTitle.Bind(OptionLimit, "uts.lobbysize.limit_option");
                AppDomain.CurrentDomain.SetData(MaxKey, new Func<int>(() => CurrentMax));

                // Next to the role-count block of the General tab, like the impostor count options.
                var opts = CustomOption.options;
                opts.Remove(OptionLimit);
                int idx = opts.IndexOf(CustomOptionHolder.crewmateRolesFill);
                if (idx < 0) idx = opts.Count - 1;
                opts.Insert(idx + 1, OptionLimit);

                HostFixPlugin.Logger?.LogInfo("[LobbySizeLimit] Option created.");
            } catch (Exception e) {
                HostFixPlugin.Logger?.LogError($"[LobbySizeLimit] CreateOptions failed: {e}");
            }
        }

        // The number typed after "/size ", captured before TOR's handler clears the chat field.
        private static int pendingSize;

        private static bool IsLobbyHost() {
            var c = AmongUsClient.Instance;
            return c != null && c.AmHost && c.CanBan()
                && c.GameState != InnerNet.InnerNetClient.GameStates.Started;
        }

        // ---- "/size N" above 15 -------------------------------------------------------------

        // Hooked on the Il2Cpp ChatController.SendChat, NOT TOR's managed DynamicLobbies.SendChatPatch.Prefix: a detour
        // on a managed TOR method can die under tiered compilation (DetourWatchdog), which happened in the first playtest.
        [HarmonyPatch(typeof(ChatController), nameof(ChatController.SendChat))]
        private static class SizeCommandPatch {
            // First: TOR's handler clears freeChatField, so the text has to be read before it runs.
            [HarmonyPriority(Priority.First)]
            public static void Prefix(ChatController __instance) {
                var chat = __instance;
                pendingSize = 0;
                try {
                    if (CurrentMax <= VanillaMax || !IsLobbyHost()) return;
                    string text = chat.freeChatField.Text;
                    if (text == null || !text.ToLower().StartsWith("/size ")) return;
                    if (int.TryParse(text.Substring(6), out int n)) {
                        pendingSize = n;
                        HostFixPlugin.Logger?.LogInfo(
                            $"[LobbySizeLimit] /size {n} seen (limit {CurrentMax}, LobbyLimit {DynamicLobbies.LobbyLimit}).");
                    }
                } catch (Exception e) {
                    HostFixPlugin.Logger?.LogWarning($"[LobbySizeLimit] reading /size failed: {e.Message}");
                }
            }

            // Last: after TOR's clamp to 15 (it skips the original, but postfixes still run).
            [HarmonyPriority(Priority.Last)]
            public static void Postfix(ChatController __instance) {
                var chat = __instance;
                int requested = pendingSize;
                pendingSize = 0;
                if (requested <= VanillaMax) return;
                try {
                    Apply(chat, requested);
                } catch (Exception e) {
                    HostFixPlugin.Logger?.LogError($"[LobbySizeLimit] applying size failed: {e}");
                }
            }
        }

        private static void Apply(ChatController chat, int requested) {
            int max = CurrentMax;
            int n = Mathf.Clamp(requested, VanillaMax + 1, max);
            var opts = GameOptionsManager.Instance.currentNormalGameOptions;

            DynamicLobbies.LobbyLimit = n;
            if (opts.MaxPlayers != n) opts.MaxPlayers = n;
            if (DestroyableSingleton<GameStartManager>.InstanceExists)
                DestroyableSingleton<GameStartManager>.Instance.LastPlayerCount = n;
            GameManager.Instance?.LogicOptions?.SyncOptions();

            chat.AddChat(PlayerControl.LocalPlayer, HFLocalization.Tr("hostfix.lobbysize.applied", n, max));
            HostFixPlugin.Logger?.LogInfo(
                $"[LobbySizeLimit] Lobby size set to {n} (requested {requested}, limit {max}), " +
                $"MaxPlayers now {opts.MaxPlayers}, clients {AmongUsClient.Instance.allClients.Count}.");
        }

        // A size above 15 stays in the saved host options, and CreateOptionsPicker.Refresh indexes an impostor-limit
        // table by MaxPlayers (GameAssembly 4.7.0), so 16..25 threw and the rest of Refresh never ran. The menu copy
        // goes back to 15 (TOR forces 15 when hosting anyway); "/size" raises it again in the lobby.
        [HarmonyPatch(typeof(CreateOptionsPicker), nameof(CreateOptionsPicker.Refresh))]
        private static class CreateMenuClampPatch {
            public static void Prefix(CreateOptionsPicker __instance) {
                try {
                    var opts = __instance.GetTargetOptions();
                    if (opts == null || opts.MaxPlayers <= VanillaMax) return;
                    HostFixPlugin.Logger?.LogInfo(
                        $"[LobbySizeLimit] create-game screen: saved MaxPlayers {opts.MaxPlayers} reset to {VanillaMax} (vanilla menu only knows 4..15).");
                    opts.SetInt(AmongUs.GameOptions.Int32OptionNames.MaxPlayers, VanillaMax);
                } catch (Exception e) {
                    HostFixPlugin.Logger?.LogWarning($"[LobbySizeLimit] create-menu clamp failed: {e.Message}");
                }
            }
        }

        // ---- keep the raised size alive -------------------------------------------------------

        [HarmonyPatch(typeof(GameStartManager), nameof(GameStartManager.Update))]
        private static class WatchPatch {
            private static float nextCheck;
            private static float nextFix;

            public static void Postfix() {
                try {
                    if (Time.unscaledTime < nextCheck) return;
                    nextCheck = Time.unscaledTime + 2f;
                    int limit = DynamicLobbies.LobbyLimit;
                    if (limit <= VanillaMax) return;
                    var c = AmongUsClient.Instance;
                    if (c == null || !c.AmHost) return;
                    var opts = GameOptionsManager.Instance.currentNormalGameOptions;
                    if (opts.MaxPlayers == limit) return;

                    // Something (most likely the vanilla settings screen) wrote a smaller MaxPlayers
                    // while TOR's own limit stayed raised: the server would keep the smaller one.
                    if (Time.unscaledTime < nextFix) return;
                    nextFix = Time.unscaledTime + 10f;
                    HostFixPlugin.Logger?.LogWarning(
                        $"[LobbySizeLimit] MaxPlayers was {opts.MaxPlayers}, expected {limit}: re-applying.");
                    opts.MaxPlayers = limit;
                    GameManager.Instance?.LogicOptions?.SyncOptions();
                } catch (Exception e) {
                    HostFixPlugin.Logger?.LogWarning($"[LobbySizeLimit] watch failed: {e.Message}");
                }
            }
        }
    }
}
