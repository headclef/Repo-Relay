using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace Relay;

/// <summary>
/// Relay carries the stats R.E.P.O. refuses to let a co-op client own.
///
/// Grab Strength, Tumble Launch, Throw and Tumble Wings are consumed by the master client
/// only, and always from the master's OWN replica of the player, derived from ITS OWN
/// dictionaries — which never learn a client's modded levels. Every stat-writing RPC the
/// game has is guarded by <c>SemiFunc.MasterOnlyRPC</c>, so a client cannot push a value
/// through the game's own channel either. Without help, a client's levels for those four
/// stats simply do not exist as far as the simulation is concerned.
///
/// Relay is the one place that bridges them. Mods report what they want a player to have
/// (<see cref="Report"/>); Relay sums every contribution, sends it to the host over a custom
/// Photon event, and the host applies the total to its replica of that player.
///
/// It exists as its own mod for two reasons:
///   • <b>Correctness.</b> The applied fields are additive, and each writer has to derive
///     "the player's value without my bonus" from what it last wrote. Two mods doing that
///     independently on the same field cannot tell each other's changes apart from the
///     game's, so one retracting its bonus reads to the other as a spawn re-derivation and
///     it re-applies on top — doubling. One writer that sums all contributors makes the
///     whole class of bug impossible.
///   • <b>Independence.</b> Improve and Berserk both need this, but neither should have to
///     depend on the other. They depend on Relay instead, and Relay depends on nothing.
/// </summary>
[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public class Relay : BaseUnityPlugin
{
    private const string PluginGuid = "headclef.Relay";
    private const string PluginName = "Relay";
    private const string PluginVersion = "1.0.0";

    internal static Relay Instance { get; private set; } = null!;
    internal new static ManualLogSource Logger => Instance._logger;
    private ManualLogSource _logger => base.Logger;
    internal Harmony? Harmony { get; set; }

    // ── Config ──
    internal static ConfigEntry<bool> Enabled = null!;

    private void Awake()
    {
        Instance = this;
        this.gameObject.transform.parent = null;
        this.gameObject.hideFlags = HideFlags.HideAndDontSave;

        BindConfiguration();

        Harmony ??= new Harmony(Info.Metadata.GUID);
        Harmony.PatchAll();

        // NOTE: deliberately NO Photon work here. An earlier version of this bridge, which
        // lived inside Improve, subscribed to PhotonNetwork.NetworkingClient.EventReceived at
        // plugin Awake and polled PhotonNetwork from a per-frame Update. Multiplayer connect
        // broke: the public server list would not populate and picking a region hung the game
        // on a loading screen forever, with no exception in the log. Relay touches Photon only
        // from RelayBridge.Tick, driven by an in-level coroutine. Keep it that way.
        Logger.LogInfo($"{Info.Metadata.GUID} v{Info.Metadata.Version} has loaded!");
    }

    private void OnDestroy()
    {
        RelayBridge.Teardown();
        Harmony?.UnpatchSelf();
    }

    private void BindConfiguration()
    {
        Enabled = Config.Bind("Multiplayer", "Enabled", false,
            new ConfigDescription(
                "EXPERIMENTAL - OFF BY DEFAULT. Grab Strength, Tumble Launch, Throw and Tumble " +
                "Wings are simulated by R.E.P.O. on the host's machine, from the host's own copy " +
                "of your character, so as a co-op client they normally do nothing for you no " +
                "matter which mod grants them. Turn this on and your client reports those levels " +
                "to the host, where Relay applies them to the host's copy of you. The host must " +
                "also run Relay with this turned on - against a host without it, nothing happens " +
                "and nothing breaks. An earlier always-on version of this bridge broke multiplayer " +
                "connect (the server list would not load and picking a region hung the game), so " +
                "it is off unless you opt in. With it off, every mod behaves exactly as it does " +
                "without Relay installed - your other stats are unaffected either way, they " +
                "already work as a client."));
    }

    // ══════════════════════ Public API ══════════════════════

    /// <summary>The four stats Relay can carry, named as the game's own dictionaries are.</summary>
    public const string StatGrabStrength = "playerUpgradeStrength";
    public const string StatTumbleLaunch = "playerUpgradeLaunch";
    public const string StatThrow = "playerUpgradeThrow";
    public const string StatTumbleWings = "playerUpgradeTumbleWings";

    /// <summary>
    /// Report how many levels of <paramref name="statName"/> the LOCAL player should have from
    /// <paramref name="sourceId"/>, on top of what the host already knows about (their
    /// purchased upgrades). Call it whenever your number changes; Relay is idempotent and only
    /// sends when the total actually moves, so calling it on a timer is fine.
    ///
    /// Sources are independent: Relay sums them, so two mods granting Tumble Launch both land.
    /// Use a stable <paramref name="sourceId"/> (your plugin GUID) and <see cref="Clear"/> it
    /// when your effect ends.
    /// </summary>
    public static void Report(string sourceId, string statName, int levels)
        => RelayBridge.Report(sourceId, statName, levels);

    /// <summary>Drop every contribution from <paramref name="sourceId"/>.</summary>
    public static void Clear(string sourceId) => RelayBridge.Clear(sourceId);

    /// <summary>
    /// True when the bridge is actually able to deliver: the switch is on, we are in a
    /// multiplayer level, and either we are the host (nothing to deliver — our own writes land
    /// natively) or the host has answered our hello, proving it runs Relay with the bridge on.
    ///
    /// Gate any effect whose COST is local but whose BENEFIT is one of the four bridged stats
    /// on this — otherwise a client pays and receives nothing. Berserk does exactly that.
    /// </summary>
    public static bool CanDeliver => RelayBridge.CanDeliver;
}
