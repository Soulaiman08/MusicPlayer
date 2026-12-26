using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicPlayer.Audio;
using MusicPlayer.DSP;
using MusicPlayer.Database;
using MusicPlayer.Services;

namespace MusicPlayer.ViewModels;

/// <summary>
/// Platform-agnostic Equalizer & DSP ViewModel managing the 10-band EQ, presets,
/// bass boost, virtualizer, reverb, loudness, and sound effects.
/// </summary>
public partial class EqualizerViewModel : ViewModelBase, IDisposable
{
    private readonly PlaybackService _playback;
    private readonly DatabaseService _db;
    private readonly SettingsService _settings;
    private readonly Action<string, int>? _showStatus;

    private bool _isApplyingEqPreset;
    private string? _lastAppliedEqPresetName;
    private readonly object _eqSaveLock = new();
    private readonly float[] _pendingBandSaves = new float[10];
    private readonly bool[] _bandSavePending = new bool[10];
    private Timer? _eqSaveTimer;

    [ObservableProperty] private EqPreset _currentEqPreset = EqPreset.Presets[0];
    [ObservableProperty] private bool _eqEnabled;
    [ObservableProperty] private float _preampDb;
    [ObservableProperty] private float _band0;
    [ObservableProperty] private float _band1;
    [ObservableProperty] private float _band2;
    [ObservableProperty] private float _band3;
    [ObservableProperty] private float _band4;
    [ObservableProperty] private float _band5;
    [ObservableProperty] private float _band6;
    [ObservableProperty] private float _band7;
    [ObservableProperty] private float _band8;
    [ObservableProperty] private float _band9;

    [ObservableProperty] private bool _bassBoostEnabled;
    [ObservableProperty] private float _bassBoostStrength;
    [ObservableProperty] private bool _virtualizerEnabled;
    [ObservableProperty] private float _virtualizerStrength;
    [ObservableProperty] private bool _reverbEnabled;
    [ObservableProperty] private ReverbPreset _reverbPreset;
    [ObservableProperty] private bool _loudnessEnabled;
    [ObservableProperty] private float _loudnessGain;
    [ObservableProperty] private int _currentSoundEffect = -1;
    [ObservableProperty] private bool _isMagicSoundOn;

    public ObservableCollection<EqPreset> EqPresets { get; } = new();

    public EqualizerViewModel(PlaybackService playback, DatabaseService db, SettingsService settings, Action<string, int>? showStatus = null)
    {
        _playback = playback;
        _db = db;
        _settings = settings;
        _showStatus = showStatus;

        foreach (var preset in EqPreset.Presets)
            EqPresets.Add(preset);

        LoadFromSettings();
    }

