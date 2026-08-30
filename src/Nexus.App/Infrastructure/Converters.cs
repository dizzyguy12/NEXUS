namespace Nexus.App.Infrastructure;

using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;

/// <summary>Formatting helpers shared by converters and view models.</summary>
public static class Format
{
    /// <summary>Formats a byte count the way a file manager would.</summary>
    public static string Bytes(long? bytes)
    {
        if (bytes is not { } value || value < 0)
        {
            return string.Empty;
        }

        if (value < 1024)
        {
            return value == 1 ? "1 byte" : $"{value} bytes";
        }

        string[] units = ["KB", "MB", "GB", "TB", "PB"];
        double size = value;
        var unit = -1;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return size >= 100
            ? size.ToString("0", CultureInfo.CurrentCulture) + " " + units[unit]
            : size.ToString("0.#", CultureInfo.CurrentCulture) + " " + units[unit];
    }

    /// <summary>Formats a timestamp relative to now, falling back to a date when it is old.</summary>
    public static string Relative(DateTimeOffset? value)
    {
        if (value is not { } instant)
        {
            return string.Empty;
        }

        var span = DateTimeOffset.Now - instant.ToLocalTime();

        if (span.TotalSeconds < 0)
        {
            return "just now";
        }

        if (span.TotalSeconds < 45)
        {
            return "just now";
        }

        if (span.TotalMinutes < 60)
        {
            var minutes = (int)span.TotalMinutes;
            return minutes <= 1 ? "1 min ago" : $"{minutes} min ago";
        }

        if (span.TotalHours < 24)
        {
            var hours = (int)span.TotalHours;
            return hours == 1 ? "1 hour ago" : $"{hours} hours ago";
        }

        if (span.TotalDays < 7)
        {
            var days = (int)span.TotalDays;
            return days == 1 ? "yesterday" : $"{days} days ago";
        }

        var local = instant.ToLocalTime();
        return local.Year == DateTimeOffset.Now.Year
            ? local.ToString("d MMM", CultureInfo.CurrentCulture)
            : local.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    /// <summary>Formats a duration for the search timing readout.</summary>
    public static string Duration(TimeSpan span) =>
        span.TotalSeconds < 1
            ? span.TotalMilliseconds.ToString("0", CultureInfo.CurrentCulture) + " ms"
            : span.TotalSeconds.ToString("0.00", CultureInfo.CurrentCulture) + " s";

    /// <summary>Formats a count with thousands separators.</summary>
    public static string Count(long value) => value.ToString("N0", CultureInfo.CurrentCulture);

    /// <summary>Shortens a path so the meaningful tail stays visible.</summary>
    public static string ShortenPath(string? path, int maxLength = 62)
    {
        if (string.IsNullOrEmpty(path) || path.Length <= maxLength)
        {
            return path ?? string.Empty;
        }

        var segments = path.Split(System.IO.Path.DirectorySeparatorChar);
        if (segments.Length <= 2)
        {
            return "…" + path[^Math.Min(maxLength, path.Length)..];
        }

        var root = segments[0];
        var tail = new List<string>();
        var length = root.Length + 4;

        for (var i = segments.Length - 1; i >= 1; i--)
        {
            if (length + segments[i].Length + 1 > maxLength)
            {
                break;
            }

            tail.Insert(0, segments[i]);
            length += segments[i].Length + 1;
        }

        return tail.Count == 0
            ? path[..maxLength] + "…"
            : root + System.IO.Path.DirectorySeparatorChar + "…" +
              System.IO.Path.DirectorySeparatorChar + string.Join(System.IO.Path.DirectorySeparatorChar, tail);
    }
}

/// <summary>Maps a boolean to <see cref="Visibility"/>. <c>Invert</c> as parameter flips it.</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (string.Equals(parameter as string, "Invert", StringComparison.OrdinalIgnoreCase))
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility.Visible;
}

/// <summary>Shows an element only when a string has content.</summary>
public sealed class StringToVisibilityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasText = value is string s && !string.IsNullOrWhiteSpace(s);
        if (string.Equals(parameter as string, "Invert", StringComparison.OrdinalIgnoreCase))
        {
            hasText = !hasText;
        }

        return hasText ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Shows an element only when a collection has items.</summary>
public sealed class CountToVisibilityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var count = value switch
        {
            int i => i,
            long l => (int)l,
            System.Collections.ICollection c => c.Count,
            _ => 0,
        };

        var visible = count > 0;
        if (string.Equals(parameter as string, "Invert", StringComparison.OrdinalIgnoreCase))
        {
            visible = !visible;
        }

        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Shows an element only when the bound object is non-null.</summary>
public sealed class ObjectToVisibilityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var visible = value is not null;
        if (string.Equals(parameter as string, "Invert", StringComparison.OrdinalIgnoreCase))
        {
            visible = !visible;
        }

        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Maps a <see cref="ResultKind"/> onto its icon geometry.</summary>
