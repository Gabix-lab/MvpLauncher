using System;

namespace MvpLauncher.Infrastructure
{
    public static class DiscordSyncConfig
    {
        // Élesben a bot a Bot-Hostingon fut, a nyilvános HTTPS címen.
        // Fejlesztéskor a bot processze a localhost:3000-en figyel.
        // A feloldás sorrendje:
        //   1. MVP_DISCORD_API környezeti változó (teszthez / gyors váltáshoz)
        //   2. a beégetett cím (éles, Bot-Hosting)
        public const string DefaultApiBase = "https://dripgrx0dw.apps.bot-hosting.cloud";

        public static string ApiBase =>
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MVP_DISCORD_API"))
                ? DefaultApiBase
                : Environment.GetEnvironmentVariable("MVP_DISCORD_API")!.TrimEnd('/');

        public const int SettingsDebounceMs = 2000;
        public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    }
}
