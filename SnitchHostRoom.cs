// TOR Host Tools (C) 2026 DaUnknown-0, GPL-3.0-or-later, based on The Other Roles (GPL-3.0). See LICENSE.

/*
 * Snitch: the evil host was missing from the Snitch's meeting list. TOR 4.8.0 StartMeetingPatch.Prefix sends the own room
 * (ShareRoom) and then clears Snitch.playerRoomMap; the Snitch reads it 0.4 s later. Vanilla RpcStartMeeting runs
 * StartMeeting locally before sending the RPC, so the host's ShareRoom arrives before the clients' own reset wipes it.
 * Fix (host only): send ShareRoom again after the StartMeeting RPC, next frame and 0.15 s later (packet order). Both land
 * after the reset, inside the 0.4 s; a duplicate just overwrites the room.
 */

using System;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using Hazel;
using UnityEngine;

namespace HostFixPlugin;

internal static class SnitchHostRoom {
    internal static ConfigEntry<bool> Enabled;

    static FieldInfo snitchField;      // TheOtherRoles.Snitch.snitch
    static byte shareRoomRpc;
    static bool ready;

    // pending re-sends of one meeting
    static bool pending;
    static byte pendingRoom;
    static int firstFrame;
    static float secondTime;
    static bool firstDone;

    internal static void Init(ConfigFile config, Harmony harmony) {
        Enabled = config.Bind("Fixes", "SnitchHostRoom", true,
            "Re-send the host's room after a meeting starts, so an evil host appears in the Snitch's meeting list.");
        try {
            var tor = HostFixPlugin.TORAssembly;
            snitchField = tor.GetType("TheOtherRoles.Snitch")?.GetField("snitch", BindingFlags.Public | BindingFlags.Static);
            var rpcEnum = tor.GetType("TheOtherRoles.CustomRPC");
            if (snitchField == null || rpcEnum == null || !Enum.IsDefined(rpcEnum, "ShareRoom")) {
                HostFixPlugin.Logger.LogWarning("[SnitchHostRoom] TOR's Snitch/ShareRoom not found, fix disabled.");
                return;
            }
            shareRoomRpc = Convert.ToByte(Enum.Parse(rpcEnum, "ShareRoom"));
            harmony.PatchAll(typeof(StartMeetingPatch));
            harmony.PatchAll(typeof(HudUpdatePatch));
            ready = true;
            HostFixPlugin.Logger.LogInfo($"[SnitchHostRoom] active (ShareRoom rpc {shareRoomRpc}).");
        } catch (Exception e) {
            HostFixPlugin.Logger.LogError($"[SnitchHostRoom] init failed: {e}");
        }
    }

    // Same condition and room value as TOR's own send in StartMeetingPatch.Prefix.
    [HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.StartMeeting))]
    static class StartMeetingPatch {
        static void Prefix() {
            try {
                if (!ready || !Enabled.Value) return;
                if (AmongUsClient.Instance == null || !AmongUsClient.Instance.AmHost || PlayerControl.LocalPlayer == null) return;
                if (snitchField.GetValue(null) as PlayerControl == null) return;
                var tracker = HudManager.Instance ? HudManager.Instance.roomTracker : null;
                if (tracker == null) return;
                pendingRoom = tracker.LastRoom != null ? (byte)tracker.LastRoom.RoomId : byte.MinValue;
                firstFrame = Time.frameCount + 1;
                secondTime = Time.realtimeSinceStartup + 0.15f;
                firstDone = false;
                pending = true;
            } catch (Exception e) { HostFixPlugin.Logger.LogError($"[SnitchHostRoom] {e.Message}"); }
        }
    }

    [HarmonyPatch(typeof(HudManager), nameof(HudManager.Update))]
    static class HudUpdatePatch {
        static void Postfix() {
            if (!pending) return;
            try {
                if (AmongUsClient.Instance == null || !AmongUsClient.Instance.AmHost || PlayerControl.LocalPlayer == null) { pending = false; return; }
                if (!firstDone && Time.frameCount >= firstFrame) { Send(); firstDone = true; }
                if (firstDone && Time.realtimeSinceStartup >= secondTime) { Send(); pending = false; }
            } catch (Exception e) { pending = false; HostFixPlugin.Logger.LogError($"[SnitchHostRoom] {e.Message}"); }
        }
    }

    static void Send() {
        var w = AmongUsClient.Instance.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, shareRoomRpc, SendOption.Reliable, -1);
        w.Write(PlayerControl.LocalPlayer.PlayerId);
        w.Write(pendingRoom);
        AmongUsClient.Instance.FinishRpcImmediately(w);
    }
}
