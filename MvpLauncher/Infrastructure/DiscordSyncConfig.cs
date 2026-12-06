using System;

namespace MvpLauncher.Infrastructure
{
    public static class DiscordSyncConfig
    {
        // Fejlesztéskor a bot processze a localhost:3000-en figyel.
        // Élesben a hosting nyilvános címe (Bot-Hosting: a primary port
        // HTTPS címe). A feloldás sorrendje:
        //   1. MVP_DISCORD_API környezeti változó (teszthez / gyors váltáshoz)
        //   2. a beégetett cím (éles)
        public const string DefaultApiBase = "http://localhost:3000";

        public static string ApiBase =>
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MVP_DISCORD_API"))
                ? DefaultApiBase
                : Environment.GetEnvironmentVariable("MVP_DISCORD_API")!.TrimEnd('/');

        public const int SettingsDebounceMs = 2000;
        public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    }
}
