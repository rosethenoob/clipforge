namespace ClipForge.Core.Media;

/// <summary>Sound levels for the meters in Settings.</summary>
public static class MeterLevel
{
    /// <summary>
    /// A level measured at the saved volume, as it would be with the slider where it is now. The engine measures after
    /// the saved volume, so a slider moved since then shifts the sound by the ratio between the two, and the meter can
    /// show that before Save. A saved volume of 0 leaves nothing to measure, so the level stays as measured.
    /// </summary>
    /// <param name="savedFraction">The saved volume, 1 = 100%.</param>
    /// <param name="sliderPercent">The slider, 100 = 100%.</param>
    public static double AtSlider(double measuredDb, double savedFraction, double sliderPercent)
    {
        if (savedFraction <= 0)
            return measuredDb;
        var now = sliderPercent / 100;
        return now <= 0 ? double.NegativeInfinity : measuredDb + 20 * Math.Log10(now / savedFraction);
    }
}
