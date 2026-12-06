using System.Globalization;

namespace Snowcloak.UI;

internal static class ImageQuotaFormatter
{
    public static string Format(long usageBytes, long quotaBytes)
    {
        var usage = (usageBytes / 1024d / 1024d).ToString("0.#", CultureInfo.InvariantCulture);
        if (quotaBytes <= 0)
            return $"{usage} MiB used";
        var quota = (quotaBytes / 1024d / 1024d).ToString("0.#", CultureInfo.InvariantCulture);
        return $"{usage} of {quota} MiB";
    }
}
