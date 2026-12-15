using System.Globalization;
using Avalonia.Controls;
using Avalonia.Threading;

namespace DoushaMediaCenter.Controls;

/// <summary>Makes a number box jump to its maximum as soon as a larger number is typed.</summary>
public static class NumberLimit
{
    public static NumericUpDown CapWhileTyping(this NumericUpDown box)
    {
        box.ClipValueToMinMax = true; // too small (still being typed) is raised to the minimum on leaving the box
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property != NumericUpDown.TextProperty || !IsOver(box.Text, box.Maximum))
                return;
            // Not inside the change itself: the box is still syncing its text and value.
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsOver(box.Text, box.Maximum))
                    return;
                box.Value = box.Maximum;
                box.Text = box.Maximum.ToString(box.FormatString, CultureInfo.CurrentCulture);
            });
        };
        return box;
    }

    /// <summary>Also true for numbers too long for a decimal.</summary>
    internal static bool IsOver(string? text, decimal maximum) =>
        double.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var value) && value > (double)maximum;
}
