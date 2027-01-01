using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OsmoMimo.Core.Localization;
using OsmoMimo.Core.Media;
using OsmoMimo.Core.Models;
using OsmoMimo.WinUI.Windows;

namespace OsmoMimo.WinUI;

public sealed partial class MainWindow
{
    private static readonly string[] ModelProfileIds =
    {
        CameraProfiles.AutoId,
        CameraProfiles.Pocket4ProId,
        CameraProfiles.Pocket4Id,
        CameraProfiles.Pocket3Id,
        CameraProfiles.Pocket2Id,
        CameraProfiles.DjiOtherId,
        CameraProfiles.GenericUvcId,
    };

    private static string ModelProfileDisplayLabel(string id) => id switch
    {
        CameraProfiles.Pocket4ProId => Loc.T("model_p4p"),
        CameraProfiles.Pocket4Id => Loc.T("model_p4"),
        CameraProfiles.Pocket3Id => Loc.T("model_p3"),
        CameraProfiles.Pocket2Id => Loc.T("model_p2"),
        CameraProfiles.DjiOtherId => Loc.T("model_dji_other"),
        CameraProfiles.GenericUvcId => Loc.T("model_generic"),
        _ => Loc.T("model_auto"),
    };

    private void PopulateLanguageCombo()
    {
        if (LanguageCombo == null) return;
        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        int idx = 0;
        for (int i = 0; i < Loc.Options.Count; i++)
        {
            if (string.Equals(Loc.Options[i].Code, _settings.Language, StringComparison.OrdinalIgnoreCase))
                idx = i;
        }
        if (LanguageCombo.Items.Count != Loc.Options.Count)
        {
            LanguageCombo.Items.Clear();
            foreach (var opt in Loc.Options)
                LanguageCombo.Items.Add(new ComboBoxItem { Content = opt.DisplayName, Tag = opt.Code });
        }
        if (LanguageCombo.SelectedIndex != idx)
            LanguageCombo.SelectedIndex = idx;
        _suppressUiEvents = prevSuppress;
    }

    private void PopulateModelProfileCombo()
    {
        if (ModelProfileCombo == null) return;
        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        int idx = 0;
        for (int i = 0; i < ModelProfileIds.Length; i++)
        {
            string id = ModelProfileIds[i];
            if (string.Equals(id, _settings.CameraProfileId, StringComparison.OrdinalIgnoreCase))
                idx = i;
        }
        if (ModelProfileCombo.Items.Count == ModelProfileIds.Length)
        {
            for (int i = 0; i < ModelProfileIds.Length; i++)
            {
                if (ModelProfileCombo.Items[i] is ComboBoxItem existing)
                    existing.Content = ModelProfileDisplayLabel(ModelProfileIds[i]);
            }
        }
        else
        {
            ModelProfileCombo.Items.Clear();
            foreach (var id in ModelProfileIds)
                ModelProfileCombo.Items.Add(new ComboBoxItem { Content = ModelProfileDisplayLabel(id), Tag = id });
        }
        if (ModelProfileCombo.SelectedIndex != idx)
            ModelProfileCombo.SelectedIndex = idx;
        _suppressUiEvents = prevSuppress;
        UpdateModelProfileNote();
    }

    private string _lastVideoComboSig = "";

