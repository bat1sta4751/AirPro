using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AirPro.Core.Config;

public enum QualityPreset
{
    Balanced720p,
    Standard1080p,
    High1440p,
    Ultra4K,
    Custom
}

public enum VideoCodecPreference
{
    HevcH265,
    H264
}

public enum DecoderEnginePreference
{
    AutoHardware,
    MediaFoundationHardware,
    FfmpegSoftware
}

public enum MdnsEnginePreference
{
    Auto,
    BuiltInMulticast,
    BonjourDnssd
}

public enum PinAccessMode
{
    None,
    FixedPin,
    RandomPin
}

public sealed class AirProSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static bool IsPortableMode { get; } =
        File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt"));

    public static string SettingsDirectory { get; } = IsPortableMode
        ? Path.Combine(AppContext.BaseDirectory, "Data")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AirPro");

    public static string SettingsFilePath => Path.Combine(SettingsDirectory, "settings.json");

    // Identity & Discovery
    public string DeviceName { get; set; } = $"AirPro ({Environment.MachineName})";
    public string MacAddress { get; set; } = GenerateDefaultMac();
    public string DeviceUuid { get; set; } = Guid.NewGuid().ToString().ToLowerInvariant();
    public string Ed25519SeedBase64 { get; set; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    // General & Window Behavior
    public bool StartWithWindows { get; set; } = false;
    public bool StartMinimizedToTray { get; set; } = true;
    public bool AutoOpenOnConnect { get; set; } = true;
    public bool AutoCloseOnDisconnect { get; set; } = true;
    public bool AutoResizeOnOrientationChange { get; set; } = true;
    public bool AlwaysOnTop { get; set; } = false;
    public bool KeepDisplayAwake { get; set; } = true;
    public bool BorderlessWindow { get; set; } = true;
    public double WindowScreenFillPercent { get; set; } = 85.0; // 40% - 100%
    public bool ShowStatsOverlay { get; set; } = false;
    public string ScreenshotFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "AirPro");

    // Video & Performance
    public QualityPreset QualityPreset { get; set; } = QualityPreset.High1440p;
    public int CustomWidth { get; set; } = 2560;
    public int CustomHeight { get; set; } = 1440;
    public int TargetFps { get; set; } = 60; // 30, 60, 120
    public VideoCodecPreference VideoCodec { get; set; } = VideoCodecPreference.HevcH265;
    public DecoderEnginePreference DecoderEngine { get; set; } = DecoderEnginePreference.AutoHardware;
    public bool LowLatencyMode { get; set; } = true;
    public bool EnableVSync { get; set; } = true;
    public bool OverscanCompensation { get; set; } = false;

    // Audio
    public bool EnableAudio { get; set; } = true;
    public double AudioVolume { get; set; } = 1.0; // 0.0 - 1.0
    public bool AudioMuted { get; set; } = false;
    public int AudioBufferMs { get; set; } = 35; // 15 - 120 ms
    public int AudioSyncOffsetMs { get; set; } = 0; // -200 to +200 ms

    // Network & Security
    public MdnsEnginePreference MdnsEngine { get; set; } = MdnsEnginePreference.Auto;
    public int RtspPort { get; set; } = 7000;
    public int MirrorVideoPort { get; set; } = 7100;
    public int EventPort { get; set; } = 7001;
    public int AudioDataPort { get; set; } = 6000;
    public int AudioControlPort { get; set; } = 6001;
    public int TimingPort { get; set; } = 6002;
    public PinAccessMode PinMode { get; set; } = PinAccessMode.None;
    public string FixedPin { get; set; } = "1234";
    public int DisconnectTimeoutSeconds { get; set; } = 12;

    public (int Width, int Height) GetEffectiveResolution()
    {
        return QualityPreset switch
        {
            QualityPreset.Balanced720p => (1280, 720),
            QualityPreset.Standard1080p => (1920, 1080),
            QualityPreset.High1440p => (2560, 1440),
            QualityPreset.Ultra4K => (3840, 2160),
            QualityPreset.Custom => (Math.Clamp(CustomWidth, 640, 3840), Math.Clamp(CustomHeight, 480, 2160)),
            _ => (1920, 1080)
        };
    }

    public byte[] GetEd25519Seed()
    {
        try
        {
            var bytes = Convert.FromBase64String(Ed25519SeedBase64);
            if (bytes.Length == 32) return bytes;
        }
        catch { }

        var fresh = RandomNumberGenerator.GetBytes(32);
        Ed25519SeedBase64 = Convert.ToBase64String(fresh);
        return fresh;
    }

    public AirProSettings Clone()
    {
        string json = JsonSerializer.Serialize(this, JsonOptions);
        return JsonSerializer.Deserialize<AirProSettings>(json, JsonOptions) ?? new AirProSettings();
    }

    public void Sanitize()
    {
        DeviceName = string.IsNullOrWhiteSpace(DeviceName)
            ? "AirPro"
            : DeviceName.Trim()[..Math.Min(DeviceName.Trim().Length, 63)];
        WindowScreenFillPercent = Math.Clamp(WindowScreenFillPercent, 40.0, 100.0);
        CustomWidth = Math.Clamp(CustomWidth, 640, 3840);
        CustomHeight = Math.Clamp(CustomHeight, 480, 2160);
        TargetFps = Math.Clamp(TargetFps, 24, 120);
        AudioVolume = Math.Clamp(AudioVolume, 0.0, 1.0);
        AudioBufferMs = Math.Clamp(AudioBufferMs, 15, 150);
        AudioSyncOffsetMs = Math.Clamp(AudioSyncOffsetMs, -200, 200);
        RtspPort = RtspPort is >= 1024 and <= 65535 ? RtspPort : 7000;
        MirrorVideoPort = MirrorVideoPort is >= 1024 and <= 65535 ? MirrorVideoPort : 7100;
        EventPort = EventPort is >= 1024 and <= 65535 ? EventPort : 7001;
        AudioDataPort = AudioDataPort is >= 1024 and <= 65535 ? AudioDataPort : 6000;
        AudioControlPort = AudioControlPort is >= 1024 and <= 65535 ? AudioControlPort : 6001;
        TimingPort = TimingPort is >= 1024 and <= 65535 ? TimingPort : 6002;
        DisconnectTimeoutSeconds = Math.Clamp(DisconnectTimeoutSeconds, 4, 60);
    }

    public static AirProSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string json = File.ReadAllText(SettingsFilePath);
                var loaded = JsonSerializer.Deserialize<AirProSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    loaded.Sanitize();
                    return loaded;
                }
            }
        }
        catch { }

        var defaults = new AirProSettings();
        defaults.Save();
        return defaults;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            string json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(SettingsFilePath, json);
        }
        catch { }
    }

    private static string GenerateDefaultMac()
    {
        var b = RandomNumberGenerator.GetBytes(6);
        b[0] = (byte)((b[0] & 0xFE) | 0x02); // locally administered unicast
        return string.Join(":", b.Select(x => x.ToString("X2")));
    }
}
