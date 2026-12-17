using CommunityToolkit.Mvvm.ComponentModel;
using OpenQCY_Desktop.Protocol;

namespace OpenQCY_Desktop.ViewModels;

public partial class EqualizerBandViewModel : ObservableObject
{
    // Index = filter type sent to the N65. Type 05 only appears in the factory presets.
    private static readonly string[] CanonicalFilterTypeNames =
        ["High-pass", "Low-pass", "Peak", "High shelf", "Low shelf", "Factory shelf"];

    private readonly UiStrings _text;
    private bool _isRefreshingLanguage;
    private byte _filterTypeIndex;

    public EqualizerBandViewModel(int number, QcyEqualizerBand band, UiStrings text)
    {
        _text = text;
        Number = number;
        Frequency = band.Frequency;
        Gain = band.Gain;
        Q = band.Q;
        _filterTypeIndex = Math.Min(band.Type, (byte)(CanonicalFilterTypeNames.Length - 1));
        FilterTypes = BuildFilterTypes();
        FilterType = FilterTypes[_filterTypeIndex];
    }

    public event EventHandler? Changed;

    public int Number { get; }

    public string Title => _text.BandTitle(Number);

    [ObservableProperty]
    public partial IReadOnlyList<string> FilterTypes { get; set; }

    [ObservableProperty]
    public partial double Frequency { get; set; }

    [ObservableProperty]
    public partial double Gain { get; set; }

    [ObservableProperty]
    public partial double Q { get; set; }

    [ObservableProperty]
    public partial string FilterType { get; set; }

    public string GainDisplay => $"{Gain:+0.0;-0.0;0.0} dB";

    public void RefreshLanguage()
    {
        _isRefreshingLanguage = true;
        try
        {
            OnPropertyChanged(nameof(Title));
            FilterTypes = BuildFilterTypes();
            FilterType = FilterTypes[_filterTypeIndex];
        }
        finally
        {
            _isRefreshingLanguage = false;
        }
    }

    public QcyEqualizerBand ToBand() => QcyN65Equalizer.Clamp(new QcyEqualizerBand(
        (ushort)Math.Clamp(Math.Round(Frequency), 0, ushort.MaxValue),
        Gain,
        Q,
        _filterTypeIndex));

    partial void OnFrequencyChanged(double oldValue, double newValue)
    {
        // A cleared NumberBox reports NaN; keep the previous frequency instead.
        if (double.IsNaN(newValue))
        {
            Frequency = oldValue;
            return;
        }

        if (!_isRefreshingLanguage)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnGainChanged(double value)
    {
        OnPropertyChanged(nameof(GainDisplay));
        if (!_isRefreshingLanguage)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnQChanged(double oldValue, double newValue)
    {
        if (double.IsNaN(newValue))
        {
            Q = oldValue;
            return;
        }

        if (!_isRefreshingLanguage)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnFilterTypeChanged(string value)
    {
        if (_isRefreshingLanguage || string.IsNullOrEmpty(value))
        {
            return;
        }

        for (var index = 0; index < FilterTypes.Count; index++)
        {
            if (FilterTypes[index] == value)
            {
                _filterTypeIndex = (byte)index;
                break;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private string[] BuildFilterTypes() =>
        CanonicalFilterTypeNames.Select(_text.FilterTypeLabel).ToArray();
}
