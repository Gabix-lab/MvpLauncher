using System.Globalization;

namespace MvpLauncher
{
    /// <summary>
    /// A beállítási mezők szövegének értelmezése. Külön osztályban van, hogy
    /// a WPF felület nélkül is tesztelhető legyen.
    /// </summary>
    public static class LaunchInputParser
    {
        /// <summary>
        /// Késleltetés másodpercben. A magyar "1,5" és a "1.5" alakot is
        /// elfogadja, és a végtelen/NaN értékeket elutasítja.
        /// </summary>
        public static bool TryParseDelaySeconds(string? raw, out double seconds)
        {
            var normalized = (raw ?? "").Trim().Replace(',', '.');
            return double.TryParse(
                       normalized,
                       NumberStyles.Float,
                       CultureInfo.InvariantCulture,
                       out seconds)
                   && !double.IsNaN(seconds)
                   && !double.IsInfinity(seconds);
        }

        /// <summary>
        /// "play.example.com", "play.example.com:25566", "minecraft://..."
        /// és "[::1]:25566" alakokat is kezel. Port nélkül null-t ad vissza,
        /// ilyenkor a CmlLib a 25565-ös alapértéket használja.
        /// </summary>
        public static (string Host, int? Port) ParseServerAddress(string? raw)
        {
            var value = (raw ?? "").Trim();
            if (value.Length == 0) return ("", null);

            const string scheme = "minecraft://";
            if (value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
                value = value.Substring(scheme.Length);

            value = value.TrimEnd('/');
            if (value.Length == 0) return ("", null);

            if (value[0] == '[')
            {
                var end = value.IndexOf(']');
                if (end > 0)
                {
                    var hostV6 = value.Substring(1, end - 1);
                    if (end + 1 == value.Length) return (hostV6, null);

                    if (end + 2 <= value.Length && value[end + 1] == ':' &&
                        int.TryParse(value.Substring(end + 2), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out var portV6) &&
                        portV6 > 0 && portV6 <= 65535)
                    {
                        return (hostV6, portV6);
                    }

                    // Hibás port (pl. "[::1]:abc") — ne próbáljunk belépni.
                    return ("", null);
                }
            }

            var colon = value.LastIndexOf(':');
            if (colon > 0 && value.IndexOf(':') == colon)
            {
                if (int.TryParse(value.Substring(colon + 1), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var port) &&
                    port > 0 && port <= 65535)
                {
                    return (value.Substring(0, colon), port);
                }

                // Egy kettőspont van, de a port hibás: érvénytelen cím.
                return ("", null);
            }

            return (value, null);
        }
    }
}
