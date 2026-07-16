using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace Relay;

/// <summary>
/// The bridge itself. Driven only by <see cref="RelayPatch"/>'s in-level coroutine — see the
/// lifecycle note in <see cref="Relay.Awake"/> for why that matters.
///
/// Two halves:
///   • <b>Sender</b> (co-op client): sums every mod's reported levels and tells the master.
///   • <b>Receiver</b> (master): applies the sender's totals to ITS replica of that player,
///     which is the copy the simulation actually reads.
///
/// Safety rules, all load-bearing:
///   • The master's StatsManager dictionaries are NEVER written. The host is the only peer
///     that saves (<c>StatsManager.SaveGame</c> returns early unless master) and it
///     serializes dictionaries only, so a client's bonus can never reach the host's .es3.
///     It lives on live components and in a Character Stats overlay, both of which die with
///     the scene or the player.
///   • The player is resolved from the event's SENDER actor number, never the payload — the
///     mirror of the game's own OwnerOnlyRPC. An event can only ever speak for its own player.
///   • Per-instance bookkeeping is keyed to the component we applied to, so a respawned avatar
///     re-baselines instead of stacking a second bonus.
/// </summary>
internal static class RelayBridge
{
    private const byte EventReport = 117;   // client → master: my bridged levels
    private const byte EventAck = 118;      // master → sender: I am running Relay, bridge on
    private const string Magic = "headclef.Relay";
    private const float Eps = 0.001f;

    // Re-send every N ticks (~10s at the 0.5s tick) even when nothing changed, so a host that
    // started listening late still learns our totals — and so the ack keeps refreshing.
    private const int HeartbeatTicks = 20;
    private const float AckTimeout = 15f;   // > heartbeat, so a live host never looks dead

    // Wire order. PerLevel mirrors the game's own derivation (PhysGrabber: grabStrength +=
    // lvl * 0.2f, throwStrength += lvl * 0.3f); CsKeys are Character Stats' short names.
    private static readonly string[] StatNames =
    {
        Relay.StatGrabStrength, Relay.StatTumbleLaunch, Relay.StatThrow, Relay.StatTumbleWings
    };
    private static readonly float[] PerLevel = { 0.2f, 1f, 0.3f, 1f };
    private static readonly string[] CsKeys = { "Strength", "Launch", "Throw", "Tumble Wings" };

    // ── Contributions (this machine's local player) ──
    private static readonly Dictionary<string, int[]> _sources = new();

    // ── Sender state ──
    private static bool _subscribed;
    private static int _ticksSinceSend;
    private static float _lastAck = -999f;
    private static readonly int[] _lastSent = { -1, -1, -1, -1 };

    // ── Receiver state (master) ──
    private static readonly Dictionary<int, int[]> _desired = new();
    private static readonly Dictionary<(int actor, int stat), AppliedStat> _applied = new();

    private sealed class AppliedStat
    {
        public UnityEngine.Object? component;   // instance we applied to — a new spawn rebaselines
        public float baseValue;                 // the player's value without our bonus
        public float lastWritten;               // exactly what we last wrote (base + bonus)
    }

    // ══════════════════════ API backing ══════════════════════

    internal static void Report(string sourceId, string statName, int levels)
    {
        if (string.IsNullOrEmpty(sourceId)) return;
        int idx = Array.IndexOf(StatNames, statName);
        if (idx < 0) return;

        if (!_sources.TryGetValue(sourceId, out var arr))
        {
            arr = new int[StatNames.Length];
            _sources[sourceId] = arr;
        }
        arr[idx] = Mathf.Max(0, levels);
    }

    internal static void Clear(string sourceId)
    {
        if (!string.IsNullOrEmpty(sourceId))
            _sources.Remove(sourceId);
    }

    /// <summary>Sum every contributor, per stat. This is why there is one bridge and not one
    /// per mod: a single writer that adds everything up cannot fight itself.</summary>
    private static int[] Totals()
    {
        var totals = new int[StatNames.Length];
        foreach (var arr in _sources.Values)
            for (int i = 0; i < totals.Length; i++)
                totals[i] += arr[i];
        return totals;
    }

    internal static bool CanDeliver
    {
        get
        {
            try
            {
                // Single player: our own writes are the simulation. Nothing to bridge.
                if (!SemiFunc.IsMultiplayer()) return true;
                // Host: same — the master reads its own components, which are ours.
                if (SemiFunc.IsMasterClientOrSingleplayer()) return true;
                // Client: only if the switch is on AND the host proved it runs Relay too.
                if (!Relay.Enabled.Value) return false;
                return Time.unscaledTime - _lastAck < AckTimeout;
            }
            catch { return false; }
        }
    }

    // ══════════════════════ Lifecycle ══════════════════════

