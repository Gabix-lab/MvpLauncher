using CmlLib.Core;
using System.IO;

namespace MvpLauncher
{
    /// <summary>
    /// Describes the per-version game instances. Every supported Minecraft version
    /// gets its own folder under <c>%APPDATA%\.mvlauncher\instances</c>, while the
    /// heavy, version-independent files (versions, libraries, assets, runtime)
    /// stay in the shared launcher folder.
    /// </summary>
    public static class GameInstance
    {
        public const string DefaultGameVersion = "1.19.4";

        public static readonly IReadOnlyList<string> SupportedGameVersions = new[]
        {
            "1.19.4",
            "1.20",
            "1.20.1"
        };

        // Directories Minecraft creates inside the game directory. Creating them
        // up front makes the isolation visible and lets the UI work immediately
        // after switching to a version that has never been launched.
        private static readonly string[] StandardDirectories =
        {
            "mods",
            "config",
            "logs",
            "resourcepacks",
            "shaderpacks",
            "saves",
            "crash-reports",
            "screenshots",
            "debug"
        };

        // Per-game data that used to live in the shared launcher root before
        // instances were introduced. Only the default version inherits it.
        private static readonly string[] LegacyGameEntries =
        {
            "mods",
            "config",
            "logs",
            "resourcepacks",
            "shaderpacks",
            "saves",
            "crash-reports",
            "screenshots",
            "debug",
            "options.txt",
            "optionsof.txt",
            "servers.dat",
            "usercache.json",
            "usernamecache.json",
            "realms_persistence.json",
            "fabric-version.marker",
            "assets-checked.marker"
        };

        public static string Normalize(string? gameVersion)
        {
            if (!string.IsNullOrWhiteSpace(gameVersion))
            {
                var trimmed = gameVersion.Trim();
                foreach (var supported in SupportedGameVersions)
                {
                    if (string.Equals(supported, trimmed, StringComparison.OrdinalIgnoreCase))
                        return supported;
                }
            }

            return DefaultGameVersion;
        }

        public static bool IsSupported(string? gameVersion)
        {
            if (string.IsNullOrWhiteSpace(gameVersion)) return false;

            var trimmed = gameVersion.Trim();
            foreach (var supported in SupportedGameVersions)
            {
                if (string.Equals(supported, trimmed, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public static string GetInstancesRoot(string sharedBasePath) =>
            Path.Combine(sharedBasePath, "instances");

        public static string GetInstancePath(string sharedBasePath, string gameVersion) =>
            Path.Combine(GetInstancesRoot(sharedBasePath), Normalize(gameVersion));

        /// <summary>
        /// Builds a <see cref="MinecraftPath"/> whose game directory is the instance
        /// folder, but whose versions/libraries/assets/runtime point at the shared
        /// launcher folder. CmlLib uses <c>BasePath</c> for the <c>--gameDir</c>
        /// argument, so this is what isolates all per-game data.
        /// </summary>
        public static MinecraftPath CreateMinecraftPath(string sharedBasePath, string gameVersion)
        {
            var shared = new MinecraftPath(sharedBasePath);
            var instance = new MinecraftPath(GetInstancePath(sharedBasePath, gameVersion))
            {
                Library = shared.Library,
                Versions = shared.Versions,
                Assets = shared.Assets,
                Resource = shared.Resource,
                Runtime = shared.Runtime
            };

            return instance;
        }

        public static void EnsureInstanceLayout(
            string sharedBasePath,
            string gameVersion,
            bool migrateLegacyData = true)
        {
            var normalizedVersion = Normalize(gameVersion);
            var instancePath = GetInstancePath(sharedBasePath, normalizedVersion);

            try { Directory.CreateDirectory(instancePath); } catch { }

            var migrationMarker = Path.Combine(instancePath, ".legacy-migrated");
            if (migrateLegacyData &&
                string.Equals(normalizedVersion, DefaultGameVersion, StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(migrationMarker))
            {
                MigrateLegacyGameData(sharedBasePath, instancePath);

                try
                {
                    File.WriteAllText(migrationMarker, DateTime.UtcNow.ToString("O"));
                }
                catch { }
            }

            foreach (var directory in StandardDirectories)
            {
                try
                {
                    Directory.CreateDirectory(Path.Combine(instancePath, directory));
                }
                catch { }
            }
        }

        private static void MigrateLegacyGameData(string sharedBasePath, string instancePath)
        {
            foreach (var entry in LegacyGameEntries)
            {
                var source = Path.Combine(sharedBasePath, entry);
                var destination = Path.Combine(instancePath, entry);

                var sourceIsDirectory = Directory.Exists(source);
                var sourceIsFile = File.Exists(source);
                if (!sourceIsDirectory && !sourceIsFile) continue;

                try
                {
                    if (sourceIsDirectory)
                    {
                        if (Directory.Exists(destination))
                        {
                            // Never merge into an existing instance. An empty
                            // directory (for example from an interrupted first
                            // start) can safely be replaced with the legacy data.
                            if (Directory.EnumerateFileSystemEntries(destination).Any())
                                continue;

                            Directory.Delete(destination);
                        }

                        Directory.Move(source, destination);
                    }
                    else
                    {
                        if (File.Exists(destination)) continue;

                        var parent = Path.GetDirectoryName(destination);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                        File.Move(source, destination);
                    }
                }
                catch
                {
                    // A locked file (for example a log file) must not prevent the
                    // launcher from starting. Fall back to a copy when possible.
                    try
                    {
                        if (sourceIsDirectory)
                        {
                            CopyDirectory(source, destination);
                        }
                        else if (!File.Exists(destination))
                        {
                            File.Copy(source, destination, overwrite: false);
                        }
                    }
                    catch { }
                }
            }
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);

            foreach (var file in Directory.GetFiles(source))
            {
                var target = Path.Combine(destination, Path.GetFileName(file));
                if (!File.Exists(target))
                    File.Copy(file, target, overwrite: false);
            }

            foreach (var directory in Directory.GetDirectories(source))
            {
                CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
            }
        }
    }
}
