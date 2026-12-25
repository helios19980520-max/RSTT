using System.Globalization;

namespace RSTT.App.ViewModels;

public static class ByteSize
{
    public static string Format(long bytes)
    {
        var megabytes = bytes / 1024d / 1024d;
        return megabytes >= 1024
            ? string.Create(CultureInfo.InvariantCulture, $"{megabytes / 1024:0.#} GB")
            : string.Create(CultureInfo.InvariantCulture, $"{megabytes:0} MB");
    }
}