    /// <summary>
    /// The ONLY place that may touch Photon. Called twice a second from the in-level coroutine.
    /// </summary>
    internal static void Tick()
    {
        try
        {
            if (!Relay.Enabled.Value) { Teardown(); return; }
            if (!SemiFunc.IsMultiplayer()) { Teardown(); return; }

            // IsMessageQueueRunning is false while PUN loads a synced scene on join. Stay out
            // of Photon entirely until the room is live and the queue is pumping.
            if (!PhotonNetwork.InRoom || !PhotonNetwork.IsMessageQueueRunning) return;

            Subscribe();   // master listens for reports; client listens for the ack

            if (PhotonNetwork.IsMasterClient) ReceiverTick();
            else SenderTick();
        }
        catch (Exception ex)
        {
            Relay.Logger.LogDebug($"Relay tick skipped: {ex.Message}");
        }
    }

    /// <summary>Level ended, run reset, or the switch went off: drop the subscription and the
    /// per-instance tracking. Reported levels survive — they are just data, and clients
    /// re-broadcast on the next level anyway.</summary>
    internal static void Teardown()
    {
        Unsubscribe();
        _applied.Clear();
        _desired.Clear();
        _lastSent[0] = _lastSent[1] = _lastSent[2] = _lastSent[3] = -1;
        _ticksSinceSend = 0;
        _lastAck = -999f;
    }

    private static void Subscribe()
    {
        if (_subscribed) return;
        try
        {
            if (PhotonNetwork.NetworkingClient == null) return;
            PhotonNetwork.NetworkingClient.EventReceived += OnEvent;
            _subscribed = true;
        }
        catch { /* try again next tick */ }
    }

    private static void Unsubscribe()
    {
        if (!_subscribed) return;
        try
        {
            if (PhotonNetwork.NetworkingClient != null)
                PhotonNetwork.NetworkingClient.EventReceived -= OnEvent;
        }
        catch { /* going away anyway */ }
        _subscribed = false;
    }

    // ══════════════════════ Sender (co-op client) ══════════════════════

    private static void SenderTick()
    {
        if (!SemiFunc.RunIsLevel()) return;

        var totals = Totals();
        bool changed = false;
        for (int i = 0; i < totals.Length; i++)
            if (totals[i] != _lastSent[i]) changed = true;

        _ticksSinceSend++;
        if (!changed && _ticksSinceSend < HeartbeatTicks) return;

        PhotonNetwork.RaiseEvent(
            EventReport,
            new object[] { Magic, totals[0], totals[1], totals[2], totals[3] },
            new RaiseEventOptions { Receivers = ReceiverGroup.MasterClient },
            SendOptions.SendReliable);

        for (int i = 0; i < totals.Length; i++) _lastSent[i] = totals[i];
        _ticksSinceSend = 0;

        if (changed)
            Relay.Logger.LogDebug(
                $"Relay sent: Strength {totals[0]}, Launch {totals[1]}, Throw {totals[2]}, Wings {totals[3]}.");
    }

    // ══════════════════════ Receiver (master) ══════════════════════

    private static void OnEvent(EventData photonEvent)
    {
        try
        {
            if (photonEvent.CustomData is not object[] data || data.Length < 1) return;
            if (data[0] is not string magic || magic != Magic) return;

            if (photonEvent.Code == EventAck)
            {
                // Only the current master can vouch for the bridge being live.
                if (PhotonNetwork.MasterClient != null &&
                    photonEvent.Sender == PhotonNetwork.MasterClient.ActorNumber)
                    _lastAck = Time.unscaledTime;
                return;
            }

            if (photonEvent.Code != EventReport) return;
            if (!PhotonNetwork.IsMasterClient) return;
            if (data.Length < 5) return;

            var levels = new int[StatNames.Length];
            for (int i = 0; i < levels.Length; i++)
            {
                if (data[i + 1] is not int lvl) return;
                levels[i] = Mathf.Max(0, lvl);
            }

            // Keyed by the SENDER's actor number — an event can only ever affect its own player.
            _desired[photonEvent.Sender] = levels;

            // Tell them we are really here, so effects that cost something locally can gate on it.
            PhotonNetwork.RaiseEvent(
                EventAck,
                new object[] { Magic },
                new RaiseEventOptions { TargetActors = new[] { photonEvent.Sender } },
                SendOptions.SendReliable);
        }
        catch (Exception ex)
        {
            Relay.Logger.LogDebug($"Relay event ignored: {ex.Message}");
        }
    }

    private static void ReceiverTick()
    {
        if (!SemiFunc.RunIsLevel() || _desired.Count == 0) return;
        if (GameDirector.instance == null) return;

        foreach (var pair in _desired)
        {
            var avatar = AvatarFromActor(pair.Key);
            if (avatar == null) continue;

            for (int stat = 0; stat < StatNames.Length; stat++)
            {
                ReconcileStat(pair.Key, avatar, stat, pair.Value[stat]);
                SetOverlay(avatar, stat, pair.Value[stat]);
            }
        }
    }

