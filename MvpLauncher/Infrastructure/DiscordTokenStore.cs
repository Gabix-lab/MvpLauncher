using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MvpLauncher.Infrastructure
{
    public sealed class DiscordAuthState
    {
        public string Token { get; set; } = "";
        public string DiscordId { get; set; } = "";
        public string Username { get; set; } = "";
    }

    public sealed class DiscordTokenStore
    {
        private static readonly byte[] Entropy =
            Encoding.UTF8.GetBytes("MvpLauncher.DiscordSync.v1");

        private readonly string _path;
        private readonly object _lock = new();

        public DiscordTokenStore()
        {
            _path = Path.Combine(
                TestMode.ResolveDataDirectory(
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        ".mvplauncher")),
                "discord-token.bin");
        }

        public DiscordAuthState? Load()
        {
            lock (_lock)
            {
                try
                {
                    if (!File.Exists(_path)) return null;

                    var protectedBytes = File.ReadAllBytes(_path);
                    var bytes = ProtectedData.Unprotect(
                        protectedBytes, Entropy, DataProtectionScope.CurrentUser);
                    var json = Encoding.UTF8.GetString(bytes);
                    var state = JsonSerializer.Deserialize<DiscordAuthState>(json);

                    if (state == null || string.IsNullOrWhiteSpace(state.Token))
                        return null;

                    return state;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[DiscordSync] Token betöltési hiba: {ex.Message}");
                    return null;
                }
            }
        }

        public bool Save(DiscordAuthState state)
        {
            lock (_lock)
            {
                try
                {
                    var dir = Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    var json = JsonSerializer.Serialize(state);
                    var bytes = ProtectedData.Protect(
                        Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.CurrentUser);

                    // Write to a temporary file first, so a crash never leaves a
                    // half-written token file behind.
                    var tempPath = _path + ".tmp";
                    File.WriteAllBytes(tempPath, bytes);
                    File.Move(tempPath, _path, true);
                    return true;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[DiscordSync] Token mentési hiba: {ex.Message}");
                    return false;
                }
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                try
                {
                    if (File.Exists(_path)) File.Delete(_path);

                    var tempPath = _path + ".tmp";
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[DiscordSync] Token törlési hiba: {ex.Message}");
                }
            }
        }
    }
}
