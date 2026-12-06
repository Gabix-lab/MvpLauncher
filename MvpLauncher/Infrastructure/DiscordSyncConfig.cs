using System;

namespace MvpLauncher.Infrastructure
{
    public static class DiscordSyncConfig
    {
        // Fejlesztéskor a bot processze a localhost:3000-en figyel.
        // Élesben ide kerül a hosting nyilvános címe (pl. https://api.domain.hu).
        public const string ApiBase = "http://localhost:3000";
        public const int SettingsDebounceMs = 2000;
        public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    }
}
