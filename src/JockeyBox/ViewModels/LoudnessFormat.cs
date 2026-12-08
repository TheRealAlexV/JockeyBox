using System.Globalization;

namespace JockeyBox.ViewModels;

/// <summary>
/// One spelling for a measured loudness value, shared by the Diagnostics window and the
/// channel strip.
///
/// <para><b>Why a shared type.</b> The strip shows the same numbers as Diagnostics, at a
/// fraction of the size. Two formatters would drift - one decimal in one place, two in the
/// other - and the same reading would not look like the same reading. Every value is one
/// decimal and every unit is spelled out here.</para>
///
/// <para><b>n/a is not zero.</b> A measure with no history is <see cref="double.NaN"/>
/// (see <c>AnalysisSnapshot</c>), and it renders as "n/a". Printing 0.0 would claim a
/// measurement nobody took.</para>
/// </summary>
internal static class LoudnessFormat
{
    /// <summary>What a value that has not been measured reads as.</summary>
    public const string Missing = "n/a";

    /// <summary>"-23.0 LUFS", or "n/a" when the measure is <see cref="double.NaN"/>.</summary>
    public static string WithUnit(double value, string unit) =>
        double.IsNaN(value) ? Missing : Number(value) + " " + unit;

    /// <summary>"-23.0", or "n/a" when the measure is <see cref="double.NaN"/>.</summary>
    public static string Number(double value) =>
        double.IsNaN(value) ? Missing : value.ToString("0.0", CultureInfo.InvariantCulture);

    public static bool IsNumber(double value) => !double.IsNaN(value);
}
