using System.Globalization;

namespace HardwareTest.OpenTap.Plugins.Basic;

/// Reads one cell of a published result table. The bench checks and the recording share it, so both see the same number.
public static class ResultCell
{
    /// A blank cell, or text that is not a number, is a missing number (NaN), which every check refuses. Convert alone would read a blank cell as zero.
    /// Text is read in the language of the station, as before: "1,5" is 1.5 on a German station and 15 on an English one. A step should publish numbers, not text.
    public static double Number(object? raw) => TryNumber(raw, out var value) ? value : double.NaN;

    /// False when the cell holds something that is not a number. A blank cell is only a missing number.
    public static bool TryNumber(object? raw, out double value)
    {
        value = double.NaN;
        if (raw is null or DBNull) return true;
        try { value = Convert.ToDouble(raw, CultureInfo.CurrentCulture); }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException) { return false; }
        return true;
    }
}
