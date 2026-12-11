using Dalamud.Configuration;
using EspiGambaHelper.Core;

namespace EspiGambaHelper;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public int DiceMaximum { get; set; } = 10;
    public int VipBonus { get; set; } = 5;
    public bool SendTellsAutomatically { get; set; }
    public List<VipPlayer> Vips { get; set; } = [];
    public string PresetName { get; set; } = "";
    public string ThemeName { get; set; } = "";
    /// <summary>Record games into the local stats database as the gamba plugins announce them.</summary>
    public bool RecordLiveStats { get; set; } = true;
    /// <summary>Marbles a party or alliance member gets in a SimpleMarbles race, 1 to 4.</summary>
    public int MarblesPerPlayer { get; set; } = 1;
    /// <summary>Marbles a VIP gets instead, 1 to 4.</summary>
    public int MarblesPerVip { get; set; } = 2;
    /// <summary>The dealer is in their own party list. They only get marbles when this is set.</summary>
    public bool MarblesIncludeSelf { get; set; }
    // Enable is deliberately session-only: loading the plugin never starts giving out games or marbles.
}