    private static PlayerAvatar? AvatarFromActor(int actorNumber)
    {
        foreach (var player in SemiFunc.PlayerGetList())
        {
            if (player == null || player.isLocal || player.photonView == null) continue;
            if (player.photonView.OwnerActorNr == actorNumber) return player;
        }
        return null;
    }

    /// <summary>
    /// Keep <c>component value == base + perLevel × desired</c>, deriving the true base from
    /// what we last wrote:
    ///   • cur &gt; lastWritten → the game added on top (a vanilla pickup, or PhysGrabber's
    ///     <c>+=</c> spawn derivation) → fold the extra into the base;
    ///   • cur &lt; lastWritten → the game re-assigned it (PlayerTumble.Setup and PlayerAvatar
    ///     write the dictionary value straight over our bonus at spawn) → that IS the new base.
    /// Idempotent, so racing the spawn derivation costs at most one tick.
    /// </summary>
    private static void ReconcileStat(int actor, PlayerAvatar avatar, int stat, int desired)
    {
        var component = StatComponent(avatar, stat);
        if (component == null) return;

        float cur = StatGet(avatar, stat);
        var key = (actor, stat);

        if (!_applied.TryGetValue(key, out var applied) || applied.component != component)
        {
            if (desired == 0) return; // nothing wanted, nothing applied to this instance
            applied = new AppliedStat { component = component, baseValue = cur, lastWritten = cur };
            _applied[key] = applied;
        }
        else if (cur > applied.lastWritten + Eps)
        {
            applied.baseValue += cur - applied.lastWritten;
        }
        else if (cur < applied.lastWritten - Eps)
        {
            applied.baseValue = cur;
        }

        float want = applied.baseValue + PerLevel[stat] * desired;
        if (Mathf.Abs(want - cur) > Eps) StatSet(avatar, stat, want);
        applied.lastWritten = StatGet(avatar, stat); // read back — Launch rounds to int
    }

    private static UnityEngine.Object? StatComponent(PlayerAvatar avatar, int stat) => stat switch
    {
        0 or 2 => avatar.physGrabber,
        1 => avatar.tumble,
        3 => avatar,
        _ => null
    };

    private static float StatGet(PlayerAvatar avatar, int stat) => stat switch
    {
        0 => avatar.physGrabber.grabStrength,
        1 => avatar.tumble.tumbleLaunch,
        2 => avatar.physGrabber.throwStrength,
        3 => avatar.upgradeTumbleWings,
        _ => 0f
    };

    private static void StatSet(PlayerAvatar avatar, int stat, float value)
    {
        switch (stat)
        {
            case 0: avatar.physGrabber.grabStrength = value; break;
            case 1: avatar.tumble.tumbleLaunch = Mathf.RoundToInt(value); break;
            case 2: avatar.physGrabber.throwStrength = value; break;
            case 3: avatar.upgradeTumbleWings = value; break;
        }
    }

    // ══════════════════════ Character Stats overlay (soft dependency) ══════════════════════

    // Bridging the live component fixes the FORCE, because the game computes that from the
    // field. It does not fix anything that reads the LEVEL: on the host, Character Stats
    // caches the client's level from the master's dictionaries, which only carry the purchased
    // base — and we must never write those. So consumers like Increase Tumble Damage, which
    // scales enemy damage by the Launch LEVEL, would still see the base and scale by nothing.
    //
    // Character Stats' temporary-bonus overlay is exactly the right channel: GetUpgradeLevel
    // returns cached level + temporary bonus, and the bonus never touches a dictionary and is
    // never saved. This is the same mechanism Berserk already uses for its own overlay.
    //
    // Soft dependency: if Character Stats is not installed we simply bridge the force and skip
    // the overlay, so Relay never forces the dependency onto a mod that does not want it.

    private static bool? _csPresent;

    private static bool CsPresent
    {
        get
        {
            _csPresent ??= BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("headclef.CharacterStats");
            return _csPresent.Value;
        }
    }

    private static void SetOverlay(PlayerAvatar avatar, int stat, int levels)
    {
        if (!CsPresent) return;
        try
        {
            string steamId = SemiFunc.PlayerGetSteamID(avatar);
            if (string.IsNullOrEmpty(steamId)) return;
            SetOverlayImpl(steamId, CsKeys[stat], levels);
        }
        catch (Exception ex)
        {
            _csPresent = false; // don't retry every tick if the API moved
            Relay.Logger.LogDebug($"Relay overlay skipped: {ex.Message}");
        }
    }

    // Kept out of line so the Character Stats type is only resolved when it is really installed.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SetOverlayImpl(string steamId, string key, int amount)
    {
        if (amount > 0)
            Character_Stats.Character_Stats.SetTemporaryBonus(steamId, key, amount);
        else
            Character_Stats.Character_Stats.ClearTemporaryBonus(steamId, key);
    }
}