public sealed class ResultKindToIconConverter : IValueConverter
{
    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = value is ResultKind kind ? kind switch
        {
            ResultKind.Folder => "Icon.Kind.Folder",
            ResultKind.Document => "Icon.Kind.Document",
            ResultKind.Image => "Icon.Kind.Image",
            ResultKind.Video => "Icon.Kind.Video",
            ResultKind.Audio => "Icon.Kind.Audio",
            ResultKind.Code => "Icon.Kind.Code",
            ResultKind.Archive => "Icon.Kind.Archive",
            ResultKind.Model3D => "Icon.Kind.Model3D",
            ResultKind.Data => "Icon.Kind.Data",
            ResultKind.Project => "Icon.Kind.Project",
            ResultKind.Repository => "Icon.Kind.Repository",
            ResultKind.WebPage => "Icon.Kind.WebPage",
            ResultKind.Resource => "Icon.Kind.Resource",
            ResultKind.Executable => "Icon.Kind.Executable",
            ResultKind.Font => "Icon.Kind.Font",
            _ => "Icon.Kind.File",
        } : "Icon.Kind.File";

        return Application.Current?.TryFindResource(key);
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Gives each result kind a stable accent colour so the eye can sort a dense list by
/// shape and hue before reading a single word.
/// </summary>
public sealed class ResultKindToBrushConverter : IValueConverter
{
    private static readonly Dictionary<ResultKind, Color> Palette = new()
    {
        [ResultKind.Folder] = Color.FromRgb(0xF0, 0xA8, 0x3C),
        [ResultKind.Document] = Color.FromRgb(0x8F, 0xA4, 0xB8),
        [ResultKind.Image] = Color.FromRgb(0x63, 0xD4, 0x9B),
        [ResultKind.Video] = Color.FromRgb(0x7C, 0xB8, 0xF5),
        [ResultKind.Audio] = Color.FromRgb(0xB4, 0x92, 0xE8),
        [ResultKind.Code] = Color.FromRgb(0x22, 0xE2, 0xEC),
        [ResultKind.Archive] = Color.FromRgb(0xD0, 0xA2, 0x6E),
        [ResultKind.Model3D] = Color.FromRgb(0x4E, 0xD8, 0xC4),
        [ResultKind.Data] = Color.FromRgb(0x9A, 0xB0, 0xC4),
        [ResultKind.Project] = Color.FromRgb(0x22, 0xE2, 0xEC),
        [ResultKind.Repository] = Color.FromRgb(0xC4, 0xF6, 0xFC),
        [ResultKind.WebPage] = Color.FromRgb(0x6E, 0xC6, 0xE0),
        [ResultKind.Resource] = Color.FromRgb(0x4E, 0xD8, 0xC4),
        [ResultKind.Executable] = Color.FromRgb(0xF2, 0x54, 0x5B),
        [ResultKind.Font] = Color.FromRgb(0xC8, 0xB0, 0x8A),
    };

    private static readonly Dictionary<ResultKind, SolidColorBrush> Cache = [];

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var kind = value is ResultKind k ? k : ResultKind.File;

        if (Cache.TryGetValue(kind, out var cached))
        {
            return cached;
        }

        var colour = Palette.TryGetValue(kind, out var c) ? c : Color.FromRgb(0x5E, 0x72, 0x85);
        var brush = new SolidColorBrush(colour);
        brush.Freeze();
        Cache[kind] = brush;
        return brush;
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Maps provider health onto the status dot colour.</summary>
public sealed class ProviderHealthToBrushConverter : IValueConverter
{
    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = value is ProviderHealth health ? health switch
        {
            ProviderHealth.Ready => "Nexus.Status.Success",
            ProviderHealth.RateLimited => "Nexus.Status.Warning",
            ProviderHealth.Unauthorized or ProviderHealth.Error => "Nexus.Status.Danger",
            _ => "Nexus.Status.Idle",
        } : "Nexus.Status.Idle";

        return Application.Current?.TryFindResource(key);
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Formats a byte count for display.</summary>
public sealed class BytesConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Format.Bytes(value switch { long l => l, int i => i, null => null, _ => null });

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Formats a timestamp relative to now.</summary>
public sealed class RelativeTimeConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Format.Relative(value as DateTimeOffset?);

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Formats a count with thousands separators.</summary>
public sealed class CountConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            long l => Format.Count(l),
            int i => Format.Count(i),
            _ => string.Empty,
        };

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Formats a <see cref="SearchMode"/> for chip labels.</summary>
public sealed class ModeLabelConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is SearchMode mode ? SearchModes.Label(mode) : string.Empty;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>True when the bound value equals the converter parameter. Used by mode chips.</summary>
public sealed class EqualityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value?.ToString()?.Equals(parameter?.ToString(), StringComparison.OrdinalIgnoreCase) == true;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true && parameter is not null ? parameter : Binding.DoNothing;
}

/// <summary>True when the first two bound values compare equal.</summary>
public sealed class MultiEqualityConverter : IMultiValueConverter
{
    /// <inheritdoc />
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is null || values[1] is null)
        {
            return false;
        }

        return values[0].Equals(values[1]);
    }

    /// <inheritdoc />
    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Multiplies a double by the parameter. Used for proportional layout maths in XAML.</summary>
public sealed class ScaleConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var input = value is double d ? d : 0;
        var factor = double.TryParse(parameter as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)
            ? f
            : 1;
        return input * factor;
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Resolves an icon resource key into its geometry, for data-driven icon lists.</summary>
public sealed class IconKeyToGeometryConverter : IValueConverter
{
    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string key ? Application.Current?.TryFindResource(key) : null;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Shows a workspace only when it is the active one. Every workspace stays loaded so
/// switching back is instant and scroll position survives, which a ContentControl swap
/// would discard.
/// </summary>
public sealed class WorkspaceVisibilityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
