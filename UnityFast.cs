// TOR Host Tools - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

global using Time = HostFixPlugin.FastTime;

using System;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace HostFixPlugin {
    /// <summary>Engine reads for the code that runs every frame. A method call through Il2CppInterop goes over
    /// il2cpp_runtime_invoke and hands a value type back as a new boxed object on the il2cpp heap (Time.time, activeSelf,
    /// Unity's own ==); the engine function behind it is a plain C function and allocates nothing. An engine function that
    /// is not found falls back to the interop call. Same idea as UnityFast.cs in TOR - Forgotten Fixes.</summary>
    internal static unsafe class Fast {
        internal static IntPtr Icall(string name) {
            try { return IL2CPP.il2cpp_resolve_icall(name); } catch { return IntPtr.Zero; }
        }
        private static int Offset<T>(string name) => (int)IL2CPP.il2cpp_field_get_offset(
            IL2CPP.GetIl2CppField(Il2CppClassPointerStore<T>.NativeClassPtr, name));

        private static readonly int cachedPtrAt = Offset<UnityEngine.Object>("m_CachedPtr");

        internal static bool RawAlive(IntPtr obj) => obj != IntPtr.Zero && *(IntPtr*)(obj + cachedPtrAt) != IntPtr.Zero;
        /// <summary>Pointer of a living object, Zero for null and destroyed ones.</summary>
        internal static IntPtr Ptr(UnityEngine.Object o) => o is not null && RawAlive(o.Pointer) ? o.Pointer : IntPtr.Zero;
        /// <summary>Unity's `o != null` without the boxed bool.</summary>
        internal static bool Alive(UnityEngine.Object o) => Ptr(o) != IntPtr.Zero;

        /// <summary>One static field holding a game object: a raw read, the wrapper is made once per object.</summary>
        internal sealed class Slot<T> where T : UnityEngine.Object {
            private readonly IntPtr slotField;
            private IntPtr last;
            private T wrapper;

            internal Slot(string name) : this(Il2CppClassPointerStore<T>.NativeClassPtr, name) { }
            internal Slot(IntPtr owner, string name) { slotField = IL2CPP.GetIl2CppField(owner, name); }

            internal IntPtr Raw { get { IntPtr p; IL2CPP.il2cpp_field_static_get_value(slotField, &p); return p; } }
            internal bool Up => RawAlive(Raw);
            internal T Value {
                get {
                    var p = Raw;
                    if (p == last) return wrapper;     // the wrapper holds the object, so its address cannot be reused
                    wrapper = p == IntPtr.Zero ? null : Il2CppInterop.Runtime.Runtime.Il2CppObjectPool.Get<T>(p);
                    last = p;
                    return wrapper;
                }
            }
        }

        // AmHost is HostId == ClientId in the game's code, IsGameStarted is GameState == Started.
        private static readonly Slot<AmongUsClient> client = new("Instance");
        private static readonly int gameStateAt = Offset<InnerNet.InnerNetClient>("GameState");
        private static readonly int hostIdAt = Offset<InnerNet.InnerNetClient>("HostId");
        private static readonly int clientIdAt = Offset<InnerNet.InnerNetClient>("ClientId");
        internal static bool AmHost {
            get { var c = client.Raw; return RawAlive(c) && *(int*)(c + hostIdAt) == *(int*)(c + clientIdAt); }
        }
        internal static bool GameStarted {
            get { var c = client.Raw; return RawAlive(c) && *(int*)(c + gameStateAt) == (int)InnerNet.InnerNetClient.GameStates.Started; }
        }
        internal static readonly Slot<PlayerControl> LocalPlayer = new("LocalPlayer");
        internal static readonly Slot<ShipStatus> Ship = new("Instance");
        internal static readonly Slot<MeetingHud> Meeting = new("Instance");
        internal static readonly Slot<ExileController> Exile = new("Instance");

        // HudManager.Instance is not a question: with no HUD in the scene (menu, end screen) that getter builds an empty
        // one, whose Update then throws every frame. This reads the field the getter fills.
        private static readonly Slot<HudManager> hud =
            new(Il2CppClassPointerStore<DestroyableSingleton<HudManager>>.NativeClassPtr, "_instance");
        /// <summary>The HUD of the running lobby or round, null where there is none.</summary>
        internal static HudManager Hud => hud.Up ? hud.Value : null;

        private static readonly delegate* unmanaged[Cdecl]<IntPtr, byte> fActiveSelf =
            (delegate* unmanaged[Cdecl]<IntPtr, byte>)Icall("UnityEngine.GameObject::get_activeSelf");
        private static readonly delegate* unmanaged[Cdecl]<int, byte> fMouseDown =
            (delegate* unmanaged[Cdecl]<int, byte>)Icall("UnityEngine.Input::GetMouseButtonDown");
        internal static bool Clicked => fMouseDown != null ? fMouseDown(0) != 0 : Input.GetMouseButtonDown(0);

        internal static bool ActiveSelf(GameObject g) {
            var p = Ptr(g);
            return p != IntPtr.Zero && fActiveSelf != null ? fActiveSelf(p) != 0 : g.activeSelf;
        }

        private static readonly int tmpTextAt = Offset<TMPro.TMP_Text>("m_text");
        private static readonly int tmpDirtyAt = Offset<TMPro.TMP_Text>("m_IsTextBackingStringDirty");
        /// <summary>`t.text == s`, compared in place instead of building a managed copy of the whole text.</summary>
        internal static bool SaysText(TMPro.TMP_Text t, string s) {
            var p = Ptr(t);
            if (p == IntPtr.Zero || *(byte*)(p + tmpDirtyAt) != 0) return t.text == s;
            var n = *(IntPtr*)(p + tmpTextAt);
            if (n == IntPtr.Zero || s == null) return n == IntPtr.Zero && s == null;
            return new ReadOnlySpan<char>((void*)(n + 2 * IntPtr.Size + 4), *(int*)(n + 2 * IntPtr.Size)).SequenceEqual(s);
        }
    }

    internal static unsafe class FastTime {
        private static readonly delegate* unmanaged[Cdecl]<float> f_deltaTime = (delegate* unmanaged[Cdecl]<float>)Fast.Icall("UnityEngine.Time::get_deltaTime");
        private static readonly delegate* unmanaged[Cdecl]<float> f_unscaledTime = (delegate* unmanaged[Cdecl]<float>)Fast.Icall("UnityEngine.Time::get_unscaledTime");
        private static readonly delegate* unmanaged[Cdecl]<float> f_realtimeSinceStartup = (delegate* unmanaged[Cdecl]<float>)Fast.Icall("UnityEngine.Time::get_realtimeSinceStartup");
        private static readonly delegate* unmanaged[Cdecl]<int> f_frameCount = (delegate* unmanaged[Cdecl]<int>)Fast.Icall("UnityEngine.Time::get_frameCount");
        public static float deltaTime => f_deltaTime != null ? f_deltaTime() : UnityEngine.Time.deltaTime;
        public static float unscaledTime => f_unscaledTime != null ? f_unscaledTime() : UnityEngine.Time.unscaledTime;
        public static float realtimeSinceStartup => f_realtimeSinceStartup != null ? f_realtimeSinceStartup() : UnityEngine.Time.realtimeSinceStartup;
        public static int frameCount => f_frameCount != null ? f_frameCount() : UnityEngine.Time.frameCount;
    }

    /// <summary>The ping line is written new every frame. While the game writes the same text again, the finished line of the
    /// last pass goes back out as it is; asked anew four times a second and on every click (the click opens the mod list).</summary>
    internal static class PingMemo {
        private static string cameIn, wentOut;
        private static float until;

        internal static bool Serve(TMPro.TMP_Text t) {
            if (wentOut == null || FastTime.realtimeSinceStartup >= until || Fast.Clicked) return false;
            if (Fast.SaysText(t, wentOut)) return true;
            if (!Fast.SaysText(t, cameIn)) return false;
            t.text = wentOut;
            return true;
        }
        internal static void Remember(string before, string after) {
            cameIn = before;
            wentOut = after;
            until = FastTime.realtimeSinceStartup + 0.25f;
        }
    }
}
