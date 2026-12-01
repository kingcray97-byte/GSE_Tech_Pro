using GseTechPro.App.ViewModels;

namespace GseTechPro.App.Services;

/// <summary>
/// Text for the scope toolbar's sample-rate tile. Some scopes pick their own rate from the timebase (the Hantek
/// 6074BE locks its ADC rate to the timebase and ignores the requested rate), so the requested rate is not always
/// what a capture uses. Pure logic (no UI).
/// </summary>
public static class ScopeSampleRateLabel
{
    /// <summary>Shown before the first capture on a scope that sets its own rate.</summary>
    public const string Auto = "Auto";

    /// <param name="requestedHz">The rate the app asks for.</param>
    /// <param name="lastCaptureHz">The rate the last capture actually used with the current settings, or <c>null</c>
    /// when nothing was captured since the timebase, rate or device last changed.</param>
    /// <param name="deviceSetsRate">True when the connected scope chooses its own rate.</param>
    public static string For(double requestedHz, double? lastCaptureHz, bool deviceSetsRate)
    {
        if (lastCaptureHz is double actual && double.IsFinite(actual) && actual > 0)
            return SavedWaveformRowViewModel.FormatSampleRate(actual);
        return deviceSetsRate ? Auto : SavedWaveformRowViewModel.FormatSampleRate(requestedHz);
    }
}
