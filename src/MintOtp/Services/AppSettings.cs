namespace MintOtp.Services;

/// <summary>Only presentation and behavior preferences are persisted.</summary>
public sealed class AppSettings
{
    public bool AlwaysOnTop { get; set; }
    public bool MonitorClipboard { get; set; } = true;
    public bool AutoShow { get; set; } = true;
    public bool AutoCopy { get; set; }
    public bool ClearClipboardAfter30Seconds { get; set; }
    public bool CloseToTray { get; set; } = true;
    public bool CompactMode { get; set; }
    public bool GeneratePasswordForEvery2FA { get; set; }
}
