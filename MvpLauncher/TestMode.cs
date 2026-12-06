using System;
using System.IO;

namespace MvpLauncher
{
    /// <summary>
    /// Háttér-tesztelési mód. Ha a MVP_TEST_DIR környezeti változó be van
    /// állítva, a launcher nem nyúl a valódi felhasználói adatokhoz: külön
    /// mappát használ a beállításokhoz és a tokenhez, láthatatlanul indul,
    /// és a UI-teszt eredményét egy riportfájlba írja.
    ///
    /// Így a fejlesztő a gép használata közben is futtathat tesztet: nem
    /// lopja el a fókuszt, nem takarja el a képernyőt, és nem írja felül
    /// a valódi párosítást vagy beállításokat.
    /// </summary>
    public static class TestMode
    {
        public static readonly string? DataDir = ResolveDataDir();

        public static bool Enabled => !string.IsNullOrEmpty(DataDir);

        private static string? ResolveDataDir()
        {
            try
            {
                var dir = Environment.GetEnvironmentVariable("MVP_TEST_DIR");
                if (string.IsNullOrWhiteSpace(dir)) return null;
                Directory.CreateDirectory(dir);
                return dir;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>A valódi vagy a teszt adatmappa.</summary>
        public static string ResolveDataDirectory(string fallback)
        {
            return DataDir ?? fallback;
        }

        /// <summary>Egy sor hozzáfűzése a riporthoz (MVP_TEST_REPORT).</summary>
        public static void Report(string line)
        {
            try
            {
                var path = Environment.GetEnvironmentVariable("MVP_TEST_REPORT");
                if (string.IsNullOrWhiteSpace(path)) return;
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch
            {
                // A riport írása soha ne döntse el a tesztet.
            }
        }
    }
}
