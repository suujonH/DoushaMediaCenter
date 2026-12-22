using Avalonia.Media;
using Material.Icons;
using Material.Icons.Avalonia;

namespace DoushaMediaCenter.Controls;

/// <summary>The icons of the program: Material Design Icons, all on a 24×24 canvas, so equal sizes look equal.</summary>
public static class Icons
{
    /// <summary>In the text color of where it stands, unless a brush is given.</summary>
    public static MaterialIcon Of(MaterialIconKind kind, double size = 16, IBrush? foreground = null)
    {
        var icon = new MaterialIcon { Kind = kind, IconSize = size };
        if (foreground != null)
            icon.Foreground = foreground;
        return icon;
    }

    /// <summary>The outline to fill, for controls that draw an icon as part of something else.</summary>
    public static Geometry PathOf(MaterialIconKind kind) => Geometry.Parse(MaterialIconDataProvider.GetData(kind));
}