    private void PopulateVideoDeviceCombo()
    {
        if (VideoDeviceCombo == null) return;
        string sig = Loc.ActiveLanguage + "|" + _settings.PreferredVideoDevice + "|" +
                     string.Join(";", _videoDevices.Select(v => $"{v.Path}|{v.Name}|{v.ModelName}|{v.IsDjiDevice}"));
        if (sig == _lastVideoComboSig && VideoDeviceCombo.Items.Count > 0) return;
        _lastVideoComboSig = sig;

        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        VideoDeviceCombo.Items.Clear();
        VideoDeviceCombo.Items.Add(new ComboBoxItem { Content = Loc.T("dev_auto_option"), Tag = "__auto__" });

        int sel = 0;
        for (int i = 0; i < _videoDevices.Count; i++)
        {
            var v = _videoDevices[i];
            string tag = v.IsDjiDevice ? $"[{v.ModelName}] " : "";
            string label = string.IsNullOrWhiteSpace(v.Name) ? v.Path : $"{tag}{v.Name}";
            VideoDeviceCombo.Items.Add(new ComboBoxItem { Content = label, Tag = v.Path });
            if (!string.IsNullOrEmpty(_settings.PreferredVideoDevice) &&
                (string.Equals(v.Name, _settings.PreferredVideoDevice, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(v.Path, _settings.PreferredVideoDevice, StringComparison.OrdinalIgnoreCase)))
            {
                sel = i + 1;
            }
        }
        if (_videoDevices.Count == 0)
        {
            VideoDeviceCombo.Items.Add(new ComboBoxItem { Content = Loc.T("dev_none_found"), Tag = "__none__", IsEnabled = false });
        }
        VideoDeviceCombo.SelectedIndex = sel;
        _suppressUiEvents = prevSuppress;
    }

    private void UpdateModelProfileNote()
    {
        if (ModelProfileNote == null) return;
        string effId = _settings.CameraProfileId;
        if (string.Equals(effId, CameraProfiles.AutoId, StringComparison.OrdinalIgnoreCase))
        {
            effId = _probeData?.Ok == true ? _probeData.ProfileId : CameraProfiles.DjiOtherId;
        }
        var p = CameraProfiles.GetById(effId);
        ModelProfileNote.Text = !string.IsNullOrEmpty(p.NotesKey) ? Loc.T(p.NotesKey) : "";
    }

    private void UpdateModelBadge()
    {
        if (ModelBadgeText == null) return;
        if (_connected && _probeData != null && _probeData.Ok)
        {
            var p = CameraProfiles.GetById(_probeData.ProfileId);
            ModelBadgeText.Text = p.BadgeText;
        }
        else if (!string.Equals(_settings.CameraProfileId, CameraProfiles.AutoId, StringComparison.OrdinalIgnoreCase))
        {
            var p = CameraProfiles.GetById(_settings.CameraProfileId);
            ModelBadgeText.Text = p.BadgeText;
        }
        else
        {
            ModelBadgeText.Text = Loc.T("badge_waiting");
        }
    }

    private CameraProfile GetActiveProfile()
    {
        if (_probeData != null && _probeData.Ok)
            return CameraProfiles.GetById(_probeData.ProfileId);
        if (!string.Equals(_settings.CameraProfileId, CameraProfiles.AutoId, StringComparison.OrdinalIgnoreCase))
            return CameraProfiles.GetById(_settings.CameraProfileId);
        return CameraProfiles.DjiOther;
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || LanguageCombo.SelectedItem is not ComboBoxItem ci || ci.Tag is not string code) return;
        if (string.Equals(code, _settings.Language, StringComparison.OrdinalIgnoreCase)) return;
        _settings.Language = code;
        _settings.Save();
        Loc.SetLanguage(code, notify: true);
    }

