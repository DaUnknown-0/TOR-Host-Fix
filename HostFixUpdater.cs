// TOR Host Fix - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * The updater of this mod. Check, download, installation and the button in the main menu are in ModUpdater.cs, the file all
 * mods share. The names in here are looked up by reflection (see there) and stay as they are.
 */

using System;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;

namespace HostFixPlugin {
    public class HostFixUpdater : MonoBehaviour {
        public const string RepositoryOwner = "DaUnknown-0";
        public const string RepositoryName = "TOR-Host-Fix";
        public const string PluginAssetName = "HostFixPlugin.dll";

        public static HostFixUpdater Instance { get; private set; }

        public HostFixUpdater(IntPtr ptr) : base(ptr) { }

        private UpdaterCore core;

        public void Awake() {
            if (Instance) Destroy(Instance);
            Instance = this;
            core = new UpdaterCore(this, new UpdaterSetup {
                Repo = RepositoryName, Dll = PluginAssetName, Name = HostFixPlugin.PluginName, Running = HostFixPlugin.Version, Log = HostFixPlugin.Logger,
                ButtonHeight = 0.30f, AnnouncementNumber = 6971, AnnouncementDelay = 1.5f, Translate = Translate
            });
        }

        public void Start() => core.Start();

        // ---- the contract with the Mod Manager (reflection, also from older versions of Forgotten Fixes) ----
        [HideFromIl2Cpp] public bool HasUpdate() => core.HasUpdate;
        [HideFromIl2Cpp] public void TriggerUpdateFromManager() => core.InstallUpdate();
        [HideFromIl2Cpp] public int GetUpdateState() => core.State;
        [HideFromIl2Cpp] public float GetUpdateProgress() => core.Progress;
        [HideFromIl2Cpp] public bool GetCheckCompleted() => core.CheckCompleted;
        [HideFromIl2Cpp] public void TriggerCheckFromManager() => core.Check();
        [HideFromIl2Cpp] public string GetReleaseNotes() => core.ReleaseNotes;
        [HideFromIl2Cpp] public bool HasChannelRelease(bool stable) => core.HasChannelRelease(stable);
        [HideFromIl2Cpp] public void TriggerChannelSwitch(bool stable) => core.InstallChannel(stable);
        [HideFromIl2Cpp] public bool ReleasesLoaded() => core.ReleasesLoaded;

        [HideFromIl2Cpp]
        private static string Translate(UpdaterText what, object[] args) => HFLocalization.Tr("hostfix.updater." + what switch {
            UpdaterText.Updating => "popup_updating",
            UpdaterText.Downloading => "popup_downloading_progress",
            UpdaterText.Copying => "popup_copying",
            UpdaterText.Done => "popup_success",
            UpdaterText.Failed => "popup_failed",
            UpdaterText.Button => "button_label",
            UpdaterText.Announcement => "announcement_body",
            UpdaterText.ShortTitle => "announcement_shorttitle",
            _ => "announcement_title"
        }, args);
    }
}
