using Game.Settings;

namespace Cargo3.Briar;

public sealed partial class UiOptions
{
    internal const int CentralPartnerWaitDefault = 45;

    [SettingsUISection("Main", "Trade")]
    [SettingsUISlider(min = 1, max = 1440, step = 1)]
    public int PartnerWaitMinutes { get; set; } = CentralPartnerWaitDefault;
}