    private void OnModelProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || ModelProfileCombo.SelectedItem is not ComboBoxItem ci || ci.Tag is not string id) return;
        _settings.CameraProfileId = id;
        _settings.Save();

        if (_probeData != null && _probeData.Ok)
        {
            var eff = CameraProfiles.ResolveEffective(id, _probeData.Name, _probeData.Path);
            _probeData.ProfileId = eff.Id;
            _probeData.ModelName = eff.DisplayName;
            _probeData.ShortTag = eff.ShortTag;
            _probeData.ConnectionBadge = eff.ConnectionBadge;
            _probeData.FilePrefix = eff.FilePrefix;
            _probeData.Verification = eff.Verification;
            int w = _lastRawFrame?.Cols ?? _selectedRes.W;
            int h = _lastRawFrame?.Rows ?? _selectedRes.H;
            ApplyZoomCapForResolution(w, h);
        }
        UpdateModelBadge();
        UpdateModelProfileNote();
    }

    private void OnVideoDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || VideoDeviceCombo.SelectedItem is not ComboBoxItem ci || ci.Tag is not string tag) return;
        if (tag == "__none__") return;
        if (tag == "__auto__")
        {
            _settings.PreferredVideoDevice = "";
            _settings.Save();
            Bootstrap();
            return;
        }
        var chosen = _videoDevices.FirstOrDefault(v => string.Equals(v.Path, tag, StringComparison.OrdinalIgnoreCase));
        if (chosen != null)
        {
            _settings.PreferredVideoDevice = chosen.Name;
            _settings.Save();
            ConnectToDevice(chosen);
        }
    }

    private async void OnChangelogClick(object sender, RoutedEventArgs e)
    {
        if (Content.XamlRoot != null)
            await ChangelogDialog.ShowAsync(Content.XamlRoot);
    }

    private void ApplyLocalization()
    {
        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;

        Title = AppInfo.DisplayTitle;
        ToolTipService.SetToolTip(BtnMin, Loc.T("tip_min"));
        ToolTipService.SetToolTip(BtnMax, Loc.T("tip_max"));
        ToolTipService.SetToolTip(BtnClose, Loc.T("tip_close"));

        UpdateModelBadge();
        StatusPillText.Text = _connected ? Loc.T("status_connected") : Loc.T("status_disconnected");
        if (_wifi.IsConnected) UpdateWifiStatusPill(true);

        // Toolbar
        if (_formatTree.Count == 0) ResBtn.Content = Loc.T("res_placeholder");
        else UpdateResButtonText();
        ToolTipService.SetToolTip(ResBtn, Loc.T("tip_res"));
        ToolTipService.SetToolTip(FpsBtn, Loc.T("tip_fps"));
        ToolTipService.SetToolTip(CodecBtn, Loc.T("tip_codec"));
        TxtBtnReconnect.Text = Loc.T("btn_reconnect");
        ToolTipService.SetToolTip(BtnReconnect, Loc.T("tip_reconnect"));
        TxtBtnPip.Text = Loc.T("btn_pip");
        ToolTipService.SetToolTip(BtnPip, Loc.T("tip_pip"));
        TxtBtnPanel.Text = Loc.T("btn_panel");
        ToolTipService.SetToolTip(BtnTogglePanel, Loc.T("tip_panel"));

        // Scopes & Dock
        LblScopeHist.Text = Loc.T("scope_hist");
        LblScopeWave.Text = Loc.T("scope_wave");
        TxtDockRecenter.Text = Loc.T("dock_recenter");
        ToolTipService.SetToolTip(PillRecenter, Loc.T("tip_recenter"));
        TxtDockSelfie.Text = Loc.T("dock_selfie");
        ToolTipService.SetToolTip(PillFlip, Loc.T("tip_selfie"));
        TxtDockBox.Text = Loc.T("dock_box");
        ToolTipService.SetToolTip(PillBoxTrack, Loc.T("tip_box"));
        SyncTimerButton(_settings.Recording.SnapshotTimerSec);
        ToolTipService.SetToolTip(PillTimer, Loc.T("tip_timer"));
        ToolTipService.SetToolTip(BtnSnapshot, Loc.T("tip_snapshot"));
        ToolTipService.SetToolTip(BtnRecord, Loc.T("tip_record"));
        PillMuteText.Text = PillMute.IsChecked == true ? Loc.T("dock_mic_muted") : Loc.T("dock_mic_on");
        ToolTipService.SetToolTip(PillMute, Loc.T("tip_mute"));
        TxtDockVcam.Text = Loc.T("dock_vcam");
        ToolTipService.SetToolTip(PillVcam, Loc.T("tip_vcam"));
        PillMirrorText.Text = Loc.T("dock_mirror");
        TxtDockGrid.Text = Loc.T("dock_grid");
        ToolTipService.SetToolTip(PillGrid, Loc.T("tip_grid"));

        // Album Overlay & Banners
        TxtAlbumOvTitle.Text = Loc.T("alb_ov_title");
        TxtAlbumOvDesc.Text = Loc.T("alb_ov_desc");
        BtnAlbumOvFocus.Content = Loc.T("alb_ov_focus");
        BtnAlbumOvClose.Content = Loc.T("alb_ov_close");
        FfmpegMissingBanner.Title = Loc.T("ffmpeg_banner_title");
        FfmpegMissingBanner.Message = Loc.T("ffmpeg_banner_msg");

        // Tabs
        SelGimbal.Text = Loc.T("tab_gimbal");
        SelImage.Text = Loc.T("tab_image");
        SelTracking.Text = Loc.T("tab_tracking");
        SelOutput.Text = Loc.T("tab_output");
        SelWifi.Text = Loc.T("tab_wifi");
        SelSettings.Text = Loc.T("tab_settings");

        // Gimbal tab
        CoopBanner.Title = Loc.T("coop_banner_title");
        CoopBanner.Message = Loc.T("coop_banner_msg");
        SecJoystick.Text = Loc.T("sec_joystick");
        BadgeJoyCommon.Text = Loc.T("badge_common");
        JoystickPad.RefreshLocalization();
        UsbGimbalHint.Text = Loc.T("usb_gimbal_hint");
        BtnGRecenter.Content = Loc.T("btn_g_recenter");
        BtnGFlip.Content = Loc.T("btn_g_selfie");
        BtnGRoll0.Content = Loc.T("btn_g_roll0");
        BtnGZoom1.Content = Loc.T("btn_g_zoom1");
        SecAxes.Text = Loc.T("sec_axes");
        SlPan.SetTitle(Loc.T("sl_pan"));
        SlTilt.SetTitle(Loc.T("sl_tilt"));
        SlRoll.SetTitle(Loc.T("sl_roll"));
        SlZoom.SetTitle(Loc.T("sl_zoom"));
        SlSpeed.SetTitle(Loc.T("sl_speed"));
        LblDragInvert.Text = Loc.T("lbl_drag_invert");
        ChkInvertX.Content = Loc.T("btn_invert_h");
        ChkInvertY.Content = Loc.T("btn_invert_v");
        BtnInvertDrag.Content = Loc.T("btn_invert_grab");
        LblDragIndicator.Text = Loc.T("lbl_drag_indicator");
        SecPresets.Text = Loc.T("sec_presets");
        TxtSavePreset.Text = Loc.T("btn_save_preset");
        HintPresets.Text = Loc.T("hint_presets");
        RebuildPresetButtons();

        // Image tab
        SecColorLut.Text = Loc.T("sec_color_lut");
        ProfOff.Content = Loc.T("prof_off");
        ProfDlog.Content = Loc.T("prof_dlog");
        ProfHlg.Content = Loc.T("prof_hlg");
        ProfLut.Content = Loc.T("prof_lut");
        if (string.IsNullOrEmpty(_settings.Color.LutPath)) LutLabel.Text = Loc.T("lut_none");
        BtnLoadLut.Content = Loc.T("btn_load_lut");
        SlLutInt.SetTitle(Loc.T("sl_lut_int"));
        SecColorGrade.Text = Loc.T("sec_color_grade");
        BadgeColorGradeCommon.Text = Loc.T("badge_common");
        BtnResetColor.Content = Loc.T("btn_reset");
        SlEv.SetTitle(Loc.T("sl_ev"));
        SlBright.SetTitle(Loc.T("sl_bright"));
        SlContrast.SetTitle(Loc.T("sl_contrast"));
        SlSat.SetTitle(Loc.T("sl_sat"));
        SlGamma.SetTitle(Loc.T("sl_gamma"));
        SlTemp.SetTitle(Loc.T("sl_temp"));
        SlTint.SetTitle(Loc.T("sl_tint"));
        SlSharp.SetTitle(Loc.T("sl_sharp"));
        SecMonitor.Text = Loc.T("sec_monitor");
        LblGrid.Text = Loc.T("lbl_grid");
        LblZebra.Text = Loc.T("lbl_zebra");
        SlZebra.SetTitle(Loc.T("sl_zebra"));
        LblFalseColor.Text = Loc.T("lbl_false_color");
        LblPeaking.Text = Loc.T("lbl_peaking");
        ChkHist.Content = Loc.T("btn_hist");
        ChkWave.Content = Loc.T("btn_wave");
        ChkHud.Content = Loc.T("btn_hud");
        LblHudOptionsTitle.Text = Loc.T("hud_sec_title");
        LblHudStream.Text = Loc.T("hud_row_stream");
        LblHudMode.Text = Loc.T("hud_row_mode");
        LblHudCam.Text = Loc.T("hud_row_cam");
        LblHudGimbal.Text = Loc.T("hud_row_gimbal");
        LblHudBat.Text = Loc.T("hud_row_bat");
        LblHudSd.Text = Loc.T("hud_row_sd");
        LblHudTrack.Text = Loc.T("hud_row_track");
        InitHudPosCombo(HudPosStreamCombo, _settings.Monitor.HudPosStreamInfo);
        InitHudPosCombo(HudPosModeCombo, _settings.Monitor.HudPosModeSpec);
        InitHudPosCombo(HudPosCamParamsCombo, _settings.Monitor.HudPosCamParams);
        InitHudPosCombo(HudPosGimbalCombo, _settings.Monitor.HudPosGimbal);
        InitHudPosCombo(HudPosBatteryCombo, _settings.Monitor.HudPosBattery);
        InitHudPosCombo(HudPosStorageCombo, _settings.Monitor.HudPosStorage);
        InitHudPosCombo(HudPosTrackCombo, _settings.Monitor.HudPosTrack);
        SecTransform.Text = Loc.T("sec_transform");
        BtnMirrorH.Content = Loc.T("btn_mirror_h");
        BtnFlipV.Content = Loc.T("btn_flip_v");
        BtnRotate.Content = Loc.F("btn_rotate", _settings.Color.RotateDeg);

        // Tracking tab
        SecPcTrack.Text = Loc.T("sec_pc_track");
        if (!_settings.Tracking.Enabled) TrackStatusLbl.Text = Loc.T("track_idle");
        BtnBoxSelect.Content = Loc.T("btn_box_select");
        BtnTrackFace.Content = Loc.T("btn_lock_face");
        BtnStopTrack.Content = Loc.T("btn_stop");
        LblAlgo.Text = Loc.T("lbl_algo");
        SecFraming.Text = Loc.T("sec_framing");
        FrameLeft.Content = Loc.T("frame_left");
        FrameCenter.Content = Loc.T("frame_center");
        FrameRight.Content = Loc.T("frame_right");
        SlTargetY.SetTitle(Loc.T("sl_target_y"));
        SlHeadroom.SetTitle(Loc.T("sl_headroom"));
        SlTrackSens.SetTitle(Loc.T("sl_track_sens"));
        SlTrackDz.SetTitle(Loc.T("sl_track_dz"));
        LblAutoZoom.Text = Loc.T("lbl_auto_zoom");
        SecCoop.Text = Loc.T("sec_coop");
        DescCoop.Text = Loc.T("desc_coop");
        BtnCoopToggle.Content = _coopMode ? Loc.T("btn_coop_off") : Loc.T("btn_coop_on");
        BtnSyncPose.Content = Loc.T("btn_sync_pose");

        // Output tab
        SecAudio.Text = Loc.T("sec_audio");
        WifiOutputAudioNote.Text = Loc.T("wifi_out_audio_note");
        SlAudioVol.SetTitle(Loc.T("sl_audio_vol"));
        BtnAudioMute.Content = Loc.T("btn_mute");
        SecRecord.Text = Loc.T("sec_record");
        WifiOutputRecNote.Text = Loc.T("wifi_out_rec_note");
        BtnBrowseRec.Content = Loc.T("btn_browse");
        ToolTipService.SetToolTip(BtnOpenRec, Loc.T("tip_open_rec"));
        LblContainer.Text = Loc.T("lbl_container");
        SlBitrate.SetTitle(Loc.T("sl_bitrate"));
        LblRecColor.Text = Loc.T("lbl_rec_color");
        LblRecAudio.Text = Loc.T("lbl_rec_audio");
        SecSnapshot.Text = Loc.T("sec_snapshot");
        BtnBrowseSnap.Content = Loc.T("btn_browse");
        ToolTipService.SetToolTip(BtnOpenSnap, Loc.T("tip_open_snap"));
        LblSnapFmt.Text = Loc.T("lbl_snap_fmt");
        LblSnapTimer.Text = Loc.T("lbl_snap_timer");
        SecVcam.Text = Loc.T("sec_vcam");
        DescVcam.Text = Loc.T("desc_vcam");
        if (!ObsVirtualCamService.IsObsVirtualCamInstalled())
            BtnVcam.Content = Loc.T("btn_vcam_missing");
        else
            BtnVcam.Content = _vcam.IsActive ? Loc.T("btn_vcam_off") : Loc.T("btn_vcam_on");

        // Wi-Fi tab
        SecWifiConnect.Text = Loc.T("wifi_sec_connect");
        TxtWifiWizardDesc.Text = Loc.T("wifi_wizard_desc");
        BtnRecheckWireless.Content = Loc.T("wifi_recheck");
        TxtWifiStep1Title.Text = Loc.T("wifi_step1_title");
        BtnBleWake.Content = Loc.T("wifi_btn_wake");
        TxtWifiStep2Title.Text = Loc.T("wifi_step2_title");
        BtnBleJoinAp.Content = Loc.T("wifi_btn_join");
        BtnBleCopyPass.Content = Loc.T("wifi_btn_copy_pass");
        TxtWifiStep3Title.Text = Loc.T("wifi_step3_title");
        LblWifiLiveView.Text = Loc.T("wifi_opt_liveview");
        LblWifiUseVideo.Text = Loc.T("wifi_opt_usevideo");
        if (!_wifiConnectBusy) BtnWifiConnect.Content = Loc.T("wifi_btn_connect");
        BtnWifiDisconnect.Content = Loc.T("wifi_btn_disconnect");
        TxtWifiStep3Note.Text = Loc.T("wifi_step3_note");
        TxtWifiAdvParams.Text = Loc.T("wifi_adv_params");

        SecWifiMode.Text = Loc.T("wifi_sec_mode");
        LblWifiModeGroup.Text = Loc.T("wifi_lbl_mode");
        BtnWifiModeVideo.Content = Loc.T("wifi_mode_video");
        BtnWifiModePhoto.Content = Loc.T("wifi_mode_photo");
        BtnWifiModeSlowMo.Content = Loc.T("wifi_mode_slowmo");
        BtnWifiModeLowLight.Content = Loc.T("wifi_mode_lowlight");
        BtnWifiModeTimelapse.Content = Loc.T("wifi_mode_timelapse");
        BtnWifiModeHyperlapse.Content = Loc.T("wifi_mode_hyperlapse");
        BtnWifiModeMotionlapse.Content = Loc.T("wifi_mode_motionlapse");
        BtnWifiModePano.Content = Loc.T("wifi_mode_pano");
        LblPhotoAspect.Text = Loc.T("wifi_lbl_aspect");
        LblPhotoFmt.Text = Loc.T("wifi_lbl_format");
        TxtLapseVid.Text = Loc.T("wifi_lapse_vid");
        TxtLapseJpeg.Text = Loc.T("wifi_lapse_jpeg");
        TxtLapseRaw.Text = Loc.T("wifi_lapse_raw");
        TxtHyperlapseHint.Text = Loc.T("wifi_readonly_hint");
        BtnMotLR.Content = Loc.T("wifi_dir_lr");
        BtnMotRL.Content = Loc.T("wifi_dir_rl");
        BtnMotCustom.Content = Loc.T("wifi_dir_custom");
        LblPanoType.Text = Loc.T("wifi_lbl_type");
        LblPanoFmt.Text = Loc.T("wifi_lbl_format");
        TxtPanoHint.Text = Loc.T("wifi_pano_ro_hint");
        TxtWifiOpenAlbum.Text = Loc.T("wifi_open_album");

        SecWifiCam.Text = Loc.T("wifi_sec_cam");
        WifiCamConnBadge.Text = Loc.T(_wifi.IsConnected ? "wifi_badge_connected" : "wifi_badge_disconnected");
        LblWifiProToggle.Text = Loc.T("wifi_pro_toggle");
        LblWifiGrpExpWb.Text = Loc.T("wifi_grp_exp_wb");
        BtnWifiExpAuto.Content = Loc.T("wifi_exp_auto");
        BtnWifiExpManual.Content = Loc.T("wifi_exp_manual");
        LblWifiIsoMax.Text = Loc.T("wifi_lbl_iso_max");
        LblWifiShutter.Text = Loc.T("wifi_lbl_shutter");
        LblWifiWb.Text = Loc.T("wifi_lbl_wb");
        LblWifiGrpColor.Text = Loc.T("wifi_grp_color");
        LblWifiGrpFocus.Text = Loc.T("wifi_grp_focus");
        BtnWifiShowcase.Content = Loc.T("wifi_showcase");
        LblWifiGrpCodec.Text = Loc.T("wifi_grp_codec");
        LblWifiGrpAudio.Text = Loc.T("wifi_grp_audio");
        BtnWifiAudioMono.Content = Loc.T("wifi_audio_mono");
        BtnWifiAudioStereo.Content = Loc.T("wifi_audio_stereo");

        SecWifiTrack.Text = Loc.T("wifi_sec_track");
        ChkWifiBoxActiveTrack.Content = Loc.T("wifi_box_active");
        LblWifiTrackMode.Text = Loc.T("wifi_lbl_track_mode");
        var prevTrackIdx = WifiTrackModeCombo.SelectedIndex;
        if (WifiTrackModeCombo.Items.Count == 3)
        {
            if (WifiTrackModeCombo.Items[0] is ComboBoxItem tm0) tm0.Content = Loc.T("wifi_track_smart");
            if (WifiTrackModeCombo.Items[1] is ComboBoxItem tm1) tm1.Content = Loc.T("wifi_track_face");
            if (WifiTrackModeCombo.Items[2] is ComboBoxItem tm2) tm2.Content = Loc.T("wifi_track_smart_alt");
        }
        else
        {
            WifiTrackModeCombo.Items.Clear();
            WifiTrackModeCombo.Items.Add(new ComboBoxItem { Content = Loc.T("wifi_track_smart"), Tag = (byte)0x00 });
            WifiTrackModeCombo.Items.Add(new ComboBoxItem { Content = Loc.T("wifi_track_face"), Tag = (byte)0x01 });
            WifiTrackModeCombo.Items.Add(new ComboBoxItem { Content = Loc.T("wifi_track_smart_alt"), Tag = (byte)0x02 });
            WifiTrackModeCombo.SelectedIndex = Math.Clamp(prevTrackIdx, 0, 2);
        }
        BtnWifiBoxSelect.Content = Loc.T("btn_box_select");
        BtnWifiStopTrack.Content = Loc.T("wifi_btn_stop_track");

        SecWifiGimbal.Text = Loc.T("wifi_sec_gimbal");
        BtnWifiGimbalLock.Content = Loc.T("wifi_gimbal_lock");
        BtnWifiGimbalFollow.Content = Loc.T("wifi_gimbal_follow");
        LblWifiZoom.Text = Loc.T("wifi_lbl_zoom");

        // Settings tab
        SecModelDevice.Text = Loc.T("sec_model_device");
        UsbModelDeviceHint.Text = Loc.T("usb_model_hint");
        LblTargetModel.Text = Loc.T("lbl_target_model");
        LblVideoDev.Text = Loc.T("lbl_video_dev");
        ToolTipService.SetToolTip(BtnRefreshDevices, Loc.T("btn_refresh"));
        SecDiag.Text = Loc.T("sec_diag");
        BtnWifiCopyLog.Content = Loc.T("wifi_btn_copy_log");
        BtnWifiRestartLv.Content = Loc.T("wifi_btn_restart_lv");
        TxtWifiExpRaw.Text = Loc.T("wifi_exp_raw");
        WifiLogBox.PlaceholderText = Loc.T("wifi_log_placeholder");
        RawPayloadBox.Header = Loc.T("wifi_raw_payload_hdr");
        BtnWifiSendRaw.Content = Loc.T("wifi_btn_send_raw");
        LblCaps.Text = Loc.T("lbl_caps");
        TxtBtnCaps.Text = Loc.T("btn_view");
        LblRescan.Text = Loc.T("lbl_rescan");
        TxtBtnScan.Text = Loc.T("btn_scan");
        LblCfgDir.Text = Loc.T("lbl_cfg_dir");
        TxtBtnOpenCfg.Text = Loc.T("btn_open");
        SecGeneral.Text = Loc.T("sec_general");
        LblLanguage.Text = Loc.T("lbl_language");
        LblResetAll.Text = Loc.T("lbl_reset_all");
        BtnResetAll.Content = Loc.T("btn_reset");
        SettingsAboutSub.Text = Loc.F("settings_about_sub", AppInfo.Version, AppInfo.Author);
        BtnAbout.Content = Loc.T("btn_about");

        // Re-localize ComboBox items while preserving selection
        RefillCombo(GridCombo, GridModes.Select(g => Loc.T(g.LocKey)).ToList(), Math.Max(0, Array.FindIndex(GridModes, g => g.Key == _settings.Monitor.GridMode)));
        RefillCombo(PeakingColorCombo, new[] { Loc.T("peak_red"), Loc.T("peak_green"), Loc.T("peak_cyan") },
            _settings.Monitor.PeakingColor switch { "green" => 1, "cyan" => 2, _ => 0 });
        RefillCombo(AlgoCombo, new[] { Loc.T("algo_csrt"), Loc.T("algo_kcf") }, _settings.Tracking.Algorithm == "kcf" ? 1 : 0);
        RefillCombo(RecContainerCombo, new[] { Loc.T("rec_mp4"), Loc.T("rec_mkv") }, _settings.Recording.Container == "mkv" ? 1 : 0);
        RefillCombo(SnapFmtCombo, new[] { Loc.T("snap_png"), Loc.T("snap_jpg") }, _settings.Recording.SnapshotFormat == "jpg" ? 1 : 0);
        RefillCombo(SnapTimerCombo, new[] { Loc.T("timer_0"), Loc.T("timer_3"), Loc.T("timer_5"), Loc.T("timer_10") },
            _settings.Recording.SnapshotTimerSec switch { 3 => 1, 5 => 2, 10 => 3, _ => 0 });

        PopulateModelProfileCombo();
        PopulateVideoDeviceCombo();
        PopulateLanguageCombo();

        // Canvas, PiP, Footer
        CanvasView.SetPlaceholder(Loc.T("canvas_placeholder"));
        _pip?.RefreshLocalization();
        FooterShortcuts.Text = Loc.T("footer_shortcuts");
        if (_formatTree.Count > 0) RebuildResFlyoutLocalization();
        UpdateConnectionStepHighlights();
        UpdateProtocolControlStates();

        _suppressUiEvents = prevSuppress;
    }

    private static void RefillCombo(ComboBox combo, IEnumerable<string> labels, int selectedIndex)
    {
        var list = labels as IList<string> ?? labels.ToList();
        if (combo.Items.Count == list.Count)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem existing)
                    existing.Content = list[i];
                else
                    combo.Items[i] = new ComboBoxItem { Content = list[i] };
            }
        }
        else
        {
            combo.Items.Clear();
            foreach (var l in list) combo.Items.Add(new ComboBoxItem { Content = l });
        }
        if (combo.Items.Count > 0)
        {
            int target = Math.Clamp(selectedIndex, 0, combo.Items.Count - 1);
            if (combo.SelectedIndex != target) combo.SelectedIndex = target;
        }
    }

    private void RebuildResFlyoutLocalization()
    {
        var items = ResFlyout.Items.OfType<ToggleMenuFlyoutItem>().ToList();
        var landscape = _formatTree.Keys.Where(k => k.W >= k.H).OrderByDescending(k => k.W * k.H).ToList();
        var portrait = _formatTree.Keys.Where(k => k.H > k.W).OrderByDescending(k => k.W * k.H).ToList();
        var ordered = landscape.Select(k => (k.W, k.H, Vert: false)).Concat(portrait.Select(k => (k.W, k.H, Vert: true))).ToList();
        for (int i = 0; i < Math.Min(items.Count, ordered.Count); i++)
        {
            var o = ordered[i];
            items[i].Text = FormatResItemText(o.W, o.H, o.Vert);
            items[i].IsChecked = (o.W, o.H) == _selectedRes;
        }
        UpdateResButtonText();
    }
}