    public void LoadFromSettings()
    {
        _isApplyingEqPreset = true;
        try
        {
            EqEnabled = _settings.EqualizerEnabled;
            float.TryParse(_db.GetSetting("pref_eq_preamp", "0"), NumberStyles.Float, CultureInfo.InvariantCulture, out var preamp);
            PreampDb = Math.Clamp(preamp, -12f, 12f);
            BassBoostEnabled = _settings.BassBoostEnabled;
            BassBoostStrength = _settings.BassBoostStrength;
            VirtualizerEnabled = _settings.VirtualizerEnabled;
            VirtualizerStrength = _settings.VirtualizerStrength;
            CurrentSoundEffect = _settings.SoundEffect;

            if (bool.TryParse(_db.GetSetting("pref_reverb_enabled", "False"), out var revEn))
                ReverbEnabled = revEn;
            if (int.TryParse(_db.GetSetting("pref_reverb_preset", "0"), out var revPre))
                ReverbPreset = (ReverbPreset)revPre;
            if (bool.TryParse(_db.GetSetting("pref_loudness_enabled", "False"), out var loudEn))
                LoudnessEnabled = loudEn;
            if (float.TryParse(_db.GetSetting("pref_loudness_gain", "0"), NumberStyles.Float, CultureInfo.InvariantCulture, out var loudGain))
                LoudnessGain = loudGain;

            string presetName = _db.GetSetting("pref_eq_preset", "Normal");
            var preset = EqPresets.FirstOrDefault(p => p.Name == presetName)
                         ?? EqPresets.FirstOrDefault(p => p.Name == "Normal")
                         ?? EqPresets[0];
            CurrentEqPreset = preset;

            if (preset.Name == "Custom")
            {
                float[] gains = new float[10];
                for (int i = 0; i < 10; i++)
                {
                    var s = _db.GetSetting($"pref_eq_band_{i}", "0");
                    float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out gains[i]);
                    gains[i] = Math.Clamp(gains[i], -15f, 15f);
                }
                ApplyBandsInternal(gains);
            }
            else
            {
                ApplyBandsInternal(preset.BandGains);
            }
        }
        finally
        {
            _isApplyingEqPreset = false;
        }
    }

    [RelayCommand]
    private void SelectEqPreset(EqPreset? preset)
    {
        if (preset != null)
            CurrentEqPreset = preset;
    }

    [RelayCommand]
    public void ResetEqualizer()
    {
        _isApplyingEqPreset = true;
        try
        {
            float[] flat = new float[10];
            ApplyBandsInternal(flat);
            _playback.Engine.ResetEqualizer();

            for (int i = 0; i < 10; i++)
                _db.SetSetting($"pref_eq_band_{i}", "0");

            var normal = EqPresets.FirstOrDefault(p => p.Name == "Normal") ?? EqPresets.FirstOrDefault(p => p.Name == "Flat");
            if (normal != null)
            {
                CurrentEqPreset = normal;
                _db.SetSetting("pref_eq_preset", normal.Name);
            }
        }
        finally
        {
            _isApplyingEqPreset = false;
        }
    }

    partial void OnCurrentEqPresetChanged(EqPreset value)
    {
        if (value == null || _isApplyingEqPreset) return;
        // Selection guard: re-selecting the already-applied preset is a
        // no-op — no re-apply and no duplicate "Preset applied" toast.
        if (string.Equals(value.Name, _lastAppliedEqPresetName, StringComparison.Ordinal)) return;
        _lastAppliedEqPresetName = value.Name;

        _isApplyingEqPreset = true;
        try
        {
            if (value.Name == "Custom")
            {
                float[] gains = new float[10];
                for (int i = 0; i < 10; i++)
                {
                    var s = _db.GetSetting($"pref_eq_band_{i}", "0");
                    float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out gains[i]);
                    gains[i] = Math.Clamp(gains[i], -15f, 15f);
                }
                ApplyBandsInternal(gains);
            }
            else
            {
                ApplyBandsInternal(value.BandGains);
            }
            _db.SetSetting("pref_eq_preset", value.Name);
            _showStatus?.Invoke("Preset applied", 2400);
        }
        finally
        {
            _isApplyingEqPreset = false;
        }
    }

    private void ApplyBandsInternal(float[] gains)
    {
        if (gains == null || gains.Length < 10) return;
        Band0 = gains[0];
        Band1 = gains[1];
        Band2 = gains[2];
        Band3 = gains[3];
        Band4 = gains[4];
        Band5 = gains[5];
        Band6 = gains[6];
        Band7 = gains[7];
        Band8 = gains[8];
        Band9 = gains[9];
        _playback.Engine.SetAllBands(gains);
    }

    private void HandleBandChange(int band, float value)
    {
        _playback.Engine.SetBandGain(band, value);
        if (_isApplyingEqPreset) return;

        lock (_eqSaveLock)
        {
            _pendingBandSaves[band] = value;
            _bandSavePending[band] = true;
            _eqSaveTimer?.Dispose();
            _eqSaveTimer = new Timer(_ => FlushPendingBandSaves(), null, 250, Timeout.Infinite);
        }

        if (CurrentEqPreset?.Name != "Custom")
        {
            var custom = EqPresets.FirstOrDefault(p => p.Name == "Custom");
            if (custom != null)
            {
                _isApplyingEqPreset = true;
                try { CurrentEqPreset = custom; }
                finally { _isApplyingEqPreset = false; }
                _db.SetSetting("pref_eq_preset", "Custom");
            }
        }
    }

    private void FlushPendingBandSaves()
    {
        lock (_eqSaveLock)
        {
            for (int i = 0; i < 10; i++)
            {
                if (_bandSavePending[i])
                {
                    _db.SetSetting($"pref_eq_band_{i}", _pendingBandSaves[i].ToString(CultureInfo.InvariantCulture));
                    _bandSavePending[i] = false;
                }
            }
        }
    }

    partial void OnEqEnabledChanged(bool value)
    {
        _playback.Engine.EqualizerEnabled = value;
        _settings.EqualizerEnabled = value;
    }

    partial void OnPreampDbChanged(float value)
    {
        value = Math.Clamp(value, -12f, 12f);
        _playback.Engine.PreampDb = value;
        _db.SetSetting("pref_eq_preamp", value.ToString(CultureInfo.InvariantCulture));
    }

    partial void OnBand0Changed(float value) => HandleBandChange(0, value);
    partial void OnBand1Changed(float value) => HandleBandChange(1, value);
    partial void OnBand2Changed(float value) => HandleBandChange(2, value);
    partial void OnBand3Changed(float value) => HandleBandChange(3, value);
    partial void OnBand4Changed(float value) => HandleBandChange(4, value);
    partial void OnBand5Changed(float value) => HandleBandChange(5, value);
    partial void OnBand6Changed(float value) => HandleBandChange(6, value);
    partial void OnBand7Changed(float value) => HandleBandChange(7, value);
    partial void OnBand8Changed(float value) => HandleBandChange(8, value);
    partial void OnBand9Changed(float value) => HandleBandChange(9, value);

    partial void OnBassBoostStrengthChanged(float value)
    {
        _playback.Engine.BassBoostStrength = value;
        _settings.BassBoostStrength = value;
    }

    partial void OnBassBoostEnabledChanged(bool value)
    {
        _playback.Engine.BassBoostEnabled = value;
        _settings.BassBoostEnabled = value;
    }

    partial void OnVirtualizerStrengthChanged(float value)
    {
        _playback.Engine.VirtualizerStrength = value;
        _settings.VirtualizerStrength = value;
    }

    partial void OnVirtualizerEnabledChanged(bool value)
    {
        _playback.Engine.VirtualizerEnabled = value;
        _settings.VirtualizerEnabled = value;
    }

    partial void OnReverbPresetChanged(ReverbPreset value)
    {
        _playback.Engine.ReverbPreset = value;
        _db.SetSetting("pref_reverb_preset", ((int)value).ToString());
    }

    partial void OnReverbEnabledChanged(bool value)
    {
        _playback.Engine.ReverbEnabled = value;
        _db.SetSetting("pref_reverb_enabled", value.ToString());
    }

    partial void OnLoudnessEnabledChanged(bool value)
    {
        _playback.Engine.LoudnessEnabled = value;
        _db.SetSetting("pref_loudness_enabled", value.ToString());
    }

    partial void OnLoudnessGainChanged(float value)
    {
        _playback.Engine.LoudnessGain = value;
        _db.SetSetting("pref_loudness_gain", value.ToString(CultureInfo.InvariantCulture));
    }

    partial void OnCurrentSoundEffectChanged(int value)
    {
        _playback.Engine.ActiveSoundEffect = (SoundEffectType)value;
        _settings.SoundEffect = value;
        IsMagicSoundOn = value == 4;
        if (!_isApplyingEqPreset)
            _showStatus?.Invoke("Preset applied", 2400);
    }

    partial void OnIsMagicSoundOnChanged(bool value)
    {
        if (value && CurrentSoundEffect != 4)
            CurrentSoundEffect = 4;
        else if (!value && CurrentSoundEffect == 4)
            CurrentSoundEffect = -1;
    }

    public void Dispose()
    {
        FlushPendingBandSaves();
        _eqSaveTimer?.Dispose();
    }
}
