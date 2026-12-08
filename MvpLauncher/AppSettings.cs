using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;

namespace MvpLauncher
{
    public class Profile
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "Offline";
        public string Uuid { get; set; } = "";
    }

    public class AppSettings
    {
        public List<Profile> Profiles { get; set; } = new();
        public string SelectedProfile { get; set; } = "";
        public int RamMb { get; set; } = 4096;
        public string Theme { get; set; } = "System";
        public string LauncherBehavior { get; set; } = "Hide";
        public string Language { get; set; } = "hu";
        public string JavaPreset { get; set; } = "Default";
        public string JavaArgs { get; set; } = "";
        public string SelectedGameVersion { get; set; } = GameInstance.DefaultGameVersion;
        public ObservableCollection<InstanceProfile> InstanceProfiles { get; set; } = new();
        public string SelectedInstanceProfile { get; set; } = "";
        public List<string> MultiLaunchAccounts { get; set; } = new();
        public double MultiLaunchDelaySeconds { get; set; } = 1.5;
        public bool AutoJoinServerEnabled { get; set; }
        public string AutoJoinServerAddress { get; set; } = "";

        public static string SettingsPath =>
            Path.Combine(
                TestMode.ResolveDataDirectory(
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        ".mvplauncher")),
                "settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    var json = File.ReadAllText(SettingsPath);
                    var s = JsonSerializer.Deserialize<AppSettings>(json);
                    if (s != null)
                    {
                        s.Normalize();
                        return s;
                    }
                }
            }
            catch { }

            return new AppSettings
            {
                Profiles = new List<Profile> { new Profile { Name = "Player" } },
                SelectedProfile = "Player",
                RamMb = 4096,
                Theme = "System",
                LauncherBehavior = "Hide",
                Language = "hu",
                JavaPreset = "Default",
                JavaArgs = "",
                SelectedGameVersion = GameInstance.DefaultGameVersion,
                InstanceProfiles = new ObservableCollection<InstanceProfile>(),
                SelectedInstanceProfile = "",
                MultiLaunchAccounts = new List<string>()
            };
        }

        public void Normalize()
        {
            if (Profiles == null)
                Profiles = new List<Profile>();

            Profiles.RemoveAll(p => p == null || string.IsNullOrWhiteSpace(p.Name));

            if (Profiles.Count == 0)
            {
                Profiles = new List<Profile> { new Profile { Name = "Player" } };
                SelectedProfile = "Player";
            }
            else if (string.IsNullOrEmpty(SelectedProfile))
            {
                SelectedProfile = Profiles[0].Name;
            }

            if (string.IsNullOrEmpty(Language)) Language = "hu";
            if (string.IsNullOrEmpty(JavaPreset)) JavaPreset = "Default";
            if (JavaArgs == null) JavaArgs = "";

            if (Theme != "Dark" && Theme != "Light" && Theme != "System")
                Theme = "System";

            if (LauncherBehavior != "Close" && LauncherBehavior != "Hide" && LauncherBehavior != "Nothing")
                LauncherBehavior = "Hide";

            SelectedGameVersion = GameInstance.Normalize(SelectedGameVersion);

            if (InstanceProfiles == null)
            {
                InstanceProfiles = new ObservableCollection<InstanceProfile>();
            }
            else
            {
                for (var i = InstanceProfiles.Count - 1; i >= 0; i--)
                {
                    var profile = InstanceProfiles[i];
                    if (profile == null || string.IsNullOrWhiteSpace(profile.Name))
                        InstanceProfiles.RemoveAt(i);
                }
            }

            if (MultiLaunchAccounts == null)
                MultiLaunchAccounts = new List<string>();

            if (double.IsNaN(MultiLaunchDelaySeconds) || double.IsInfinity(MultiLaunchDelaySeconds))
                MultiLaunchDelaySeconds = 1.5;
            MultiLaunchDelaySeconds = Math.Clamp(MultiLaunchDelaySeconds, 0, 60);

            if (AutoJoinServerAddress == null) AutoJoinServerAddress = "";
            AutoJoinServerAddress = AutoJoinServerAddress.Trim();
        }

        public void CopyFrom(AppSettings source)
        {
            if (source == null) return;

            source.Normalize();

            Profiles = new List<Profile>(source.Profiles);
            SelectedProfile = source.SelectedProfile;
            RamMb = source.RamMb;
            Theme = source.Theme;
            LauncherBehavior = source.LauncherBehavior;
            Language = source.Language;
            JavaPreset = source.JavaPreset;
            JavaArgs = source.JavaArgs;
            SelectedGameVersion = source.SelectedGameVersion;

            // Keep the same ObservableCollection instance so the existing WPF
            // bindings stay attached.
            InstanceProfiles.Clear();
            foreach (var profile in source.InstanceProfiles)
                InstanceProfiles.Add(profile);

            SelectedInstanceProfile = source.SelectedInstanceProfile;
            MultiLaunchAccounts = new List<string>(source.MultiLaunchAccounts);
            MultiLaunchDelaySeconds = source.MultiLaunchDelaySeconds;
            AutoJoinServerEnabled = source.AutoJoinServerEnabled;
            AutoJoinServerAddress = source.AutoJoinServerAddress;
        }

        public void Save()
        {
            try
            {
                var dir = Path.GetDirectoryName(SettingsPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var json = JsonSerializer.Serialize(this, new JsonSerializerOptions
                {
                    WriteIndented = true
                });
                File.WriteAllText(SettingsPath, json);
            }
            catch { }
        }
    }
}