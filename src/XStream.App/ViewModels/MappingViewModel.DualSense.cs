using CommunityToolkit.Mvvm.ComponentModel;
using XStream.Core.Input;

namespace XStream.App.ViewModels;

/// <summary>
/// The Mapping page's "DualSense" card: adaptive triggers, trigger rumble and resistance, haptics, the lightbar, the
/// touchpad as a mouse on PCs and the mute button. One set for every game, saved at once. Always shown (a DualSense
/// may be plugged in later, and DualShock 4s use the lightbar and touchpad settings too).
/// </summary>
public sealed partial class MappingViewModel
{
    private bool _loadingDs;

    [ObservableProperty] public partial bool DsAdaptiveTriggers { get; set; } = true;
    [ObservableProperty] public partial bool DsTriggerRumble { get; set; }
    [ObservableProperty] public partial bool DsTriggerResistance { get; set; }
    [ObservableProperty] public partial bool DsHaptics { get; set; } = true;
    [ObservableProperty] public partial int DsLightbarIndex { get; set; }
    [ObservableProperty] public partial bool DsTouchpadMouse { get; set; } = true;
    [ObservableProperty] public partial bool DsMicrophone { get; set; } = true;

    public string[] DsLightbarNames { get; } = ["The game's colour", "Vexel green", "Off"];
    private static readonly DualSenseLightbar[] DsLightbars = [DualSenseLightbar.GameColour, DualSenseLightbar.VexelGreen, DualSenseLightbar.Off];

    private void InitDualSense()
    {
        LoadDualSense();
        _store.Changed += _ => { if (!_saving) LoadDualSense(); };
    }

    private void LoadDualSense()
    {
        var d = _store.Current.DualSense ?? new DualSenseSettings();
        _loadingDs = true;
        try
        {
            DsAdaptiveTriggers = d.AdaptiveTriggers;
            DsTriggerRumble = d.TriggerRumble;
            DsTriggerResistance = d.TriggerResistance;
            DsHaptics = d.Haptics;
            DsLightbarIndex = Math.Max(0, Array.IndexOf(DsLightbars, d.Lightbar));
            DsTouchpadMouse = d.TouchpadMouse;
            DsMicrophone = d.Microphone;
        }
        finally { _loadingDs = false; }
    }

    private void SaveDualSense()
    {
        if (_loadingDs) return;
        var d = new DualSenseSettings
        {
            AdaptiveTriggers = DsAdaptiveTriggers, TriggerRumble = DsTriggerRumble, TriggerResistance = DsTriggerResistance,
            Haptics = DsHaptics, Lightbar = DsLightbars[Math.Clamp(DsLightbarIndex, 0, DsLightbars.Length - 1)],
            TouchpadMouse = DsTouchpadMouse, Microphone = DsMicrophone,
        };
        Save(s => s with { DualSense = d });
    }

    partial void OnDsAdaptiveTriggersChanged(bool value) => SaveDualSense();
    partial void OnDsTriggerRumbleChanged(bool value) => SaveDualSense();
    partial void OnDsTriggerResistanceChanged(bool value) => SaveDualSense();
    partial void OnDsHapticsChanged(bool value) => SaveDualSense();
    partial void OnDsLightbarIndexChanged(int value) => SaveDualSense();
    partial void OnDsTouchpadMouseChanged(bool value) => SaveDualSense();
    partial void OnDsMicrophoneChanged(bool value) => SaveDualSense();
}
